using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Misc;
using Antlr4.Runtime.Tree;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Parser.Grammar;

namespace PhoenixmlDb.XQuery.Parser;

/// <summary>
/// Public API for parsing XQuery 3.1 source text into an abstract syntax tree (AST).
/// </summary>
/// <remarks>
/// <para>
/// This class provides two parsing strategies:
/// <list type="bullet">
///   <item><description><see cref="Parse(string)"/> — throws <see cref="XQueryParseException"/> on syntax errors. Use when you expect valid input and want fail-fast behavior.</description></item>
///   <item><description><see cref="TryParse"/> — returns <c>null</c> on failure and populates an error list. Use for IDE-style validation or when you want to report all errors without exceptions.</description></item>
/// </list>
/// </para>
/// <para>
/// The returned <see cref="XQueryExpression"/> AST can be inspected, transformed, or passed directly
/// to <c>QueryEngine.Compile</c> for compilation
/// and execution. This is useful for syntax validation without execution, AST-level transformations,
/// or building tooling such as formatters and linters.
/// </para>
/// </remarks>
/// <example>
/// <para>Parse and validate syntax:</para>
/// <code>
/// var parser = new XQueryParserFacade();
/// if (parser.TryParse("for $x in (1,2,3) return $x * 2", out var errors) is { } ast)
///     Console.WriteLine("Valid XQuery");
/// else
///     foreach (var error in errors)
///         Console.Error.WriteLine($"Line {error.Line}: {error.Message}");
/// </code>
/// </example>
public sealed class XQueryParserFacade
{
    /// <summary>
    /// When <c>true</c>, the parser accepts XPath/XSLT-only constructs that XQuery rejects —
    /// currently the <c>namespace::</c> axis (XQuery raises XQST0134, but XPath 3.1 and XSLT 3.0
    /// retain it as an optional axis used by stylesheets like DocBook xslTNG). Default <c>false</c>
    /// preserves strict XQuery semantics.
    /// </summary>
    public bool AllowNamespaceAxis { get; init; }

    /// <summary>
    /// When <c>true</c>, a raw <c>&amp;</c> character is accepted inside string literals and is treated
    /// as a literal ampersand rather than the start of an entity reference. XPath (used by XSLT
    /// stylesheets) has no entity references — the <c>&amp;amp;</c> was already decoded to <c>&amp;</c>
    /// by the XML parser before the expression text reached this parser — so an XPath string literal
    /// can legitimately contain a bare <c>&amp;</c> (e.g. the W3C regex conformance test
    /// <c>regex-070</c> mode j uses <c>'Special characters$&amp;'</c>). Default <c>false</c> preserves
    /// strict XQuery semantics, under which <c>&amp;</c> must introduce a predefined entity reference or
    /// character reference.
    /// </summary>
    public bool AllowRawAmpersand { get; init; }

    /// <summary>
    /// Whether to apply XQuery's source-level end-of-line normalization (§A.2.1) before
    /// parsing. Default <c>true</c>, which is correct for a query FILE.
    /// </summary>
    /// <remarks>
    /// XSLT sets this false. An XPath expression embedded in a stylesheet has already been
    /// through an XML parser, so a <c>&amp;#xD;</c> character reference inside a string literal
    /// is DATA by the time it reaches here — XML explicitly exempts character references from
    /// line-ending normalization (XML 1.0 §2.11), while normalizing literal line breaks in the
    /// file. Applying the query-source rule a second time cannot distinguish the two and
    /// silently rewrites the data:
    ///
    ///     string-to-codepoints('&amp;#x9;&amp;#xa;&amp;#xd;')   gave 9 10 10, must be 9 10 13
    ///
    /// For a real .xq file the normalization stays on and stays correct: there a
    /// <c>&amp;#xD;</c> is six ASCII characters the XQuery lexer decodes itself, untouched by
    /// this pass, and only genuine line breaks are rewritten.
    /// </remarks>
    public bool NormalizeLineEndings { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, the text is parsed as an XPath 3.1 expression, not an XQuery: XQuery-only
    /// syntax (a prolog, FLWOR clauses beyond a single <c>for</c> or <c>let</c>, switch, typeswitch,
    /// try/catch, constructors, annotations, …) is XPST0003, a <c>&lt;</c> is always an operator,
    /// string literals are taken verbatim (XPath has no entity references, so <c>"&amp;amp;"</c> is
    /// five characters), the namespace axis is available, and line endings are left as they are.
    /// Implies <see cref="AllowNamespaceAxis"/> and <see cref="AllowRawAmpersand"/> and overrides
    /// <see cref="NormalizeLineEndings"/>. Default <c>false</c>.
    /// </summary>
    public bool XPath { get; init; }

    /// <summary>
    /// Maximum ANTLR parser rule-invocation nesting depth accepted before the parse is aborted with a
    /// catchable <see cref="XQueryParseException"/>. The generated recursive-descent parser (and the
    /// visitor that later walks its tree) recurse once per grammar rule, so an adversarially deep query —
    /// e.g. thousands of nested parentheses or predicates — would otherwise exhaust the native call stack
    /// and abort the process with an uncatchable <see cref="StackOverflowException"/> on untrusted input.
    /// </summary>
    /// <remarks>
    /// Each level of user-visible expression nesting (a parenthesis, a predicate, …) costs about 14
    /// grammar-rule frames (logicExpr, notExpr and opExpr cover the precedence chain, #401; it cost 27
    /// with a rule per level, and the cap was 2500), so this cap corresponds to on the order of ~90 levels
    /// of nesting, as before — far above any realistic query. The cap is in frames, and a left-recursive
    /// rule's frame is larger and unwinds through UnrollRecursionContexts when the guard throws: at 2500
    /// the new grammar overflowed a 1&#160;MB stack (Windows, net8.0). At 1300 the guard's error on
    /// 5,000 nested parentheses and 20,000 nested predicates is reached on a 768&#160;KB thread, where the
    /// old grammar at 2500 overflowed.
    /// The guard also stops the parse when the stack of the thread runs low, so the cap does not have
    /// to fit the smallest stack or the shape with the largest frames.
    /// The guard fires while the rule is being <em>entered</em>, so it bails before descending further, and
    /// throws a plain <see cref="XQueryParseException"/> (not a <see cref="RecognitionException"/>) so ANTLR's
    /// error-recovery strategy cannot swallow it and resume the runaway recursion.
    /// </remarks>
    internal const int MaxParseDepth = 1300;

    /// <summary>
    /// Parses an XQuery expression string into an AST, throwing on any syntax error.
    /// </summary>
    /// <param name="xquery">The XQuery source text. Must not be <c>null</c>.</param>
    /// <returns>The root <see cref="XQueryExpression"/> node of the parsed AST.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="xquery"/> is <c>null</c>.</exception>
    /// <exception cref="XQueryParseException">Thrown when the input contains one or more syntax errors. The <see cref="XQueryParseException.Errors"/> property contains location details.</exception>
    /// <seealso cref="TryParse"/>
    public XQueryExpression Parse(string xquery) => Parse(xquery, null);

    /// <summary>
    /// Parses an expression embedded in a host language whose static context binds namespace
    /// prefixes the expression has no prolog to declare, such as an XPath expression in an XSLT
    /// stylesheet.
    /// </summary>
    /// <param name="xquery">The expression text.</param>
    /// <param name="typeNamespaceResolver">
    /// Gives the namespace URI the host binds to a prefix, or null when it binds none. Used for the
    /// prefix of a type name (<c>cast as p:size</c>). A binding it gives takes precedence over the
    /// prefixes XQuery predeclares, other than <c>xs</c>; a prefix it does not bind keeps the
    /// meaning it has without a resolver, which for an unknown prefix is XPST0081.
    /// </param>
    public XQueryExpression Parse(string xquery, Func<string, string?>? typeNamespaceResolver)
        => ParseCore(xquery, typeNamespaceResolver, diagnosticMode: false);

    private XQueryExpression ParseCore(
        string xquery,
        Func<string, string?>? typeNamespaceResolver,
        bool diagnosticMode)
    {
        ArgumentNullException.ThrowIfNull(xquery);

        // XQuery spec §A.2.1: end-of-line normalization — #xD#xA → #xA, lone #xD → #xA.
        // Skipped for embedded XPath, where a CR can only have come from a character
        // reference the XML parser already decoded — see NormalizeLineEndings.
        if (NormalizeLineEndings && !XPath && xquery.Contains('\r'))
            xquery = xquery.Replace("\r\n", "\n").Replace('\r', '\n');

        var inputStream = new AntlrInputStream(xquery);
        var lexer = new XQueryLexer(inputStream) { AllowRawAmpersand = AllowRawAmpersand || XPath };
        var adapter = new XQueryLexerAdapter(lexer) { XPath = XPath };
        var tokenStream = new CommonTokenStream(adapter);
        var parser = new Grammar.XQueryParser(tokenStream);

        var lexerErrors = new XQueryErrorListener();
        var parserErrors = new XQueryErrorListener();
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(lexerErrors);

        var builder = new XQueryAstBuilder
        {
            AllowNamespaceAxis = AllowNamespaceAxis,
            AllowRawAmpersand = AllowRawAmpersand || XPath,
            XPath = XPath,
            MaxParseDepth = MaxParseDepth,
            TypeNamespaceResolver = typeNamespaceResolver
        };
        builder.SetTokenStream(tokenStream);
        var literalSequenceCandidate = builder.TryReadLiteralSequence(tokenStream, out var literalTokens);
        if (lexerErrors.HasErrors)
            throw new XQueryParseException(lexerErrors.Errors);
        if (literalSequenceCandidate)
            return builder.VisitLiteralSequence(literalTokens);
        tokenStream.Seek(0);

        // Bound recursion depth so pathologically nested input fails with a catchable parse error
        // instead of overflowing the native stack and aborting the host. See MaxParseDepth.
        parser.AddParseListener(new DepthGuardListener(MaxParseDepth));

        // Two stages: SLL prediction first, which gives up at the first syntax error, then full LL
        // with error reporting only for input that SLL could not parse. An input that SLL parses
        // has the parse LL gives it. Full LL prediction on every expression was most of the
        // allocation of a stylesheet compile (#401).
        parser.RemoveErrorListeners();
        Grammar.XQueryParser.ModuleContext tree;
        if (diagnosticMode)
        {
            parser.AddErrorListener(parserErrors);
            parser.Interpreter.PredictionMode = PredictionMode.LL;
            parser.ErrorHandler = new DefaultErrorStrategy();
            tree = parser.module();
        }
        else
        {
            parser.Interpreter.PredictionMode = PredictionMode.SLL;
            parser.ErrorHandler = new BailErrorStrategy();
            try
            {
                tree = parser.module();
            }
            catch (ParseCanceledException)
            {
                tokenStream.Seek(0);
                parser.Reset();
                // A fresh depth count: the first stage's ended where it gave up.
                parser.RemoveParseListeners();
                parser.AddParseListener(new DepthGuardListener(MaxParseDepth));
                parser.AddErrorListener(parserErrors);
                parser.ErrorHandler = new DefaultErrorStrategy();
                parser.Interpreter.PredictionMode = PredictionMode.LL;
                tree = parser.module();
            }
        }

        if (lexerErrors.HasErrors)
            throw new XQueryParseException(lexerErrors.Errors);
        if (parserErrors.HasErrors)
            throw new XQueryParseException(parserErrors.Errors);

        if (XPath)
            XPathSubsetCheck.Check(tree);

        ValueExprCheck.Check(tree);

        return builder.Visit(tree);
    }

    /// <summary>
    /// Attempts to parse an XQuery expression without throwing on syntax errors.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="Parse(string)"/>, this method never throws for syntax errors. It returns <c>null</c>
    /// and populates <paramref name="errors"/> with all parse errors including line and column information.
    /// This is the preferred method for interactive validation scenarios.
    /// </remarks>
    /// <param name="xquery">The XQuery source text.</param>
    /// <param name="errors">When the method returns <c>null</c>, contains one or more <see cref="ParseError"/> instances with location details. Empty on success.</param>
    /// <returns>The parsed AST on success, or <c>null</c> if parsing failed.</returns>
    /// <seealso cref="Parse(string)"/>
    public XQueryExpression? TryParse(string xquery, out IReadOnlyList<ParseError> errors)
    {
        try
        {
            errors = [];
            return ParseCore(xquery, null, diagnosticMode: true);
        }
        catch (XQueryParseException ex)
        {
            errors = ex.Errors;
            return null;
        }
    }

    /// <summary>
    /// A parse listener that tracks ANTLR rule-invocation nesting depth and aborts the parse with a
    /// catchable <see cref="XQueryParseException"/> once it exceeds <see cref="MaxParseDepth"/>. Fires as
    /// each rule is entered (before descending into its children) so the runaway recursion stops early.
    /// A plain exception is thrown deliberately: ANTLR's <c>DefaultErrorStrategy</c> only catches
    /// <see cref="RecognitionException"/>, so a non-recognition exception propagates straight out of
    /// <c>module()</c> rather than triggering error recovery that would resume the descent.
    /// </summary>
    internal sealed class DepthGuardListener(int maxDepth) : IParseTreeListener
    {
        private int _depth;

        // The limit in frames is calibrated for nested parentheses. Other nesting, such as direct
        // element constructors, uses more stack for each frame, and reached the limit with so
        // little stack left that a catch block in the caller overflowed it: CoreCLR runs a catch
        // block before it removes the frames of the parse. The stack check keeps the same room
        // for the caller as the guard during execution does.
        public void EnterEveryRule(ParserRuleContext ctx)
        {
            Execution.CompileCancellation.ThrowIfRequested();
            if (++_depth > maxDepth || !Execution.StackGuard.HasRoom())
                throw new XQueryParseException(
                    $"XPST0003: query nesting depth exceeds the maximum supported limit of {maxDepth} " +
                    "grammar levels or the stack of this thread; the query is too deeply nested to parse safely.");
        }

        public void ExitEveryRule(ParserRuleContext ctx) => _depth--;
        public void VisitTerminal(ITerminalNode node) { }
        public void VisitErrorNode(IErrorNode node) { }
    }
}
