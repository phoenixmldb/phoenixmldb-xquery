using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Parser.Grammar;
using XQueryParserType = PhoenixmlDb.XQuery.Parser.Grammar.XQueryParser;

namespace PhoenixmlDb.XQuery.Parser;

/// <summary>
/// Converts an ANTLR parse tree into the XQuery AST node types.
/// </summary>
internal sealed class XQueryAstBuilder : XQueryParserBaseVisitor<XQueryExpression>
{
    /// <summary>
    /// Every recursion over the parse tree comes through here. The left-recursive operator rules
    /// make a chain of n operators a parse tree n levels deep, so a long chain needs more stack
    /// than the nesting limit in <see cref="XQueryParserFacade"/> allows for, and it does not count
    /// towards that limit.
    /// </summary>
    public override XQueryExpression Visit(IParseTree tree)
        => Execution.StackGuard.HasRoom()
            ? base.Visit(tree)
            : Execution.StackGuard.OnNewStack(() => base.Visit(tree));

    /// <summary>
    /// When <c>true</c>, accepts the <c>namespace::</c> axis (XPath 3.1 / XSLT 3.0 retain it).
    /// XQuery raises XQST0134 when this is <c>false</c> (default).
    /// </summary>
    public bool AllowNamespaceAxis { get; init; }

    /// <summary>
    /// When <c>true</c>, a raw <c>&amp;</c> in a string literal is a literal ampersand and the literal's
    /// text is taken verbatim (no entity/character-reference decoding). XPath — used by XSLT — has no
    /// entity references, so the <c>&amp;amp;</c> was already decoded by the XML parser upstream. Default
    /// <c>false</c> keeps strict XQuery entity decoding.
    /// </summary>
    public bool AllowRawAmpersand { get; init; }

    /// <summary>
    /// When <c>true</c>, the expression is XPath, not XQuery: the namespace axis is available and a
    /// <c>&lt;</c> after a lone <c>/</c> is a comparison, since XPath has no direct constructors.
    /// </summary>
    public bool XPath { get; init; }

    private bool NamespaceAxisAvailable => AllowNamespaceAxis || XPath;

    /// <summary>
    /// Resolves a prefix of a type name that the expression itself does not bind, from the static
    /// context of the host language. Null, or a null result, leaves the prefix unbound (XPST0081).
    /// </summary>
    public Func<string, string?>? TypeNamespaceResolver { get; init; }

    /// <summary>The declared base-uri from the prolog, used to resolve relative URIs (e.g. collation).</summary>
    private string? _baseUri;

    /// <summary>The declared default empty order from the prolog (declare default order empty greatest/least).</summary>
    private EmptyOrder _defaultEmptyOrder = EmptyOrder.Least;

    /// <summary>The module's declared boundary-space policy (true = preserve), or null when it declares none.</summary>
    private bool? _boundarySpacePreserve;

    /// <summary>
    /// Reads the prolog setters that shape how later expressions are BUILT (default order empty,
    /// boundary-space) before any of them is. Both module kinds visited their variable and function
    /// declarations first, so a function's `order by` took the default empty order and its
    /// constructors the strip policy whatever the prolog said (QT3 fn-load-xquery-module-042-046).
    /// </summary>
    private void ReadBuildSetters(XQueryParserType.PrologContext prolog)
    {
        // Full Text 3.0 [26]: declare ft-option; a later declaration's groups replace an earlier one's.
        // An extension option's prefix may come from a namespace declaration of the same prolog,
        // which the module walk registers only later.
        if (prolog.ftOptionDecl().Length > 0)
            foreach (var nsDecl in prolog.namespaceDecl())
                _prologNamespaces.TryAdd(GetNcNameText(nsDecl.ncName()), UnquoteString(nsDecl.StringLiteral().GetText()));
        foreach (var ftOption in prolog.ftOptionDecl())
            _ftDefaultOptions = (_ftDefaultOptions ?? new FtMatchOptions()).With(BuildFtMatchOptions(ftOption.ftMatchOptions()));
        foreach (var optionDecl in prolog.optionDecl())
        {
            if (optionDecl.KW_BOUNDARY_SPACE() != null)
                _boundarySpacePreserve = optionDecl.KW_PRESERVE() != null;
            else if (optionDecl.KW_ORDER() != null && optionDecl.KW_EMPTY() != null)
                _defaultEmptyOrder = optionDecl.KW_GREATEST() != null ? EmptyOrder.Greatest : EmptyOrder.Least;
        }
    }

    /// <summary>The declared default collation URI from the prolog.</summary>
    private string? _defaultCollation;

    /// <summary>The declared default element/type namespace URI from the prolog (null = not set, "" = empty).</summary>
    private string? _defaultElementNamespace;
    private readonly HashSet<string> _schemaImportNamespaces = new(StringComparer.Ordinal);

    /// <summary>Prefixes declared via xmlns:* in direct element constructors, mapped to namespace URIs.</summary>
    private readonly Dictionary<string, string> _directElemPrefixes = new(StringComparer.Ordinal);

    /// <summary>Prefix→namespace URI map from prolog namespace declarations, for resolving annotation names.</summary>
    private readonly Dictionary<string, string> _prologNamespaces = new(StringComparer.Ordinal)
    {
        ["xml"] = "http://www.w3.org/XML/1998/namespace",
        ["xs"] = "http://www.w3.org/2001/XMLSchema",
        ["xsi"] = "http://www.w3.org/2001/XMLSchema-instance",
        ["fn"] = "http://www.w3.org/2005/xpath-functions",
        ["math"] = "http://www.w3.org/2005/xpath-functions/math",
        ["array"] = "http://www.w3.org/2005/xpath-functions/array",
        ["map"] = "http://www.w3.org/2005/xpath-functions/map",
        ["local"] = "http://www.w3.org/2005/xquery-local-functions",
        // Saxon-style convenience binding: lets users write
        // `declare option output:omit-xml-declaration "yes";` without first declaring
        // the namespace. Per W3C XQuery 3.1 §2.1.1, implementations may add additional
        // predeclared namespaces; the serialization-parameters namespace is the
        // canonical one developers reach for first when configuring output.
        ["output"] = "http://www.w3.org/2010/xslt-xquery-serialization",
        // Same rationale for err: standard XQuery error namespace, used in try/catch
        // and `fn:error()` calls. Predeclared by Saxon and by the XPath 3.1 spec.
        ["err"] = "http://www.w3.org/2005/xqt-errors"
    };

    /// <summary>The W3C serialization parameters namespace URI.</summary>
    private const string SerializationNamespace = "http://www.w3.org/2010/xslt-xquery-serialization";

    /// <summary>
    /// Known serialization parameter names that may be set via <c>declare option output:name "value"</c>.
    /// Per XQuery 3.1 spec section 2.2.4, use-character-maps is excluded (XQST0109).
    /// </summary>
    private static readonly HashSet<string> KnownSerializationParams = new(StringComparer.Ordinal)
    {
        "method", "version", "encoding", "indent", "media-type",
        "omit-xml-declaration", "standalone", "doctype-public", "doctype-system",
        "cdata-section-elements", "byte-order-mark", "normalization-form",
        "suppress-indentation", "undeclare-prefixes", "item-separator",
        "html-version", "include-content-type", "build-tree",
        "parameter-document", "allow-duplicate-names", "json-node-output-method",
        "escape-uri-attributes"
    };

    /// <summary>Token stream for lookahead checks (e.g. leading-lone-slash constraint).</summary>
    private CommonTokenStream? _tokenStream;

    private static SourceLocation GetLocation(ParserRuleContext ctx)
    {
        var start = ctx.Start;
        var stop = ctx.Stop ?? start;
        return new SourceLocation(start.Line, start.Column, start.StartIndex, stop.StopIndex);
    }

    private static SourceLocation GetLocation(IToken token)
    {
        return new SourceLocation(token.Line, token.Column, token.StartIndex, token.StopIndex);
    }

    /// <summary>Sets the token stream for lookahead checks.</summary>
    internal void SetTokenStream(CommonTokenStream tokenStream) => _tokenStream = tokenStream;

    /// <summary>
    /// Recognizes the common parser-in-the-large case of comma-separated literal expressions
    /// without asking ANTLR to retain about eighteen wrapper contexts for every literal. Semantic
    /// literal construction is deliberately deferred until the caller has checked lexer errors,
    /// preserving the normal parser's diagnostic precedence.
    /// </summary>
    internal bool TryReadLiteralSequence(CommonTokenStream tokens, out List<IToken> sequenceTokens)
    {
        sequenceTokens = [];
        var expectLiteral = true;
        var tokenCount = 0;
        while (true)
        {
            var token = tokens.LT(1);
            if (token.Type == TokenConstants.EOF)
                break;
            tokens.Consume();
            if (token.Channel != TokenConstants.DefaultChannel)
                continue;
            if ((tokenCount++ & 127) == 0)
                Execution.CompileCancellation.ThrowIfRequested();
            if (expectLiteral)
            {
                if (!IsLiteral(token.Type))
                    return false;
            }
            else if (token.Type != XQueryLexer.COMMA)
            {
                return false;
            }
            sequenceTokens.Add(token);
            expectLiteral = !expectLiteral;
        }

        return sequenceTokens.Count > 0 && !expectLiteral;
    }

    /// <summary>Builds the AST after a complete literal-only candidate passed lexical validation.</summary>
    internal XQueryExpression VisitLiteralSequence(IReadOnlyList<IToken> sequenceTokens)
    {
        var items = new List<XQueryExpression>((sequenceTokens.Count + 1) / 2);
        for (var i = 0; i < sequenceTokens.Count; i += 2)
        {
            if ((i & 127) == 0)
                Execution.CompileCancellation.ThrowIfRequested();
            if (!TryBuildLiteral(sequenceTokens[i], out var literal))
                throw new InvalidOperationException($"Token {sequenceTokens[i].Type} is not a literal.");
            items.Add(literal);
        }

        if (items.Count == 1)
            return items[0];
        var first = sequenceTokens[0];
        var last = sequenceTokens[^1];
        return new SequenceExpression
        {
            Items = items,
            Location = new SourceLocation(first.Line, first.Column, first.StartIndex, last.StopIndex)
        };
    }

    private static bool IsLiteral(int tokenType)
        => tokenType is XQueryLexer.IntegerLiteral
            or XQueryLexer.DecimalLiteral
            or XQueryLexer.DoubleLiteral
            or XQueryLexer.StringLiteral;

    private bool TryBuildLiteral(IToken token, out XQueryExpression expression)
    {
        expression = null!;
        var text = token.Text;
        var location = GetLocation(token);
        switch (token.Type)
        {
            case XQueryLexer.IntegerLiteral:
                text = StripDigitSeparators(text);
                object integer;
                if (long.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var value))
                    integer = value;
                else
                    integer = System.Numerics.BigInteger.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
                expression = new IntegerLiteral { Value = integer, Location = location };
                return true;
            case XQueryLexer.DecimalLiteral:
                text = StripDigitSeparators(text);
                if (!decimal.TryParse(text, System.Globalization.NumberStyles.Number,
                        System.Globalization.CultureInfo.InvariantCulture, out var decimalValue))
                    throw new XQueryParseException(
                        $"FOAR0002: The decimal literal {text} is outside the range this processor supports for xs:decimal");
                expression = new DecimalLiteral { Value = decimalValue, Location = location };
                return true;
            case XQueryLexer.DoubleLiteral:
                expression = new DoubleLiteral
                {
                    Value = double.Parse(StripDigitSeparators(text), System.Globalization.CultureInfo.InvariantCulture),
                    Location = location
                };
                return true;
            case XQueryLexer.StringLiteral:
                expression = new StringLiteral { Value = UnquoteStringLiteral(text), Location = location };
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// XQuery 3.1 §3.3.5 leading-lone-slash constraint: when "/" appears as a complete path
    /// expression (not followed by a RelativePathExpr in the grammar), the token immediately
    /// following must NOT be one that could begin a RelativePathExpr. If it could, the
    /// expression is ambiguous and must raise XPST0003.
    /// </summary>
    private void CheckLeadingLoneSlash(XQueryParserType.RootedPathContext context)
    {
        if (_tokenStream == null) return;

        // The slash token's index in the stream
        var slashToken = context.SLASH().Symbol;
        int idx = slashToken.TokenIndex + 1;

        // Skip hidden-channel tokens (whitespace, comments)
        while (idx < _tokenStream.Size)
        {
            var tok = _tokenStream.Get(idx);
            if (tok.Channel == Lexer.DefaultTokenChannel)
                break;
            idx++;
        }
        if (idx >= _tokenStream.Size) return; // EOF — lone slash is fine

        var next = _tokenStream.Get(idx);
        if (CanStartRelativePathExpr(next.Type) && !(XPath && next.Type == XQueryLexer.LESS_THAN))
        {
            // Core's XQueryException takes (message, errorCode); passing the code first put "XPST0003" in Message and
            // the sentence in ErrorCode (xquery#62, QT3 PathExpr-3, -5 and 20 more).
            throw new XQueryException(errorCode: "XPST0003", message:
                $"Leading lone '/' followed by token '{next.Text}' is ambiguous (XQuery 3.1 §3.3.5). " +
                $"A '/' not followed by a RelativePathExpr must not be followed by a token that could start one.");
        }
    }

    /// <summary>
    /// Returns true if the given token type could be the first token of a RelativePathExpr.
    /// This includes names, wildcards, axis abbreviations, literals, and constructors.
    /// </summary>
    private static bool CanStartRelativePathExpr(int tokenType)
    {
        return tokenType switch
        {
            // Wildcards and names
            XQueryLexer.STAR => true,
            XQueryLexer.NCName => true,
            XQueryLexer.URIQualifiedName => true,

            // Abbreviated axis steps
            XQueryLexer.DOT => true,
            XQueryLexer.DOTDOT => true,
            XQueryLexer.AT_SIGN => true,

            // Parentheses (could be node test like node(), element(), or parenthesized expr)
            XQueryLexer.LPAREN => true,

            // Variable reference
            XQueryLexer.DOLLAR => true,

            // Literals (can appear as postfixExpr -> primaryExpr)
            XQueryLexer.IntegerLiteral => true,
            XQueryLexer.DecimalLiteral => true,
            XQueryLexer.DoubleLiteral => true,
            XQueryLexer.StringLiteral => true,

            // Direct constructors in XQuery — '<' could start an element constructor. XPath has
            // none, so there it is a comparison (CheckLeadingLoneSlash): / < 5
            XQueryLexer.LESS_THAN => true,

            // Keywords that are also valid NCNames (element name tests).
            // In XQuery, any keyword can be an element name in abbreviated forward step.
            // Per spec, if these follow a lone '/', '/' must begin a path -> XPST0003.
            XQueryLexer.KW_FOR => true,
            XQueryLexer.KW_LET => true,
            XQueryLexer.KW_RETURN => true,
            XQueryLexer.KW_IN => true,
            XQueryLexer.KW_WHERE => true,
            XQueryLexer.KW_ORDER => true,
            XQueryLexer.KW_BY => true,
            XQueryLexer.KW_STABLE => true,
            XQueryLexer.KW_ASCENDING => true,
            XQueryLexer.KW_DESCENDING => true,
            XQueryLexer.KW_EMPTY => true,
            XQueryLexer.KW_GREATEST => true,
            XQueryLexer.KW_LEAST => true,
            XQueryLexer.KW_COLLATION => true,
            XQueryLexer.KW_GROUP => true,
            XQueryLexer.KW_COUNT => true,
            XQueryLexer.KW_ALLOWING => true,
            XQueryLexer.KW_IF => true,
            XQueryLexer.KW_THEN => true,
            XQueryLexer.KW_ELSE => true,
            XQueryLexer.KW_SOME => true,
            XQueryLexer.KW_EVERY => true,
            XQueryLexer.KW_SATISFIES => true,
            XQueryLexer.KW_SWITCH => true,
            XQueryLexer.KW_CASE => true,
            XQueryLexer.KW_DEFAULT => true,
            XQueryLexer.KW_TYPESWITCH => true,
            XQueryLexer.KW_TRY => true,
            XQueryLexer.KW_CATCH => true,
            XQueryLexer.KW_AND => true,
            XQueryLexer.KW_OR => true,
            XQueryLexer.KW_NOT => true,
            XQueryLexer.KW_EQ => true,
            XQueryLexer.KW_NE => true,
            XQueryLexer.KW_LT => true,
            XQueryLexer.KW_LE => true,
            XQueryLexer.KW_GT => true,
            XQueryLexer.KW_GE => true,
            XQueryLexer.KW_IS => true,
            XQueryLexer.KW_DIV => true,
            XQueryLexer.KW_IDIV => true,
            XQueryLexer.KW_MOD => true,
            XQueryLexer.KW_INSTANCE => true,
            XQueryLexer.KW_OF => true,
            XQueryLexer.KW_TREAT => true,
            XQueryLexer.KW_AS => true,
            XQueryLexer.KW_CASTABLE => true,
            XQueryLexer.KW_CAST => true,
            XQueryLexer.KW_TO => true,
            XQueryLexer.KW_UNION => true,
            XQueryLexer.KW_INTERSECT => true,
            XQueryLexer.KW_EXCEPT => true,
            XQueryLexer.KW_NODE => true,
            XQueryLexer.KW_ELEMENT => true,
            XQueryLexer.KW_ATTRIBUTE => true,
            XQueryLexer.KW_TEXT => true,
            XQueryLexer.KW_COMMENT => true,
            XQueryLexer.KW_DOCUMENT_NODE => true,
            XQueryLexer.KW_PROCESSING_INSTRUCTION => true,
            XQueryLexer.KW_SCHEMA_ELEMENT => true,
            XQueryLexer.KW_SCHEMA_ATTRIBUTE => true,
            XQueryLexer.KW_NAMESPACE_NODE => true,
            XQueryLexer.KW_FUNCTION => true,
            XQueryLexer.KW_ITEM => true,
            XQueryLexer.KW_CHILD => true,
            XQueryLexer.KW_DESCENDANT => true,
            XQueryLexer.KW_SELF => true,
            XQueryLexer.KW_DESCENDANT_OR_SELF => true,
            XQueryLexer.KW_FOLLOWING_SIBLING => true,
            XQueryLexer.KW_FOLLOWING => true,
            XQueryLexer.KW_PARENT => true,
            XQueryLexer.KW_ANCESTOR => true,
            XQueryLexer.KW_PRECEDING_SIBLING => true,
            XQueryLexer.KW_PRECEDING => true,
            XQueryLexer.KW_ANCESTOR_OR_SELF => true,
            XQueryLexer.KW_NAMESPACE => true,
            XQueryLexer.KW_DOCUMENT => true,
            XQueryLexer.KW_MAP => true,
            XQueryLexer.KW_ARRAY => true,
            XQueryLexer.KW_VALIDATE => true,
            XQueryLexer.KW_ORDERED => true,
            XQueryLexer.KW_UNORDERED => true,

            // Slash — '/' or '//' after a lone '/' would be a path
            XQueryLexer.SLASH => true,
            XQueryLexer.DSLASH => true,

            _ => false
        };
    }

    /// <summary>
    /// Safely visits an enclosed expression, returning EmptySequence for empty { }.
    /// </summary>
    private XQueryExpression VisitEnclosedExprSafe(XQueryParserType.EnclosedExprContext ctx)
    {
        var expr = ctx.expr();
        return expr != null ? Visit(expr) : EmptySequence.Instance;
    }

    private static string UnquoteString(string literal)
    {
        // Remove surrounding quotes and unescape doubled quotes
        if (literal.Length < 2) return literal;
        var quote = literal[0];
        var inner = literal[1..^1];
        inner = quote == '"'
            ? inner.Replace("\"\"", "\"")
            : inner.Replace("''", "'");
        // Decode XML predefined entity references and character references
        return DecodeEntityRefs(inner);
    }

    /// <summary>
    /// Unquotes a plain string literal, honouring XPath vs XQuery entity semantics. In XPath mode
    /// (<see cref="AllowRawAmpersand"/>) the literal text is taken verbatim: XPath has no entity or
    /// character references, and any <c>&amp;amp;</c> was already decoded by the XML parser upstream,
    /// so a bare <c>&amp;</c> is a literal ampersand. In strict XQuery mode entities are decoded.
    /// </summary>
    private string UnquoteStringLiteral(string literal)
    {
        if (AllowRawAmpersand)
        {
            if (literal.Length < 2) return literal;
            var quote = literal[0];
            var inner = literal[1..^1];
            return quote == '"'
                ? inner.Replace("\"\"", "\"")
                : inner.Replace("''", "'");
        }
        return UnquoteString(literal);
    }

    /// <summary>
    /// Unquotes an attribute value string with XML 1.0 §3.3.3 attribute value normalization:
    /// literal whitespace characters (#xD, #xA, #x9) are replaced with #x20 (space) BEFORE
    /// decoding entity/character references, so &#xD; etc. are preserved as their referenced characters.
    /// </summary>
    private static string UnquoteAttrString(string literal)
    {
        if (literal.Length < 2) return literal;
        var quote = literal[0];
        var inner = literal[1..^1];
        inner = quote == '"'
            ? inner.Replace("\"\"", "\"")
            : inner.Replace("''", "'");
        // XML 1.0 §3.3.3: normalize literal whitespace BEFORE decoding entity/char refs
        // so that &#xD; &#xA; &#x9; are preserved while literal \r \n \t become spaces
        if (inner.Contains('\n') || inner.Contains('\r') || inner.Contains('\t'))
            inner = inner.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        return DecodeEntityRefs(inner);
    }

    /// <summary>
    /// Normalizes an xs:anyURI value by collapsing whitespace (per XML Schema anyURI facets):
    /// replace sequences of whitespace characters with a single space, then trim.
    /// </summary>
    private static string NormalizeAnyUri(string uri)
    {
        // xs:anyURI applies collapse whitespace facet: replace \t, \n, \r with space,
        // collapse consecutive spaces, trim leading/trailing.
        return System.Text.RegularExpressions.Regex.Replace(uri, @"\s+", " ").Trim();
    }

    /// <summary>
    /// The text of an XQuery string literal with its predefined entity references (<c>&amp;lt;</c>,
    /// <c>&amp;amp;</c> ...) and character references (<c>&amp;#x9;</c>) expanded. XPST0003 for a
    /// malformed reference, XQST0090 for one to a character XML does not allow. Shared with the
    /// facade's prolog reader (<see cref="XQueryFacade"/>).
    /// </summary>
    internal static string DecodeEntityRefs(string text)
    {
        if (!text.Contains('&')) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '&' && i + 1 < text.Length)
            {
                var semi = text.IndexOf(';', i + 1);
                // Note: XQueryException here resolves to PhoenixmlDb.Core.XQueryException,
                // whose constructor is (string message, string? errorCode) — message first.
                if (semi <= i)
                    throw new XQueryException($"Invalid entity reference at position {i}: missing ';'", "XPST0003");
                var entity = text[(i + 1)..semi];
                if (entity.Length == 0)
                    throw new XQueryException("Invalid entity reference: '&;'", "XPST0003");
                var decoded = entity switch
                {
                    "lt" => "<",
                    "gt" => ">",
                    "amp" => "&",
                    "quot" => "\"",
                    "apos" => "'",
                    _ when entity.StartsWith('#') => DecodeCharRef(entity),
                    _ => throw new XQueryException($"Unknown entity reference: '&{entity};'", "XPST0003")
                };
                sb.Append(decoded);
                i = semi;
                continue;
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static string DecodeCharRef(string entity)
    {
        // A numeric character reference: &#NNN; (decimal) or &#xHHH; (hex). The leading
        // '&' and trailing ';' are already stripped, so 'entity' is e.g. "#0" or "#xD800".
        //
        // XQuery 3.1 §3.1.1: a character reference must denote a character that is permitted
        // by the XML 1.0 Char production. A syntactically malformed reference is XPST0003; a
        // well-formed reference to a code point that is NOT a valid XML character (C0 controls
        // other than #x9/#xA/#xD, surrogates #xD800-#xDFFF, #xFFFE/#xFFFF, or anything above
        // #x10FFFF) is XQST0090. Prior to this fix such references were silently accepted
        // (e.g. &#xFFFF;) or misreported as XPST0003, producing illegal XML on serialization.
        //
        // XQueryException resolves to PhoenixmlDb.Core.XQueryException — ctor (message, errorCode).
        var hex = entity.StartsWith("#x", StringComparison.Ordinal);
        var digits = hex ? entity[2..] : entity[1..];
        var digitsValid = digits.Length > 0 && (hex
            ? digits.All(Uri.IsHexDigit)
            : digits.All(char.IsAsciiDigit));
        if (!digitsValid)
            throw new XQueryException($"Invalid character reference: '&{entity};'", "XPST0003");

        long codepoint;
        try
        {
            codepoint = hex
                ? Convert.ToInt64(digits, 16)
                : long.Parse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            // Well-formed digits but far beyond the Unicode range — not a valid XML character.
            throw new XQueryException($"Character reference '&{entity};' does not denote a valid XML character", "XQST0090");
        }

        if (!IsValidXmlChar(codepoint))
            throw new XQueryException(
                $"Character reference '&{entity};' (U+{codepoint:X4}) does not denote a valid XML character", "XQST0090");

        return char.ConvertFromUtf32((int)codepoint);
    }

    /// <summary>
    /// Tests a code point against the XML 1.0 <c>Char</c> production
    /// (<c>#x9 | #xA | #xD | [#x20-#xD7FF] | [#xE000-#xFFFD] | [#x10000-#x10FFFF]</c>).
    /// </summary>
    private static bool IsValidXmlChar(long c) =>
        c is 0x9 or 0xA or 0xD
        || (c >= 0x20 && c <= 0xD7FF)
        || (c >= 0xE000 && c <= 0xFFFD)
        || (c >= 0x10000 && c <= 0x10FFFF);

    private static string DecodeAttrContent(string text)
    {
        // XPST0003: an unescaped '}' is illegal in a direct attribute value literal.
        // The escape form is '}}' (collapses to a single literal '}'). The earlier
        // assumption that the lexer separated '}}' from '}' was wrong — ANTLR's
        // longest-match rule lets ATTR_*_CHAR greedily swallow trailing '}}' as one
        // token (e.g. '.}}' is a single ATTR_DQ_CHAR), so the decode must do the
        // pairing itself: scan, treat '}}' as literal '}', error on bare '}'.
        // Reported by Martin Honnen — `<element foo="{{.}}"/>` was failing because
        // the lexer routed it through ATTR_VALUE_DQ mode (the {{ split off cleanly)
        // but the trailing '.}}' came through here as ATTR_DQ_CHAR with an unpaired
        // '}}' that got rejected as bare.
        if (text.Contains('}'))
        {
            var sb = new System.Text.StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '}')
                {
                    if (i + 1 < text.Length && text[i + 1] == '}')
                    {
                        sb.Append('}');
                        i++; // skip the paired char
                        continue;
                    }
                    throw new XQueryParseException("XPST0003: Unmatched '}' in direct attribute value literal — use '}}' to escape");
                }
                sb.Append(text[i]);
            }
            text = sb.ToString();
        }
        // XML 1.0 §3.3.3: attribute value normalization — replace #xD, #xA, #x9 with #x20 (space)
        if (text.Contains('\n') || text.Contains('\r') || text.Contains('\t'))
            text = text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        // Decode XML entity references (predefined + character references) in attribute value text
        if (text.Contains('&'))
            return DecodeEntityRefs(text);
        return text;
    }

    /// <summary>
    /// Builds an expression for an attribute value that may contain enclosed expressions.
    /// Combines literal text parts and {expr} into fn:concat or returns a single part.
    /// </summary>
    private XQueryExpression BuildAttrValueFromParts(XQueryParserType.DirAttributeContext a)
    {
        var parts = new List<XQueryExpression>();

        foreach (var dq in a.dirAttrValueContent())
        {
            if (dq.ATTR_DQ_CHAR() != null)
                parts.Add(new StringLiteral { Value = DecodeAttrContent(dq.ATTR_DQ_CHAR().GetText()) });
            else if (dq.ATTR_DQ_ESCAPE_LBRACE() != null)
                parts.Add(new StringLiteral { Value = "{" });
            else if (dq.ATTR_DQ_ESCAPE_RBRACE() != null)
                parts.Add(new StringLiteral { Value = "}" });
            else if (dq.expr() != null)
                parts.Add(WrapAttrEnclosedExpr(Visit(dq.expr())));
        }

        foreach (var sq in a.dirAttrValueContentSq())
        {
            if (sq.ATTR_SQ_CHAR() != null)
                parts.Add(new StringLiteral { Value = DecodeAttrContent(sq.ATTR_SQ_CHAR().GetText()) });
            else if (sq.ATTR_SQ_ESCAPE_LBRACE() != null)
                parts.Add(new StringLiteral { Value = "{" });
            else if (sq.ATTR_SQ_ESCAPE_RBRACE() != null)
                parts.Add(new StringLiteral { Value = "}" });
            else if (sq.expr() != null)
                parts.Add(WrapAttrEnclosedExpr(Visit(sq.expr())));
        }

        if (parts.Count == 0)
            return new StringLiteral { Value = "" };
        if (parts.Count == 1)
            return parts[0];

        // Multiple parts: wrap in fn:concat
        return new FunctionCallExpression
        {
            Name = new Core.QName(Functions.FunctionNamespaces.Fn, "concat"),
            Arguments = parts,
            Location = GetLocation(a)
        };
    }

    /// <summary>
    /// Wraps an enclosed expression inside an attribute value with string-join(data(expr), ' ')
    /// so that sequences are space-separated per XQuery §3.7.1.3 attribute content rules.
    /// </summary>
    private static XQueryExpression WrapAttrEnclosedExpr(XQueryExpression expr)
    {
        // string-join(data(expr), ' ')
        return new FunctionCallExpression
        {
            Name = new Core.QName(Functions.FunctionNamespaces.Fn, "string-join"),
            Arguments = new List<XQueryExpression>
            {
                new FunctionCallExpression
                {
                    Name = new Core.QName(Functions.FunctionNamespaces.Fn, "data"),
                    Arguments = new List<XQueryExpression> { expr }
                },
                new StringLiteral { Value = " " }
            }
        };
    }

    private static QName MakeQName(string localName, string? prefix = null)
    {
        return new QName(default, localName, prefix);
    }

    // ==================== Module / Top-level ====================

    public override XQueryExpression VisitModule(XQueryParserType.ModuleContext context)
    {
        // Validate version declaration: XQST0031 (unsupported version), XQST0087 (invalid encoding)
        var versionDecl = context.versionDecl();
        if (versionDecl != null)
        {
            var literals = versionDecl.StringLiteral();
            var hasVersion = versionDecl.KW_VERSION() != null;
            if (hasVersion && literals.Length > 0)
            {
                var version = UnquoteString(literals[0].GetText());
                if (version != "1.0" && version != "3.0" && version != "3.1" && version != "4.0")
                    throw new XQueryParseException($"XQST0031: Unsupported XQuery version '{version}'");
            }
            // Encoding is literals[1] when version is present, literals[0] when encoding-only
            var encodingIndex = hasVersion ? 1 : 0;
            if (literals.Length > encodingIndex)
            {
                var encoding = UnquoteString(literals[encodingIndex].GetText());
                // Encoding must be a valid EncName: [A-Za-z] ([A-Za-z0-9._-])*
                if (string.IsNullOrEmpty(encoding) || !char.IsAsciiLetter(encoding[0])
                    || !encoding.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                    throw new XQueryParseException($"XQST0087: Invalid encoding name '{encoding}'");
            }
        }

        // For main modules, visit the query body
        var mainModule = context.mainModule();
        if (mainModule != null)
            return Visit(mainModule);

        // Library modules: parse declarations (functions, variables) but no query body
        var libraryModule = context.libraryModule();
        if (libraryModule != null)
        {
            var moduleDecl = libraryModule.moduleDecl();
            var modulePrefix = GetNcNameText(moduleDecl.ncName());
            var moduleUri = UnquoteString(moduleDecl.StringLiteral().GetText());

            var declarations = new List<XQueryExpression>();

            // Register the module namespace
            declarations.Add(new NamespaceDeclarationExpression
            {
                Prefix = modulePrefix,
                Uri = moduleUri,
                Location = GetLocation(moduleDecl)
            });
            // The module declaration binds its prefix like any other prolog namespace; a type
            // name such as hat:hatsize in a function signature resolves through it.
            _prologNamespaces[modulePrefix] = moduleUri;

            // Parse prolog declarations (same as main module prolog)
            var prolog = libraryModule.prolog();
            if (prolog != null)
            {
                ReadBuildSetters(prolog);
                foreach (var nsDecl in prolog.namespaceDecl())
                {
                    var prefix = GetNcNameText(nsDecl.ncName());
                    var uri = UnquoteString(nsDecl.StringLiteral().GetText());
                    declarations.Add(new NamespaceDeclarationExpression
                    {
                        Prefix = prefix,
                        Uri = uri,
                        Location = GetLocation(nsDecl)
                    });
                    _prologNamespaces[prefix] = uri;
                }

                foreach (var importDecl in prolog.importDecl())
                {
                    var schemaImport = importDecl.schemaImport();
                    var moduleImport = importDecl.moduleImport();
                    if (moduleImport != null)
                    {
                        string? prefix = null;
                        if (moduleImport.ncName() != null)
                            prefix = GetNcNameText(moduleImport.ncName());
                        var stringLiterals = moduleImport.StringLiteral();
                        var nsUri = UnquoteString(stringLiterals[0].GetText());
                        var hints = new List<string>();
                        if (moduleImport.KW_AT() != null)
                        {
                            for (var i = 1; i < stringLiterals.Length; i++)
                                hints.Add(UnquoteString(stringLiterals[i].GetText()));
                        }
                        // `import module namespace p = "uri"` BINDS p in the statically known
                        // namespaces (XQuery 3.1 §4.11), exactly as declare namespace does. The
                        // prefix was extracted into the AST node and never registered, so every
                        // later use of it failed with XPST0081 — a real module-using query could
                        // not name a single one of the functions it imported. Identical to the
                        // import-schema defect fixed 2026-08-23; the two sites were written
                        // alike and broken alike.
                        if (prefix != null)
                        {
                            _prologNamespaces[prefix] = nsUri;
                            _moduleImportPrefixes.Add(prefix);
                        }

                        declarations.Add(new ModuleImportExpression
                        {
                            Prefix = prefix,
                            NamespaceUri = nsUri,
                            LocationHints = hints,
                            Location = GetLocation(moduleImport)
                        });
                    }
                    else if (schemaImport != null)
                    {
                        AddSchemaImport(declarations, schemaImport, importDecl);
                    }
                }

                // Process default element/function namespace declarations (library modules
                // commonly say `declare default function namespace "..."` so unprefixed function
                // declarations belong to the module's namespace).
                foreach (var defNs in prolog.defaultNamespaceDecl())
                {
                    var uri = UnquoteString(defNs.StringLiteral().GetText());
                    var isFunction = defNs.KW_FUNCTION() != null;
                    if (uri == "http://www.w3.org/2000/xmlns/" || uri == "http://www.w3.org/XML/1998/namespace")
                        throw new XQueryParseException(
                            $"XQST0070: Namespace URI '{uri}' cannot be used as a default {(isFunction ? "function" : "element")} namespace");
                    if (!isFunction)
                        _defaultElementNamespace = uri;
                    declarations.Add(new NamespaceDeclarationExpression
                    {
                        Prefix = isFunction ? "##default-function" : "##default-element",
                        Uri = uri,
                        Location = GetLocation(defNs)
                    });
                }

                // BEFORE variables and functions: a record declaration registers its type
                // name, and a later var/function signature may use it. The declaration's own
                // field types may reference it too, which is why registration precedes any
                // field resolution.
                foreach (var recDecl in prolog.recordDecl())
                    declarations.Add(BuildRecordDecl(recDecl));

                foreach (var varDecl in prolog.varDecl())
                    declarations.Add(VisitVarDecl(varDecl));

                foreach (var funcDecl in prolog.functionDecl())
                    declarations.Add(VisitFunctionDecl(funcDecl));

                // Decimal-format declarations in library modules are module-private but
                // must still be emitted into the module AST so the static analyzer can
                // re-key them to EQName form and propagate them to the importing module
                // (so format-number(..., "lib:euro") called from inside lib:* functions resolves).
                ProcessDecimalFormatDecls(prolog, declarations);

                // Context-item declarations in library modules constrain the
                // importing query's context-item type. XQuery 3.1 §4.16 requires
                // the library-module form to be `external` with no default value.
                // Schema-typed constraints (e.g. `as u:decimal-or-string`) may not
                // resolve at parse time when no ISchemaProvider is registered — in
                // that case we skip emitting the decl so the importing query can
                // still compile (matches pre-fix behavior for the schema-only case).
                foreach (var ctxDecl in prolog.contextItemDecl())
                {
                    // Only the main module may supply the context item's value; both
                    // "declare context item := V" and an external default are values
                    // (XQuery 3.1 §5.16, XQST0113; QT3 contextDecl-048/052). They were
                    // silently dropped here.
                    if (ctxDecl.exprSingle() != null)
                        throw new XQueryParseException(
                            "XQST0113: A context item declaration in a library module must not specify a value");
                    XdmSequenceType? typeConstraint = null;
                    if (ctxDecl.sequenceType() != null)
                    {
                        var seqTypeCtx = ctxDecl.sequenceType();
                        if (seqTypeCtx is XQueryParserType.ItemSequenceTypeContext itemSeq && itemSeq.occurrenceIndicator() != null)
                            throw new XQueryParseException("XPST0003: Occurrence indicator not allowed in context item type declaration");
                        try
                        {
                            typeConstraint = BuildSequenceType(seqTypeCtx);
                        }
                        catch (XQueryParseException)
                        {
                            continue;
                        }
                    }
                    declarations.Add(new ContextItemDeclarationExpression
                    {
                        DefaultValue = null,
                        TypeConstraint = typeConstraint,
                        IsExternal = true,
                        Location = GetLocation(ctxDecl)
                    });
                }

                string? libBaseUri = null;
                foreach (var optionDecl in prolog.optionDecl())
                {
                    if (optionDecl.KW_BASE_URI() != null)
                        libBaseUri = UnquoteString(optionDecl.StringLiteral().GetText());
                    // XQST0108: output/serialization declarations are not permitted in library modules
                    if (GetSerializationParamName(optionDecl) != null)
                        throw new XQueryParseException(
                            "XQST0108: Output declarations are not permitted in a library module");
                    declarations.Add(VisitOptionDecl(optionDecl));
                }

                // Library module body is empty (no query expression)
                return new ModuleExpression
                {
                    Declarations = declarations,
                    Body = EmptySequence.Instance,
                    BaseUri = libBaseUri,
                    TargetNamespace = moduleUri,
                    DefaultCollation = _defaultCollation
                };
            }

            // Library module body is empty (no query expression)
            return new ModuleExpression
            {
                Declarations = declarations,
                Body = EmptySequence.Instance,
                TargetNamespace = moduleUri,
                DefaultCollation = _defaultCollation
            };
        }

        return EmptySequence.Instance;
    }

    public override XQueryExpression VisitMainModule(XQueryParserType.MainModuleContext context)
    {
        var prolog = context.prolog();
        if (prolog == null || prolog.ChildCount == 0)
            return Visit(context.queryBody());
        ReadBuildSetters(prolog);

        // XPST0003 — enforce prolog ordering. The "Setter" group (namespace, default
        // namespace, decimal-format, imports, etc.) must precede the "Var/Func/Option"
        // group. The grammar permits any interleaving so we validate the actual
        // child order after parsing.
        bool sawSecondGroup = false;
        foreach (var child in prolog.children)
        {
            if (child is XQueryParserType.NamespaceDeclContext
                or XQueryParserType.DefaultNamespaceDeclContext
                or XQueryParserType.ImportDeclContext
                or XQueryParserType.DecimalFormatDeclContext
                or XQueryParserType.FtOptionDeclContext)
            {
                if (sawSecondGroup)
                    throw new XQueryParseException(
                        "XPST0003: Namespace/import/setter declarations must appear before variable, function and option declarations");
            }
            else if (child is XQueryParserType.VarDeclContext
                or XQueryParserType.FunctionDeclContext
                or XQueryParserType.ContextItemDeclContext)
            {
                sawSecondGroup = true;
            }
            else if (child is XQueryParserType.OptionDeclContext optDecl
                && optDecl.KW_OPTION() != null)
            {
                // True `declare option QName "..."` belongs to the second group
                // (unlike setters like base-uri, ordering, collation which are first group).
                sawSecondGroup = true;
            }
        }

        var declarations = new List<XQueryExpression>();

        // Process namespace declarations
        foreach (var nsDecl in prolog.namespaceDecl())
        {
            var prefix = GetNcNameText(nsDecl.ncName());
            var uri = UnquoteString(nsDecl.StringLiteral().GetText());
            // XQST0070: cannot declare xml/xmlns prefixes, cannot bind any prefix to
            // the XML or XMLNS reserved namespaces.
            if (prefix == "xml" || prefix == "xmlns")
                throw new XQueryParseException(
                    $"XQST0070: The prefix '{prefix}' is reserved and cannot be declared");
            if (uri == "http://www.w3.org/XML/1998/namespace" || uri == "http://www.w3.org/2000/xmlns/")
                throw new XQueryParseException(
                    $"XQST0070: Namespace URI '{uri}' is reserved and cannot be bound to a prefix");
            declarations.Add(new NamespaceDeclarationExpression
            {
                Prefix = prefix,
                Uri = uri,
                Location = GetLocation(nsDecl)
            });
            _prologNamespaces[prefix] = uri;
        }

        // Process module imports + schema imports
        foreach (var importDecl in prolog.importDecl())
        {
            var moduleImport = importDecl.moduleImport();
            var schemaImport = importDecl.schemaImport();
            if (moduleImport != null)
            {
                string? prefix = null;
                if (moduleImport.ncName() != null)
                    prefix = GetNcNameText(moduleImport.ncName());

                var stringLiterals = moduleImport.StringLiteral();
                var namespaceUri = UnquoteString(stringLiterals[0].GetText());

                var locationHints = new List<string>();
                if (moduleImport.KW_AT() != null)
                {
                    for (var i = 1; i < stringLiterals.Length; i++)
                        locationHints.Add(UnquoteString(stringLiterals[i].GetText()));
                }

                // See the sibling site above: import module binds its prefix.
                if (prefix != null)
                {
                    _prologNamespaces[prefix] = namespaceUri;
                    _moduleImportPrefixes.Add(prefix);
                }

                declarations.Add(new ModuleImportExpression
                {
                    Prefix = prefix,
                    NamespaceUri = namespaceUri,
                    LocationHints = locationHints,
                    Location = GetLocation(importDecl)
                });
            }
            else if (schemaImport != null)
            {
                AddSchemaImport(declarations, schemaImport, importDecl);
            }
        }

        // Process default namespace declarations
        foreach (var defNs in prolog.defaultNamespaceDecl())
        {
            var uri = UnquoteString(defNs.StringLiteral().GetText());
            var isFunction = defNs.KW_FUNCTION() != null;
            // XQST0070: the XML and XMLNS reserved namespaces cannot be used as defaults.
            if (uri == "http://www.w3.org/XML/1998/namespace" || uri == "http://www.w3.org/2000/xmlns/")
                throw new XQueryParseException(
                    $"XQST0070: Namespace URI '{uri}' cannot be used as a default {(isFunction ? "function" : "element")} namespace");
            if (!isFunction)
                _defaultElementNamespace = uri;
            declarations.Add(new NamespaceDeclarationExpression
            {
                Prefix = isFunction ? "##default-function" : "##default-element",
                Uri = uri,
                Location = GetLocation(defNs)
            });
        }

        // Process variable declarations
        foreach (var varDecl in prolog.varDecl())
            declarations.Add(VisitVarDecl(varDecl));

        // XQST0060: if default function namespace is empty, unprefixed function decls are illegal.
        bool defaultFnNsIsEmpty = false;
        var defaultFunctionNamespace = "http://www.w3.org/2005/xpath-functions";
        foreach (var defNs in prolog.defaultNamespaceDecl())
        {
            if (defNs.KW_FUNCTION() != null)
            {
                var uri = UnquoteString(defNs.StringLiteral().GetText());
                if (string.IsNullOrEmpty(uri)) defaultFnNsIsEmpty = true;
                defaultFunctionNamespace = uri;
            }
        }

        // Record declarations first — see the sibling site above.
        foreach (var recDecl in prolog.recordDecl())
            declarations.Add(BuildRecordDecl(recDecl));

        // Process function declarations — enforce XQST0034 (duplicate signature)
        var seenFunctionSigs = new HashSet<string>();
        foreach (var funcDecl in prolog.functionDecl())
        {
            var fd = (FunctionDeclarationExpression)VisitFunctionDecl(funcDecl);
            // XQST0060: function name must be in a namespace
            var hasPrefix = !string.IsNullOrEmpty(fd.Name.Prefix);
            if (!hasPrefix && defaultFnNsIsEmpty)
                throw new XQueryParseException(
                    $"XQST0060: Function '{fd.Name.LocalName}' declaration has no namespace (default function namespace is empty)");
            // Dedup by expanded name and arity (XQuery 3.1 §4.18): the namespace URI, which the
            // prolog's namespace declarations (read above, before any function declaration) give
            // for a prefix, and the default function namespace for a name with none. Compared by
            // prefix, a:f and Q{urn:x}f, or a:f and b:f with a and b bound to one URI, were two
            // functions, and a call ran the later one. A prefix with no binding keeps its spelling
            // (it is an error of its own).
            var declaredUri = fd.Name.ExpandedNamespace
                ?? (hasPrefix
                    ? (_prologNamespaces.TryGetValue(fd.Name.Prefix!, out var boundUri) ? boundUri : null)
                    : defaultFunctionNamespace);
            var sig = declaredUri is not null
                ? $"Q{{{declaredUri}}}{fd.Name.LocalName}#{fd.Parameters.Count}"
                : $"{fd.Name.Prefix}:{fd.Name.LocalName}#{fd.Parameters.Count}";
            if (!seenFunctionSigs.Add(sig))
                throw new XQueryParseException(
                    $"XQST0034: Duplicate function declaration for {fd.Name.LocalName}#{fd.Parameters.Count}");
            declarations.Add(fd);
        }

        // Process option/setter declarations (boundary-space, construction, ordering, etc.)
        // Also detect duplicates per XQST0065/0067/0068/0069/0055/0032/0066.
        // Pre-scan for base-uri so it's available for resolving relative URIs (e.g. collation)
        // regardless of declaration order in the prolog.
        string? mainBaseUri = null;
        foreach (var od in prolog.optionDecl())
        {
            if (od.KW_BASE_URI() != null)
            {
                mainBaseUri = NormalizeAnyUri(UnquoteString(od.StringLiteral().GetText()));
                _baseUri = mainBaseUri;
                break;
            }
        }
        var seenSetters = new HashSet<string>();
        var seenSerializationParams = new HashSet<string>(StringComparer.Ordinal);
        Analysis.CopyNamespacesMode? mainCopyNs = null;
        Analysis.ConstructionMode? mainConstructionMode = null;
        bool? mainBoundarySpacePreserve = null;
        foreach (var optionDecl in prolog.optionDecl())
        {
            if (optionDecl.KW_BASE_URI() != null)
            {
                mainBaseUri = NormalizeAnyUri(UnquoteString(optionDecl.StringLiteral().GetText()));
                _baseUri = mainBaseUri;
            }
            if (optionDecl.KW_COPY_NAMESPACES() != null)
            {
                // preserveMode: KW_PRESERVE | KW_NO_PRESERVE
                // inheritMode:  KW_INHERIT  | KW_NO_INHERIT
                var preserveMode = optionDecl.preserveMode();
                var inheritMode = optionDecl.inheritMode();
                bool preserve = preserveMode?.KW_PRESERVE() != null;
                bool inherit = inheritMode?.KW_INHERIT() != null;
                mainCopyNs = (preserve, inherit) switch
                {
                    (true, true) => Analysis.CopyNamespacesMode.PreserveInherit,
                    (true, false) => Analysis.CopyNamespacesMode.PreserveNoInherit,
                    (false, true) => Analysis.CopyNamespacesMode.NoPreserveInherit,
                    (false, false) => Analysis.CopyNamespacesMode.NoPreserveNoInherit,
                };
            }
            // Extract boundary-space mode from prolog
            if (optionDecl.KW_BOUNDARY_SPACE() != null)
            {
                mainBoundarySpacePreserve = optionDecl.KW_PRESERVE() != null;
            }
            // Extract construction mode from prolog (XQuery 3.1 §2.2.1)
            if (optionDecl.KW_CONSTRUCTION() != null)
            {
                mainConstructionMode = optionDecl.KW_STRIP() != null
                    ? Analysis.ConstructionMode.Strip
                    : Analysis.ConstructionMode.Preserve;
            }

            // Identify the setter kind by scanning the token text of the decl's children
            // (each setter is a distinct alternative of the optionDecl rule).
            string? kind = null;
            string? errCode = null;
            var txt = optionDecl.GetText();
            if (txt.Contains("boundary-space")) { kind = "boundary-space"; errCode = "XQST0068"; }
            else if (txt.Contains("construction")) { kind = "construction"; errCode = "XQST0067"; }
            else if (txt.Contains("ordering")) { kind = "ordering"; errCode = "XQST0065"; }
            else if (txt.Contains("defaultorderempty") || (txt.Contains("default") && txt.Contains("order") && txt.Contains("empty")))
            {
                kind = "default-order"; errCode = "XQST0069";
                // Extract greatest/least from the grammar: declare default order empty (greatest|least)
                if (optionDecl.KW_GREATEST() != null || txt.Contains("greatest"))
                    _defaultEmptyOrder = EmptyOrder.Greatest;
                else
                    _defaultEmptyOrder = EmptyOrder.Least;
            }
            else if (txt.Contains("copy-namespaces")) { kind = "copy-namespaces"; errCode = "XQST0055"; }
            else if (txt.Contains("base-uri")) { kind = "base-uri"; errCode = "XQST0032"; }
            else if (txt.Contains("defaultcollation") || (txt.Contains("default") && txt.Contains("collation")))
            { kind = "default-collation"; errCode = "XQST0038"; }

            if (kind != null && !seenSetters.Add(kind))
                throw new XQueryParseException($"{errCode}: Duplicate prolog declaration for {kind}");

            // XQST0038: default collation must be a statically known collation
            if (kind == "default-collation")
            {
                // Use the ANTLR parse tree to extract the StringLiteral token
                var stringLiteral = optionDecl.StringLiteral();
                if (stringLiteral != null)
                {
                    var collUri = UnquoteString(stringLiteral.GetText());
                    // Resolve relative collation URI against the declared base-uri
                    if (!string.IsNullOrEmpty(_baseUri) && !collUri.Contains("://"))
                    {
                        try
                        {
                            var baseU = new Uri(_baseUri, UriKind.Absolute);
                            collUri = new Uri(baseU, collUri).AbsoluteUri;
                        }
                        catch (UriFormatException) { /* leave as-is if base URI is invalid */ }
                    }
                    if (!IsKnownCollation(collUri))
                        throw new XQueryParseException(
                            $"XQST0038: Default collation '{collUri}' is not a statically known collation");
                    _defaultCollation = collUri;
                }
            }

            // XPST0081: general option declarations (declare option prefix:name ...) must have
            // a declared namespace prefix.
            if (optionDecl.KW_OPTION() != null && optionDecl.eqName() != null)
            {
                var optName = GetEqName(optionDecl.eqName());
                if (!string.IsNullOrEmpty(optName.Prefix)
                    && string.IsNullOrEmpty(optName.ExpandedNamespace)
                    && !_prologNamespaces.ContainsKey(optName.Prefix))
                {
                    throw new XQueryParseException(
                        $"XPST0081: Namespace prefix '{optName.Prefix}' is not declared in option declaration");
                }
            }

            // XQST0109/XQST0110: Validate serialization output declarations
            var serParam = GetSerializationParamName(optionDecl);
            if (serParam != null)
            {
                // XQST0110: duplicate serialization parameter
                if (!seenSerializationParams.Add(serParam))
                    throw new XQueryParseException(
                        $"XQST0110: Duplicate serialization parameter declaration '{serParam}'");
                // XQST0109: unknown serialization parameter or use-character-maps (not settable from prolog)
                if (!KnownSerializationParams.Contains(serParam))
                    throw new XQueryParseException(
                        $"XQST0109: Unknown serialization parameter '{serParam}'");
            }

            declarations.Add(VisitOptionDecl(optionDecl));
        }

        // SEPM0009: standalone=yes/no combined with omit-xml-declaration=yes is a conflict.
        // Detect this after all serialization parameters have been collected.
        if (seenSerializationParams.Contains("standalone") && seenSerializationParams.Contains("omit-xml-declaration"))
        {
            // Need to check the actual values — only standalone=yes/no + omit-xml-declaration=yes is an error
            string? standaloneValue = null;
            string? omitXmlDeclValue = null;
            foreach (var od in prolog.optionDecl())
            {
                var sp = GetSerializationParamName(od);
                if (sp == "standalone" && od.StringLiteral() != null)
                    standaloneValue = UnquoteString(od.StringLiteral().GetText()).ToLowerInvariant();
                if (sp == "omit-xml-declaration" && od.StringLiteral() != null)
                    omitXmlDeclValue = UnquoteString(od.StringLiteral().GetText()).ToLowerInvariant();
            }
            if (standaloneValue is "yes" or "no" && omitXmlDeclValue == "yes")
                throw new XQueryParseException(
                    "SEPM0009: It is a serialization error to specify standalone=yes or standalone=no together with omit-xml-declaration=yes");
        }

        ProcessDecimalFormatDecls(prolog, declarations);
        // Process context item declarations — at most one allowed (XQST0099)
        var contextItemDecls = prolog.contextItemDecl();
        if (contextItemDecls.Length > 1)
            throw new XQueryParseException("XQST0099: A module must contain at most one context item declaration");
        foreach (var ctxDecl in contextItemDecls)
        {
            // Type constraint: "as <ItemType>" — occurrence indicators are not allowed (XPST0003)
            XdmSequenceType? typeConstraint = null;
            if (ctxDecl.sequenceType() != null)
            {
                var seqTypeCtx = ctxDecl.sequenceType();
                if (seqTypeCtx is XQueryParserType.ItemSequenceTypeContext itemSeq && itemSeq.occurrenceIndicator() != null)
                    throw new XQueryParseException("XPST0003: Occurrence indicator not allowed in context item type declaration");
                typeConstraint = BuildSequenceType(seqTypeCtx);
            }

            var isExternal = ctxDecl.KW_EXTERNAL() != null;
            var exprs = ctxDecl.exprSingle();
            XQueryExpression? initExpr = exprs != null ? Visit(exprs) : null;

            declarations.Add(new ContextItemDeclarationExpression
            {
                DefaultValue = initExpr,
                TypeConstraint = typeConstraint,
                IsExternal = isExternal,
                Location = GetLocation(ctxDecl)
            });
        }

        if (declarations.Count == 0 && _defaultCollation == null && mainBaseUri == null && mainCopyNs == null && mainConstructionMode == null)
            return Visit(context.queryBody());

        return new ModuleExpression
        {
            Declarations = declarations,
            Body = Visit(context.queryBody()),
            // After Body: the query body's SequenceTypes are collected while it is visited.
            SchemaTypedSequenceTypes = _schemaTypedSequenceTypes.ToArray(),
            SchemaKindTestTypes = _schemaKindTestTypes.ToArray(),
            Location = GetLocation(context),
            BaseUri = mainBaseUri,
            CopyNamespacesMode = mainCopyNs,
            ConstructionMode = mainConstructionMode,
            DefaultCollation = _defaultCollation,
            BoundarySpacePreserve = mainBoundarySpacePreserve
        };
    }

    /// <summary>
    /// Parses every `declare decimal-format ...` declaration in the prolog and appends
    /// matching DecimalFormatDeclarationExpression entries to <paramref name="declarations"/>.
    /// Shared by main-module and library-module prolog processing so library modules can
    /// export module-private decimal formats (re-keyed to EQName during static analysis).
    /// </summary>
    private static void ProcessDecimalFormatDecls(XQueryParserType.PrologContext prolog, List<XQueryExpression> declarations)
    {
        var seenDecimalFormatNames = new HashSet<string>(StringComparer.Ordinal);
        bool seenDefaultDecimalFormat = false;
        var knownDfProps = new HashSet<string>(StringComparer.Ordinal)
        {
            "decimal-separator","grouping-separator","infinity","minus-sign","NaN",
            "percent","per-mille","zero-digit","digit","pattern-separator","exponent-separator"
        };
        var singleCharProps = new HashSet<string>(StringComparer.Ordinal)
        {
            "decimal-separator","grouping-separator","minus-sign","percent","per-mille",
            "zero-digit","digit","pattern-separator","exponent-separator"
        };
        var prologPrefixMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var nsDecl2 in prolog.namespaceDecl())
        {
            var pfx = GetNcNameText(nsDecl2.ncName());
            var u = UnquoteString(nsDecl2.StringLiteral().GetText());
            prologPrefixMap[pfx] = u;
        }
        foreach (var dfDecl in prolog.decimalFormatDecl())
        {
            string? name = null;
            if (dfDecl.eqName() != null)
            {
                name = dfDecl.eqName().GetText();
                var colon = name.IndexOf(':');
                if (colon > 0 && !name.StartsWith("Q{", StringComparison.Ordinal))
                {
                    var pfx = name[..colon];
                    var local = name[(colon + 1)..];
                    if (prologPrefixMap.TryGetValue(pfx, out var u))
                        name = "Q{" + u + "}" + local;
                }
            }

            if (name == null)
            {
                if (seenDefaultDecimalFormat)
                    throw new XQueryParseException("XQST0111: Duplicate default decimal-format declaration");
                seenDefaultDecimalFormat = true;
            }
            else if (!seenDecimalFormatNames.Add(name))
            {
                throw new XQueryParseException($"XQST0111: Duplicate decimal-format declaration '{name}'");
            }

            var props = new Dictionary<string, string>();
            var ncNames = dfDecl.ncName();
            var stringLiterals = dfDecl.StringLiteral();
            for (int i = 0; i < Math.Min(ncNames.Length, stringLiterals.Length); i++)
            {
                var propName = ncNames[i].GetText();
                // As any string literal: quotes stripped, doubled quotes and character references
                // decoded. zero-digit="&#66720;" was checked as the eight characters of its source.
                var propValue = stringLiterals[i].GetText();
                if (propValue.Length >= 2 && (propValue[0] == '"' || propValue[0] == '\''))
                {
                    var quote = propValue[0];
                    propValue = propValue[1..^1].Replace(new string(quote, 2), quote.ToString(), StringComparison.Ordinal);
                }
                if (propValue.Contains('&', StringComparison.Ordinal))
                    propValue = DecodeEntityRefs(propValue);
                if (!knownDfProps.Contains(propName))
                    throw new XQueryParseException($"XPST0003: Unknown decimal-format property '{propName}'");
                if (props.ContainsKey(propName))
                    throw new XQueryParseException($"XQST0114: Duplicate property '{propName}' in decimal-format declaration");
                if (singleCharProps.Contains(propName))
                {
                    var codepoints = System.Globalization.StringInfo.ParseCombiningCharacters(propValue).Length;
                    if (codepoints != 1)
                        throw new XQueryParseException($"XQST0097: decimal-format property '{propName}' must be a single character");
                }
                if (propName == "zero-digit")
                {
                    // The string+index overloads read a surrogate pair as one code point, so a
                    // supplementary-plane zero (Osmanya U+104A0, W3C numberformat71) qualifies.
                    bool ok = propValue.Length > 0
                        && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(propValue, 0) == System.Globalization.UnicodeCategory.DecimalDigitNumber
                        && System.Globalization.CharUnicodeInfo.GetDecimalDigitValue(propValue, 0) == 0;
                    if (!ok)
                        throw new XQueryParseException($"XQST0097: zero-digit '{propValue}' is not the zero of a decimal digit family");
                }
                props[propName] = propValue;
            }

            var usedChars = new Dictionary<char, string>();
            void CheckDistinct(string prop)
            {
                char defaultVal = prop switch
                {
                    "decimal-separator" => '.',
                    "grouping-separator" => ',',
                    "minus-sign" => '-',
                    "percent" => '%',
                    "per-mille" => '‰',
                    "zero-digit" => '0',
                    "digit" => '#',
                    "pattern-separator" => ';',
                    "exponent-separator" => 'e',
                    _ => '\0'
                };
                var c = props.TryGetValue(prop, out var v) && v.Length == 1 ? v[0] : defaultVal;
                if (usedChars.TryGetValue(c, out var other))
                    throw new XQueryParseException($"XQST0098: property '{prop}' conflicts with '{other}' (both use '{c}')");
                usedChars[c] = prop;
            }
            foreach (var p in new[] { "decimal-separator", "grouping-separator", "percent", "per-mille", "zero-digit", "digit", "pattern-separator", "exponent-separator" })
                CheckDistinct(p);

            char zeroDigit = props.TryGetValue("zero-digit", out var zd) && zd.Length == 1 ? zd[0] : '0';
            foreach (var p in new[] { "decimal-separator", "grouping-separator", "percent", "per-mille", "pattern-separator" })
            {
                if (!props.TryGetValue(p, out var pv) || pv.Length != 1) continue;
                var ch = pv[0];
                if (char.IsDigit(ch) &&
                    System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.DecimalDigitNumber)
                {
                    if (ch >= zeroDigit && ch < zeroDigit + 10)
                        throw new XQueryParseException($"XQST0098: property '{p}' value '{ch}' is a digit of the zero-digit family");
                }
            }

            declarations.Add(new DecimalFormatDeclarationExpression
            {
                FormatName = name,
                Properties = props
            });
        }
    }

    public override XQueryExpression VisitOptionDecl(XQueryParserType.OptionDeclContext context)
    {
        // Accept prolog setter declarations (boundary-space, construction, ordering, etc.)
        // These affect the static context but are not yet fully implemented.
        // Return an empty expression so the query can proceed.
        return EmptySequence.Instance;
    }

    private static bool IsKnownCollation(string uri)
    {
        if (string.IsNullOrEmpty(uri)) return false;
        return uri == "http://www.w3.org/2005/xpath-functions/collation/codepoint"
            || uri == "http://www.w3.org/2005/xpath-functions/collation/html-ascii-case-insensitive"
            || uri == "http://www.w3.org/2010/09/qt-fots-catalog/collation/caseblind"
            || uri == "http://www.w3.org/2005/xpath-functions/collation/caseblind"
            || uri.StartsWith("http://www.w3.org/2013/collation/UCA", StringComparison.Ordinal);
    }

    /// <summary>
    /// Checks whether the given option declaration is a serialization output declaration.
    /// Returns the local name of the serialization parameter, or null if not a serialization option.
    /// </summary>
    private string? GetSerializationParamName(XQueryParserType.OptionDeclContext optionDecl)
    {
        if (optionDecl.KW_OPTION() == null || optionDecl.eqName() == null)
            return null;
        var name = GetEqName(optionDecl.eqName());
        // Check for Q{serialization-ns}local form
        if (!string.IsNullOrEmpty(name.ExpandedNamespace))
            return name.ExpandedNamespace == SerializationNamespace ? name.LocalName : null;
        // Check for prefix:local form where prefix is bound to the serialization namespace
        if (!string.IsNullOrEmpty(name.Prefix) && _prologNamespaces.TryGetValue(name.Prefix, out var ns))
            return ns == SerializationNamespace ? name.LocalName : null;
        return null;
    }

    /// <summary>
    /// Reserved namespaces for XQST0045 annotation checks.
    /// </summary>
    private static readonly HashSet<string> ReservedAnnotationNamespaces = new(StringComparer.Ordinal)
    {
        "http://www.w3.org/XML/1998/namespace",
        "http://www.w3.org/2001/XMLSchema",
        "http://www.w3.org/2001/XMLSchema-instance",
        "http://www.w3.org/2005/xpath-functions",
        "http://www.w3.org/2005/xpath-functions/math",
        "http://www.w3.org/2005/xpath-functions/array",
        "http://www.w3.org/2005/xpath-functions/map",
        "http://www.w3.org/2012/xquery"
    };

    /// <summary>
    /// Validates annotations against reserved namespaces per XQST0045.
    /// Annotations in no namespace are also disallowed (unless they are %public or %private).
    /// </summary>
    private void ValidateAnnotations(IEnumerable<XQueryParserType.AnnotationContext> annotations)
    {
        foreach (var ann in annotations)
        {
            var annName = GetEqName(ann.eqName());
            var ns = annName.ExpandedNamespace;

            // Resolve prefix→namespace if not already expanded
            if (string.IsNullOrEmpty(ns) && !string.IsNullOrEmpty(annName.Prefix))
            {
                if (_prologNamespaces.TryGetValue(annName.Prefix, out var resolved))
                    ns = resolved;
            }

            // %public and %private are in the XQuery namespace and always allowed; so are XQuery
            // Update's %updating and %simple (XQUF 3.0 §2.3.1).
            if (string.IsNullOrEmpty(annName.Prefix) && annName.LocalName is "public" or "private" or "updating" or "simple"
                && string.IsNullOrEmpty(annName.ExpandedNamespace))
                continue;

            // Per XQuery 3.1 §4.15: unprefixed annotations (not Q{}) are in the
            // http://www.w3.org/2012/xquery namespace by default.
            // Q{} explicitly opts into no namespace and is allowed.
            var annText = ann.eqName().GetText();
            bool isExplicitNoNamespace = annText.StartsWith("Q{", StringComparison.Ordinal);
            if (string.IsNullOrEmpty(ns) && string.IsNullOrEmpty(annName.Prefix)
                && !isExplicitNoNamespace)
            {
                ns = "http://www.w3.org/2012/xquery";
            }

            // %xq:public with xq bound to the XQuery namespace IS %public, not a reserved name.
            if (ns == XQueryAnnotationNamespace && annName.LocalName is "public" or "private" or "updating" or "simple")
                continue;

            // XQST0045: annotations in reserved namespaces
            if (ns != null && ReservedAnnotationNamespaces.Contains(ns))
            {
                throw new XQueryParseException(
                    $"XQST0045: Annotation %{ann.eqName().GetText()} is in a reserved namespace");
            }
        }
    }

    /// <summary>
    /// Returns true if any annotation in the list is <c>%private</c>.
    /// </summary>
    private bool HasPrivateAnnotation(IEnumerable<XQueryParserType.AnnotationContext> annotations)
        => annotations.Any(a => IsXQueryAnnotation(a, "private"));

    /// <summary>
    /// XQuery Update's annotations on a declaration or an inline function: <c>true</c> for
    /// <c>%updating</c> (or the XQuery Update 1.0 keyword <c>updating</c>, which behaves exactly as
    /// %updating), <c>false</c> for <c>%simple</c>, <c>null</c> for neither. More than one is
    /// XUST0033 (XQUF 3.0 §2.3.1).
    /// </summary>
    private bool? UpdatingAnnotation(IEnumerable<XQueryParserType.AnnotationContext> annotations, int updatingKeywords)
    {
        int updating = updatingKeywords, simple = 0;
        foreach (var ann in annotations)
        {
            if (IsXQueryAnnotation(ann, "updating")) updating++;
            else if (IsXQueryAnnotation(ann, "simple")) simple++;
        }
        if (updating + simple > 1)
            throw new XQueryParseException("XUST0033: More than one %updating or %simple annotation in one annotation set");
        return updating == 1 ? true : simple == 1 ? false : null;
    }

    /// <summary>
    /// The updating function assertion of a function test (XQUF 3.0 §2.3.2): <c>%simple</c> and
    /// <c>%updating("prohibited")</c> match only simple functions, as a test with neither does;
    /// <c>%updating</c> and <c>%updating("allowed")</c> match both kinds; <c>%updating("required")</c>
    /// matches only updating functions. More than one is XUST0034 (§2.3.2). XQUF 3.0 gives no code
    /// for another value, more than one value, or a value on <c>%simple</c>: that is a function
    /// assertion in the XQuery namespace that is not defined, XQST0045 (XQuery 3.1 §2.5.5.7: no
    /// user-defined function assertion in a reserved namespace).
    /// </summary>
    private UpdatingAssertion FunctionTestAssertion(IEnumerable<XQueryParserType.AnnotationContext> annotations)
    {
        UpdatingAssertion? found = null;
        foreach (var ann in annotations)
        {
            var simple = IsXQueryAnnotation(ann, "simple");
            if (!simple && !IsXQueryAnnotation(ann, "updating"))
                continue;
            if (found is not null)
                throw new XQueryParseException("XUST0034: More than one updating function assertion in one function test");
            var values = ann.literal();
            if (values.Length == 0)
            {
                found = simple ? UpdatingAssertion.Prohibited : UpdatingAssertion.Allowed;
                continue;
            }
            var value = !simple && values.Length == 1 && values[0].StringLiteral() is { } text
                ? UnquoteStringLiteral(text.GetText())
                : null;
            found = value switch
            {
                "prohibited" => UpdatingAssertion.Prohibited,
                "allowed" => UpdatingAssertion.Allowed,
                "required" => UpdatingAssertion.Required,
                _ => throw new XQueryParseException(
                    $"XQST0045: %{ann.eqName().GetText()}({string.Join(", ", values.Select(v => v.GetText()))}) is not an updating function assertion: "
                    + "the assertions are %simple, %updating, and %updating(\"prohibited\"), (\"allowed\") or (\"required\")"),
            };
        }
        return found ?? UpdatingAssertion.Prohibited;
    }

    private const string XQueryAnnotationNamespace = "http://www.w3.org/2012/xquery";

    /// <summary>
    /// Whether <paramref name="ann"/> is the annotation <paramref name="localName"/> in the XQuery
    /// namespace (%public, %private, %updating, %simple): unprefixed, prefixed with a prefix bound
    /// to the XQuery namespace, or written Q{http://www.w3.org/2012/xquery}.
    /// Only the bare spelling was recognised, so `%private %xq:public` was not seen as the
    /// conflict it is (XQST0106/XQST0116; QT3 modules-pub-priv-30/34) and was rejected as an
    /// unknown annotation in a reserved namespace instead (XQST0045).
    /// </summary>
    private bool IsXQueryAnnotation(XQueryParserType.AnnotationContext ann, string localName)
    {
        if (ann.eqName() is not { } eq)
            return false;
        var name = GetEqName(eq);
        if (name.LocalName != localName)
            return false;
        if (name.ExpandedNamespace != null)
            return name.ExpandedNamespace == XQueryAnnotationNamespace;
        if (string.IsNullOrEmpty(name.Prefix))
            return !eq.GetText().StartsWith("Q{", StringComparison.Ordinal);
        return _prologNamespaces.TryGetValue(name.Prefix, out var uri) && uri == XQueryAnnotationNamespace;
    }

    /// <summary>
    /// Validates that %public and %private annotations are not conflicting or duplicated.
    /// Raises XQST0106 for functions, XQST0116 for variables.
    /// </summary>
    private void ValidateVisibilityAnnotations(
        IEnumerable<XQueryParserType.AnnotationContext> annotations, string errorCode)
    {
        int publicCount = 0, privateCount = 0;
        foreach (var ann in annotations)
        {
            if (IsXQueryAnnotation(ann, "public")) publicCount++;
            else if (IsXQueryAnnotation(ann, "private")) privateCount++;
        }

        if (publicCount > 0 && privateCount > 0)
            throw new XQueryParseException(
                $"{errorCode}: Declaration cannot have both %public and %private annotations");
        if (publicCount > 1)
            throw new XQueryParseException(
                $"{errorCode}: Duplicate %public annotation");
        if (privateCount > 1)
            throw new XQueryParseException(
                $"{errorCode}: Duplicate %private annotation");
    }

    public override XQueryExpression VisitFunctionDecl(XQueryParserType.FunctionDeclContext context)
    {
        ValidateAnnotations(context.annotation());
        ValidateVisibilityAnnotations(context.annotation(), "XQST0106");
        var isUpdating = UpdatingAnnotation(context.annotation(), context.KW_UPDATING().Length) == true;
        var funcName = GetEqName(context.eqName());

        // Per XQuery 3.1 §4.18: reserved function names cannot be used as the name
        // of a function declaration when the default function namespace is not the
        // standard fn namespace. This enforces XPST0003 for declarations like
        // "declare function attribute() { ... }".
        // EQName syntax Q{uri}localname is always namespaced — skip the check even when
        // Namespace == NamespaceId.None (ExpandedNamespace holds the raw URI string before interning).
        if (funcName.Namespace == NamespaceId.None && string.IsNullOrEmpty(funcName.Prefix)
            && string.IsNullOrEmpty(funcName.ExpandedNamespace))
        {
            var isReserved = funcName.LocalName is "attribute" or "comment" or "document-node"
                or "element" or "empty-sequence" or "function" or "if" or "item"
                or "namespace-node" or "node" or "processing-instruction"
                or "schema-attribute" or "schema-element" or "switch" or "text"
                or "typeswitch" or "array" or "map";
            if (isReserved)
                throw new XQueryParseException(
                    $"XPST0003: '{funcName.LocalName}' is a reserved function name and cannot be used in an unprefixed function declaration");
        }

        var parameters = new List<FunctionParameter>();
        var paramList = context.paramList();
        if (paramList != null)
        {
            foreach (var p in paramList.param())
            {
                var pName = GetEqName(p.varName().eqName());
                if (parameters.Any(ep => ep.Name.LocalName == pName.LocalName
                        && (ep.Name.ExpandedNamespace ?? "") == (pName.ExpandedNamespace ?? "")
                        && ep.Name.Prefix == pName.Prefix
                        && ep.Name.Namespace == pName.Namespace))
                    throw new XQueryParseException(
                        $"XQST0039: Duplicate parameter name ${pName.LocalName} in function declaration");
                XdmSequenceType? pType = null;
                if (p.typeDeclaration() != null)
                    pType = BuildSequenceType(p.typeDeclaration().sequenceType());
                parameters.Add(new FunctionParameter { Name = pName, Type = pType });
            }
        }

        XdmSequenceType? returnType = null;
        if (context.sequenceType() != null)
            returnType = BuildSequenceType(context.sequenceType());

        XQueryExpression body;
        if (context.KW_EXTERNAL() != null)
            body = EmptySequence.Instance;
        else
            body = VisitEnclosedExprSafe(context.enclosedExpr());

        return new FunctionDeclarationExpression
        {
            Name = funcName,
            Parameters = parameters,
            ReturnType = returnType,
            Body = body,
            IsExternal = context.KW_EXTERNAL() != null,
            IsPrivate = HasPrivateAnnotation(context.annotation()),
            IsUpdating = isUpdating,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitVarDecl(XQueryParserType.VarDeclContext context)
    {
        ValidateAnnotations(context.annotation());
        ValidateVisibilityAnnotations(context.annotation(), "XQST0116");
        // A variable is neither updating nor simple (XQUF 3.0 §2.3.1).
        if (context.KW_UPDATING().Length > 0
            || context.annotation().Any(a => IsXQueryAnnotation(a, "updating") || IsXQueryAnnotation(a, "simple")))
            throw new XQueryParseException("XUST0032: A variable declaration cannot be annotated %updating or %simple");
        var varName = GetEqName(context.varName().eqName());
        XdmSequenceType? typeDecl = null;
        if (context.typeDeclaration() != null)
            typeDecl = BuildSequenceType(context.typeDeclaration().sequenceType());

        var isExternal = context.KW_EXTERNAL() != null;
        XQueryExpression? value = null;

        var exprSingle = context.exprSingle();
        if (exprSingle != null)
            value = Visit(exprSingle);
        else if (!isExternal)
            value = EmptySequence.Instance;

        return new VariableDeclarationExpression
        {
            Name = varName,
            TypeDeclaration = typeDecl,
            Value = value,
            IsExternal = isExternal,
            IsPrivate = HasPrivateAnnotation(context.annotation()),
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitQueryBody(XQueryParserType.QueryBodyContext context)
    {
        return Visit(context.expr());
    }

    public override XQueryExpression VisitExpr(XQueryParserType.ExprContext context)
    {
        var singles = context.exprSingle();
        if (singles.Length == 1)
            return Visit(singles[0]);

        // Multiple comma-separated expressions → SequenceExpression
        var items = singles.Select(Visit).ToList();
        return new SequenceExpression
        {
            Items = items,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitExprSingle(XQueryParserType.ExprSingleContext context)
    {
        // ExprSingle delegates to one of the alternatives
        return Visit(context.children[0]);
    }

    // ==================== Literals ====================

    /// <summary>
    /// Names declared by <c>declare record NAME (...)</c>. XPath 4.0 named record types.
    /// </summary>
    /// <remarks>
    /// Registration happens BEFORE the field types are resolved, because a field may reference
    /// the record being declared — the Generators library writes
    /// <c>move-next as fn($this as f:generator) as f:generator</c> inside the declaration of
    /// f:generator itself. Resolving fields first would make the type unknown to its own
    /// signature.
    /// </remarks>
    private readonly HashSet<string> _declaredRecordTypes = new(StringComparer.Ordinal);

    /// <summary>
    /// Prefixes bound by <c>import module</c>. A type named with one of these that is not
    /// otherwise known is taken to be a record type the imported module declares.
    /// </summary>
    /// <remarks>
    /// The parser cannot see the imported module: resolving <c>at "lib.xqm"</c> needs the
    /// importing file's location, and only the DECLARED base-uri from the prolog is available
    /// here. So an imported record type cannot be confirmed at parse time, and the choice is
    /// between assuming it exists or rejecting every module that exports one — which makes
    /// record types unusable across modules, the case the feature is mostly for.
    ///
    /// The cost is real and worth stating: a typo in an imported type name becomes a permissive
    /// record type instead of an error. Confirming it properly means resolving module location
    /// hints during parsing, or deferring type resolution to static analysis where the imported
    /// module is loaded. See BUGS.md #13.
    /// </remarks>
    private readonly HashSet<string> _moduleImportPrefixes = new(StringComparer.Ordinal);

    /// <summary>Key for <see cref="_declaredRecordTypes"/>: the name as written.</summary>
    private static string RecordTypeKey(QName name)
        => string.IsNullOrEmpty(name.Prefix) ? name.LocalName : $"{name.Prefix}:{name.LocalName}";

    /// <summary>
    /// Builds <c>declare record NAME (fields)</c>: registers the type name and synthesizes the
    /// constructor function the declaration implies.
    /// </summary>
    /// <remarks>
    /// The constructor is emitted as an ORDINARY function declaration whose body is a map
    /// constructor. That reuses the existing machinery wholesale — parameter binding, arity
    /// checking, and in particular XPath 4.0 keyword arguments, which is how the constructor is
    /// actually called: <c>f:generator(initialized := true(), state := map{})</c>. Inventing a
    /// separate constructor concept would have needed all of that again.
    /// </remarks>
    private FunctionDeclarationExpression BuildRecordDecl(XQueryParserType.RecordDeclContext ctx)
    {
        var name = GetEqName(ctx.eqName());
        _declaredRecordTypes.Add(RecordTypeKey(name));

        var parameters = new List<FunctionParameter>();
        var entries = new List<MapEntry>();
        foreach (var field in ctx.recordFieldDecl())
        {
            var fieldName = GetNcNameText(field.ncName());
            var paramName = new QName(NamespaceId.None, fieldName);
            parameters.Add(new FunctionParameter
            {
                Name = paramName,
                // Field types are deliberately NOT applied to the constructor parameters yet:
                // they may reference the record being declared, and validating them here would
                // require the type to be fully resolved before it exists. See BUGS.md #13.
                Type = null,
            });
            entries.Add(new MapEntry
            {
                Key = new StringLiteral { Value = fieldName, Location = GetLocation(field) },
                Value = new VariableReference { Name = paramName, Location = GetLocation(field) },
            });
        }

        return new FunctionDeclarationExpression
        {
            Name = name,
            Parameters = parameters,
            ReturnType = null,
            Body = new MapConstructor { Entries = entries, Location = GetLocation(ctx) },
            Location = GetLocation(ctx),
        };
    }

    /// <summary>
    /// Strips XPath 4.0 digit separators from a numeric literal's text. The grammar guarantees
    /// they only appear between digits, so removing them cannot change the value.
    /// </summary>
    private static string StripDigitSeparators(string text)
        => text.Contains('_', StringComparison.Ordinal)
            ? text.Replace("_", "", StringComparison.Ordinal)
            : text;

    public override XQueryExpression VisitLiteral(XQueryParserType.LiteralContext context)
    {
        if (context.IntegerLiteral() != null)
        {
            var text = StripDigitSeparators(context.IntegerLiteral().GetText());
            object value;
            if (long.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var l))
                value = l;
            else
                value = System.Numerics.BigInteger.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
            return new IntegerLiteral
            {
                Value = value,
                Location = GetLocation(context)
            };
        }
        if (context.DecimalLiteral() != null)
        {
            var text = StripDigitSeparators(context.DecimalLiteral().GetText());
            // xs:decimal here is .NET decimal (±7.9e28). A literal beyond that is an overflow the
            // spec lets a processor report as FOAR0002; it escaped as .NET's own OverflowException
            // message (W3C numberformat63).
            if (!decimal.TryParse(text, System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture, out var decimalValue))
                throw new XQueryParseException(
                    $"FOAR0002: The decimal literal {text} is outside the range this processor supports for xs:decimal");
            return new DecimalLiteral
            {
                Value = decimalValue,
                Location = GetLocation(context)
            };
        }
        if (context.DoubleLiteral() != null)
        {
            var text = StripDigitSeparators(context.DoubleLiteral().GetText());
            return new DoubleLiteral
            {
                Value = double.Parse(text, System.Globalization.CultureInfo.InvariantCulture),
                Location = GetLocation(context)
            };
        }
        if (context.StringLiteral() != null)
        {
            return new StringLiteral
            {
                Value = UnquoteStringLiteral(context.StringLiteral().GetText()),
                Location = GetLocation(context)
            };
        }
        throw new XQueryParseException($"Unknown literal type at {context.Start.Line}:{context.Start.Column}");
    }

    // ==================== Variables ====================

    public override XQueryExpression VisitVarRef(XQueryParserType.VarRefContext context)
    {
        var name = GetEqName(context.varName().eqName());
        return new VariableReference
        {
            Name = name,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitContextItemExpr(XQueryParserType.ContextItemExprContext context)
    {
        return ContextItemExpression.Instance;
    }

    public override XQueryExpression VisitParenthesizedExpr(XQueryParserType.ParenthesizedExprContext context)
    {
        var expr = context.expr();
        if (expr == null)
            return EmptySequence.Instance;
        return Visit(expr);
    }

    // ==================== Function Call ====================

    public override XQueryExpression VisitFunctionCall(XQueryParserType.FunctionCallContext context)
    {
        var name = GetEqName(context.eqName());
        var args = GetArguments(context.argumentList());

        // Per XQuery 3.1 §3.1.1: reserved function names cannot be used as unprefixed
        // function calls. They are reserved for node kind tests, sequence types, and
        // syntactic keywords. Using them as function calls raises XPST0003.
        // EQName syntax Q{uri}localname is always namespaced — skip the check even when
        // Namespace == NamespaceId.None (ExpandedNamespace holds the raw URI string before interning).
        if (name.Namespace == NamespaceId.None && string.IsNullOrEmpty(name.Prefix)
            && string.IsNullOrEmpty(name.ExpandedNamespace))
        {
            var isReserved = name.LocalName is "attribute" or "comment" or "document-node"
                or "element" or "empty-sequence" or "function" or "if" or "item"
                or "namespace-node" or "node" or "processing-instruction"
                or "schema-attribute" or "schema-element" or "switch" or "text"
                or "typeswitch" or "array" or "map";

            if (isReserved)
            {
                // For 0-arg calls of kind-test names, interpret as node kind tests
                // (ANTLR may parse "node()" as a function call in some contexts like union exprs)
                if (args.Count == 0)
                {
                    var kindTest = name.LocalName switch
                    {
                        "node" => new KindTest { Kind = XdmNodeKind.None },
                        "text" => new KindTest { Kind = XdmNodeKind.Text },
                        "comment" => new KindTest { Kind = XdmNodeKind.Comment },
                        "processing-instruction" => new KindTest { Kind = XdmNodeKind.ProcessingInstruction },
                        "document-node" => new KindTest { Kind = XdmNodeKind.Document },
                        "element" => new KindTest { Kind = XdmNodeKind.Element },
                        "attribute" => new KindTest { Kind = XdmNodeKind.Attribute },
                        "namespace-node" => new KindTest { Kind = XdmNodeKind.Namespace },
                        _ => (KindTest?)null
                    };

                    if (kindTest != null)
                    {
                        if (kindTest.Kind == XdmNodeKind.Namespace && !NamespaceAxisAvailable)
                        {
                            // XQuery does not support the namespace axis — XQST0134.
                            // XPath/XSLT callers set AllowNamespaceAxis to keep the axis available.
                            throw new XQueryParseException([new ParseError(
                                "XQST0134: The namespace axis is not available in XQuery",
                                context.Start.Line, context.Start.Column)]);
                        }
                        var axis = kindTest.Kind switch
                        {
                            XdmNodeKind.Attribute => Axis.Attribute,
                            XdmNodeKind.Namespace => Axis.Namespace,
                            _ => Axis.Child
                        };
                        return new PathExpression
                        {
                            IsAbsolute = false,
                            Steps = [new StepExpression
                            {
                                Axis = axis,
                                NodeTest = kindTest,
                                Predicates = [],
                                Location = GetLocation(context)
                            }],
                            Location = GetLocation(context)
                        };
                    }
                }

                // Reserved name with arguments (or non-kind-test name like "if", "switch") — XPST0003
                throw new XQueryParseException(
                    $"XPST0003: '{name.LocalName}' is a reserved function name and cannot be used as an unprefixed function call");
            }
        }

        return new FunctionCallExpression
        {
            Name = name,
            Arguments = args,
            Location = GetLocation(context)
        };
    }

    private List<XQueryExpression> GetArguments(XQueryParserType.ArgumentListContext argList)
    {
        var args = new List<XQueryExpression>();
        if (argList?.argument() == null) return args;

        foreach (var arg in argList.argument())
        {
            if (arg.QUESTION() != null)
                args.Add(ArgumentPlaceholder.Instance);
            else if (arg.ncName() != null && arg.ASSIGN() != null)
            {
                // XPath 4.0: keyword argument (name := value)
                args.Add(new KeywordArgument
                {
                    Name = GetNcNameText(arg.ncName()),
                    Value = Visit(arg.exprSingle()),
                    Location = GetLocation(arg)
                });
            }
            else
                args.Add(Visit(arg.exprSingle()));
        }
        return args;
    }

    public override XQueryExpression VisitNamedFunctionRef(XQueryParserType.NamedFunctionRefContext context)
    {
        var name = GetEqName(context.eqName());
        // An arity no int can hold names no function there is (QT3 fn-function-arity-017).
        if (!int.TryParse(context.IntegerLiteral().GetText(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var arity))
            throw new XQueryException(errorCode: "FOAR0002", message:
                $"The arity {context.IntegerLiteral().GetText()} of a named function reference is too large");
        // A reserved function name cannot be an unprefixed function name anywhere (XQuery 3.1
        // §A.3), a reference included: attribute#0 is not a valid instance of the grammar. It
        // was XPST0017, "unknown function" (QT3 named-function-ref-reserved-function-names).
        if (name.Namespace == NamespaceId.None && string.IsNullOrEmpty(name.Prefix)
            && string.IsNullOrEmpty(name.ExpandedNamespace)
            && name.LocalName is "attribute" or "comment" or "document-node"
                or "element" or "empty-sequence" or "function" or "if" or "item"
                or "namespace-node" or "node" or "processing-instruction"
                or "schema-attribute" or "schema-element" or "switch" or "text"
                or "typeswitch" or "array" or "map")
            throw new XQueryParseException([new ParseError(
                $"XPST0003: '{name.LocalName}' is a reserved function name and cannot be used in an unprefixed function reference",
                context.Start.Line, context.Start.Column)]);
        return new NamedFunctionRef
        {
            Name = name,
            Arity = arity,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitInlineFunctionExpr(XQueryParserType.InlineFunctionExprContext context)
    {
        // Check for thin arrow shorthand: -> $x { body }
        if (context.THIN_ARROW() != null)
        {
            var varName = GetEqName(context.varName().eqName());
            var body = Visit(context.expr());
            return new InlineFunctionExpression
            {
                Parameters = [new FunctionParameter { Name = varName }],
                Body = body,
                Location = GetLocation(context)
            };
        }

        // XQST0045/XQST0125: validate annotations on inline function expressions
        ValidateAnnotations(context.annotation());
        foreach (var ann in context.annotation())
        {
            var annText = ann.GetText();
            if (annText.Contains("public", StringComparison.Ordinal)
                || annText.Contains("private", StringComparison.Ordinal))
                throw new XQueryParseException(
                    "XQST0125: Inline function expression cannot be annotated with %public or %private");
        }

        // Standard: function($params) as Type { body }
        var parameters = new List<FunctionParameter>();
        var paramList = context.paramList();
        if (paramList != null)
        {
            foreach (var p in paramList.param())
            {
                var pName = GetEqName(p.varName().eqName());
                XdmSequenceType? pType = null;
                if (p.typeDeclaration() != null)
                    pType = BuildSequenceType(p.typeDeclaration().sequenceType());

                if (parameters.Any(ep => ep.Name.LocalName == pName.LocalName
                        && (ep.Name.ExpandedNamespace ?? "") == (pName.ExpandedNamespace ?? "")
                        && ep.Name.Prefix == pName.Prefix
                        && ep.Name.Namespace == pName.Namespace))
                    throw new XQueryParseException(
                        $"XQST0039: Duplicate parameter name ${pName.LocalName} in inline function");
                parameters.Add(new FunctionParameter { Name = pName, Type = pType });
            }
        }

        XdmSequenceType? returnType = null;
        if (context.sequenceType() != null)
            returnType = BuildSequenceType(context.sequenceType());

        var declaredUpdating = UpdatingAnnotation(context.annotation(), 0);
        var funcBody = VisitEnclosedExprSafe(context.enclosedExpr());
        return new InlineFunctionExpression
        {
            Parameters = parameters,
            ReturnType = returnType,
            Body = funcBody,
            DeclaredUpdating = declaredUpdating,
            Location = GetLocation(context)
        };
    }

    // ==================== Operator Expressions ====================

    // The operators from 'or' to 'cast as' are logicExpr, notExpr and opExpr (#401). An operand
    // without an operator is LogicOperand and OpOperand.
    public override XQueryExpression VisitOpOperand(XQueryParserType.OpOperandContext context)
        => Visit(context.arrowExpr());

    public override XQueryExpression VisitLogicOperand(XQueryParserType.LogicOperandContext context)
        => Visit(context.notExpr());

    public override XQueryExpression VisitLogicOr(XQueryParserType.LogicOrContext context)
        => new BinaryExpression
        {
            Left = Visit(context.logicExpr(0)),
            Operator = BinaryOperator.Or,
            Right = Visit(context.logicExpr(1)),
            Location = GetLocation(context)
        };

    public override XQueryExpression VisitLogicAnd(XQueryParserType.LogicAndContext context)
        => new BinaryExpression
        {
            Left = Visit(context.logicExpr(0)),
            Operator = BinaryOperator.And,
            Right = Visit(context.logicExpr(1)),
            Location = GetLocation(context)
        };

    public override XQueryExpression VisitNotExpr(XQueryParserType.NotExprContext context)
    {
        // XQuery 4.0: 'not' as unary operator. Grammar's semantic predicate guarantees
        // we only enter this branch when the input is `not <expr>` (no opening paren),
        // so `not(...)` falls through to function call parsing as before.
        if (context.KW_NOT() != null)
        {
            return new UnaryExpression
            {
                Operator = UnaryOperator.Not,
                Operand = Visit(context.opExpr())
            };
        }
        return Visit(context.opExpr());
    }

    public override XQueryExpression VisitOpComparison(XQueryParserType.OpComparisonContext context)
    {
        NotAgain<XQueryParserType.OpComparisonContext>(context.opExpr(0), "comparison");
        NotAgain<XQueryParserType.OpComparisonContext>(context.opExpr(1), "comparison");
        return Binary(context, context.opExpr(0), GetComparisonOperator(context.compOp()), context.opExpr(1));
    }

    public override XQueryExpression VisitOpOtherwise(XQueryParserType.OpOtherwiseContext context)
        => Binary(context, context.opExpr(0), BinaryOperator.Otherwise, context.opExpr(1));

    public override XQueryExpression VisitOpStringConcat(XQueryParserType.OpStringConcatContext context)
    {
        // a || b || c is one expression with three operands, as the grammar's list gave it.
        var operands = new List<XQueryParserType.OpExprContext>();
        XQueryParserType.OpExprContext current = context;
        while (current is XQueryParserType.OpStringConcatContext concat)
        {
            operands.Add(concat.opExpr(1));
            current = concat.opExpr(0);
        }
        operands.Add(current);
        operands.Reverse();
        return new StringConcatExpression
        {
            Operands = operands.Select(Visit).ToList(),
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitOpRange(XQueryParserType.OpRangeContext context)
    {
        NotAgain<XQueryParserType.OpRangeContext>(context.opExpr(0), "range");
        NotAgain<XQueryParserType.OpRangeContext>(context.opExpr(1), "range");
        return new RangeExpression
        {
            Start = Visit(context.opExpr(0)),
            End = Visit(context.opExpr(1)),
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitOpAdditive(XQueryParserType.OpAdditiveContext context)
        => Binary(context, context.opExpr(0),
            context.PLUS() != null ? BinaryOperator.Add : BinaryOperator.Subtract, context.opExpr(1));

    public override XQueryExpression VisitOpMultiplicative(XQueryParserType.OpMultiplicativeContext context)
        => Binary(context, context.opExpr(0),
            context.STAR() != null ? BinaryOperator.Multiply
            : context.KW_DIV() != null ? BinaryOperator.Divide
            : context.KW_IDIV() != null ? BinaryOperator.IntegerDivide
            : BinaryOperator.Modulo, context.opExpr(1));

    public override XQueryExpression VisitOpUnion(XQueryParserType.OpUnionContext context)
        => Binary(context, context.opExpr(0), BinaryOperator.Union, context.opExpr(1));

    public override XQueryExpression VisitOpIntersectExcept(XQueryParserType.OpIntersectExceptContext context)
        => Binary(context, context.opExpr(0),
            context.KW_INTERSECT() != null ? BinaryOperator.Intersect : BinaryOperator.Except, context.opExpr(1));

    public override XQueryExpression VisitOpInstanceOf(XQueryParserType.OpInstanceOfContext context)
    {
        NotAgain<XQueryParserType.OpInstanceOfContext>(context.opExpr(), "instance of");
        return new InstanceOfExpression
        {
            Expression = Visit(context.opExpr()),
            TargetType = BuildSequenceType(context.sequenceType()),
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitOpTreat(XQueryParserType.OpTreatContext context)
    {
        NotAgain<XQueryParserType.OpTreatContext>(context.opExpr(), "treat as");
        return new TreatExpression
        {
            Expression = Visit(context.opExpr()),
            TargetType = BuildSequenceType(context.sequenceType()),
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitOpCastable(XQueryParserType.OpCastableContext context)
    {
        NotAgain<XQueryParserType.OpCastableContext>(context.opExpr(), "castable as");
        var expr = Visit(context.opExpr());
        var targetType = BuildSingleType(context.singleType());
        // XPST0080: cannot cast(able) to abstract types (xs:anyAtomicType, xs:anySimpleType, xs:NOTATION)
        //
        // A schema-defined type also reports ItemType.AnyAtomicType, because the engine has
        // no value space of its own for it and defers to the schema provider. That is a
        // representation detail, not the user writing xs:anyAtomicType, so it must not trip
        // this rule — SchemaTypeLocalName distinguishes the two.
        if (targetType.ItemType is ItemType.AnyAtomicType && targetType.SchemaTypeLocalName is null)
            throw new XQueryParseException(
                "XPST0080: Target type of 'castable as' must not be xs:anyAtomicType");
        if (targetType.ItemType is ItemType.Notation)
            throw new XQueryParseException(
                "XPST0080: Target type of 'castable as' must not be xs:NOTATION");
        return new CastableExpression
        {
            Expression = expr,
            TargetType = targetType,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitOpCast(XQueryParserType.OpCastContext context)
    {
        NotAgain<XQueryParserType.OpCastContext>(context.opExpr(), "cast as");
        var expr = Visit(context.opExpr());
        var targetType = BuildSingleType(context.singleType());
        // XPST0080: cannot cast to abstract types (xs:anyAtomicType, xs:anySimpleType, xs:NOTATION)
        // (see VisitOpCastable for the schema-defined type case).
        if (targetType.ItemType is ItemType.AnyAtomicType && targetType.SchemaTypeLocalName is null)
            throw new XQueryParseException(
                "XPST0080: Target type of 'cast as' must not be xs:anyAtomicType");
        if (targetType.ItemType is ItemType.Notation)
            throw new XQueryParseException(
                "XPST0080: Target type of 'cast as' must not be xs:NOTATION");
        return new CastExpression
        {
            Expression = expr,
            TargetType = targetType,
            Location = GetLocation(context)
        };
    }

    // XQuery Full-Text: contains text expression
    public override XQueryExpression VisitOpFtContains(XQueryParserType.OpFtContainsContext context)
    {
        NotAgain<XQueryParserType.OpFtContainsContext>(context.opExpr(), "contains text");
        var baseExpr = Visit(context.opExpr());
        var selection = BuildFtSelection(context.ftSelection());
        return new FtContainsExpression
        {
            Source = baseExpr,
            Selection = selection,
            Ignore = context.ftIgnoreOption() is { } ignore ? BuildFtUnion(ignore.ftUnionExpr()) : null,
            DefaultOptions = _ftDefaultOptions,
            Location = GetLocation(context)
        };
    }

    private BinaryExpression Binary(ParserRuleContext context, XQueryParserType.OpExprContext left, BinaryOperator op,
        XQueryParserType.OpExprContext right)
        => new()
        {
            Left = Visit(left),
            Operator = op,
            Right = Visit(right),
            Location = GetLocation(context)
        };

    /// <summary>
    /// XPST0003 when <paramref name="operand"/> is itself an expression of the same kind without
    /// parentheses: the grammar allows one comparison, range, cast, castable, treat, instance of
    /// or contains text on an operand (a = b = c, 1 to 2 to 3). Its separate rules refused
    /// them; the one left-recursive rule does not.
    /// </summary>
    private static void NotAgain<T>(XQueryParserType.OpExprContext operand, string what) where T : XQueryParserType.OpExprContext
    {
        if (operand is T)
            throw new XQueryParseException(
                [new ParseError($"XPST0003: a {what} expression cannot be the operand of another without parentheses",
                    operand.Start.Line, operand.Start.Column)]);
    }

    private static BinaryOperator GetComparisonOperator(XQueryParserType.CompOpContext ctx)
    {
        if (ctx.KW_EQ() != null) return BinaryOperator.Equal;
        if (ctx.KW_NE() != null) return BinaryOperator.NotEqual;
        if (ctx.KW_LT() != null) return BinaryOperator.LessThan;
        if (ctx.KW_LE() != null) return BinaryOperator.LessOrEqual;
        if (ctx.KW_GT() != null) return BinaryOperator.GreaterThan;
        if (ctx.KW_GE() != null) return BinaryOperator.GreaterOrEqual;
        if (ctx.EQUALS() != null) return BinaryOperator.GeneralEqual;
        if (ctx.NOT_EQUALS() != null) return BinaryOperator.GeneralNotEqual;
        if (ctx.LESS_THAN() != null) return BinaryOperator.GeneralLessThan;
        if (ctx.LESS_EQ() != null) return BinaryOperator.GeneralLessOrEqual;
        if (ctx.GREATER_THAN() != null) return BinaryOperator.GeneralGreaterThan;
        if (ctx.GREATER_EQ() != null) return BinaryOperator.GeneralGreaterOrEqual;
        if (ctx.KW_IS() != null) return BinaryOperator.Is;
        if (ctx.LSHIFT() != null) return BinaryOperator.Precedes;
        if (ctx.RSHIFT() != null) return BinaryOperator.Follows;
        throw new XQueryParseException($"Unknown comparison operator at {ctx.Start.Line}:{ctx.Start.Column}");
    }

    public override XQueryExpression VisitArrowExpr(XQueryParserType.ArrowExprContext context)
    {
        var expr = Visit(context.unaryExpr());
        var arrowOps = context.arrowOp();
        var funcSpecs = context.arrowFunctionSpecifier();
        var argLists = context.argumentList();

        for (int i = 0; i < arrowOps.Length; i++)
        {
            var funcSpec = funcSpecs[i];
            var argList = argLists[i];
            var args = GetArguments(argList);
            var isThinArrow = arrowOps[i].THIN_ARROW() != null;
            var isMapArrow = arrowOps[i].MAP_ARROW() != null;

            // XPath 4.0 mapping arrow: E =?> name(args) looks the FUNCTION up as a field of E
            // and calls it with E as its first argument — record method dispatch. The Generators
            // library is built on it:
            //
            //     declare record f:generator ( ..., get-current as fn($this as f:generator) ... );
            //     declare function gn:value($gen as f:generator) { $gen =?> get-current() };
            //
            // so `$gen =?> get-current()` means `$gen?get-current($gen)`, NOT a call to a global
            // function named get-current. Reading it as a per-item map over a global function —
            // which is what "mapping arrow" suggests, and what I implemented first — produces
            // "Unknown function: get-current#1" against a module that defines no such function.
            //
            // E is bound in a let first: it is evaluated ONCE and used twice (as the lookup base
            // and as the first argument). The corpus passes expressions here, not just variables
            // — `$in-out-args(1) =?> move-next()` — so re-evaluating would repeat the work and,
            // for anything non-deterministic, change the answer.
            if (isMapArrow)
            {
                var tmp = new QName(NamespaceId.None, $"phx-arrow-{i}");
                var tmpRef = new VariableReference { Name = tmp, Location = GetLocation(context) };

                var dispatchArgs = new List<XQueryExpression> { tmpRef };
                dispatchArgs.AddRange(args);

                XQueryExpression target = funcSpec.eqName() != null
                    ? new LookupExpression
                    {
                        Base = tmpRef,
                        Key = new StringLiteral
                        {
                            Value = GetEqName(funcSpec.eqName()).LocalName,
                            Location = GetLocation(context),
                        },
                        Location = GetLocation(context),
                    }
                    : Visit(funcSpec);

                expr = new FlworExpression
                {
                    Clauses = new FlworClause[]
                    {
                        new LetClause
                        {
                            Bindings = new[]
                            {
                                new LetBinding { Variable = tmp, Expression = expr },
                            },
                        },
                    },
                    ReturnExpression = new DynamicFunctionCallExpression
                    {
                        FunctionExpression = target,
                        Arguments = dispatchArgs,
                        Location = GetLocation(context),
                    },
                    Location = GetLocation(context),
                };
                continue;
            }

            // Fat arrow (=>): expr => fn(args) → fn(expr, args) — expr is first argument
            // Thin arrow (->): expr -> fn(args) → fn(args) with expr as context item
            if (funcSpec.eqName() != null)
            {
                var funcName = GetEqName(funcSpec.eqName());
                var allArgs = isThinArrow ? new List<XQueryExpression>(args) : new List<XQueryExpression> { expr };
                if (!isThinArrow) allArgs.AddRange(args);

                var call = new FunctionCallExpression
                {
                    Name = funcName,
                    Arguments = allArgs,
                    Location = GetLocation(context)
                };

                // A fat arrow is the call itself: an ArrowExpression around it would hold expr a
                // second time, so a chain of n arrows held 2^n paths for every pass to walk.
                expr = isThinArrow
                    ? new ArrowExpression
                    {
                        Expression = expr,
                        FunctionCall = call,
                        IsThinArrow = true,
                        Location = GetLocation(context)
                    }
                    : call;
            }
            else
            {
                // Variable or parenthesized — dynamic function call
                var funcExpr = Visit(funcSpec);
                var allArgs = isThinArrow ? new List<XQueryExpression>(args) : new List<XQueryExpression> { expr };
                if (!isThinArrow) allArgs.AddRange(args);

                var call = new DynamicFunctionCallExpression
                {
                    FunctionExpression = funcExpr,
                    Arguments = allArgs,
                    Location = GetLocation(context)
                };

                expr = isThinArrow
                    ? new ArrowExpression
                    {
                        Expression = expr,
                        FunctionCall = call,
                        IsThinArrow = true,
                        Location = GetLocation(context)
                    }
                    : call;
            }
        }

        return expr;
    }

    public override XQueryExpression VisitUnaryExpr(XQueryParserType.UnaryExprContext context)
    {
        var expr = Visit(context.simpleMapExpr());

        // Count unary operators from right-to-left
        var ops = new List<UnaryOperator>();
        foreach (var child in context.children)
        {
            if (child is ITerminalNode tn)
            {
                if (tn.Symbol.Type == XQueryLexer.MINUS)
                    ops.Add(UnaryOperator.Minus);
                else if (tn.Symbol.Type == XQueryLexer.PLUS)
                    ops.Add(UnaryOperator.Plus);
            }
        }

        // Apply operators from innermost to outermost (right to left in source)
        for (int i = ops.Count - 1; i >= 0; i--)
        {
            expr = new UnaryExpression
            {
                Operator = ops[i],
                Operand = expr,
                Location = GetLocation(context)
            };
        }

        return expr;
    }

    public override XQueryExpression VisitSimpleMapExpr(XQueryParserType.SimpleMapExprContext context)
    {
        var paths = context.pathExpr();
        if (paths.Length == 1)
            return Visit(paths[0]);

        var result = Visit(paths[0]);
        for (int i = 1; i < paths.Length; i++)
        {
            result = new SimpleMapExpression
            {
                Left = result,
                Right = Visit(paths[i]),
                Location = GetLocation(context)
            };
        }
        return result;
    }

    // ==================== Path Expressions ====================

    public override XQueryExpression VisitRootedPath(XQueryParserType.RootedPathContext context)
    {
        var relative = context.relativePathExpr();
        if (relative == null)
        {
            // Leading-lone-slash: check that the next token cannot start a RelativePathExpr
            CheckLeadingLoneSlash(context);

            // Just "/" — root document
            return new PathExpression
            {
                IsAbsolute = true,
                Steps = [],
                Location = GetLocation(context)
            };
        }

        return BuildRelativePathExpression(relative, isAbsolute: true, location: GetLocation(context));
    }

    public override XQueryExpression VisitDescendantPath(XQueryParserType.DescendantPathContext context)
    {
        return BuildRelativePathExpression(context.relativePathExpr(), isAbsolute: true, location: GetLocation(context),
            prependDescendantOrSelf: true);
    }

    public override XQueryExpression VisitRelativePath(XQueryParserType.RelativePathContext context)
    {
        var stepContexts = context.relativePathExpr().stepExpr();

        // If there's exactly one step and it's a postfix expression (not an axis step),
        // delegate directly to the postfix expression to produce a non-path AST node
        if (stepContexts.Length == 1 && stepContexts[0].postfixExpr() != null)
        {
            return Visit(stepContexts[0].postfixExpr());
        }

        var relativePathCtx = context.relativePathExpr();
        return BuildRelativePathExpression(relativePathCtx, isAbsolute: false, location: GetLocation(context));
    }

    /// <summary>
    /// Builds a path expression from a relative path, properly handling postfix expression
    /// steps (parenthesized expressions, function calls, etc.) at any position.
    /// When a postfix step appears in the middle of a path (e.g., A/(expr)/B), it is
    /// converted to a SimpleMapExpression mapping operation.
    /// </summary>
    private XQueryExpression BuildRelativePathExpression(
        XQueryParserType.RelativePathExprContext ctx,
        bool isAbsolute,
        SourceLocation? location,
        bool prependDescendantOrSelf = false)
    {
        // Collect all steps with their separator info (/ or //)
        var parsedSteps = new List<(bool isAxis, StepExpression? axisStep, XQueryExpression? postfixExpr, bool precededByDSlash)>();

        int stepIdx = 0;
        bool nextPrecededByDSlash = prependDescendantOrSelf;
        var stepContexts = ctx.stepExpr();

        for (int i = 0; i < ctx.ChildCount; i++)
        {
            var child = ctx.children[i];
            if (child is ITerminalNode tn && tn.Symbol.Type == XQueryLexer.DSLASH)
            {
                nextPrecededByDSlash = true;
            }
            else if (child is XQueryParserType.StepExprContext stepCtx)
            {
                if (stepCtx.axisStep() != null)
                {
                    var step = BuildAxisStep(stepCtx.axisStep());
                    parsedSteps.Add((true, step, null, nextPrecededByDSlash));
                }
                else
                {
                    // PostfixExpr step
                    var expr = Visit(stepCtx.postfixExpr());
                    parsedSteps.Add((false, null, expr, nextPrecededByDSlash));
                }
                nextPrecededByDSlash = false;
                stepIdx++;
            }
        }

        if (parsedSteps.Count == 0)
        {
            return new PathExpression
            {
                IsAbsolute = isAbsolute,
                Steps = [],
                Location = location
            };
        }

        // Build the expression by processing steps left to right.
        // We accumulate axis steps into PathExpressions and insert SimpleMapExpressions
        // when we encounter postfix expression steps.
        XQueryExpression? current = null;
        var currentSteps = new List<StepExpression>();
        bool currentIsAbsolute = isAbsolute;

        for (int i = 0; i < parsedSteps.Count; i++)
        {
            var (isAxisStep, axisStep, postfixExpr, precededByDSlash) = parsedSteps[i];

            if (precededByDSlash)
            {
                currentSteps.Add(new StepExpression
                {
                    Axis = Axis.DescendantOrSelf,
                    NodeTest = new KindTest { Kind = XdmNodeKind.None },
                    Predicates = [],
                    Location = location
                });
            }

            if (isAxisStep)
            {
                currentSteps.Add(axisStep!);
            }
            else
            {
                // PostfixExpr step — flush accumulated axis steps to a path, then map
                if (i == 0 && !currentIsAbsolute && currentSteps.Count == 0)
                {
                    // First step is a postfixExpr (e.g., $var/path) — use as initial expression
                    current = postfixExpr;
                }
                else
                {
                    // Flush accumulated axis steps into a path
                    if (currentSteps.Count > 0 || currentIsAbsolute || current == null)
                    {
                        var path = new PathExpression
                        {
                            IsAbsolute = currentIsAbsolute,
                            InitialExpression = current,
                            Steps = currentSteps,
                            Location = location
                        };
                        current = path;
                        currentSteps = [];
                        currentIsAbsolute = false;
                    }

                    // Map the postfix expression over each node from the left side
                    current = new SimpleMapExpression
                    {
                        Left = current,
                        Right = postfixExpr!,
                        IsPathStep = true,
                        Location = location
                    };
                }
                currentIsAbsolute = false;
            }
        }

        // Flush any remaining axis steps
        if (currentSteps.Count > 0 || current == null)
        {
            return new PathExpression
            {
                IsAbsolute = currentIsAbsolute,
                InitialExpression = current,
                Steps = currentSteps,
                Location = location
            };
        }

        return current;
    }

    private StepExpression BuildAxisStep(XQueryParserType.AxisStepContext ctx)
    {
        Axis axis;
        Ast.NodeTest nodeTest;

        var forwardStep = ctx.forwardStep();
        var reverseStep = ctx.reverseStep();

        if (forwardStep != null)
        {
            if (forwardStep.forwardAxis() != null)
            {
                axis = GetForwardAxis(forwardStep.forwardAxis());
                nodeTest = BuildNodeTest(forwardStep.nodeTest());
            }
            else
            {
                // Abbreviated forward step
                var abbrev = forwardStep.abbrevForwardStep();
                nodeTest = BuildNodeTest(abbrev.nodeTest());
                // Per XPath §3.3.2: if there's an @, or if the node test is attribute()
                // or namespace-node(), use the corresponding axis
                if (abbrev.AT_SIGN() != null)
                    axis = Axis.Attribute;
                else if (nodeTest is KindTest kt && kt.Kind == XdmNodeKind.Attribute)
                    axis = Axis.Attribute;
                else if (nodeTest is SchemaAttributeTest)
                    axis = Axis.Attribute;
                else if (nodeTest is KindTest kt2 && kt2.Kind == XdmNodeKind.Namespace)
                {
                    if (!NamespaceAxisAvailable)
                    {
                        // XQuery does not support the namespace axis — XQST0134
                        throw new XQueryParseException([new ParseError(
                            "XQST0134: The namespace axis is not available in XQuery",
                            abbrev.Start.Line, abbrev.Start.Column)]);
                    }
                    axis = Axis.Namespace;
                }
                else
                    axis = Axis.Child;
            }
        }
        else
        {
            if (reverseStep!.reverseAxis() != null)
            {
                axis = GetReverseAxis(reverseStep.reverseAxis());
                nodeTest = BuildNodeTest(reverseStep.nodeTest());
            }
            else
            {
                // Abbreviated reverse step: ..
                axis = Axis.Parent;
                nodeTest = new KindTest { Kind = XdmNodeKind.None };
            }
        }

        var predicates = BuildPredicates(ctx.predicateList());

        return new StepExpression
        {
            Axis = axis,
            NodeTest = nodeTest,
            Predicates = predicates,
            Location = GetLocation(ctx)
        };
    }

    private Axis GetForwardAxis(XQueryParserType.ForwardAxisContext ctx)
    {
        if (ctx.KW_CHILD() != null) return Axis.Child;
        if (ctx.KW_DESCENDANT() != null) return Axis.Descendant;
        if (ctx.KW_ATTRIBUTE() != null) return Axis.Attribute;
        if (ctx.KW_SELF() != null) return Axis.Self;
        if (ctx.KW_DESCENDANT_OR_SELF() != null) return Axis.DescendantOrSelf;
        if (ctx.KW_FOLLOWING_SIBLING() != null) return Axis.FollowingSibling;
        if (ctx.KW_FOLLOWING() != null) return Axis.Following;
        if (ctx.KW_NAMESPACE() != null)
        {
            if (NamespaceAxisAvailable) return Axis.Namespace;
            // XQuery does not support the namespace axis — XQST0134
            throw new XQueryParseException([new ParseError(
                "XQST0134: The namespace axis is not available in XQuery",
                ctx.Start.Line, ctx.Start.Column)]);
        }
        throw new XQueryParseException($"Unknown forward axis");
    }

    private static Axis GetReverseAxis(XQueryParserType.ReverseAxisContext ctx)
    {
        if (ctx.KW_PARENT() != null) return Axis.Parent;
        if (ctx.KW_ANCESTOR() != null) return Axis.Ancestor;
        if (ctx.KW_PRECEDING_SIBLING() != null) return Axis.PrecedingSibling;
        if (ctx.KW_PRECEDING() != null) return Axis.Preceding;
        if (ctx.KW_ANCESTOR_OR_SELF() != null) return Axis.AncestorOrSelf;
        throw new XQueryParseException($"Unknown reverse axis");
    }

    private Ast.NodeTest BuildNodeTest(XQueryParserType.NodeTestContext ctx)
    {
        if (ctx.kindTest() != null)
            return BuildKindTest(ctx.kindTest());
        return BuildNameTest(ctx.nameTest());
    }

    private Ast.NodeTest BuildNameTest(XQueryParserType.NameTestContext ctx)
    {
        if (ctx.eqName() != null)
        {
            var name = GetEqName(ctx.eqName());
            var nt = new NameTest
            {
                LocalName = name.LocalName,
                Prefix = name.Prefix,
                NamespaceUri = name.ExpandedNamespace
            };
            if (name.ExpandedNamespace != null && string.IsNullOrEmpty(name.ExpandedNamespace))
                nt.ResolvedNamespace = NamespaceId.None;
            return nt;
        }
        // Wildcard
        return Visit(ctx.wildcard()) switch
        {
            _ => BuildWildcardTest(ctx.wildcard())
        };
    }

    /// <summary>
    /// NCName:* and *:NCName are single tokens in the XPath grammar ("ws: explicit"): no
    /// whitespace or comment may separate their parts. The grammar builds them from separate
    /// tokens, which skip hidden whitespace and comments, so `* :ncname` and `*(:c:):ncname`
    /// parsed and then failed at run time for want of a context item (QT3 K2-Axes-5..16).
    /// </summary>
    private static void RequireAdjacent(params Antlr4.Runtime.IToken[] tokens)
    {
        for (var i = 1; i < tokens.Length; i++)
        {
            if (tokens[i].StartIndex != tokens[i - 1].StopIndex + 1)
                throw new XQueryParseException(
                    "XPST0003: No whitespace or comment is allowed inside a wildcard name test such as *:name or prefix:*");
        }
    }

    private Ast.NodeTest BuildWildcardTest(XQueryParserType.WildcardContext ctx)
    {
        if (ctx is XQueryParserType.WildcardAllContext)
            return new NameTest { LocalName = "*" };
        if (ctx is XQueryParserType.WildcardLocalAllContext wla)
        {
            RequireAdjacent(wla.ncName().Stop, wla.COLON().Symbol, wla.STAR().Symbol);
            return new NameTest { LocalName = "*", Prefix = GetNcNameText(wla.ncName()) };
        }
        if (ctx is XQueryParserType.WildcardNsAllContext wna)
        {
            RequireAdjacent(wna.STAR().Symbol, wna.COLON().Symbol, wna.ncName().Start);
            return new NameTest { LocalName = GetNcNameText(wna.ncName()), NamespaceUri = "*" };
        }
        if (ctx is XQueryParserType.WildcardBracedUriAllContext wbu)
        {
            // Q{namespace-uri}* — wildcard matching all names in the given namespace
            var text = wbu.BracedURILiteral().GetText(); // e.g. "Q{http://example.com}"
            var namespaceUri = NormalizeWhitespace(text[2..^1]); // Extract+normalize content between Q{ and }
            var nt = new NameTest { LocalName = "*", NamespaceUri = namespaceUri };
            // Pre-resolve empty namespace to NamespaceId.None
            if (string.IsNullOrEmpty(namespaceUri))
                nt.ResolvedNamespace = NamespaceId.None;
            return nt;
        }
        throw new XQueryParseException("Unknown wildcard type");
    }

    /// <summary>
    /// Validates that a prefix used in element()/attribute() kind tests is declared.
    /// Raises XPST0081 if the prefix is not bound.
    /// </summary>
    private void ValidateKindTestPrefix(string? prefix, string kindTestName)
    {
        if (string.IsNullOrEmpty(prefix)) return;
        // Built-in prefixes are always valid
        if (prefix is "xs" or "xsi" or "fn" or "math" or "map" or "array" or "xml") return;
        // XSLT / external-namespace callers (AllowNamespaceAxis) resolve prefixes in a
        // post-parse pass against the enclosing xsl:* element's in-scope namespaces —
        // bindings this parser never sees. Deferring here lets a prefix that IS declared
        // on the stylesheet (but not in the XQuery prolog) reach that pass instead of
        // being wrongly rejected. Martin Honnen 2026-07-30: self::attribute(x:expand-text)
        // in an XSpec stylesheet, where xmlns:x is on xsl:stylesheet. Pure XQuery
        // (AllowNamespaceAxis false) still validates against its prolog declarations.
        if (AllowNamespaceAxis) return;
        if (TypeNamespaceResolver?.Invoke(prefix) is { Length: > 0 }) return;
        if (!_prologNamespaces.ContainsKey(prefix) && !_directElemPrefixes.ContainsKey(prefix))
            throw new XQueryParseException(
                $"XPST0081: Namespace prefix '{prefix}' in {kindTestName}() test is not declared");
    }

    /// <summary>
    /// Known XML Schema type names (in the xs namespace). Used for XPST0008 validation
    /// of type names in element()/attribute() kind tests.
    /// </summary>
    private static readonly HashSet<string> KnownSchemaTypes = new(StringComparer.Ordinal)
    {
        "anyType", "anySimpleType", "anyAtomicType", "untyped", "untypedAtomic",
        "string", "boolean", "decimal", "float", "double", "duration",
        "dateTime", "time", "date", "gYearMonth", "gYear", "gMonthDay", "gDay", "gMonth",
        "hexBinary", "base64Binary", "anyURI", "QName", "NOTATION",
        "normalizedString", "token", "language", "NMTOKEN", "NMTOKENS",
        "Name", "NCName", "ID", "IDREF", "IDREFS", "ENTITY", "ENTITIES",
        "integer", "nonPositiveInteger", "negativeInteger", "long", "int", "short", "byte",
        "nonNegativeInteger", "unsignedLong", "unsignedInt", "unsignedShort", "unsignedByte",
        "positiveInteger", "yearMonthDuration", "dayTimeDuration",
        "dateTimeStamp", "error", "numeric"
    };

    /// <summary>
    /// Validates that a type name used in element()/attribute() kind tests refers to a known type.
    /// Raises XPST0008 if the type is not recognized.
    /// </summary>
    private void ValidateKindTestTypeName(QName typeName, string kindTestName)
    {
        // Types with prefix "xs" or "xsi" are validated against known schema types
        if (IsSchemaPrefix(typeName.Prefix))
        {
            if (!KnownSchemaTypes.Contains(typeName.LocalName))
                throw new XQueryParseException(
                    $"XPST0008: Unknown schema type 'xs:{typeName.LocalName}' in {kindTestName}() test");
        }
        else if (string.IsNullOrEmpty(typeName.Prefix) && string.IsNullOrEmpty(typeName.ExpandedNamespace))
        {
            // A name with no prefix that is no built-in type: in an expression of a host
            // language it is a type in the default namespace for elements and types, which an
            // imported schema may declare (element(*, moneyType) in a stylesheet whose schema
            // has no target namespace, or with xpath-default-namespace). The analyzer checks it.
            if (HostDefaultTypeNamespace(typeName.LocalName) is { } defaultNamespace)
                _schemaKindTestTypes.Add((defaultNamespace, typeName.LocalName, kindTestName));
            else if (QueryDefaultTypeNamespace(typeName) is { } queryDefault)
                _schemaKindTestTypes.Add((queryDefault, typeName.LocalName, kindTestName));
            // Otherwise unprefixed type names in kind tests default to xs namespace
            else if (!KnownSchemaTypes.Contains(typeName.LocalName))
                throw new XQueryParseException(
                    $"XPST0008: Unknown schema type '{typeName.LocalName}' in {kindTestName}() test");
        }
        else
        {
            // A type in another namespace is one an imported schema may declare. Schemas are
            // imported after parsing, so the name is recorded and the analyzer checks it
            // (XPST0008 if no imported schema declares it). This raised XPST0008 for every such
            // name — "we don't support schema imports" — long after schema imports worked.
            var uri = ResolveTypeNamespace(typeName)
                ?? throw new XQueryParseException($"XPST0081: Unbound namespace prefix '{typeName.Prefix}' in {kindTestName}() test");
            if (uri == XsdNamespaceUri)
            {
                if (!KnownSchemaTypes.Contains(typeName.LocalName))
                    throw new XQueryParseException(
                        $"XPST0008: Unknown schema type '{typeName.Prefix}:{typeName.LocalName}' in {kindTestName}() test");
                return;
            }
            _schemaKindTestTypes.Add((uri, typeName.LocalName, kindTestName));
        }
    }

    private const string XsdNamespaceUri = "http://www.w3.org/2001/XMLSchema";

    // Schema-defined type names used in element()/attribute() tests, checked by the analyzer
    // once schemas are imported.
    private readonly List<(string NamespaceUri, string LocalName, string KindTest)> _schemaKindTestTypes = [];

    /// <summary>
    /// For a type name with no prefix in an expression of a host language: the default namespace
    /// for elements and types that the host gives (empty for none), where the name is a type
    /// of that namespace and not a built-in one. Null where the name is a built-in type, or
    /// the expression is not a host language's.
    /// </summary>
    private string? HostDefaultTypeNamespace(string localName)
    {
        if (!AllowNamespaceAxis)
            return null;
        var defaultNamespace = TypeNamespaceResolver?.Invoke("") ?? "";
        if (defaultNamespace == XsdNamespaceUri)
            return null;
        return defaultNamespace.Length == 0 && KnownSchemaTypes.Contains(localName) ? null : defaultNamespace;
    }

    /// <summary>The namespace URI of a type name: EQName, xs/xsd, or a prefix bound in scope.</summary>
    /// <summary>
    /// For a type name with no prefix in a query: the default namespace for elements and types
    /// that the prolog declares, also by <c>import schema default element namespace "..."</c>
    /// (XQuery 3.1 §3.1.1: an unprefixed type name is in it); null when there is none, or the name
    /// is a built-in type, which keeps reading as one. <c>element(*, Enumeration)</c> was refused
    /// as an unknown xs type (QT3 ForExprType026..041, step-expr-si-1..3).
    /// </summary>
    private string? QueryDefaultTypeNamespace(QName name)
        => string.IsNullOrEmpty(name.Prefix) && string.IsNullOrEmpty(name.ExpandedNamespace)
            && !string.IsNullOrEmpty(_defaultElementNamespace) && _defaultElementNamespace != XsdNamespaceUri
            && !KnownSchemaTypes.Contains(name.LocalName)
                ? _defaultElementNamespace
                : null;

    /// <summary>
    /// Whether a type name's prefix names the XML Schema namespace. <c>xs</c> is predeclared,
    /// but a query may declare it again (only <c>xml</c> and <c>xmlns</c> may not be, XQST0070)
    /// and a host language may bind it to anything: <c>declare namespace xs = "urn:x";</c> makes
    /// <c>xs:integer</c> the name <c>Q{urn:x}integer</c>, no built-in type (XPST0051). It was taken
    /// for the built-in type by its prefix alone. <c>xsd</c>, which XQuery does not predeclare,
    /// keeps naming XML Schema where nothing binds it, as before.
    /// </summary>
    private bool IsSchemaPrefix(string? prefix)
        => prefix is "xs" or "xsd" && (BoundPrefixUri(prefix) is not { } uri || uri == XsdNamespaceUri);

    /// <summary>
    /// The URI a prefix is bound to in a type name, or null: a direct element constructor's
    /// binding, then the host language's (over the prefixes XQuery predeclares, XSLT 3.0 §5.3.3),
    /// then the prolog's, the predeclared ones included.
    /// </summary>
    private string? BoundPrefixUri(string prefix)
    {
        if (_directElemPrefixes.TryGetValue(prefix, out var dirNs))
            return dirNs;
        if (TypeNamespaceResolver?.Invoke(prefix) is { Length: > 0 } hostNs)
            return hostNs;
        return _prologNamespaces.TryGetValue(prefix, out var prologNs) ? prologNs : null;
    }

    private string? ResolveTypeNamespace(QName name)
    {
        if (!string.IsNullOrEmpty(name.ExpandedNamespace))
            return name.ExpandedNamespace;
        if (string.IsNullOrEmpty(name.Prefix) && HostDefaultTypeNamespace(name.LocalName) is { } hostDefault)
            return hostDefault;
        if (QueryDefaultTypeNamespace(name) is { } queryDefault)
            return queryDefault;
        if (string.IsNullOrEmpty(name.Prefix) || IsSchemaPrefix(name.Prefix))
            return XsdNamespaceUri;
        // A prefix the host language binds counts too: element(*, o:orderType) in a stylesheet
        // was XPST0081 with xmlns:o on the stylesheet.
        return BoundPrefixUri(name.Prefix);
    }

    private Ast.NodeTest BuildKindTest(XQueryParserType.KindTestContext ctx)
    {
        if (ctx.anyKindTest() != null)
            return new KindTest { Kind = XdmNodeKind.None };
        if (ctx.textTest() != null)
            return new KindTest { Kind = XdmNodeKind.Text };
        if (ctx.commentTest() != null)
            return new KindTest { Kind = XdmNodeKind.Comment };
        if (ctx.namespaceNodeTest() != null)
            return new KindTest { Kind = XdmNodeKind.Namespace };
        if (ctx.piTest() != null)
        {
            var pi = ctx.piTest();
            NameTest? name = null;
            if (pi.ncName() != null)
                name = new NameTest { LocalName = GetNcNameText(pi.ncName()) };
            else if (pi.StringLiteral() != null)
            {
                var piName = UnquoteString(pi.StringLiteral().GetText()).Trim();
                // XPTY0004: PI name given as a string literal must be a valid NCName
                if (!IsValidNCName(piName))
                    throw new XQueryParseException(
                        $"XPTY0004: '{piName}' is not a valid NCName for processing-instruction() test");
                name = new NameTest { LocalName = piName };
            }
            return new KindTest { Kind = XdmNodeKind.ProcessingInstruction, Name = name };
        }
        if (ctx.documentTest() is { } documentTest)
        {
            // The inner test was dropped entirely, so its name was never checked:
            // document-node(element(notBound:x)) compiled (XPST0081 expected) and
            // document-node(schema-element(undeclared)) escaped the schema check (XPST0008;
            // QT3 K2-NodeTest-19..25). Building it validates it; the analyzer checks the rest.
            NodeTest? inner = documentTest.elementTest() is { } innerElement ? BuildElementKindTest(innerElement)
                : documentTest.schemaElementTest() is { } innerSchema ? BuildSchemaElementTest(innerSchema)
                : null;
            return new KindTest { Kind = XdmNodeKind.Document, DocumentInnerTest = inner };
        }
        if (ctx.elementTest() != null)
            return BuildElementKindTest(ctx.elementTest());
        if (ctx.attributeTest() != null)
        {
            var at = ctx.attributeTest();
            NameTest? name = null;
            XdmTypeName? typeName = null;
            var isWildcard = at.STAR() != null;
            if (!isWildcard && at.eqName().Length > 0)
            {
                var qn = GetEqName(at.eqName()[0]);
                ValidateKindTestPrefix(qn.Prefix, "attribute");
                name = new NameTest { LocalName = qn.LocalName, Prefix = qn.Prefix, NamespaceUri = qn.ExpandedNamespace };
            }
            var typeIdx = isWildcard ? 0 : 1;
            if (at.eqName().Length > typeIdx)
            {
                var tn = GetEqName(at.eqName()[typeIdx]);
                ValidateKindTestPrefix(tn.Prefix, "attribute");
                ValidateKindTestTypeName(tn, "attribute");
                typeName = new XdmTypeName { LocalName = tn.LocalName, Prefix = tn.Prefix, NamespaceUri = QueryDefaultTypeNamespace(tn) };
            }
            return new KindTest { Kind = XdmNodeKind.Attribute, Name = name, TypeName = typeName };
        }
        // Schema tests — build AST nodes unconditionally. The static analyzer will
        // reject these with XPST0008 if no ISchemaProvider is registered.
        //
        // The prefix is checked first, as element()/attribute() above already do: an unbound prefix
        // is XPST0081 however the name is used. Without it the name reached the analyser with no
        // namespace and failed as an unknown declaration, XPST0008 (QT3 K2-NameTest-35/36,
        // xquery#83).
        if (ctx.schemaAttributeTest() != null)
        {
            var eqName = GetEqName(ctx.schemaAttributeTest().eqName());
            ValidateKindTestPrefix(eqName.Prefix, "schema-attribute");
            return new SchemaAttributeTest
            {
                LocalName = eqName.LocalName,
                Prefix = eqName.Prefix,
                NamespaceUri = ResolveSchemaDeclarationNamespace(eqName, isElement: false)
            };
        }
        if (ctx.schemaElementTest() != null)
            return BuildSchemaElementTest(ctx.schemaElementTest());
        return new KindTest { Kind = XdmNodeKind.None };
    }

    private KindTest BuildElementKindTest(XQueryParserType.ElementTestContext et)
    {
            NameTest? name = null;
            XdmTypeName? typeName = null;
            var isWildcard = et.STAR() != null;
            if (!isWildcard && et.eqName().Length > 0)
            {
                var qn = GetEqName(et.eqName()[0]);
                ValidateKindTestPrefix(qn.Prefix, "element");
                // Preserve the EQName URI (Q{uri}local) so kind-test matching can compare
                // by URI string at runtime. Without this, Q{...}L on element() always
                // returned 0 (no namespace info reached the matcher).
                name = new NameTest { LocalName = qn.LocalName, Prefix = qn.Prefix, NamespaceUri = qn.ExpandedNamespace };
            }
            // Type annotation is the eqName after COMMA (first eqName if wildcard, second if named)
            var typeIdx = isWildcard ? 0 : 1;
            if (et.eqName().Length > typeIdx)
            {
                var tn = GetEqName(et.eqName()[typeIdx]);
                ValidateKindTestPrefix(tn.Prefix, "element");
                ValidateKindTestTypeName(tn, "element");
                typeName = new XdmTypeName { LocalName = tn.LocalName, Prefix = tn.Prefix, NamespaceUri = ResolveTypeNamespace(tn) };
            }
            return new KindTest { Kind = XdmNodeKind.Element, Name = name, TypeName = typeName };
    }

    private SchemaElementTest BuildSchemaElementTest(XQueryParserType.SchemaElementTestContext ctx)
    {
        var eqName = GetEqName(ctx.eqName());
        ValidateKindTestPrefix(eqName.Prefix, "schema-element");
        return new SchemaElementTest
        {
            LocalName = eqName.LocalName,
            Prefix = eqName.Prefix,
            NamespaceUri = ResolveSchemaDeclarationNamespace(eqName, isElement: true)
        };
    }

    /// <summary>
    /// The namespace of the declaration a schema-element() or schema-attribute() test names. Only
    /// a Q{uri}name carried one before, so schema-element(p:name) looked the declaration up in no
    /// namespace and failed XPST0008 for every prefixed name. An unprefixed element name takes
    /// the default element namespace; an unprefixed attribute name is in no namespace.
    /// </summary>
    private string? ResolveSchemaDeclarationNamespace(QName name, bool isElement)
    {
        if (name.ExpandedNamespace != null)
            return name.ExpandedNamespace;
        if (string.IsNullOrEmpty(name.Prefix))
        {
            // The default namespace for elements; in a host language's expression the host's
            // (xpath-default-namespace in XSLT), which schema-element(N) did not see.
            if (!isElement)
                return null;
            return _defaultElementNamespace
                ?? (AllowNamespaceAxis && TypeNamespaceResolver?.Invoke("") is { Length: > 0 } hostDefault ? hostDefault : null);
        }
        if (_directElemPrefixes.TryGetValue(name.Prefix, out var directUri))
            return directUri;
        if (_prologNamespaces.TryGetValue(name.Prefix, out var prologUri))
            return prologUri;
        // A prefix the host language binds (xmlns:o on an element of a stylesheet). Without
        // this the declaration was looked for in no namespace, and
        // `$v instance of schema-element(o:order)` was false for every element.
        return TypeNamespaceResolver?.Invoke(name.Prefix) is { Length: > 0 } hostUri ? hostUri : null;
    }

    private List<XQueryExpression> BuildPredicates(XQueryParserType.PredicateListContext ctx)
    {
        var preds = new List<XQueryExpression>();
        if (ctx?.predicate() == null) return preds;

        foreach (var pred in ctx.predicate())
        {
            preds.Add(Visit(pred.expr()));
        }
        return preds;
    }

    // ==================== Postfix Expressions ====================

    public override XQueryExpression VisitPostfixExpr(XQueryParserType.PostfixExprContext context)
    {
        var expr = Visit(context.primaryExpr());

        // Apply predicates, argument lists, and lookups
        foreach (var child in context.children.Skip(1))
        {
            if (child is XQueryParserType.PredicateContext pred)
            {
                expr = new FilterExpression
                {
                    Primary = expr,
                    Predicates = [Visit(pred.expr())],
                    Location = GetLocation(pred)
                };
            }
            else if (child is XQueryParserType.ArgumentListContext argList)
            {
                var args = GetArguments(argList);
                expr = new DynamicFunctionCallExpression
                {
                    FunctionExpression = expr,
                    Arguments = args,
                    Location = GetLocation(argList)
                };
            }
            else if (child is XQueryParserType.LookupContext lookup)
            {
                var key = BuildLookupKey(lookup.keySpecifier());
                expr = new LookupExpression
                {
                    Base = expr,
                    Key = key,
                    Location = GetLocation(lookup)
                };
            }
        }

        return expr;
    }

    private XQueryExpression? BuildLookupKey(XQueryParserType.KeySpecifierContext ctx)
    {
        if (ctx.STAR() != null) return null; // Wildcard lookup
        if (ctx.ncName() != null)
            return new StringLiteral { Value = GetNcNameText(ctx.ncName()) };
        if (ctx.IntegerLiteral() != null)
            return new IntegerLiteral { Value = long.Parse(ctx.IntegerLiteral().GetText()) };
        if (ctx.parenthesizedExpr() != null)
            return Visit(ctx.parenthesizedExpr());
        throw new XQueryParseException("Unknown key specifier");
    }

    public override XQueryExpression VisitUnaryLookup(XQueryParserType.UnaryLookupContext context)
    {
        var key = BuildLookupKey(context.keySpecifier());
        return new UnaryLookupExpression
        {
            Key = key,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitPrimaryExpr(XQueryParserType.PrimaryExprContext context)
    {
        // Delegate to the single child
        return Visit(context.children[0]);
    }

    // ==================== FLWOR ====================

    public override XQueryExpression VisitFlworExpr(XQueryParserType.FlworExprContext context)
    {
        var clauses = new List<FlworClause>();

        // Initial clause
        clauses.Add(BuildFlworClause(context.initialClause()));

        // Intermediate clauses
        foreach (var intermediate in context.intermediateClause())
        {
            clauses.Add(BuildFlworClause(intermediate));
        }

        var exprSingles = context.exprSingle();
        var returnExpr = Visit(exprSingles[0]);

        // XPath 4.0: optional otherwise clause
        XQueryExpression? otherwiseExpr = null;
        if (exprSingles.Length > 1)
            otherwiseExpr = Visit(exprSingles[1]);

        return new FlworExpression
        {
            Clauses = clauses,
            ReturnExpression = returnExpr,
            OtherwiseExpression = otherwiseExpr,
            Location = GetLocation(context)
        };
    }

    private FlworClause BuildFlworClause(XQueryParserType.InitialClauseContext ctx)
    {
        if (ctx.forClause() != null) return BuildForClause(ctx.forClause());
        if (ctx.letClause() != null) return BuildLetClause(ctx.letClause());
        if (ctx.windowClause() != null) return BuildWindowClause(ctx.windowClause());
        throw new XQueryParseException("Unknown initial clause type");
    }

    private FlworClause BuildFlworClause(XQueryParserType.IntermediateClauseContext ctx)
    {
        if (ctx.forClause() != null) return BuildForClause(ctx.forClause());
        if (ctx.letClause() != null) return BuildLetClause(ctx.letClause());
        if (ctx.whereClause() != null) return new WhereClause { Condition = Visit(ctx.whereClause().exprSingle()) };
        if (ctx.orderByClause() != null) return BuildOrderByClause(ctx.orderByClause());
        if (ctx.groupByClause() != null) return BuildGroupByClause(ctx.groupByClause());
        if (ctx.countClause() != null) return new CountClause { Variable = GetEqName(ctx.countClause().varName().eqName()) };
        if (ctx.windowClause() != null) return BuildWindowClause(ctx.windowClause());
        if (ctx.whileClause() != null) return new Ast.WhileClause { Condition = Visit(ctx.whileClause().exprSingle()) };
        throw new XQueryParseException("Unknown intermediate clause type");
    }

    private ForClause BuildForClause(XQueryParserType.ForClauseContext ctx)
    {
        var bindings = ctx.forBinding().Select(BuildForBinding).ToList();
        var isMember = ctx.KW_MEMBER() != null;
        return new ForClause { Bindings = bindings, IsMember = isMember };
    }

    private ForBinding BuildForBinding(XQueryParserType.ForBindingContext ctx)
    {
        var varName = GetEqName(ctx.varName().eqName());
        XdmSequenceType? typeDecl = null;
        if (ctx.typeDeclaration() != null)
            typeDecl = BuildSequenceType(ctx.typeDeclaration().sequenceType());

        QName? posVar = null;
        if (ctx.positionalVar() != null)
        {
            var pv = GetEqName(ctx.positionalVar().varName().eqName());
            posVar = pv;
            if (pv.LocalName == varName.LocalName
                && pv.Prefix == varName.Prefix
                && pv.Namespace == varName.Namespace)
                throw new XQueryParseException(
                    $"XQST0089: Range variable and positional variable must have different names (${varName.LocalName})");
        }

        QName? scoreVar = ctx.ftScoreVar() is { } sv ? GetEqName(sv.varName().eqName()) : null;
        // Full Text 3.0 §2.3: the score variable must differ from the range and positional variables.
        if (scoreVar is { } score
            && (SameName(score, varName) || (posVar is { } position && SameName(score, position))))
            throw new XQueryParseException(
                $"XQST0089: The score variable ${score.LocalName} has the name of another variable of the same for clause");

        return new ForBinding
        {
            Variable = varName,
            TypeDeclaration = typeDecl,
            AllowingEmpty = ctx.allowingEmpty() != null,
            PositionalVariable = posVar,
            ScoreVariable = scoreVar,
            Expression = Visit(ctx.exprSingle())
        };
    }

    private static bool SameName(QName a, QName b)
        => a.LocalName == b.LocalName && a.Prefix == b.Prefix && a.Namespace == b.Namespace;

    private LetClause BuildLetClause(XQueryParserType.LetClauseContext ctx)
    {
        var bindings = ctx.letBinding().Select(BuildLetBinding).ToList();
        return new LetClause { Bindings = bindings };
    }

    private LetBinding BuildLetBinding(XQueryParserType.LetBindingContext ctx)
    {
        // Full Text 3.0 [51]: let score $s := expr
        if (ctx.ftScoreVar() is { } scoreVar)
            return new LetBinding
            {
                Variable = GetEqName(scoreVar.varName().eqName()),
                IsScore = true,
                Expression = Visit(ctx.exprSingle())
            };

        var varName = GetEqName(ctx.varName().eqName());
        XdmSequenceType? typeDecl = null;
        if (ctx.typeDeclaration() != null)
            typeDecl = BuildSequenceType(ctx.typeDeclaration().sequenceType());

        return new LetBinding
        {
            Variable = varName,
            TypeDeclaration = typeDecl,
            Expression = Visit(ctx.exprSingle())
        };
    }

    private OrderByClause BuildOrderByClause(XQueryParserType.OrderByClauseContext ctx)
    {
        bool stable = ctx.KW_STABLE() != null;
        var specs = ctx.orderSpecList().orderSpec().Select(BuildOrderSpec).ToList();
        return new OrderByClause { Stable = stable, OrderSpecs = specs };
    }

    private OrderSpec BuildOrderSpec(XQueryParserType.OrderSpecContext ctx)
    {
        var direction = OrderDirection.Ascending;
        if (ctx.orderDirection() != null)
            direction = ctx.orderDirection().KW_DESCENDING() != null ? OrderDirection.Descending : OrderDirection.Ascending;

        var emptyOrder = _defaultEmptyOrder;
        if (ctx.emptyOrderSpec() != null)
            emptyOrder = ctx.emptyOrderSpec().KW_GREATEST() != null ? EmptyOrder.Greatest : EmptyOrder.Least;

        string? collation = null;
        if (ctx.collationSpec() != null)
        {
            collation = UnquoteString(ctx.collationSpec().StringLiteral().GetText());
            // Resolve relative collation URI against the declared base-uri
            if (!string.IsNullOrEmpty(_baseUri) && !collation.Contains("://"))
            {
                try
                {
                    var baseU = new Uri(_baseUri, UriKind.Absolute);
                    collation = new Uri(baseU, collation).AbsoluteUri;
                }
                catch (UriFormatException) { /* leave as-is if base URI is invalid */ }
            }
            if (!IsKnownCollation(collation))
                throw new XQueryParseException(
                    $"XQST0076: Collation '{collation}' is not a statically known collation");
        }

        return new OrderSpec
        {
            Expression = Visit(ctx.exprSingle()),
            Direction = direction,
            EmptyOrder = emptyOrder,
            Collation = collation
        };
    }

    private GroupByClause BuildGroupByClause(XQueryParserType.GroupByClauseContext ctx)
    {
        var specs = ctx.groupingSpecList().groupingSpec().Select(BuildGroupingSpec).ToList();
        return new GroupByClause { GroupingSpecs = specs };
    }

    private GroupingSpec BuildGroupingSpec(XQueryParserType.GroupingSpecContext ctx)
    {
        var varName = GetEqName(ctx.varName().eqName());
        XQueryExpression? expr = null;
        if (ctx.exprSingle() != null)
            expr = Visit(ctx.exprSingle());

        XdmSequenceType? typeDecl = null;
        if (ctx.typeDeclaration() != null)
            typeDecl = BuildSequenceType(ctx.typeDeclaration().sequenceType());

        string? collation = null;
        if (ctx.collationSpec() != null)
            collation = UnquoteString(ctx.collationSpec().StringLiteral().GetText());

        return new GroupingSpec { Variable = varName, Expression = expr, TypeDeclaration = typeDecl, Collation = collation };
    }

    private WindowClause BuildWindowClause(XQueryParserType.WindowClauseContext ctx)
    {
        var kind = ctx.KW_TUMBLING() != null ? WindowKind.Tumbling : WindowKind.Sliding;
        var varName = GetEqName(ctx.varName().eqName());
        XdmSequenceType? typeDecl = null;
        if (ctx.typeDeclaration() != null)
            typeDecl = BuildSequenceType(ctx.typeDeclaration().sequenceType());

        var inExpr = Visit(ctx.exprSingle());
        var startCond = BuildWindowCondition(ctx.windowStartCondition());
        WindowCondition? endCond = null;
        bool onlyEnd = false;
        if (ctx.windowEndCondition() != null)
        {
            var endCtx = ctx.windowEndCondition();
            endCond = BuildWindowCondition(endCtx);
            onlyEnd = endCtx.KW_ONLY() != null;
        }

        // XQST0103: all variables declared within a window clause must be distinct.
        var declared = new HashSet<QName>();
        void AddUnique(QName? q)
        {
            if (q is null) return;
            if (!declared.Add(q.Value))
                throw new XQueryParseException($"XQST0103: Duplicate variable name ${q.Value.LocalName} in window clause");
        }
        AddUnique(varName);
        AddUnique(startCond.CurrentItem);
        AddUnique(startCond.Position);
        AddUnique(startCond.PreviousItem);
        AddUnique(startCond.NextItem);
        if (endCond != null)
        {
            AddUnique(endCond.CurrentItem);
            AddUnique(endCond.Position);
            AddUnique(endCond.PreviousItem);
            AddUnique(endCond.NextItem);
        }

        return new WindowClause
        {
            Kind = kind,
            Variable = varName,
            TypeDeclaration = typeDecl,
            Expression = inExpr,
            Start = startCond,
            End = endCond,
            OnlyEnd = onlyEnd
        };
    }

    private WindowCondition BuildWindowCondition(XQueryParserType.WindowStartConditionContext ctx)
    {
        var vars = ctx.windowVars();
        return new WindowCondition
        {
            CurrentItem = GetWindowVar(vars),
            Position = GetWindowPositionalVar(vars),
            PreviousItem = GetWindowPreviousVar(vars),
            NextItem = GetWindowNextVar(vars),
            When = Visit(ctx.exprSingle())
        };
    }

    private WindowCondition BuildWindowCondition(XQueryParserType.WindowEndConditionContext ctx)
    {
        var vars = ctx.windowVars();
        return new WindowCondition
        {
            CurrentItem = GetWindowVar(vars),
            Position = GetWindowPositionalVar(vars),
            PreviousItem = GetWindowPreviousVar(vars),
            NextItem = GetWindowNextVar(vars),
            When = Visit(ctx.exprSingle())
        };
    }

    private static QName? GetWindowVar(XQueryParserType.WindowVarsContext ctx)
    {
        // First $ varName in windowVars (the current item var)
        var varName = ctx.varName();
        return varName != null ? GetEqName(varName.eqName()) : null;
    }

    private static QName? GetWindowPositionalVar(XQueryParserType.WindowVarsContext ctx)
    {
        var pv = ctx.positionalVarInWindow();
        return pv != null ? GetEqName(pv.varName().eqName()) : null;
    }

    private static QName? GetWindowPreviousVar(XQueryParserType.WindowVarsContext ctx)
    {
        var pv = ctx.previousVarInWindow();
        return pv != null ? GetEqName(pv.varName().eqName()) : null;
    }

    private static QName? GetWindowNextVar(XQueryParserType.WindowVarsContext ctx)
    {
        var nv = ctx.nextVarInWindow();
        return nv != null ? GetEqName(nv.varName().eqName()) : null;
    }

    // ==================== Conditionals ====================

    public override XQueryExpression VisitIfThenElse(XQueryParserType.IfThenElseContext context)
    {
        var condition = Visit(context.expr());
        var then = Visit(context.exprSingle()[0]);
        var @else = Visit(context.exprSingle()[1]);

        return new IfExpression
        {
            Condition = condition,
            Then = then,
            Else = @else,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitBracedIf(XQueryParserType.BracedIfContext context)
    {
        // Braced if: if (cond) { body } — no else
        var exprs = context.expr();
        var condition = Visit(exprs[0]);
        var body = Visit(exprs[1]);

        return new IfExpression
        {
            Condition = condition,
            Then = body,
            Else = null,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitQuantifiedExpr(XQueryParserType.QuantifiedExprContext context)
    {
        var quantifier = context.KW_SOME() != null ? Quantifier.Some : Quantifier.Every;
        var bindings = context.quantifiedBinding().Select(b =>
        {
            var varName = GetEqName(b.varName().eqName());
            XdmSequenceType? typeDecl = null;
            if (b.typeDeclaration() != null)
                typeDecl = BuildSequenceType(b.typeDeclaration().sequenceType());

            return new QuantifiedBinding
            {
                Variable = varName,
                TypeDeclaration = typeDecl,
                Expression = Visit(b.exprSingle())
            };
        }).ToList();

        return new QuantifiedExpression
        {
            Quantifier = quantifier,
            Bindings = bindings,
            Satisfies = Visit(context.exprSingle()),
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitSwitchExpr(XQueryParserType.SwitchExprContext context)
    {
        var operand = Visit(context.expr());
        var cases = context.switchCaseClause().Select(BuildSwitchCase).ToList();
        var defaultExpr = Visit(context.exprSingle());

        return new SwitchExpression
        {
            Operand = operand,
            Cases = cases,
            Default = defaultExpr,
            Location = GetLocation(context)
        };
    }

    private SwitchCase BuildSwitchCase(XQueryParserType.SwitchCaseClauseContext ctx)
    {
        var values = ctx.switchCaseOperand().Select(op => Visit(op.exprSingle())).ToList();
        return new SwitchCase
        {
            Values = values,
            Result = Visit(ctx.exprSingle())
        };
    }

    public override XQueryExpression VisitTypeswitchExpr(XQueryParserType.TypeswitchExprContext context)
    {
        var operand = Visit(context.expr());
        var cases = context.typeswitchCaseClause().Select(BuildTypeswitchCase).ToList();

        QName? defaultVar = null;
        if (context.varName() != null)
            defaultVar = GetEqName(context.varName().eqName());
        var defaultExpr = Visit(context.exprSingle());

        return new TypeswitchExpression
        {
            Operand = operand,
            Cases = cases,
            Default = new TypeswitchDefault { Variable = defaultVar, Result = defaultExpr },
            Location = GetLocation(context)
        };
    }

    private TypeswitchCase BuildTypeswitchCase(XQueryParserType.TypeswitchCaseClauseContext ctx)
    {
        QName? variable = null;
        if (ctx.varName() != null)
            variable = GetEqName(ctx.varName().eqName());

        var types = ctx.sequenceTypeUnion().sequenceType()
            .Select(BuildSequenceType).ToList();

        return new TypeswitchCase
        {
            Variable = variable,
            Types = types,
            Result = Visit(ctx.exprSingle())
        };
    }

    public override XQueryExpression VisitTryCatchExpr(XQueryParserType.TryCatchExprContext context)
    {
        var tryExpr = VisitEnclosedExprSafe(context.enclosedExpr());
        var catches = context.catchClause().Select(BuildCatchClause).ToList();

        return new TryCatchExpression
        {
            TryExpression = tryExpr,
            CatchClauses = catches,
            Location = GetLocation(context)
        };
    }

    private CatchClause BuildCatchClause(XQueryParserType.CatchClauseContext ctx)
    {
        var errorCodes = ctx.catchErrorList().nameTest()
            .Select(nt =>
            {
                if (nt.eqName() != null)
                {
                    var name = GetEqName(nt.eqName());
                    return new NameTest { LocalName = name.LocalName, Prefix = name.Prefix, NamespaceUri = name.ExpandedNamespace };
                }
                // Wildcard: *, prefix:*, *:local, Q{uri}*
                return (NameTest)BuildWildcardTest(nt.wildcard());
            }).ToList();

        return new CatchClause
        {
            ErrorCodes = errorCodes,
            Expression = VisitEnclosedExprSafe(ctx.enclosedExpr())
        };
    }

    // ==================== Constructors ====================

    public override XQueryExpression VisitMapConstructor(XQueryParserType.MapConstructorContext context)
    {
        var entries = context.mapConstructorEntry().Select(e =>
            BuildMapEntry(e)).ToList();

        return new MapConstructor
        {
            Entries = entries,
            Location = GetLocation(context)
        };
    }

    /// <summary>
    /// Builds a map entry from the parse tree, handling colon disambiguation.
    /// Per XQuery 3.1 §A.2: NCName:NCName, NCName:*, *:NCName without intervening
    /// whitespace are QName/wildcard colons, not map entry separators.
    /// The grammar parses as exprSingle (COLON exprSingle)+ to collect all parts;
    /// this method finds the correct separator colon and merges key parts as needed.
    /// </summary>
    private MapEntry BuildMapEntry(XQueryParserType.MapConstructorEntryContext e)
    {
        var exprs = e.exprSingle();
        var colonTokens = e.COLON();

        if (exprs.Length == 2)
        {
            var keyExpr = Visit(exprs[0]);
            var valueExpr = Visit(exprs[1]);

            // Check if the colon should have been consumed by a QName in the key expression.
            // This happens when:
            //   1. The key ends with an unprefixed name test (not already a QName or wildcard)
            //   2. The colon has no whitespace around it (token positions are adjacent)
            //   3. The value starts with a simple name
            // In this case, ANTLR split "a:b" incorrectly — it should be a QName → XPST0003.
            var (_, keyStep, keyName) = ExtractTrailingNameTest(keyExpr);
            var (_, _, valueName) = ExtractLeadingNameTest(valueExpr);
            if (keyName != null && valueName != null
                && keyName.Prefix == null && !keyName.IsLocalNameWildcard && !keyName.IsNamespaceWildcard
                && IsQNameOrWildcardColon(colonTokens[0].Symbol))
            {
                throw new XQueryParseException([new ParseError(
                    "XPST0003: Map constructor entry has no key-value separator (colon consumed by QName/wildcard)",
                    e.Start.Line, e.Start.Column)]);
            }

            return new MapEntry
            {
                Key = keyExpr,
                Value = valueExpr
            };
        }

        // Multiple colons: find the correct separator.
        // Scan left to right with greedy QName/wildcard consumption.
        // A colon is part of a QName/wildcard if:
        //   1. It has no whitespace on either side and is flanked by NCName/*/keyword tokens
        //   2. The previous colon was NOT also consumed as a QName/wildcard colon
        //      (because a completed QName/wildcard doesn't expose its right edge for further merging)
        int separatorIndex = -1;
        bool previousWasQNameColon = false;

        for (int i = 0; i < colonTokens.Length; i++)
        {
            var colonToken = colonTokens[i].Symbol;
            if (!previousWasQNameColon && IsQNameOrWildcardColon(colonToken))
            {
                // This colon is consumed by a QName/wildcard. The next colon
                // cannot extend further (the merged entity is a complete expression).
                previousWasQNameColon = true;
            }
            else
            {
                // This colon is the map separator
                separatorIndex = i;
                previousWasQNameColon = false;
                break;
            }
        }

        if (separatorIndex == -1)
        {
            // All colons are QName/wildcard colons — no map separator found.
            // This is a syntax error: the map entry has a key but no value.
            throw new XQueryParseException([new ParseError(
                "XPST0003: Map constructor entry has no key-value separator (colons consumed by QNames/wildcards)",
                e.Start.Line, e.Start.Column)]);
        }

        // The entry was split at a colon that belongs to a QName. Rather than stitch the
        // pieces back together — which only ever worked for the shapes someone had listed, and
        // silently kept just the prefix for the rest (map { 1: fn:true#0 }, map { 1:
        // xs:integer('3') + 1 }) — parse the key and the value again, each from its own text.
        // On its own neither is followed by the entry's separator, so nothing is ambiguous.
        if (colonTokens[separatorIndex].Symbol is { TokenIndex: >= 0 } separator && _tokenStream != null
            && ReparseExprSingle(e.Start, PreviousVisibleToken(separator)) is { } reparsedKey
            && ReparseExprSingle(NextVisibleToken(separator), e.Stop) is { } reparsedValue)
        {
            return new MapEntry { Key = reparsedKey, Value = reparsedValue };
        }

        // Build key from exprs[0..separatorIndex] merged with QName/wildcard colons
        var mergedKey = Visit(exprs[0]);
        for (int i = 0; i < separatorIndex; i++)
        {
            mergedKey = MergeWithQNameColon(mergedKey, Visit(exprs[i + 1]));
        }

        // Build value from exprs[separatorIndex+1..end] merged similarly
        var mergedValue = Visit(exprs[separatorIndex + 1]);
        previousWasQNameColon = false;
        for (int i = separatorIndex + 1; i < colonTokens.Length; i++)
        {
            if (!previousWasQNameColon && IsQNameOrWildcardColon(colonTokens[i].Symbol))
            {
                mergedValue = MergeWithQNameColon(mergedValue, Visit(exprs[i + 1]));
                previousWasQNameColon = true;
            }
            else
            {
                // Another non-QName colon in the value — this shouldn't happen
                // in well-formed XQuery, but handle gracefully
                previousWasQNameColon = false;
                break;
            }
        }

        return new MapEntry
        {
            Key = mergedKey,
            Value = mergedValue
        };
    }

    /// <summary>Recursion bound for the sub-parses <see cref="ReparseExprSingle"/> runs.</summary>
    internal int MaxParseDepth { get; init; } = 1024;

    private IToken? PreviousVisibleToken(IToken token)
    {
        for (var i = token.TokenIndex - 1; i >= 0; i--)
            if (_tokenStream!.Get(i).Channel == Antlr4.Runtime.TokenConstants.DefaultChannel)
                return _tokenStream.Get(i);
        return null;
    }

    private IToken? NextVisibleToken(IToken token)
    {
        for (var i = token.TokenIndex + 1; i < _tokenStream!.Size; i++)
            if (_tokenStream.Get(i).Channel == Antlr4.Runtime.TokenConstants.DefaultChannel)
                return _tokenStream.Get(i);
        return null;
    }

    /// <summary>
    /// Parses the source text from <paramref name="first"/> to <paramref name="last"/> as one
    /// ExprSingle and builds it with this builder, so it sees the same prolog and namespace
    /// state. Everything outside the span is blanked rather than cut, which keeps every line and
    /// column where it was. Null when the span is not a single expression.
    /// </summary>
    private XQueryExpression? ReparseExprSingle(IToken? first, IToken? last)
    {
        if (first is null || last is null || first.StartIndex < 0 || last.StopIndex < first.StartIndex
            || first.InputStream is not { } source)
            return null;
        var text = source.GetText(new Antlr4.Runtime.Misc.Interval(0, source.Size - 1)).ToCharArray();
        for (var i = 0; i < text.Length; i++)
            if ((i < first.StartIndex || i > last.StopIndex) && text[i] != '\n')
                text[i] = ' ';

        var lexer = new XQueryLexer(new AntlrInputStream(new string(text))) { AllowRawAmpersand = AllowRawAmpersand };
        var tokens = new CommonTokenStream(new XQueryLexerAdapter(lexer) { XPath = XPath });
        var parser = new XQueryParserType(tokens);
        var errors = new XQueryErrorListener();
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(errors);
        parser.RemoveErrorListeners();
        parser.AddErrorListener(errors);
        parser.AddParseListener(new XQueryParserFacade.DepthGuardListener(MaxParseDepth));
        var tree = parser.exprSingle();
        if (errors.HasErrors || tokens.LA(1) != Antlr4.Runtime.TokenConstants.EOF)
            return null;

        var outer = _tokenStream;
        _tokenStream = tokens;
        try
        {
            return Visit(tree);
        }
        finally
        {
            _tokenStream = outer;
        }
    }

    /// <summary>
    /// Checks if a COLON token is part of a QName or wildcard (not a map separator).
    /// Per XQuery 3.1 §A.2: the colon is a QName/wildcard colon if it has no
    /// whitespace on either side and is flanked by NCName/* tokens.
    /// </summary>
    private bool IsQNameOrWildcardColon(IToken colonToken)
    {
        if (_tokenStream == null) return false;

        // Find the tokens immediately before and after the colon in the token stream.
        // We need the ACTUAL tokens (skipping whitespace/comments which are already handled by the lexer).
        int colonIndex = colonToken.TokenIndex;
        if (colonIndex < 0)
        {
            // Token index not set — fall back to character-based check
            return IsQNameOrWildcardColonByChars(colonToken);
        }

        // Get the token immediately before the colon
        IToken? prevToken = null;
        for (int i = colonIndex - 1; i >= 0; i--)
        {
            var t = _tokenStream.Get(i);
            if (t.Channel == Antlr4.Runtime.TokenConstants.DefaultChannel)
            {
                prevToken = t;
                break;
            }
        }

        // Get the token immediately after the colon
        IToken? nextToken = null;
        for (int i = colonIndex + 1; i < _tokenStream.Size; i++)
        {
            var t = _tokenStream.Get(i);
            if (t.Channel == Antlr4.Runtime.TokenConstants.DefaultChannel)
            {
                nextToken = t;
                break;
            }
        }

        if (prevToken == null || nextToken == null) return false;

        bool prevIsName = IsNcNameToken(prevToken.Type);
        bool prevIsStar = prevToken.Type == XQueryLexer.STAR;
        bool nextIsName = IsNcNameToken(nextToken.Type);
        bool nextIsStar = nextToken.Type == XQueryLexer.STAR;

        // Additionally check for no whitespace between the tokens and the colon.
        // The lexer skips whitespace, but if there's a gap in character positions,
        // whitespace was present.
        if (prevToken.StopIndex + 1 != colonToken.StartIndex) return false; // whitespace before colon
        if (colonToken.StopIndex + 1 != nextToken.StartIndex) return false; // whitespace after colon

        // Valid QName/wildcard patterns (no whitespace):
        //   NCName : NCName  → QName
        //   NCName : *       → local wildcard (prefix:*)
        //   * : NCName       → namespace wildcard (*:local)
        // NOT valid:
        //   * : *            → not a recognized pattern
        if (prevIsStar && nextIsStar) return false;
        if ((prevIsName || prevIsStar) && (nextIsName || nextIsStar)) return true;

        return false;
    }

    /// <summary>
    /// Fallback character-based check for QName/wildcard colons when token indices are not available.
    /// </summary>
    private bool IsQNameOrWildcardColonByChars(IToken colonToken)
    {
        if (_tokenStream == null) return false;

        var charStream = _tokenStream.TokenSource.InputStream;
        int colonStart = colonToken.StartIndex;
        int colonStop = colonToken.StopIndex;

        if (colonStart <= 0) return false;
        int charBefore = GetCharAt(charStream, colonStart - 1);
        bool beforeIsName = IsNameChar(charBefore);
        bool beforeIsStar = charBefore == '*';
        if (!beforeIsName && !beforeIsStar) return false;

        int charAfter = GetCharAt(charStream, colonStop + 1);
        bool afterIsName = IsNameStartChar(charAfter);
        bool afterIsStar = charAfter == '*';
        if (!afterIsName && !afterIsStar) return false;

        if (beforeIsStar && afterIsStar) return false;
        return true;
    }

    /// <summary>
    /// Returns true if the token type is an NCName or a keyword that can be used as an NCName.
    /// </summary>
    private static bool IsNcNameToken(int tokenType)
    {
        return tokenType == XQueryLexer.NCName
            // Keywords that can appear as NCNames in name contexts
            || (tokenType >= XQueryLexer.KW_FOR && tokenType <= XQueryLexer.KW_TYPE);
    }

    /// <summary>
    /// Gets a character from the character stream at a specific index.
    /// Returns -1 if the index is out of bounds.
    /// </summary>
    private static int GetCharAt(ICharStream stream, int index)
    {
        if (index < 0 || index >= stream.Size) return -1;
        // Save and restore position
        int savedIndex = stream.Index;
        stream.Seek(index);
        int c = stream.LA(1);
        stream.Seek(savedIndex);
        return c;
    }

    /// <summary>
    /// Merges two expressions connected by a QName/wildcard colon.
    /// E.g., merges path ending with NameTest("a") + path starting with NameTest("b")
    /// into a path with NameTest(prefix="a", local="b").
    /// </summary>
    /// <summary>
    /// Reattaches a namespace <paramref name="prefix"/> to the unprefixed function call at the
    /// START of <paramref name="right"/>, descending through cast/castable/treat/instance-of
    /// wrappers and preserving them. Used to repair a prefixed function call that ANTLR split
    /// across a colon in a map-entry value. Returns <c>null</c> if the leading operand is not an
    /// unprefixed function call (so the caller falls back to name-test QName merging).
    /// </summary>
    private static XQueryExpression? PrefixLeadingFunctionCall(XQueryExpression right, string prefix)
    {
        switch (right)
        {
            case FunctionCallExpression f when string.IsNullOrEmpty(f.Name.Prefix):
                return new FunctionCallExpression
                {
                    Name = MakeQName(f.Name.LocalName, prefix),
                    Arguments = f.Arguments,
                    Location = f.Location
                };
            // A named function reference is split the same way: fn:true#0 → `fn` `:` `true#0`.
            // Unhandled, the merge kept only the prefix, so map { 1: fn:true#0 } held the path
            // step `fn` as its value and calling it failed with "context item is absent".
            case NamedFunctionRef r when string.IsNullOrEmpty(r.Name.Prefix):
                return new NamedFunctionRef
                {
                    Name = MakeQName(r.Name.LocalName, prefix),
                    Arity = r.Arity,
                    Location = r.Location
                };
            case CastExpression c when PrefixLeadingFunctionCall(c.Expression, prefix) is { } inner:
                return new CastExpression { Expression = inner, TargetType = c.TargetType, Location = c.Location };
            case CastableExpression c when PrefixLeadingFunctionCall(c.Expression, prefix) is { } inner:
                return new CastableExpression { Expression = inner, TargetType = c.TargetType, Location = c.Location };
            case TreatExpression t when PrefixLeadingFunctionCall(t.Expression, prefix) is { } inner:
                return new TreatExpression { Expression = inner, TargetType = t.TargetType, Location = t.Location };
            case InstanceOfExpression i when PrefixLeadingFunctionCall(i.Expression, prefix) is { } inner:
                return new InstanceOfExpression { Expression = inner, TargetType = i.TargetType, Location = i.Location };
            default:
                return null;
        }
    }

    private XQueryExpression MergeWithQNameColon(XQueryExpression left, XQueryExpression right)
    {
        // Special case: the right-hand side BEGINS with an unprefixed function call and the
        // left supplies the prefix. ANTLR splits a prefixed function call written as a
        // map-entry value across the colon — e.g. `xs:decimal(...)` → `xs` `:` `decimal(...)`.
        // The leading call may be the whole right expression OR wrapped in a cast/castable/
        // treat/instance-of operator (e.g. `decimal(...) cast as xs:float`), in which case the
        // prefix must reattach to the INNER leading call, preserving the wrapper. Without this,
        // the wrapped form fell through to name-test merging, which returned only the bare
        // prefix and silently dropped the value (QT3 Serialization-json-18; `map{$k:pfx:fn()}`).
        var (_, _, leftFuncName) = ExtractTrailingNameTest(left);
        if (leftFuncName != null
            && PrefixLeadingFunctionCall(right, leftFuncName.LocalName) is { } prefixedCall)
        {
            return prefixedCall;
        }

        // Extract the "name" from the end of the left expression and start of the right expression
        var (leftPath, leftStep, leftName) = ExtractTrailingNameTest(left);
        var (rightPath, rightStep, rightName) = ExtractLeadingNameTest(right);

        if (leftName == null || rightName == null)
        {
            // The colon joins a name to something this merge does not know how to prefix. It
            // used to return the left part alone, silently dropping the rest of the entry: a
            // wrong value with no error. Say so instead.
            throw new XQueryParseException([new ParseError(
                "XPST0003: Cannot interpret the ':' in this map constructor entry; " +
                "parenthesize the value or put whitespace around the key-value separator",
                right.Location?.Line ?? left.Location?.Line ?? 0, right.Location?.Column ?? left.Location?.Column ?? 0)]);
        }

        // Determine the merged name test
        NameTest mergedName;
        if (leftName.LocalName == "*" && leftName.Prefix == null && leftName.NamespaceUri == null)
        {
            // *:localName — namespace wildcard
            mergedName = new NameTest
            {
                LocalName = rightName.LocalName,
                NamespaceUri = "*"
            };
        }
        else if (rightName.LocalName == "*" && rightName.Prefix == null)
        {
            // prefix:* — local name wildcard
            mergedName = new NameTest
            {
                LocalName = "*",
                Prefix = leftName.LocalName
            };
        }
        else
        {
            // prefix:localName — QName
            mergedName = new NameTest
            {
                LocalName = rightName.LocalName,
                Prefix = leftName.LocalName
            };
        }

        // Note: namespace URI resolution is deferred to static analysis / execution time,
        // matching the behavior of normally-parsed QName name tests.

        // Build the merged step using the left step's axis and predicates
        var mergedStep = new StepExpression
        {
            Axis = leftStep?.Axis ?? Axis.Child,
            NodeTest = mergedName,
            Predicates = leftStep?.Predicates ?? []
        };

        // If the left expression was a path with multiple steps, replace the last step
        if (leftPath != null && leftPath.Steps.Count > 1)
        {
            var steps = leftPath.Steps.ToList();
            steps[^1] = mergedStep;
            return new PathExpression
            {
                IsAbsolute = leftPath.IsAbsolute,
                InitialExpression = leftPath.InitialExpression,
                Steps = steps
            };
        }

        // Simple case: the left was just a single step
        return new PathExpression
        {
            Steps = [mergedStep]
        };
    }

    /// <summary>
    /// Extracts the trailing name test from an expression (for QName merging).
    /// Returns the path, step, and name test, or nulls if not extractable.
    /// </summary>
    private static (PathExpression? path, StepExpression? step, NameTest? name)
        ExtractTrailingNameTest(XQueryExpression expr)
    {
        if (expr is PathExpression path && path.Steps.Count > 0)
        {
            var lastStep = path.Steps[^1];
            if (lastStep.NodeTest is NameTest nt)
                return (path, lastStep, nt);
        }
        if (expr is StepExpression step && step.NodeTest is NameTest snt)
            return (null, step, snt);
        return (null, null, null);
    }

    /// <summary>
    /// Extracts the leading name test from an expression (for QName merging).
    /// Returns the path, step, and name test, or nulls if not extractable.
    /// </summary>
    private static (PathExpression? path, StepExpression? step, NameTest? name)
        ExtractLeadingNameTest(XQueryExpression expr)
    {
        if (expr is PathExpression path && path.Steps.Count > 0)
        {
            var firstStep = path.Steps[0];
            if (firstStep.NodeTest is NameTest nt)
                return (path, firstStep, nt);
        }
        if (expr is StepExpression step && step.NodeTest is NameTest snt)
            return (null, step, snt);
        return (null, null, null);
    }

    /// <summary>
    /// Returns true if the character is an XML NameChar (letters, digits, hyphens, underscores, etc.).
    /// </summary>
    private static bool IsNameChar(int c)
    {
        return IsNameStartChar(c)
            || c is (>= '0' and <= '9')
                 or '-'
                 or '.'
                 or 0x00B7
                 or (>= 0x0300 and <= 0x036F)
                 or (>= 0x203F and <= 0x2040);
    }

    /// <summary>
    /// Returns true if the character is an XML NameStartChar.
    /// </summary>
    private static bool IsNameStartChar(int c)
    {
        return c is (>= 'a' and <= 'z')
                  or (>= 'A' and <= 'Z')
                  or '_'
                  or (>= 0x00C0 and <= 0x00D6)
                  or (>= 0x00D8 and <= 0x00F6)
                  or (>= 0x00F8 and <= 0x02FF)
                  or (>= 0x0370 and <= 0x037D)
                  or (>= 0x037F and <= 0x1FFF)
                  or (>= 0x200C and <= 0x200D)
                  or (>= 0x2070 and <= 0x218F)
                  or (>= 0x2C00 and <= 0x2FEF)
                  or (>= 0x3001 and <= 0xD7FF)
                  or (>= 0xF900 and <= 0xFDCF)
                  or (>= 0xFDF0 and <= 0xFFFD);
    }

    public override XQueryExpression VisitSquareArrayConstructor(XQueryParserType.SquareArrayConstructorContext context)
    {
        var members = context.exprSingle().Select(Visit).ToList();
        return new ArrayConstructor
        {
            Kind = ArrayConstructorKind.Square,
            Members = members,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitCurlyArrayConstructor(XQueryParserType.CurlyArrayConstructorContext context)
    {
        var enclosed = context.enclosedExpr().expr();
        var members = enclosed != null ? new List<XQueryExpression> { Visit(enclosed) } : [];
        return new ArrayConstructor
        {
            Kind = ArrayConstructorKind.Curly,
            Members = members,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitDirElemConstructor(XQueryParserType.DirElemConstructorContext context)
    {
        return BuildDirectElement(context.startTagBody(), context.dirElemContent(), context.endTagName(), GetLocation(context));
    }

    public override XQueryExpression VisitDirElemContent(XQueryParserType.DirElemContentContext context)
    {
        // Nested element with ELEM_CONTENT_OPEN_TAG (not top-level dirElemConstructor)
        if (context.startTagBody() != null)
        {
            var child = BuildDirectElement(context.startTagBody(), context.dirElemContent(), context.endTagName(), GetLocation(context));
            // Mark as a direct child (not inside an enclosed expression), so that copy-namespaces
            // semantics are skipped when the parent incorporates this element.
            return new ElementConstructor
            {
                Name = child.Name,
                Attributes = child.Attributes,
                Content = child.Content,
                NamespaceDeclarations = child.NamespaceDeclarations,
                Location = child.Location,
                IsDirectChild = true,
                BoundarySpacePreserve = child.BoundarySpacePreserve
            };
        }

        if (context.dirElemConstructor() != null)
        {
            var child = Visit(context.dirElemConstructor());
            // Also a direct child element constructor
            if (child is ElementConstructor ec)
                return new ElementConstructor
                {
                    Name = ec.Name,
                    Attributes = ec.Attributes,
                    Content = ec.Content,
                    NamespaceDeclarations = ec.NamespaceDeclarations,
                    Location = ec.Location,
                    IsDirectChild = true,
                    BoundarySpacePreserve = ec.BoundarySpacePreserve
                };
            return child;
        }

        if (context.dirEnclosedExpr() != null)
        {
            var expr = context.dirEnclosedExpr().expr();
            if (expr == null)
                return new SequenceExpression { Items = [], Location = GetLocation(context) };
            // Wrap in SequenceExpression so that enclosed expression content is not
            // confused with direct element content text for boundary whitespace stripping.
            // A bare StringLiteral from {"\n"} would be indistinguishable from an
            // ElementContentChar and could be erroneously stripped as boundary whitespace.
            var inner = Visit(expr);
            return new SequenceExpression { Items = [inner], Location = GetLocation(context) };
        }

        if (context.ElementContentChar() != null)
        {
            var text = context.ElementContentChar().GetText();
            // Decode entity references (&lt; &gt; &amp; &quot; &apos;) and character references (&#x30; &#48;)
            bool hasCharRef = text.Contains('&');
            if (hasCharRef)
                text = DecodeEntityRefs(text);
            return new StringLiteral { Value = text, ContainsCharacterReferences = hasCharRef, Location = GetLocation(context) };
        }

        if (context.ELEM_CONTENT_ENTITY_REF() != null)
        {
            var text = DecodeEntityRefs(context.ELEM_CONTENT_ENTITY_REF().GetText());
            return new StringLiteral { Value = text, ContainsCharacterReferences = true, Location = GetLocation(context) };
        }

        if (context.ELEM_CONTENT_CHAR_REF() != null)
        {
            var text = DecodeEntityRefs(context.ELEM_CONTENT_CHAR_REF().GetText());
            return new StringLiteral { Value = text, ContainsCharacterReferences = true, Location = GetLocation(context) };
        }

        if (context.ELEM_CONTENT_ESCAPE_LBRACE() != null)
            return new StringLiteral { Value = "{", Location = GetLocation(context) };

        if (context.ELEM_CONTENT_ESCAPE_RBRACE() != null)
            return new StringLiteral { Value = "}", Location = GetLocation(context) };

        // CDATA section: <![CDATA[text]]> → text node (never boundary whitespace)
        if (context.ELEM_CONTENT_CDATA() != null)
        {
            var cdataText = context.ELEM_CONTENT_CDATA().GetText();
            // Extract content between <![CDATA[ and ]]>
            var content = cdataText[9..^3]; // Strip <![CDATA[ (9 chars) and ]]> (3 chars)
            return new StringLiteral { Value = content, ContainsCharacterReferences = true, Location = GetLocation(context) };
        }

        // Processing instruction: <?target data?> → PI constructor node
        if (context.ELEM_CONTENT_PI() != null)
        {
            var piText = context.ELEM_CONTENT_PI().GetText();
            // Parse <?target data?>
            var inner = piText[2..^2]; // Strip <? and ?>
            var spaceIdx = inner.IndexOfAny([' ', '\t', '\r', '\n']);
            string target, data;
            if (spaceIdx >= 0)
            {
                target = inner[..spaceIdx];
                data = inner[(spaceIdx + 1)..].TrimStart();
            }
            else
            {
                target = inner;
                data = "";
            }
            return new PIConstructor
            {
                DirectTarget = target,
                Value = new StringLiteral { Value = data },
                Location = GetLocation(context)
            };
        }

        // XML comment: <!-- ... --> → comment constructor node
        if (context.ELEM_CONTENT_COMMENT() != null)
        {
            var commentText = context.ELEM_CONTENT_COMMENT().GetText();
            var content = commentText[4..^3]; // Strip <!-- and -->
            return new CommentConstructor
            {
                Value = new StringLiteral { Value = content },
                IsDirect = true,
                Location = GetLocation(context)
            };
        }

        throw new InvalidOperationException("Unknown dirElemContent alternative");
    }

    private ElementConstructor BuildDirectElement(
        XQueryParserType.StartTagBodyContext startTag,
        XQueryParserType.DirElemContentContext[] contentItems,
        XQueryParserType.EndTagNameContext? endTag,
        SourceLocation location)
    {
        var startNameText = startTag.START_TAG_QNAME().GetText();
        var name = ParseQNameFromToken(startNameText);

        // XQST0118: start-tag and end-tag names must match exactly (including prefix).
        if (endTag != null)
        {
            var endNameText = endTag.END_TAG_QNAME().GetText();
            // Trim any trailing whitespace the lexer may have captured before '>'.
            endNameText = endNameText.TrimEnd();
            if (!string.Equals(startNameText, endNameText, StringComparison.Ordinal))
            {
                throw new XQueryParseException(
                    $"XQST0118: The start tag '{startNameText}' and end tag '{endNameText}' of a direct element constructor do not match");
            }
        }

        // Track namespace prefixes from xmlns:* attributes so kind test validation
        // recognizes prefixes declared in direct element constructors.
        // Also validate XQST0070: reserved namespace constraints.
        // constructorDefaultNs captures the xmlns="..." value (if any) so that content
        // expressions can see the constructor-local default element namespace.
        string? constructorDefaultNs = null;
        foreach (var a in startTag.dirAttribute())
        {
            var rawName = a.START_TAG_QNAME().GetText();
            if (rawName.StartsWith("xmlns:", StringComparison.Ordinal) && rawName.Length > 6)
            {
                var nsPrefix = rawName[6..];
                var nsUriForPrefix = a.START_TAG_STRING() != null ? UnquoteString(a.START_TAG_STRING().GetText()) : "";
                _directElemPrefixes[nsPrefix] = nsUriForPrefix;

                // XQST0070 validation for direct element namespace declarations
                if (a.START_TAG_STRING() != null)
                {
                    var nsUri = nsUriForPrefix;
                    // Cannot bind the xml namespace URI to a prefix other than 'xml'
                    if (nsUri == "http://www.w3.org/XML/1998/namespace" && nsPrefix != "xml")
                        throw new XQueryParseException(
                            $"XQST0070: The namespace URI 'http://www.w3.org/XML/1998/namespace' can only be bound to the prefix 'xml'");
                    // Cannot bind the xmlns namespace URI at all
                    if (nsUri == "http://www.w3.org/2000/xmlns/")
                        throw new XQueryParseException(
                            $"XQST0070: The namespace URI 'http://www.w3.org/2000/xmlns/' cannot be bound to any prefix");
                    // Cannot bind 'xmlns' as a prefix
                    if (nsPrefix == "xmlns")
                        throw new XQueryParseException(
                            "XQST0070: The prefix 'xmlns' cannot be used in a namespace declaration");
                }
            }
            else if (rawName == "xmlns" && a.START_TAG_STRING() != null)
            {
                // Default namespace declaration: xmlns="..."
                var nsUri = UnquoteString(a.START_TAG_STRING().GetText());
                // Cannot use the xml or xmlns namespace URI as default namespace
                if (nsUri == "http://www.w3.org/XML/1998/namespace")
                    throw new XQueryParseException(
                        $"XQST0070: The namespace URI 'http://www.w3.org/XML/1998/namespace' cannot be used as a default namespace");
                if (nsUri == "http://www.w3.org/2000/xmlns/")
                    throw new XQueryParseException(
                        $"XQST0070: The namespace URI 'http://www.w3.org/2000/xmlns/' cannot be used as a default namespace");
                // Track the constructor-local default element namespace so that enclosed
                // expressions in attribute values and content can see it (XQuery §4.13: the
                // default type namespace tracks the default element namespace).
                constructorDefaultNs = nsUri;
            }
        }

        // XQuery 3.0+ §4.13: the default type namespace is initially equal to the default
        // element namespace. An xmlns="..." attribute on a direct element constructor sets
        // the default element namespace locally for the constructor's attribute value
        // expressions and content. Save and restore _defaultElementNamespace around content
        // parsing so that XPST0051 checks in BuildAtomicType see the correct value.
        var savedDefaultElementNamespace = _defaultElementNamespace;
        if (constructorDefaultNs != null)
            _defaultElementNamespace = string.IsNullOrEmpty(constructorDefaultNs) ? null : constructorDefaultNs;

        var attrs = startTag.dirAttribute()
            .Select(a =>
            {
                var attrName = ParseQNameFromToken(a.START_TAG_QNAME().GetText());
                XQueryExpression attrVal;
                if (a.START_TAG_STRING() != null)
                {
                    var rawStr = a.START_TAG_STRING().GetText();
                    var unquoted = UnquoteAttrString(rawStr);
                    // XPST0003: an unescaped '}' is illegal in a direct attribute value;
                    // it must appear as '}}'. UnquoteString does not handle the brace escape
                    // (which is XQuery direct-constructor specific), so check the raw text.
                    var inner = rawStr.Length >= 2 ? rawStr[1..^1] : rawStr;
                    var iBrace = 0;
                    while (iBrace < inner.Length)
                    {
                        var ch = inner[iBrace];
                        if (ch == '}')
                        {
                            if (iBrace + 1 < inner.Length && inner[iBrace + 1] == '}')
                            { iBrace += 2; continue; }
                            throw new XQueryParseException(
                                "XPST0003: Unmatched '}' in direct attribute value literal — use '}}' to escape");
                        }
                        iBrace++;
                    }
                    // Collapse '}}' → '}' in the unquoted value (literal escape).
                    if (unquoted.Contains("}}", StringComparison.Ordinal))
                        unquoted = unquoted.Replace("}}", "}", StringComparison.Ordinal);
                    if (unquoted.Contains("{{", StringComparison.Ordinal))
                        unquoted = unquoted.Replace("{{", "{", StringComparison.Ordinal);
                    attrVal = new StringLiteral { Value = unquoted };
                }
                else
                {
                    attrVal = BuildAttrValueFromParts(a);
                    // XQST0022: xmlns / xmlns:* attribute values must be string literals, not enclosed
                    // expressions. An escaped brace ({{ or }}) is a literal character, so a value made
                    // only of text and escapes is still a literal (QT3 K2-DirectConElemNamespace-59).
                    var isNamespaceDecl = attrName.Prefix == "xmlns"
                        || (string.IsNullOrEmpty(attrName.Prefix) && attrName.LocalName == "xmlns");
                    if (isNamespaceDecl)
                    {
                        if (a.dirAttrValueContent().Any(dq => dq.expr() != null)
                            || a.dirAttrValueContentSq().Any(sq => sq.expr() != null))
                            throw new XQueryParseException(
                                "XQST0022: Namespace URI in a namespace declaration attribute must be a literal string");
                        attrVal = new StringLiteral
                        {
                            Value = attrVal switch
                            {
                                StringLiteral literal => literal.Value,
                                FunctionCallExpression concat => string.Concat(concat.Arguments.Cast<StringLiteral>().Select(s => s.Value)),
                                _ => throw new XQueryParseException(
                                    "XQST0022: Namespace URI in a namespace declaration attribute must be a literal string"),
                            },
                        };
                    }
                }
                return (XQueryExpression)new AttributeConstructor
                {
                    Name = attrName,
                    Value = attrVal,
                    Location = GetLocation(a)
                };
            }).ToList();

        var content = contentItems
            .Select(c => Visit(c))
            .ToList();

        // Restore the enclosing default element namespace after content parsing.
        _defaultElementNamespace = savedDefaultElementNamespace;

        return new ElementConstructor
        {
            Name = name,
            Attributes = attrs,
            Content = content,
            Location = location,
            BoundarySpacePreserve = _boundarySpacePreserve
        };
    }

    /// <summary>
    /// Parses a QName from a raw lexer token text like "prefix:local" or "local".
    /// </summary>
    private static QName ParseQNameFromToken(string text)
    {
        var colonIndex = text.IndexOf(':');
        if (colonIndex >= 0)
        {
            var prefix = text[..colonIndex];
            var local = text[(colonIndex + 1)..];
            return new QName(NamespaceId.None, local, prefix);
        }
        return new QName(NamespaceId.None, text, "");
    }

    public override XQueryExpression VisitCompDocConstructor(XQueryParserType.CompDocConstructorContext context)
    {
        return new DocumentConstructor
        {
            Content = VisitEnclosedExprSafe(context.enclosedExpr()),
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitCompElemConstructor(XQueryParserType.CompElemConstructorContext context)
    {
        XQueryExpression nameExpr;
        QName? staticName = null;
        if (context.eqName() != null)
        {
            var qname = GetEqName(context.eqName());
            // For prefixed names (foo:bar), resolve the prefix via the parser's
            // _prologNamespaces if known. Library-module function bodies in particular
            // need this — their constructors run with the importing query's runtime
            // PrefixNamespaceBindings, which doesn't include the lib's `declare
            // namespace foo = "..."` (Martin Honnen 2026-05-17, XQDY0074 in
            // schematron lib's `element sch:diagnostics { ... }`).
            if (qname.ExpandedNamespace == null && !string.IsNullOrEmpty(qname.Prefix)
                && _prologNamespaces.TryGetValue(qname.Prefix, out var prologNs))
            {
                qname = new QName(qname.Namespace, qname.LocalName, qname.Prefix) { ExpandedNamespace = prologNs };
            }
            // Only use StaticName for names where the namespace is fully resolved at
            // parse time. Unresolved prefixed names defer to runtime PrefixNamespaceBindings.
            if (qname.ExpandedNamespace != null || qname.Prefix == null)
                staticName = qname;
            if (qname.ExpandedNamespace != null)
                nameExpr = new StringLiteral { Value = $"Q{{{qname.ExpandedNamespace}}}{qname.LocalName}" };
            else if (!string.IsNullOrEmpty(qname.Prefix))
                nameExpr = new StringLiteral { Value = $"{qname.Prefix}:{qname.LocalName}" };
            else
                nameExpr = new StringLiteral { Value = qname.LocalName };
        }
        else
        {
            nameExpr = VisitEnclosedExprSafe(context.enclosedExpr()[0]);
        }

        // Content enclosed expression index depends on whether name is a literal or computed
        var contentEnclosedIndex = context.eqName() != null ? 0 : 1;
        var contentEnclosed = context.enclosedExpr()[contentEnclosedIndex];
        var contentExpr = contentEnclosed.expr() != null
            ? Visit(contentEnclosed.expr())
            : new SequenceExpression { Items = [] };

        return new ComputedElementConstructor
        {
            NameExpression = nameExpr,
            StaticName = staticName,
            HasLiteralName = context.eqName() != null,
            ContentExpression = contentExpr,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitCompAttrConstructor(XQueryParserType.CompAttrConstructorContext context)
    {
        XQueryExpression nameExpr;
        QName? staticName = null;
        if (context.eqName() != null)
        {
            var qname = GetEqName(context.eqName());
            // Resolve prefixed names against the parser's _prologNamespaces so library
            // module bodies don't fail XQDY0074 at runtime when the importing query's
            // PrefixNamespaceBindings doesn't carry the lib's prolog declarations.
            if (qname.ExpandedNamespace == null && !string.IsNullOrEmpty(qname.Prefix)
                && _prologNamespaces.TryGetValue(qname.Prefix, out var prologNs))
            {
                qname = new QName(qname.Namespace, qname.LocalName, qname.Prefix) { ExpandedNamespace = prologNs };
            }
            if (qname.ExpandedNamespace != null || qname.Prefix == null)
                staticName = qname;
            if (qname.ExpandedNamespace != null)
                nameExpr = new StringLiteral { Value = $"Q{{{qname.ExpandedNamespace}}}{qname.LocalName}" };
            else if (!string.IsNullOrEmpty(qname.Prefix))
                nameExpr = new StringLiteral { Value = $"{qname.Prefix}:{qname.LocalName}" };
            else
                nameExpr = new StringLiteral { Value = qname.LocalName };
        }
        else
        {
            nameExpr = VisitEnclosedExprSafe(context.enclosedExpr()[0]);
        }

        XQueryExpression valueExpr;
        var valueEnclosed = context.eqName() != null ? context.enclosedExpr()[0] : context.enclosedExpr()[1];
        if (valueEnclosed.expr() != null)
            valueExpr = Visit(valueEnclosed.expr());
        else
            valueExpr = EmptySequence.Instance;

        return new ComputedAttributeConstructor
        {
            NameExpression = nameExpr,
            StaticName = staticName,
            HasLiteralName = context.eqName() != null,
            ValueExpression = valueExpr,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitCompTextConstructor(XQueryParserType.CompTextConstructorContext context)
    {
        return new TextConstructor
        {
            Value = VisitEnclosedExprSafe(context.enclosedExpr()),
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitCompCommentConstructor(XQueryParserType.CompCommentConstructorContext context)
    {
        return new CommentConstructor
        {
            Value = VisitEnclosedExprSafe(context.enclosedExpr()),
            IsDirect = false,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitCompPIConstructor(XQueryParserType.CompPIConstructorContext context)
    {
        string? directTarget = null;
        XQueryExpression? targetExpr = null;
        if (context.ncName() != null)
            directTarget = GetNcNameText(context.ncName());
        else
            targetExpr = VisitEnclosedExprSafe(context.enclosedExpr()[0]);

        var valueExpr = directTarget != null
            ? VisitEnclosedExprSafe(context.enclosedExpr()[0])
            : VisitEnclosedExprSafe(context.enclosedExpr()[1]);

        return new PIConstructor
        {
            DirectTarget = directTarget,
            TargetExpression = targetExpr,
            Value = valueExpr,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitCompNamespaceConstructor(XQueryParserType.CompNamespaceConstructorContext context)
    {
        string? directPrefix = null;
        XQueryExpression? prefixExpr = null;
        if (context.ncName() != null)
            directPrefix = GetNcNameText(context.ncName());
        else
            prefixExpr = VisitEnclosedExprSafe(context.enclosedExpr()[0]);

        var uriExpr = directPrefix != null
            ? VisitEnclosedExprSafe(context.enclosedExpr()[0])
            : VisitEnclosedExprSafe(context.enclosedExpr()[1]);

        return new NamespaceConstructor
        {
            DirectPrefix = directPrefix,
            PrefixExpression = prefixExpr,
            UriExpression = uriExpr,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitOrderedExpr(XQueryParserType.OrderedExprContext context)
    {
        return VisitEnclosedExprSafe(context.enclosedExpr());
    }

    public override XQueryExpression VisitUnorderedExpr(XQueryParserType.UnorderedExprContext context)
    {
        return VisitEnclosedExprSafe(context.enclosedExpr());
    }

    public override XQueryExpression VisitDirPIConstructor(XQueryParserType.DirPIConstructorContext context)
    {
        var piText = context.DIR_PI_CONSTRUCTOR().GetText();
        var inner = piText[2..^2]; // Strip <? and ?>
        var spaceIdx = inner.IndexOfAny([' ', '\t', '\r', '\n']);
        string target, data;
        if (spaceIdx >= 0)
        {
            target = inner[..spaceIdx];
            data = inner[(spaceIdx + 1)..].TrimStart();
        }
        else
        {
            target = inner;
            data = "";
        }
        // A direct PI's target is a PITarget, which excludes any case variant of "xml" (XML 1.0
        // [17]); such a PI does not parse: XPST0003. It reached the computed-PI check at run time,
        // XQDY0064 (QT3 Constr-pi-target-1..4, K2-DirectConOther-26..28).
        if (target.Equals("xml", StringComparison.OrdinalIgnoreCase))
            throw new XQueryParseException("XPST0003: A direct processing instruction target must not be 'xml' in any case");
        return new PIConstructor
        {
            DirectTarget = target,
            Value = new StringLiteral { Value = data },
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitDirCommentConstructor(XQueryParserType.DirCommentConstructorContext context)
    {
        var commentText = context.DIR_COMMENT_CONSTRUCTOR().GetText();
        var content = commentText[4..^3]; // Strip <!-- and -->
        // A direct comment is XML syntax (XQuery 3.1 §3.9.2): "--" inside it, or "-" at its end, is
        // not a comment at all, so the query does not parse. These reached the computed-comment
        // check at run time and reported XQDY0072 (QT3 Constr-comment-6/7/8, K2-DirectConOther-7).
        if (content.Contains("--", StringComparison.Ordinal) || content.EndsWith('-'))
            throw new XQueryParseException(
                "XPST0003: A direct comment constructor must not contain '--' or end with '-'");
        return new CommentConstructor
        {
            Value = new StringLiteral { Value = content },
            IsDirect = true,
            Location = GetLocation(context)
        };
    }

    public override XQueryExpression VisitValidateExpr(XQueryParserType.ValidateExprContext context)
    {
        // Determine validation mode from grammar:
        // validateExpr : KW_VALIDATE (KW_STRICT | KW_LAX | KW_AS sequenceType | KW_TYPE eqName)? LBRACE expr RBRACE
        var mode = ValidationMode.Strict; // default when no keyword
        Ast.XdmTypeName? typeName = null;

        if (context.KW_LAX() != null)
        {
            mode = ValidationMode.Lax;
        }
        else if (context.KW_TYPE() != null)
        {
            mode = ValidationMode.Type;
            var eqName = GetEqName(context.eqName());
            typeName = new Ast.XdmTypeName
            {
                LocalName = eqName.LocalName,
                Prefix = eqName.Prefix,
                // The namespace of the prefix, or the default namespace for elements and types.
                // The name was left as written, and the type was looked for in no namespace:
                // nothing used it then, and `validate type` validated by declaration.
                NamespaceUri = eqName.ExpandedNamespace
                    ?? (string.IsNullOrEmpty(eqName.Prefix) ? _defaultElementNamespace ?? "" : ResolveTypeNamespace(eqName))
            };
        }
        // KW_STRICT or no keyword both → Strict
        // KW_AS + sequenceType is XQuery 4.0 — treat as strict for now

        var body = Visit(context.expr());

        return new ValidateExpression
        {
            Mode = mode,
            TypeName = typeName,
            Expression = body,
            Location = GetLocation(context)
        };
    }

    /// <summary>
    /// Adds a schema import. <c>import schema default element namespace "uri"</c> also makes
    /// "uri" the default element/type namespace (XQuery 3.1 §4.11), exactly as
    /// <c>declare default element namespace</c> does. It was recorded on the AST node and
    /// applied nowhere, so <c>&lt;abf/&gt;</c> after it was built in no namespace: every
    /// schema-validated constructor in such a module then failed (fn-load-xquery-module-051..).
    /// </summary>
    private void AddSchemaImport(List<XQueryExpression> declarations,
        XQueryParserType.SchemaImportContext schemaImport, Antlr4.Runtime.ParserRuleContext importDecl)
    {
        var import = BuildSchemaImport(schemaImport, importDecl);
        declarations.Add(import);
        if (import.IsDefaultElementNamespace)
        {
            _defaultElementNamespace = import.TargetNamespace;
            declarations.Add(new NamespaceDeclarationExpression
            {
                Prefix = "##default-element",
                Uri = import.TargetNamespace,
                Location = import.Location
            });
        }
    }

    private SchemaImportExpression BuildSchemaImport(
        XQueryParserType.SchemaImportContext schemaImport,
        Antlr4.Runtime.ParserRuleContext locationContext)
    {
        // schemaImport : KW_SCHEMA (KW_NAMESPACE ncName EQUALS | KW_DEFAULT KW_ELEMENT KW_NAMESPACE)?
        //                StringLiteral (KW_AT StringLiteral (COMMA StringLiteral)*)?
        string? prefix = null;
        var isDefaultElementNs = false;

        if (schemaImport.KW_NAMESPACE() != null && schemaImport.ncName() != null)
        {
            prefix = GetNcNameText(schemaImport.ncName());
        }
        else if (schemaImport.KW_DEFAULT() != null)
        {
            isDefaultElementNs = true;
        }

        var stringLiterals = schemaImport.StringLiteral();
        var targetNamespace = UnquoteString(stringLiterals[0].GetText());

        var locationHints = new List<string>();
        if (schemaImport.KW_AT() != null)
        {
            for (var i = 1; i < stringLiterals.Length; i++)
                locationHints.Add(UnquoteString(stringLiterals[i].GetText()));
        }

        // `import schema namespace p = "uri"` binds p in the statically known namespaces, exactly
        // as `declare namespace p = "uri"` does (XQuery 3.1 §4.11). The prefix was extracted into
        // the AST node and never registered, so every later use of it failed — a type name, an
        // element name, a function name, anything. That is why
        //
        //     import schema namespace s = "...unionListDefined" at "...xsd";
        //     1 castable as s:unrestrictedInteger
        //
        // reported "XPST0081: Unbound namespace prefix: s" even though the schema loaded
        // successfully: nothing had ever bound s. The message was accurate about the symptom
        // and pointed nowhere near the cause, which is why it read as a schema-support gap.
        // Static rules of §4.11, checked before the schema is looked for: a query that breaks
        // one is wrong whether or not a schema for the namespace can be found.
        if (prefix is "xml" or "xmlns")
            throw new XQueryParseException(
                $"XQST0070: The prefix '{prefix}' is reserved and cannot be bound by a schema import");
        if (prefix != null && targetNamespace.Length == 0)
            throw new XQueryParseException(
                $"XQST0057: A schema import that binds the prefix '{prefix}' must name a target namespace");
        if (!_schemaImportNamespaces.Add(targetNamespace))
            throw new XQueryParseException(
                $"XQST0058: More than one schema import names the target namespace '{targetNamespace}'");

        if (prefix != null)
            _prologNamespaces[prefix] = targetNamespace;

        return new SchemaImportExpression
        {
            Prefix = prefix,
            IsDefaultElementNamespace = isDefaultElementNs,
            TargetNamespace = targetNamespace,
            LocationHints = locationHints,
            Location = GetLocation(locationContext)
        };
    }

    /// <summary>The pragma names of an extension expression or selection: XPST0003, XPST0081.</summary>
    private void ValidatePragmas(XQueryParserType.PragmaContext[] pragmas)
    {
        foreach (var pragma in pragmas)
        {
            var contentTokens = pragma.PRAGMA_CONTENT();
            if (contentTokens.Length > 0)
            {
                var firstContent = contentTokens[0].GetText();
                var pragmaName = firstContent.Trim();

                // Per XQuery spec: Pragma ::= "(#" S? EQName (S PragmaContents)? "#)"
                // The pragma name must be a valid EQName. If there is content after the name,
                // it must be separated by whitespace. A name like "ex:name(content)" is invalid.
                // Extract just the QName part and validate
                if (!pragmaName.StartsWith("Q{", StringComparison.Ordinal))
                {
                    // For prefix:local or local names, validate that the name contains only
                    // valid QName characters. If the first content token contains non-QName
                    // characters without whitespace separation, it's a parse error.
                    var nameEnd = 0;
                    for (var ci = 0; ci < pragmaName.Length; ci++)
                    {
                        var ch = pragmaName[ci];
                        if (char.IsLetterOrDigit(ch) || ch == ':' || ch == '_' || ch == '-' || ch == '.' || ch > '\u00BF')
                            nameEnd = ci + 1;
                        else
                            break;
                    }
                    // Per XQuery spec: content after pragma name must be separated by whitespace
                    if (nameEnd < pragmaName.Length && !char.IsWhiteSpace(pragmaName[nameEnd]))
                        throw new XQueryParseException(
                            "XPST0003: Invalid pragma syntax — content must be separated from pragma name by whitespace");
                    pragmaName = pragmaName[..nameEnd];

                    var colonIdx = pragmaName.IndexOf(':');
                    if (colonIdx > 0)
                    {
                        var prefix = pragmaName[..colonIdx];
                        // Check if the prefix is declared and maps to a non-empty namespace
                        if (_prologNamespaces.TryGetValue(prefix, out var ns))
                        {
                            if (string.IsNullOrEmpty(ns))
                                throw new XQueryParseException(
                                    $"XPST0081: Namespace prefix '{prefix}' in pragma is bound to the empty namespace");
                        }
                        else
                        {
                            throw new XQueryParseException(
                                $"XPST0081: Namespace prefix '{prefix}' in pragma is not declared");
                        }
                    }
                }
            }
        }

    }

    public override XQueryExpression VisitExtensionExpr(XQueryParserType.ExtensionExprContext context)
    {
        // Extension expressions: pragma+ { expr? }
        // Pragmas are implementation-defined; we ignore them and evaluate the body expression.
        // Validate pragma QName namespace: XPST0081 for undeclared prefix or empty namespace.
        ValidatePragmas(context.pragma());

        // If there's no body expression, raise XQST0079 (no pragma recognized, no fallback).
        var expr = context.expr();
        if (expr != null)
            return Visit(expr);

        throw new XQueryParseException("XQST0079: Extension expression has no recognized pragma and no fallback expression");
    }

    // ==================== XPath 4.0: Record Constructor ====================

    public override XQueryExpression VisitRecordConstructor(XQueryParserType.RecordConstructorContext context)
    {
        var fields = new List<(string Name, XQueryExpression Value)>();
        foreach (var entry in context.recordConstructorEntry())
        {
            var name = GetNcNameText(entry.ncName());
            var value = Visit(entry.exprSingle());
            fields.Add((name, value));
        }
        return new RecordConstructorExpression { Fields = fields, Location = GetLocation(context) };
    }

    // ==================== XQuery 3.1/4.0: String Constructor ====================

    public override XQueryExpression VisitStringConstructor(XQueryParserType.StringConstructorContext context)
    {
        var parts = new List<StringConstructorPart>();
        foreach (var content in context.stringConstructorContent())
        {
            if (content.STRING_CONSTRUCTOR_CONTENT() != null)
            {
                parts.Add(new StringConstructorLiteralPart { Value = content.STRING_CONSTRUCTOR_CONTENT().GetText() });
            }
            else if (content.STRING_CONSTRUCTOR_INTERPOLATION_OPEN() != null)
            {
                if (content.expr() != null)
                {
                    var expr = Visit(content.expr());
                    parts.Add(new StringConstructorInterpolationPart { Expression = expr });
                }
                // Empty enclosed expression `{}` produces empty string — no part added
            }
            else if (content.STRING_CONSTRUCTOR_BACKTICK() != null && content.expr() == null)
            {
                // A lone backtick in content (not part of interpolation) is literal text
                parts.Add(new StringConstructorLiteralPart { Value = "`" });
            }
        }
        return new StringConstructorExpression { Parts = parts, Location = GetLocation(context) };
    }

    // ==================== XQuery Full-Text ====================

    // ==================== XQuery and XPath Full Text 3.0 ====================

    /// <summary>The module's <c>declare ft-option</c> match options ([26]); null when it declares none.</summary>
    private FtMatchOptions? _ftDefaultOptions;

    private FtSelectionNode BuildFtSelection(XQueryParserType.FtSelectionContext ctx)
    {
        var selection = BuildFtOr(ctx.ftOr());
        // [199]: FTOr FTPosFilter*. §3.6: "In a group of multiple adjacent positional filters,
        // FTOrder filters are applied first, and then the other positional filters are applied
        // from left to right". A window or distance joins its matches into one, so an
        // `ordered` after it, applied in written order, had nothing left to order.
        var filters = ctx.ftPosFilter();
        foreach (var filter in filters.Where(f => f is XQueryParserType.FtOrderContext))
            selection = BuildFtPosFilter(filter, selection);
        foreach (var filter in filters.Where(f => f is not XQueryParserType.FtOrderContext))
            selection = BuildFtPosFilter(filter, selection);
        return selection;
    }

    private FtSelectionNode BuildFtOr(XQueryParserType.FtOrContext ctx)
    {
        var operands = ctx.ftAnd().Select(BuildFtAnd).ToList();
        return operands.Count == 1 ? operands[0] : new FtOrNode { Operands = operands };
    }

    private FtSelectionNode BuildFtAnd(XQueryParserType.FtAndContext ctx)
    {
        var operands = ctx.ftMildNot().Select(BuildFtMildNot).ToList();
        return operands.Count == 1 ? operands[0] : new FtAndNode { Operands = operands };
    }

    private FtSelectionNode BuildFtMildNot(XQueryParserType.FtMildNotContext ctx)
    {
        var operands = ctx.ftUnaryNot().Select(BuildFtUnaryNot).ToList();
        return operands.Count == 1 ? operands[0] : new FtMildNotNode { Operands = operands };
    }

    private FtSelectionNode BuildFtUnaryNot(XQueryParserType.FtUnaryNotContext ctx)
    {
        var primary = BuildFtPrimaryWithOptions(ctx.ftPrimaryWithOptions());
        return ctx.KW_FTNOT() != null ? new FtNotNode { Operand = primary } : primary;
    }

    private FtSelectionNode BuildFtPrimaryWithOptions(XQueryParserType.FtPrimaryWithOptionsContext ctx)
    {
        var primary = BuildFtPrimary(ctx.ftPrimary());
        var options = ctx.ftMatchOptions() is { } mo ? BuildFtMatchOptions(mo) : null;
        var weight = ctx.ftWeight() is { } w ? Visit(w.expr()) : null;
        return options is null && weight is null
            ? primary
            : new FtWithOptionsNode { Selection = primary, Options = options, Weight = weight };
    }

    private FtSelectionNode BuildFtPrimary(XQueryParserType.FtPrimaryContext ctx)
    {
        switch (ctx)
        {
            case XQueryParserType.FtPrimaryWordsContext words:
            {
                var value = words.ftWords().ftWordsValue();
                var anyAll = words.ftWords().ftAnyallOption() is { } option
                    ? option.KW_PHRASE() != null ? FtAnyAllOption.Phrase
                    : option.KW_ANY() != null ? (option.KW_WORD() != null ? FtAnyAllOption.AnyWord : FtAnyAllOption.Any)
                    : option.KW_WORDS() != null ? FtAnyAllOption.AllWords : FtAnyAllOption.All
                    : FtAnyAllOption.Any;
                return new FtWordsNode
                {
                    Text = value.StringLiteral() is { } literal ? UnquoteStringLiteral(literal.GetText()) : null,
                    Expression = value.expr() is { } expr ? Visit(expr) : null,
                    Mode = anyAll,
                    Times = words.ftTimes() is { } times ? BuildFtRange(times.ftRange()) : null,
                };
            }
            case XQueryParserType.FtPrimaryParenthesizedContext parenthesized:
                return BuildFtSelection(parenthesized.ftSelection());
            case XQueryParserType.FtPrimaryExtensionContext extension:
                ValidatePragmas(extension.pragma());
                // [209]: no pragma is recognized, so the selection stands; with none, XQST0079.
                if (extension.ftSelection() is null)
                    throw new XQueryParseException("XQST0079: An extension selection whose pragmas are not recognized must contain a selection");
                return new FtExtensionSelectionNode { Selection = BuildFtSelection(extension.ftSelection()) };
            default:
                throw new XQueryParseException("XPST0003: Unrecognized full-text primary");
        }
    }

    private FtRange BuildFtRange(XQueryParserType.FtRangeContext ctx) => ctx switch
    {
        XQueryParserType.FtRangeExactlyContext e => new FtRange { Kind = FtRangeKind.Exactly, First = BuildFtAdditive(e.ftAdditiveExpr()) },
        XQueryParserType.FtRangeAtLeastContext l => new FtRange { Kind = FtRangeKind.AtLeast, First = BuildFtAdditive(l.ftAdditiveExpr()) },
        XQueryParserType.FtRangeAtMostContext m => new FtRange { Kind = FtRangeKind.AtMost, First = BuildFtAdditive(m.ftAdditiveExpr()) },
        XQueryParserType.FtRangeFromToContext f => new FtRange
        {
            Kind = FtRangeKind.FromTo,
            First = BuildFtAdditive(f.ftAdditiveExpr(0)),
            Second = BuildFtAdditive(f.ftAdditiveExpr(1)),
        },
        _ => throw new XQueryParseException("XPST0003: Unrecognized full-text range"),
    };

    private FtSelectionNode BuildFtPosFilter(XQueryParserType.FtPosFilterContext ctx, FtSelectionNode selection) => ctx switch
    {
        XQueryParserType.FtOrderContext => new FtPositionFilterNode { Selection = selection, Kind = FtPositionFilterKind.Ordered },
        XQueryParserType.FtWindowContext w => new FtPositionFilterNode
        {
            Selection = selection,
            Kind = FtPositionFilterKind.Window,
            Size = BuildFtAdditive(w.ftAdditiveExpr()),
            Unit = FtUnitOf(w.ftUnit()),
        },
        XQueryParserType.FtDistanceContext d => new FtPositionFilterNode
        {
            Selection = selection,
            Kind = FtPositionFilterKind.Distance,
            Range = BuildFtRange(d.ftRange()),
            Unit = FtUnitOf(d.ftUnit()),
        },
        XQueryParserType.FtScopeContext sc => new FtPositionFilterNode
        {
            Selection = selection,
            Kind = sc.KW_SAME() != null ? FtPositionFilterKind.SameScope : FtPositionFilterKind.DifferentScope,
            Unit = sc.ftBigUnit().KW_SENTENCE() != null ? FtUnit.Sentences : FtUnit.Paragraphs,
        },
        XQueryParserType.FtAtStartContext => new FtPositionFilterNode { Selection = selection, Kind = FtPositionFilterKind.AtStart },
        XQueryParserType.FtAtEndContext => new FtPositionFilterNode { Selection = selection, Kind = FtPositionFilterKind.AtEnd },
        XQueryParserType.FtEntireContentContext => new FtPositionFilterNode { Selection = selection, Kind = FtPositionFilterKind.EntireContent },
        _ => throw new XQueryParseException("XPST0003: Unrecognized full-text positional filter"),
    };

    private static FtUnit FtUnitOf(XQueryParserType.FtUnitContext ctx)
        => ctx.KW_SENTENCES() != null ? FtUnit.Sentences : ctx.KW_PARAGRAPHS() != null ? FtUnit.Paragraphs : FtUnit.Words;

    private XQueryExpression BuildFtAdditive(XQueryParserType.FtAdditiveExprContext ctx)
    {
        var operands = ctx.ftMultiplicativeExpr();
        var result = BuildFtMultiplicative(operands[0]);
        for (var i = 1; i < operands.Length; i++)
        {
            var op = ((ITerminalNode)ctx.GetChild(2 * i - 1)).Symbol.Type == XQueryParserType.PLUS ? BinaryOperator.Add : BinaryOperator.Subtract;
            result = new BinaryExpression { Left = result, Operator = op, Right = BuildFtMultiplicative(operands[i]), Location = GetLocation(ctx) };
        }
        return result;
    }

    private XQueryExpression BuildFtMultiplicative(XQueryParserType.FtMultiplicativeExprContext ctx)
    {
        var operands = ctx.ftUnionExpr();
        var result = BuildFtUnion(operands[0]);
        for (var i = 1; i < operands.Length; i++)
        {
            var op = ((ITerminalNode)ctx.GetChild(2 * i - 1)).Symbol.Type switch
            {
                XQueryParserType.STAR => BinaryOperator.Multiply,
                XQueryParserType.KW_DIV => BinaryOperator.Divide,
                XQueryParserType.KW_IDIV => BinaryOperator.IntegerDivide,
                _ => BinaryOperator.Modulo,
            };
            result = new BinaryExpression { Left = result, Operator = op, Right = BuildFtUnion(operands[i]), Location = GetLocation(ctx) };
        }
        return result;
    }

    private XQueryExpression BuildFtUnion(XQueryParserType.FtUnionExprContext ctx)
    {
        var operands = ctx.ftIntersectExceptExpr();
        var result = BuildFtIntersectExcept(operands[0]);
        for (var i = 1; i < operands.Length; i++)
            result = new BinaryExpression { Left = result, Operator = BinaryOperator.Union, Right = BuildFtIntersectExcept(operands[i]), Location = GetLocation(ctx) };
        return result;
    }

    private XQueryExpression BuildFtIntersectExcept(XQueryParserType.FtIntersectExceptExprContext ctx)
    {
        var operands = ctx.arrowExpr();
        var result = Visit(operands[0]);
        for (var i = 1; i < operands.Length; i++)
        {
            var op = ((ITerminalNode)ctx.GetChild(2 * i - 1)).Symbol.Type == XQueryParserType.KW_INTERSECT ? BinaryOperator.Intersect : BinaryOperator.Except;
            result = new BinaryExpression { Left = result, Operator = op, Right = Visit(operands[i]), Location = GetLocation(ctx) };
        }
        return result;
    }

    /// <summary>
    /// The match options of one FTMatchOptions [221]. Two options of the same group on one
    /// primary are FTST0019 ([err:FTST0019], Full Text 3.0 §3.4).
    /// </summary>
    private FtMatchOptions BuildFtMatchOptions(XQueryParserType.FtMatchOptionsContext ctx)
    {
        var options = new FtMatchOptions();
        var groups = new HashSet<string>(StringComparer.Ordinal);
        void Group(string name)
        {
            if (!groups.Add(name))
                throw new XQueryParseException($"FTST0019: More than one {name} option in one set of match options");
        }

        foreach (var option in ctx.ftMatchOption())
        {
            switch (option)
            {
                case XQueryParserType.FtLanguageOptionContext l:
                    Group("language");
                    options.Language = UnquoteStringLiteral(l.StringLiteral().GetText());
                    break;
                case XQueryParserType.FtWildcardsOptionContext:
                    Group("wildcards");
                    options.Wildcards = true;
                    break;
                case XQueryParserType.FtNoWildcardsOptionContext:
                    Group("wildcards");
                    options.Wildcards = false;
                    break;
                case XQueryParserType.FtStemmingOptionContext:
                    Group("stemming");
                    options.Stemming = true;
                    break;
                case XQueryParserType.FtNoStemmingOptionContext:
                    Group("stemming");
                    options.Stemming = false;
                    break;
                case XQueryParserType.FtCaseOptionContext c:
                    Group("case");
                    options.Case = c.KW_SENSITIVE() != null ? FtCaseMode.Sensitive : FtCaseMode.Insensitive;
                    break;
                case XQueryParserType.FtCaseFoldOptionContext f:
                    Group("case");
                    options.Case = f.KW_LOWERCASE() != null ? FtCaseMode.Lowercase : FtCaseMode.Uppercase;
                    break;
                case XQueryParserType.FtDiacriticsOptionContext d:
                    Group("diacritics");
                    options.DiacriticsSensitive = d.KW_SENSITIVE() != null;
                    break;
                case XQueryParserType.FtStopWordsOptionContext sw:
                    Group("stop words");
                    options.StopWords = new FtStopWordOption
                    {
                        Base = BuildFtStopWordList(sw.ftStopWords()),
                        Operations = sw.ftStopWordsInclExcl().Select(BuildFtStopWordOperation).ToList(),
                    };
                    break;
                case XQueryParserType.FtDefaultStopWordsOptionContext dsw:
                    Group("stop words");
                    options.StopWords = new FtStopWordOption
                    {
                        Base = new FtStopWordList { IsDefault = true },
                        Operations = dsw.ftStopWordsInclExcl().Select(BuildFtStopWordOperation).ToList(),
                    };
                    break;
                case XQueryParserType.FtNoStopWordsOptionContext:
                    Group("stop words");
                    options.StopWords = new FtStopWordOption { None = true };
                    break;
                case XQueryParserType.FtThesaurusOptionContext t:
                    Group("thesaurus");
                    options.Thesaurus = new FtThesaurusOption
                    {
                        Thesauri = [t.ftThesaurusID() is { } id ? BuildFtThesaurusId(id) : new FtThesaurusId()],
                    };
                    break;
                case XQueryParserType.FtThesaurusListOptionContext tl:
                {
                    Group("thesaurus");
                    var thesauri = new List<FtThesaurusId>();
                    if (tl.KW_DEFAULT() != null)
                        thesauri.Add(new FtThesaurusId());
                    thesauri.AddRange(tl.ftThesaurusID().Select(BuildFtThesaurusId));
                    options.Thesaurus = new FtThesaurusOption { Thesauri = thesauri };
                    break;
                }
                case XQueryParserType.FtNoThesaurusOptionContext:
                    Group("thesaurus");
                    options.Thesaurus = new FtThesaurusOption { None = true };
                    break;
                case XQueryParserType.FtExtensionOptionContext e:
                {
                    // [234]: the option name is a QName in a namespace; no option is recognized.
                    var name = GetEqName(e.eqName());
                    if (string.IsNullOrEmpty(name.ExpandedNamespace)
                        && (string.IsNullOrEmpty(name.Prefix) || !_prologNamespaces.ContainsKey(name.Prefix)))
                        throw new XQueryParseException(
                            $"XPST0081: The prefix of the full-text extension option '{e.eqName().GetText()}' is not declared");
                    options.Extensions.Add((name, UnquoteStringLiteral(e.StringLiteral().GetText())));
                    break;
                }
            }
        }
        return options;
    }

    private FtStopWordList BuildFtStopWordList(XQueryParserType.FtStopWordsContext ctx)
        => ctx.KW_AT() != null
            ? new FtStopWordList { Uri = UnquoteStringLiteral(ctx.StringLiteral(0).GetText()) }
            : new FtStopWordList { Words = ctx.StringLiteral().Select(l => UnquoteStringLiteral(l.GetText())).ToList() };

    private (bool Union, FtStopWordList List) BuildFtStopWordOperation(XQueryParserType.FtStopWordsInclExclContext ctx)
        => (ctx.KW_UNION() != null, BuildFtStopWordList(ctx.ftStopWords()));

    private FtThesaurusId BuildFtThesaurusId(XQueryParserType.FtThesaurusIDContext ctx)
    {
        var literals = ctx.StringLiteral();
        (FtRangeKind, long, long?)? levels = null;
        if (ctx.ftLiteralRange() is { } range)
        {
            var bounds = range.IntegerLiteral().Select(i => long.Parse(StripDigitSeparators(i.GetText()), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            levels = range.KW_EXACTLY() != null ? (FtRangeKind.Exactly, bounds[0], null)
                : range.KW_LEAST() != null ? (FtRangeKind.AtLeast, bounds[0], null)
                : range.KW_MOST() != null ? (FtRangeKind.AtMost, bounds[0], null)
                : (FtRangeKind.FromTo, bounds[0], bounds[1]);
        }
        return new FtThesaurusId
        {
            Uri = UnquoteStringLiteral(literals[0].GetText()),
            Relationship = literals.Length > 1 ? UnquoteStringLiteral(literals[1].GetText()) : null,
            Levels = levels,
        };
    }

    // ==================== XQuery Update Facility ====================

    public override XQueryExpression VisitInsertInto(XQueryParserType.InsertIntoContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.Into, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertAsFirst(XQueryParserType.InsertAsFirstContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.AsFirstInto, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertAsLast(XQueryParserType.InsertAsLastContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.AsLastInto, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertBefore(XQueryParserType.InsertBeforeContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.Before, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertAfter(XQueryParserType.InsertAfterContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.After, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertNodesInto(XQueryParserType.InsertNodesIntoContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.Into, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertNodesAsFirst(XQueryParserType.InsertNodesAsFirstContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.AsFirstInto, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertNodesAsLast(XQueryParserType.InsertNodesAsLastContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.AsLastInto, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertNodesBefore(XQueryParserType.InsertNodesBeforeContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.Before, Location = GetLocation(ctx) };
    public override XQueryExpression VisitInsertNodesAfter(XQueryParserType.InsertNodesAfterContext ctx)
        => new InsertExpression { Source = Visit(ctx.exprSingle(0)), Target = Visit(ctx.exprSingle(1)), Position = InsertPosition.After, Location = GetLocation(ctx) };

    public override XQueryExpression VisitDeleteNode(XQueryParserType.DeleteNodeContext ctx)
        => new DeleteExpression { Target = Visit(ctx.exprSingle()), Location = GetLocation(ctx) };
    public override XQueryExpression VisitDeleteNodes(XQueryParserType.DeleteNodesContext ctx)
        => new DeleteExpression { Target = Visit(ctx.exprSingle()), Location = GetLocation(ctx) };

    public override XQueryExpression VisitReplaceNode(XQueryParserType.ReplaceNodeContext ctx)
        => new ReplaceNodeExpression { Target = Visit(ctx.exprSingle(0)), Replacement = Visit(ctx.exprSingle(1)), Location = GetLocation(ctx) };
    public override XQueryExpression VisitReplaceValue(XQueryParserType.ReplaceValueContext ctx)
        => new ReplaceValueExpression { Target = Visit(ctx.exprSingle(0)), Value = Visit(ctx.exprSingle(1)), Location = GetLocation(ctx) };

    public override XQueryExpression VisitRenameExpr(XQueryParserType.RenameExprContext ctx)
        => new RenameExpression { Target = Visit(ctx.exprSingle(0)), NewName = Visit(ctx.exprSingle(1)), Location = GetLocation(ctx) };

    /// <summary>
    /// <c>invoke updating $f(...)</c> (XQUF 3.0 §5.5): a dynamic call that may call an updating
    /// function. The grammar takes ExprSingle arguments, so it is never a partial application.
    /// </summary>
    public override XQueryExpression VisitUpdatingFunctionCall(XQueryParserType.UpdatingFunctionCallContext ctx)
        => new DynamicFunctionCallExpression
        {
            FunctionExpression = Visit(ctx.primaryExpr()),
            Arguments = ctx.exprSingle().Select(Visit).ToList(),
            IsUpdatingInvocation = true,
            Location = GetLocation(ctx)
        };

    public override XQueryExpression VisitTransformExpr(XQueryParserType.TransformExprContext ctx)
    {
        var varNames = ctx.varName();
        var exprs = ctx.exprSingle();
        var bindings = new List<TransformCopyBinding>();
        // First N-2 exprSingle are copy bindings (paired with varNames)
        // Second-to-last is modify, last is return
        for (var i = 0; i < varNames.Length; i++)
            bindings.Add(new TransformCopyBinding { Variable = GetEqName(varNames[i].eqName()), Expression = Visit(exprs[i]) });

        return new TransformExpression
        {
            CopyBindings = bindings,
            ModifyExpr = Visit(exprs[varNames.Length]),
            ReturnExpr = Visit(exprs[varNames.Length + 1]),
            Location = GetLocation(ctx)
        };
    }

    // ==================== Type Helpers ====================

    private XdmSequenceType BuildSequenceType(XQueryParserType.SequenceTypeContext ctx)
    {
        if (ctx is XQueryParserType.EmptySequenceTypeContext)
            return XdmSequenceType.Empty;

        var itemSeqCtx = (XQueryParserType.ItemSequenceTypeContext)ctx;
        _pendingSchemaType = null;
        var (itemType, unprefixedTypeName, localTypeName) = BuildItemTypeWithInfo(itemSeqCtx.itemType());
        var schemaDefinedType = _pendingSchemaType;
        _pendingSchemaType = null;
        var occurrence = Occurrence.ExactlyOne;

        if (itemSeqCtx.occurrenceIndicator() != null)
        {
            var oi = itemSeqCtx.occurrenceIndicator();
            if (oi.QUESTION() != null) occurrence = Occurrence.ZeroOrOne;
            else if (oi.STAR() != null) occurrence = Occurrence.ZeroOrMore;
            else if (oi.PLUS() != null) occurrence = Occurrence.OneOrMore;
        }

        // xs:error is the empty union type (XSD 1.1): no value is ever an instance.
        // Therefore xs:error? and xs:error* denote exactly the empty sequence and are
        // identical to empty-sequence() (QT3 xs-error-007/015/016). Normalize them here so
        // the subtype machinery treats the two forms as equivalent. xs:error and xs:error+
        // remain unsatisfiable item types.
        if (itemType == ItemType.Error
            && (occurrence == Occurrence.ZeroOrOne || occurrence == Occurrence.ZeroOrMore))
            return XdmSequenceType.Empty;

        // Extract type annotation and names from element/attribute/document-node tests
        PhoenixmlDb.Xdm.XdmTypeName? typeAnnotation = null;
        var typeAnnotationNillable = false;
        string? elementName = null;
        string? elementNamespace = null;
        string? attributeName = null;
        string? attributeNamespace = null;
        string? documentElementName = null;
        XdmSequenceType? documentElementType = null;
        string? piName = null;
        var kindTestCtx = itemSeqCtx.itemType().kindTest();
        if (kindTestCtx?.elementTest() is { } elemTest)
            (elementName, elementNamespace, typeAnnotation, typeAnnotationNillable) = ElementTestParts(elemTest);
        else if (kindTestCtx?.attributeTest() is { } attrTest)
        {
            // Extract attribute name (first eqName when no STAR)
            if (attrTest.STAR() == null && attrTest.eqName().Length > 0)
            {
                var attrQName = GetEqName(attrTest.eqName(0));
                attributeName = attrQName.LocalName;
                // Resolve namespace URI from the prefix (same logic as element test above).
                if (attrQName.ExpandedNamespace != null)
                    attributeNamespace = attrQName.ExpandedNamespace;
                // An unprefixed attribute name is in no namespace: the default element namespace
                // does not apply to attributes (XPath 3.1 §3.3.2.1). It was left unknown, and an
                // attribute of that local name in any namespace matched.
                else if (string.IsNullOrEmpty(attrQName.Prefix))
                    attributeNamespace = "";
                else if (!string.IsNullOrEmpty(attrQName.Prefix))
                {
                    // An undeclared prefix is XPST0081, as in a path's kind test; the name was
                    // left with no namespace, which matched any.
                    ValidateKindTestPrefix(attrQName.Prefix, "attribute");
                    if (_directElemPrefixes.TryGetValue(attrQName.Prefix, out var dirUri))
                        attributeNamespace = dirUri;
                    else if (_prologNamespaces.TryGetValue(attrQName.Prefix, out var prologUri))
                        attributeNamespace = prologUri;
                    else
                        attributeNamespace = HostTypeNamePrefix(attrQName.Prefix, "attribute");
                }
            }
            // Extract type annotation
            if (attrTest.COMMA() != null)
            {
                var typeNameIdx = attrTest.STAR() != null ? 0 : 1;
                if (attrTest.eqName().Length > typeNameIdx)
                {
                    var tn = GetEqName(attrTest.eqName(typeNameIdx));
                    ValidateKindTestTypeName(tn, "attribute");
                    typeAnnotation = BuildTypeName(attrTest.eqName(typeNameIdx));
                }
            }
        }
        else if (kindTestCtx?.documentTest() is { } docTest && docTest.elementTest() is { } docElemTest)
        {
            // document-node(element(name)) or document-node(element(name, type))
            if (docElemTest.STAR() == null && docElemTest.eqName().Length > 0)
                documentElementName = GetEqName(docElemTest.eqName(0)).LocalName;
            var (name, ns, type, nillable) = ElementTestParts(docElemTest);
            documentElementType = new XdmSequenceType
            {
                ItemType = ItemType.Element, Occurrence = Occurrence.ExactlyOne,
                ElementName = name, ElementNamespace = ns, TypeAnnotation = type, TypeAnnotationNillable = nillable,
            };
        }
        else if (kindTestCtx?.documentTest()?.schemaElementTest() is { } docSchemaTest)
        {
            // document-node(schema-element(name)): the document element was not tested at all,
            // so every document matched.
            var eqName = GetEqName(docSchemaTest.eqName());
            documentElementType = new XdmSequenceType
            {
                ItemType = ItemType.SchemaElement, Occurrence = Occurrence.ExactlyOne,
                SchemaElementName = eqName.LocalName,
                SchemaElementNamespace = ResolveSchemaDeclarationNamespace(eqName, isElement: true),
            };
        }
        else if (kindTestCtx?.piTest() is { } piTest)
        {
            // processing-instruction("name") or processing-instruction(ncname)
            if (piTest.StringLiteral() != null)
                piName = UnquoteString(piTest.StringLiteral().GetText());
            else if (piTest.ncName() != null)
                piName = piTest.ncName().GetText();
        }

        // Extract schema-element(name) / schema-attribute(name) info
        string? schemaElementName = null;
        string? schemaElementNamespace = null;
        string? schemaAttributeName = null;
        string? schemaAttributeNamespace = null;
        if (kindTestCtx?.schemaElementTest() is { } schemaElemTest)
        {
            var eqName = GetEqName(schemaElemTest.eqName());
            ValidateKindTestPrefix(eqName.Prefix, "schema-element");
            schemaElementName = eqName.LocalName;
            schemaElementNamespace = ResolveSchemaDeclarationNamespace(eqName, isElement: true);
        }
        else if (kindTestCtx?.schemaAttributeTest() is { } schemaAttrTest)
        {
            var eqName = GetEqName(schemaAttrTest.eqName());
            ValidateKindTestPrefix(eqName.Prefix, "schema-attribute");
            schemaAttributeName = eqName.LocalName;
            schemaAttributeNamespace = ResolveSchemaDeclarationNamespace(eqName, isElement: false);
        }

        // Extract typed function type info: function(T1, T2, ...) as ReturnType
        IReadOnlyList<XdmSequenceType>? functionParameterTypes = null;
        XdmSequenceType? functionReturnType = null;
        var itemTypeCtx = itemSeqCtx.itemType();
        // Unwrap parenthesized item type so we can see the inner function(...) as ... construct
        if (itemTypeCtx.parenthesizedItemType() != null)
            itemTypeCtx = itemTypeCtx.parenthesizedItemType().itemType();
        if (itemType == ItemType.Function
            && (itemTypeCtx.KW_FUNCTION() != null || itemTypeCtx.KW_FN() != null)
            && itemTypeCtx.KW_AS() != null)
        {
            // Typed function test: function(T1, T2, ...) as ReturnType, or the XPath 4.0
            // spellings fn(...) and fn($named as T, ...) as ReturnType.
            //
            // Parameters now come from functionTypeParam rather than being flattened into the
            // sequenceType list, so the return type is the rule's only direct sequenceType.
            // A parameter's NAME is documentation — function types match structurally — so only
            // its sequenceType is read.
            var returnTypes = itemTypeCtx.sequenceType();
            var paramCtxs = itemTypeCtx.functionTypeParam();
            if (returnTypes.Length > 0)
                functionReturnType = BuildSequenceType(returnTypes[^1]);
            functionParameterTypes = paramCtxs.Length > 0
                ? paramCtxs.Select(pc => BuildSequenceType(pc.sequenceType())).ToArray()
                : Array.Empty<XdmSequenceType>();
        }
        var updatingAssertion = itemType == ItemType.Function
            && (itemTypeCtx.KW_FUNCTION() != null || itemTypeCtx.KW_FN() != null)
                ? FunctionTestAssertion(itemTypeCtx.annotation())
                : UpdatingAssertion.Prohibited;

        // Extract parameterized map type: map(KeyType, ValueType)
        ItemType? mapKeyType = null;
        XdmSequenceType? mapValueSequenceType = null;
        if (itemType == ItemType.Map && itemTypeCtx.KW_MAP() != null
            && itemTypeCtx.atomicOrUnionType() != null && itemTypeCtx.sequenceType().Length > 0)
        {
            // map(atomicOrUnionType, sequenceType) — parse key type from atomicOrUnionType
            var (keyItemType, _, _) = BuildAtomicType(itemTypeCtx.atomicOrUnionType());
            mapKeyType = keyItemType;
            mapValueSequenceType = BuildSequenceType(itemTypeCtx.sequenceType(0));
        }

        // Extract parameterized array type: array(MemberType)
        XdmSequenceType? arrayMemberType = null;
        if (itemType == ItemType.Array && itemTypeCtx.KW_ARRAY() != null
            && itemTypeCtx.STAR() == null && itemTypeCtx.sequenceType().Length > 0)
        {
            arrayMemberType = BuildSequenceType(itemTypeCtx.sequenceType(0));
        }

        // Extract record field definitions (XPath 4.0)
        IReadOnlyDictionary<string, RecordFieldDef>? recordFields = null;
        var recordExtensible = false;
        if (itemType == ItemType.Record && itemTypeCtx.recordFieldDecl().Length > 0)
        {
            var fields = new Dictionary<string, RecordFieldDef>();
            foreach (var fieldCtx in itemTypeCtx.recordFieldDecl())
            {
                var fieldName = GetNcNameText(fieldCtx.ncName());
                var isOptional = fieldCtx.QUESTION() != null;
                XdmSequenceType? fieldType = null;
                if (fieldCtx.KW_AS() != null && fieldCtx.sequenceType() != null)
                    fieldType = BuildSequenceType(fieldCtx.sequenceType());
                fields[fieldName] = new RecordFieldDef { Name = fieldName, Type = fieldType, Optional = isOptional };
            }
            // Check for trailing * (extensible record)
            recordExtensible = itemTypeCtx.STAR() != null && itemTypeCtx.KW_RECORD() != null
                && itemTypeCtx.recordFieldDecl().Length > 0;
        }

        // Extract union member types (XPath 4.0)
        IReadOnlyList<XdmSequenceType>? unionTypes = null;
        if (itemType == ItemType.Union && itemTypeCtx.sequenceType().Length > 0)
        {
            unionTypes = itemTypeCtx.sequenceType().Select(BuildSequenceType).ToList();
        }

        // Extract enum values (XPath 4.0)
        IReadOnlyList<string>? enumValues = null;
        if (itemType == ItemType.Enum && itemTypeCtx.StringLiteral().Length > 0)
        {
            enumValues = itemTypeCtx.StringLiteral()
                .Select(s => s.GetText().Trim('\'', '"'))
                .ToList();
        }

        // Track derived integer subtype for range checking in instance-of. Use the local-name
        // form (set regardless of prefix) so xs:int and (with xpath-default-namespace) plain int
        // both validate.
        string? derivedIntegerType = null;
        if (itemType == ItemType.Integer && localTypeName is "int" or "short" or "byte"
            or "long" or "unsignedLong" or "unsignedInt" or "unsignedShort" or "unsignedByte"
            or "nonNegativeInteger" or "positiveInteger" or "nonPositiveInteger" or "negativeInteger")
        {
            derivedIntegerType = localTypeName;
        }

        var sequenceType = new XdmSequenceType
        {
            ItemType = itemType, Occurrence = occurrence, TypeAnnotation = typeAnnotation, TypeAnnotationNillable = typeAnnotationNillable,
            ElementName = elementName, ElementNamespace = elementNamespace,
            AttributeName = attributeName, AttributeNamespace = attributeNamespace,
            DocumentElementName = documentElementName, DocumentElementType = documentElementType, PIName = piName,
            UnprefixedTypeName = unprefixedTypeName, LocalTypeName = localTypeName,
            DerivedIntegerType = derivedIntegerType,
            FunctionParameterTypes = functionParameterTypes, FunctionReturnType = functionReturnType,
            Updating = updatingAssertion,
            RecordFields = recordFields, RecordExtensible = recordExtensible,
            EnumValues = enumValues, UnionTypes = unionTypes,
            MapKeyType = mapKeyType, MapValueSequenceType = mapValueSequenceType,
            ArrayMemberType = arrayMemberType,
            SchemaElementName = schemaElementName, SchemaElementNamespace = schemaElementNamespace,
            SchemaAttributeName = schemaAttributeName, SchemaAttributeNamespace = schemaAttributeNamespace,
            SchemaTypeNamespace = schemaDefinedType?.Namespace, SchemaTypeLocalName = schemaDefinedType?.LocalName,
        };
        if (schemaDefinedType is not null)
            _schemaTypedSequenceTypes.Add(sequenceType);
        return sequenceType;
    }

    /// <summary>
    /// The namespace a host language (XSLT) binds <paramref name="prefix"/> to, for an element or
    /// attribute name in a sequence type whose prefix the query does not declare. The prefix was not
    /// resolved, and the name matched any namespace. With a host resolver, a prefix it does not bind
    /// (other than the built-in ones) is XPST0081; without one, null (no host: the query's own checks
    /// apply).
    /// </summary>
    private string? HostTypeNamePrefix(string prefix, string kindTestName)
    {
        if (TypeNamespaceResolver is not { } host)
            return null;
        if (host(prefix) is { Length: > 0 } uri)
            return uri;
        if (prefix is "xs" or "xsi" or "fn" or "math" or "map" or "array" or "xml")
            return null;
        throw new XQueryParseException($"XPST0081: Namespace prefix '{prefix}' in {kindTestName}() test is not declared");
    }

    /// <summary>The name, its namespace, and the type of an element test, as a sequence type holds them.</summary>
    private (string? Name, string? Namespace, PhoenixmlDb.Xdm.XdmTypeName? Type, bool Nillable) ElementTestParts(
        XQueryParserType.ElementTestContext elemTest)
    {
        string? elementName = null;
        string? elementNamespace = null;
        PhoenixmlDb.Xdm.XdmTypeName? typeAnnotation = null;
        var typeAnnotationNillable = false;
            // Extract element name (first eqName when no STAR)
            if (elemTest.STAR() == null && elemTest.eqName().Length > 0)
            {
                var elemQName = GetEqName(elemTest.eqName(0));
                elementName = elemQName.LocalName;
                // Resolve namespace URI from the prefix so that element(P:L) in a sequence
                // type correctly records which namespace P is bound to at this lexical point.
                // Priority: Q{uri} EQName > direct-element-constructor xmlns:P > prolog declaration.
                if (elemQName.ExpandedNamespace != null)
                    elementNamespace = elemQName.ExpandedNamespace;
                else if (!string.IsNullOrEmpty(elemQName.Prefix))
                {
                    // An undeclared prefix is XPST0081, as in a path's kind test; the name was
                    // left with no namespace, which matched any.
                    ValidateKindTestPrefix(elemQName.Prefix, "element");
                    if (_directElemPrefixes.TryGetValue(elemQName.Prefix, out var dirUri))
                        elementNamespace = dirUri;
                    else if (_prologNamespaces.TryGetValue(elemQName.Prefix, out var prologUri))
                        elementNamespace = prologUri;
                    else
                        elementNamespace = HostTypeNamePrefix(elemQName.Prefix, "element");
                }
                else if (!NamespaceAxisAvailable)
                {
                    // An unprefixed element name in XQuery is in the default element namespace, or in
                    // no namespace without one (XQuery 3.1 §3.1.2). It held no namespace, which a
                    // test reads as any namespace: element(x) matched x of every namespace.
                    elementNamespace = _defaultElementNamespace ?? "";
                }
                else if (TypeNamespaceResolver is { } host)
                {
                    // In a host language's expression (XSLT), the host's default namespace for
                    // elements and types (xpath-default-namespace), or no namespace without one.
                    elementNamespace = host("") ?? "";
                }
            }
            // Extract type annotation (second eqName, or first when STAR)
            if (elemTest.COMMA() != null)
            {
                var typeNameIdx = elemTest.STAR() != null ? 0 : 1;
                if (elemTest.eqName().Length > typeNameIdx)
                {
                    var tn = GetEqName(elemTest.eqName(typeNameIdx));
                    ValidateKindTestTypeName(tn, "element");
                    typeAnnotation = BuildTypeName(elemTest.eqName(typeNameIdx));
                    typeAnnotationNillable = elemTest.QUESTION() != null;
                }
            }
        return (elementName, elementNamespace, typeAnnotation, typeAnnotationNillable);
    }

    private readonly List<XdmSequenceType> _schemaTypedSequenceTypes = [];

    // The schema-defined type named by the item type BuildItemTypeWithInfo just built, for
    // BuildSequenceType to put on the XdmSequenceType. Reset around each use.
    private (string? Namespace, string LocalName)? _pendingSchemaType;

    private PhoenixmlDb.Xdm.XdmTypeName BuildTypeName(XQueryParserType.EqNameContext ctx)
    {
        var name = GetEqName(ctx);
        // A schema-defined type keeps its namespace, identified as validated nodes' annotations
        // identify it; built-in types are in the XSD namespace. Every name used to be put in
        // the XSD namespace, so j:stringType read as xs:stringType.
        var uri = ResolveTypeNamespace(name);
        return uri is null || uri == XsdNamespaceUri
            ? new PhoenixmlDb.Xdm.XdmTypeName(PhoenixmlDb.Core.NamespaceId.Xsd, name.LocalName)
            : new PhoenixmlDb.Xdm.XdmTypeName(XsdSchemaProvider.TypeNamespaceId(uri), name.LocalName);
    }

    private (ItemType type, string? unprefixedTypeName, string? localTypeName) BuildItemTypeWithInfo(XQueryParserType.ItemTypeContext ctx)
    {
        if (ctx.KW_ITEM() != null) return (ItemType.Item, null, null);
        if (ctx.kindTest() != null) return (BuildKindTestItemType(ctx.kindTest()), null, null);
        // Check map/array/function BEFORE atomicOrUnionType because parameterized forms
        // like map(xs:string, xs:integer) have atomicOrUnionType as a child (the key type),
        // which would incorrectly match if checked first.
        if (ctx.KW_MAP() != null) return (ItemType.Map, null, null);
        if (ctx.KW_ARRAY() != null) return (ItemType.Array, null, null);
        if (ctx.KW_FUNCTION() != null || ctx.KW_FN() != null)
        {
            // fn is a synonym for function in TYPES as well as in inline function expressions
            // (XPath 4.0 §4.6.6). It was accepted only for expressions.
            ValidateAnnotations(ctx.annotation());
            return (ItemType.Function, null, null);
        }
        if (ctx.KW_RECORD() != null) return (ItemType.Record, null, null);
        if (ctx.KW_ENUM() != null) return (ItemType.Enum, null, null);
        if (ctx.KW_UNION() != null && ctx.sequenceType().Length > 0) return (ItemType.Union, null, null);
        if (ctx.atomicOrUnionType() != null)
        {
            // A schema-defined atomic or union type from an imported schema is a valid item type
            // in any SequenceType (instance of, typeswitch, function signatures), not just a
            // cast target: XQuery 3.1 §2.5.4 "generalized atomic types". It rejected them with
            // XPST0051 outside cast/castable. The name travels to BuildSequenceType through
            // _pendingSchemaType; the schema provider decides membership at run time.
            var atomic = BuildAtomicType(ctx.atomicOrUnionType(), allowSchemaDefinedTypes: true, out var schemaType,
                allowListTypes: false);
            _pendingSchemaType = schemaType;
            return atomic;
        }
        if (ctx.parenthesizedItemType() != null) return BuildItemTypeWithInfo(ctx.parenthesizedItemType().itemType());
        return (ItemType.Item, null, null);
    }

    private ItemType BuildItemType(XQueryParserType.ItemTypeContext ctx)
        => BuildItemTypeWithInfo(ctx).type;

    private static ItemType BuildKindTestItemType(XQueryParserType.KindTestContext ctx)
    {
        if (ctx.anyKindTest() != null) return ItemType.Node;
        if (ctx.elementTest() != null) return ItemType.Element;
        if (ctx.attributeTest() != null) return ItemType.Attribute;
        if (ctx.textTest() != null) return ItemType.Text;
        if (ctx.commentTest() != null) return ItemType.Comment;
        if (ctx.piTest() != null) return ItemType.ProcessingInstruction;
        if (ctx.documentTest() != null) return ItemType.Document;
        if (ctx.namespaceNodeTest() != null) return ItemType.Namespace;
        if (ctx.schemaElementTest() != null) return ItemType.SchemaElement;
        if (ctx.schemaAttributeTest() != null) return ItemType.SchemaAttribute;
        return ItemType.Node;
    }

    private (ItemType type, string? unprefixedName, string localName) BuildAtomicType(XQueryParserType.AtomicOrUnionTypeContext ctx)
        => BuildAtomicType(ctx, allowSchemaDefinedTypes: false, out _, allowListTypes: false);

    /// <param name="ctx">The atomic-or-union type parse-tree node.</param>
    /// <param name="allowListTypes">
    /// True only in a cast/castable target position, where XQuery 3.0 permits the built-in list
    /// types xs:IDREFS/NMTOKENS/ENTITIES. As a SequenceType they remain XPST0051.
    /// </param>
    /// <param name="schemaType">
    /// Receives the namespace URI and local name of a schema-defined type, or null when the
    /// name resolved to a built-in.
    /// </param>
    /// <param name="allowSchemaDefinedTypes">
    /// When true, a prefix bound to a NON-XSD namespace yields a schema-defined type name in
    /// <paramref name="schemaType"/> instead of raising XPST0051. Only cast/castable pass true:
    /// everywhere else (instance of, sequence types, map key types) an unrecognised type must
    /// still be an error, because returning AnyAtomicType there would silently match anything.
    /// </param>
    private (ItemType type, string? unprefixedName, string localName) BuildAtomicType(
        XQueryParserType.AtomicOrUnionTypeContext ctx,
        bool allowSchemaDefinedTypes,
        out (string? Namespace, string LocalName)? schemaType,
        bool allowListTypes = false)
    {
        schemaType = null;
        var name = GetEqName(ctx.eqName());
        var localName = name.LocalName;
        // Track whether the type name was unprefixed (no xs: prefix and no EQName {uri} syntax)
        var isUnprefixed = name.Prefix == null && name.ExpandedNamespace == null;

        // XQuery 3.1 §2.4.4: an unprefixed TypeName expands through the default type namespace,
        // which is empty by default in XQuery. Without a prolog `declare default element namespace`
        // binding it to the XSD namespace, bare names such as `integer` resolve to {}integer —
        // not a defined schema type — and must raise XPST0051.
        //
        // This check is suppressed when AllowNamespaceAxis is true, which signals that the builder
        // is parsing XPath embedded in an XSLT stylesheet. In XSLT, xpath-default-namespace can
        // legitimately make bare type names resolve to xs: types; that validation is done separately
        // by the stylesheet parser (ValidateUnprefixedTypeName) after the namespace context is known.
        if (isUnprefixed && !AllowNamespaceAxis)
        {
            // Allow bare names only when the prolog has declared a default element namespace bound
            // to the XML Schema namespace (equivalent to declare default type namespace "...xs...").
            var defaultNsBoundToXsd = _defaultElementNamespace != null
                && _defaultElementNamespace == "http://www.w3.org/2001/XMLSchema";
            // A default element/type namespace bound elsewhere (`import schema default element
            // namespace "…"`) names a schema-defined type, which the schema provider resolves.
            if (!defaultNsBoundToXsd && allowSchemaDefinedTypes && !string.IsNullOrEmpty(_defaultElementNamespace))
            {
                schemaType = (_defaultElementNamespace, localName);
                return (ItemType.AnyAtomicType, null, localName);
            }
            if (!defaultNsBoundToXsd)
                throw new XQueryParseException($"XPST0051: Unqualified type name '{localName}' — use xs:{localName} or declare a default namespace bound to the XSD namespace");
        }

        // Check for unknown namespace prefix before matching local names.
        // Only xs:, xsd:, and unprefixed names are valid for built-in atomic types.
        // Also allow prefixes bound to the XML Schema namespace (e.g., xmlns:p="http://www.w3.org/2001/XMLSchema")
        if (name.Prefix != null && !IsSchemaPrefix(name.Prefix)
            && name.ExpandedNamespace == null)
        {
            // The prefix's one binding (BoundPrefixUri): a direct element constructor's
            // xmlns:p shadows the prolog's, the predeclared ones included, and a host language's
            // binding comes before the prefixes XQuery predeclares (XSLT 3.0 §5.3.3). The prolog
            // was read first, so <a xmlns:xs="urn:x">{1 instance of xs:integer}</a> took the
            // predeclared xs and said true.
            var boundUriOfPrefix = BoundPrefixUri(name.Prefix);
            var isXsdAlias = boundUriOfPrefix == XsdNamespaceUri;
            // A name declared by `declare record` is a known type. It validates as a record —
            // a map — which is what the declaration produces; per-field type checking is not
            // applied yet (BUGS.md #13).
            if (_declaredRecordTypes.Contains(RecordTypeKey(name))
                || _moduleImportPrefixes.Contains(name.Prefix))
            {
                schemaType = null;
                return (ItemType.Record, null, localName);
            }

            if (!isXsdAlias)
            {
                // Distinguish "the prefix means nothing" from "the prefix is fine, the TYPE is
                // one we do not know". Both used to raise XPST0081 "Unbound namespace prefix",
                // which is actively false in the second case and sent me looking for a
                // namespace bug for an afternoon: in
                //
                //     import schema namespace s = "...unionListDefined" at "...xsd";
                //     1 castable as s:unrestrictedInteger
                //
                // the schema loads, the prefix binds, and <s:e/> and s:f() both work in the
                // same query. What is missing is that this engine models types as a fixed enum
                // of BUILT-IN XSD types, so a schema-defined type has no representation —
                // XPST0051 is what the spec calls that, and saying so points at the real gap.
                var boundUri = boundUriOfPrefix;
                if (!string.IsNullOrEmpty(boundUri))
                {
                    // The prefix is bound; the TYPE is one this engine has no built-in for. If
                    // the caller is cast/castable, hand back the name so the schema provider
                    // can decide — an imported schema may well declare it.
                    if (allowSchemaDefinedTypes)
                    {
                        schemaType = (boundUri, localName);
                        return (ItemType.AnyAtomicType, null, localName);
                    }
                    throw new XQueryParseException(
                        $"XPST0051: '{name.Prefix}:{localName}' is not a recognized type — " +
                        $"prefix '{name.Prefix}' is bound to '{boundUri}', but schema-defined " +
                        "types are only supported as a cast/castable target.");
                }
                throw new XQueryParseException($"XPST0081: Unbound namespace prefix: {name.Prefix}");
            }
        }

        // Q{uri}local with a namespace other than XSD's names a schema-defined type, as a prefix
        // bound to that namespace does. It was looked up by its local name among the built-in
        // types, so Q{urn:s}sensitiveUnion was "not a recognized type" (QT3 CastAs-UnionType-28)
        // and Q{urn:s}string was taken for xs:string.
        if (name.ExpandedNamespace is { Length: > 0 } expanded && expanded != XsdNamespaceUri)
        {
            if (allowSchemaDefinedTypes)
            {
                schemaType = (expanded, localName);
                return (ItemType.AnyAtomicType, null, localName);
            }
            throw new XQueryParseException(
                $"XPST0051: 'Q{{{expanded}}}{localName}' is not a recognized type — schema-defined types are only supported as a cast/castable target.");
        }

        // In an expression of a host language, a name with no prefix that is no built-in type
        // is a type in the default namespace for elements and types (XPath 3.1 §2.5.4), which
        // an imported schema with no target namespace may declare: `'7' castable as small`
        // was XPST0051 in a stylesheet that imports such a schema. The schema provider
        // decides, as it does for a name with a prefix.
        if (isUnprefixed && AllowNamespaceAxis && allowSchemaDefinedTypes
            && !KnownSchemaTypes.Contains(localName) && localName is not ("numeric" or "error")
            // The host says what the default namespace is, under the empty prefix. Where that
            // is the schema namespace the name is one of its types, or an error, as before.
            && (TypeNamespaceResolver?.Invoke("") ?? "") is var defaultTypeNamespace
            && defaultTypeNamespace != XsdNamespaceUri)
        {
            schemaType = (defaultTypeNamespace, localName);
            return (ItemType.AnyAtomicType, null, localName);
        }

        var itemType = localName switch
        {
            "string" => ItemType.String,
            "boolean" => ItemType.Boolean,
            "integer" => ItemType.Integer,
            "decimal" => ItemType.Decimal,
            "double" => ItemType.Double,
            "float" => ItemType.Float,
            "date" => ItemType.Date,
            "dateTime" => ItemType.DateTime,
            // xs:dateTimeStamp (XSD 1.1) derives by restriction from xs:dateTime (mandatory timezone).
            // Modelled as DateTime for instance-of/cast/castable matching; the dedicated
            // xs:dateTimeStamp(...) constructor function enforces the timezone requirement.
            "dateTimeStamp" => ItemType.DateTime,
            "time" => ItemType.Time,
            "duration" => ItemType.Duration,
            "dayTimeDuration" => ItemType.DayTimeDuration,
            "yearMonthDuration" => ItemType.YearMonthDuration,
            "QName" => ItemType.QName,
            "anyURI" => ItemType.AnyUri,
            "anyAtomicType" => ItemType.AnyAtomicType,
            "numeric" => ItemType.Numeric, // xs:numeric is the union of xs:double/xs:float/xs:decimal
            "gYearMonth" => ItemType.GYearMonth,
            "gYear" => ItemType.GYear,
            "gMonthDay" => ItemType.GMonthDay,
            "gDay" => ItemType.GDay,
            "gMonth" => ItemType.GMonth,
            "hexBinary" => ItemType.HexBinary,
            "base64Binary" => ItemType.Base64Binary,
            "untypedAtomic" => ItemType.UntypedAtomic,
            // Derived string types
            "normalizedString" or "token" or "language" or "NMTOKEN"
                or "Name" or "NCName" or "ID" or "IDREF" or "ENTITY" => ItemType.String,
            // Built-in LIST types. Not item types, but XQuery 3.0 allows them as cast/castable
            // targets, where the result is a SEQUENCE of the member type (QT3 CastAs-ListType-7).
            // ONLY in that position: as a SequenceType — `as xs:NMTOKENS`, `instance of
            // xs:NMTOKENS`, a function parameter type — a list type remains XPST0051, which
            // CastAs-ListType-20, ForExprType047, FunctionCall-027 and instanceof111 all assert.
            // Hence the gate: allowListTypes is true only from BuildSingleType.
            "IDREFS" or "NMTOKENS" or "ENTITIES" when allowListTypes => ItemType.String,
            // Derived integer types
            "long" or "int" or "short" or "byte"
                or "nonNegativeInteger" or "positiveInteger"
                or "nonPositiveInteger" or "negativeInteger"
                or "unsignedLong" or "unsignedInt" or "unsignedShort" or "unsignedByte" => ItemType.Integer,
            "NOTATION" => ItemType.Notation,
            "error" => ItemType.Error,
            // As a cast/castable target (XQuery 3.1 §3.18.2): xs:anySimpleType is XPST0080, like
            // xs:anyAtomicType and xs:NOTATION; a type that is not atomic, or not defined, is
            // XQST0052. As a SequenceType they are not atomic types at all: XPST0051.
            "anySimpleType" when allowListTypes
                => throw new XQueryParseException("XPST0080: Target type of a cast or castable expression must not be xs:anySimpleType"),
            "anyType" or "untyped" when allowListTypes
                => throw new XQueryParseException($"XQST0052: 'xs:{localName}' is not an atomic type and cannot be a cast or castable target"),
            "anyType" or "anySimpleType" or "untyped"
                => throw new XQueryParseException($"XPST0051: '{localName}' is not an atomic type and cannot be used as a cast/castable target"),
            _ => ResolveUnknownAtomicType(name, localName, allowListTypes)
        };
        // Return the local name unconditionally as the third tuple element so cast/castable can
        // validate derived-integer ranges and string-subtype normalization. UnprefixedTypeName
        // (the second element) is only set when the source name was actually unprefixed — that
        // signals to the XSLT layer that XPST0051 validation against xpath-default-namespace
        // should run.
        return (itemType, isUnprefixed ? localName : null, localName);
    }

    /// <summary>
    /// Handle unknown type names in atomic/union type context.
    /// Raises XPST0081 for unknown namespace prefixes, XPST0051 for unknown type names.
    /// </summary>
    private static ItemType ResolveUnknownAtomicType(QName name, string localName, bool castTarget = false)
    {
        // xs: or xsd: prefix with unknown local name
        if (name.Prefix is "xs" or "xsd" || name.ExpandedNamespace == "http://www.w3.org/2001/XMLSchema")
        {
            // A cast or castable target that is not an in-scope type is XQST0052 (§3.18.2).
            throw new XQueryParseException(castTarget
                ? $"XQST0052: '{name.Prefix}:{localName}' is not a known type and cannot be a cast or castable target"
                : $"XPST0051: '{name.Prefix}:{localName}' is not a recognized atomic type");
        }

        // Unprefixed name that doesn't match any known type — raise XPST0051
        // (XQuery requires type names to be in the xs: namespace or explicitly qualified)
        throw new XQueryParseException($"XPST0051: '{localName}' is not a recognized type");
    }

    private XdmSequenceType BuildSingleType(XQueryParserType.SingleTypeContext ctx)
    {
        var (itemType, unprefixedName, localName) =
            BuildAtomicType(ctx.atomicOrUnionType(), allowSchemaDefinedTypes: true, out var schemaType,
                allowListTypes: true);
        var occurrence = ctx.QUESTION() != null ? Occurrence.ZeroOrOne : Occurrence.ExactlyOne;
        // Track the derived-integer subtype (xs:short, xs:long, …) so a `cast as`
        // to such a type can tag its result with the correct dynamic type, making
        // e.g. `xs:long(120) cast as xs:short instance of xs:short` hold. Mirrors
        // the DerivedIntegerType extraction in BuildSequenceType.
        string? derivedIntegerType = null;
        if (itemType == ItemType.Integer && localName is "int" or "short" or "byte"
            or "long" or "unsignedLong" or "unsignedInt" or "unsignedShort" or "unsignedByte"
            or "nonNegativeInteger" or "positiveInteger" or "nonPositiveInteger" or "negativeInteger")
        {
            derivedIntegerType = localName;
        }
        // A built-in list type casts to a SEQUENCE of its member type, so the occurrence widens
        // regardless of any "?" written by the author.
        var listMember = localName switch
        {
            "IDREFS" => "IDREF",
            "NMTOKENS" => "NMTOKEN",
            "ENTITIES" => "ENTITY",
            _ => null,
        };
        var allowsEmpty = occurrence == Occurrence.ZeroOrOne;
        if (listMember is not null) occurrence = Occurrence.ZeroOrMore;

        return new XdmSequenceType
        {
            ItemType = itemType,
            Occurrence = occurrence,
            UnprefixedTypeName = unprefixedName,
            LocalTypeName = localName,
            DerivedIntegerType = derivedIntegerType,
            SchemaTypeNamespace = schemaType?.Namespace,
            SchemaTypeLocalName = schemaType?.LocalName,
            ListMemberLocalName = listMember,
            AllowsEmpty = allowsEmpty,
        };
    }

    // ==================== Name Helpers ====================

    private static QName GetEqName(XQueryParserType.EqNameContext ctx)
    {
        // Handle URIQualifiedName: Q{namespace-uri}local-name
        var uriQualified = ctx.URIQualifiedName();
        if (uriQualified != null)
        {
            var text = uriQualified.GetText(); // e.g. "Q{http://example.com}localname"
            var braceOpen = text.IndexOf('{');
            var braceClose = text.IndexOf('}');
            var rawUri = text[(braceOpen + 1)..braceClose];
            // BracedURILiteral may contain XML character/predefined entity references; decode them first.
            if (rawUri.Contains('&'))
                rawUri = DecodeEntityRefs(rawUri);
            // Per spec, whitespace in BracedURILiteral is normalized (collapsed) like xs:token:
            // leading/trailing trimmed, internal runs of whitespace collapsed to a single space.
            var namespaceUri = NormalizeWhitespace(rawUri);
            var localName = text[(braceClose + 1)..];
            // XQST0070: it is a static error to use the xmlns namespace URI in an EQName.
            if (namespaceUri == "http://www.w3.org/2000/xmlns/")
                throw new XQueryParseException(
                    "XQST0070: The namespace URI http://www.w3.org/2000/xmlns/ must not be used in an EQName");
            // Q{}local — empty URI is equivalent to no-namespace, normalize to match
            // unprefixed names at resolution time.
            if (namespaceUri.Length == 0)
                return MakeQName(localName);
            return new QName(NamespaceId.None, localName) { ExpandedNamespace = namespaceUri };
        }

        var qName = ctx.qName();
        if (qName.prefixedName() != null)
        {
            var prefix = GetNcNameText(qName.prefixedName().ncName()[0]);
            var local = GetNcNameText(qName.prefixedName().ncName()[1]);
            return MakeQName(local, prefix);
        }
        var unprefixed = GetNcNameText(qName.unprefixedName().ncName());
        return MakeQName(unprefixed);
    }

    private static string GetNcNameText(XQueryParserType.NcNameContext ctx)
    {
        // NCName can be an actual NCName token or a keyword used as a name
        return ctx.GetText();
    }

    /// <summary>
    /// Normalizes whitespace in a BracedURILiteral per the XPath/XQuery 3.0 spec:
    /// strip leading/trailing whitespace and collapse internal runs of whitespace
    /// (space, tab, CR, LF) into a single space character.
    /// </summary>
    private static string NormalizeWhitespace(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new System.Text.StringBuilder(s.Length);
        bool inWs = false;
        bool started = false;
        foreach (var ch in s)
        {
            if (ch is ' ' or '\t' or '\r' or '\n')
            {
                if (started) inWs = true;
                continue;
            }
            if (inWs) { sb.Append(' '); inWs = false; }
            sb.Append(ch);
            started = true;
        }
        return sb.ToString();
    }

    // ==================== Binary Expression Helpers ====================

    private XQueryExpression BuildLeftAssociativeBinary<T>(
        T[] operands,
        Func<int, BinaryOperator> opSelector,
        ParserRuleContext ctx) where T : ParserRuleContext
    {
        if (operands.Length == 1)
            return Visit(operands[0]);

        var result = Visit(operands[0]);
        for (int i = 1; i < operands.Length; i++)
        {
            result = new BinaryExpression
            {
                Left = result,
                Operator = opSelector(i - 1),
                Right = Visit(operands[i]),
                Location = GetLocation(ctx)
            };
        }
        return result;
    }

    private XQueryExpression BuildLeftAssociativeBinaryFromTokens<T>(
        T[] operands,
        IList<IParseTree> children,
        Func<ITerminalNode, BinaryOperator> tokenToOp,
        ParserRuleContext ctx) where T : ParserRuleContext
    {
        if (operands.Length == 1)
            return Visit(operands[0]);

        // Collect operator tokens between operands
        var ops = new List<BinaryOperator>();
        foreach (var child in children)
        {
            if (child is ITerminalNode tn && tn.Symbol.Type != XQueryLexer.LPAREN && tn.Symbol.Type != XQueryLexer.RPAREN)
            {
                try
                {
                    ops.Add(tokenToOp(tn));
                }
                catch (InvalidOperationException)
                {
                    // Not an operator token — skip
                }
            }
        }

        var result = Visit(operands[0]);
        for (int i = 1; i < operands.Length; i++)
        {
            var op = i - 1 < ops.Count ? ops[i - 1] : ops[0];
            result = new BinaryExpression
            {
                Left = result,
                Operator = op,
                Right = Visit(operands[i]),
                Location = GetLocation(ctx)
            };
        }
        return result;
    }

    /// <summary>Validates that a string is a valid NCName (XML name without colons).</summary>
    private static bool IsValidNCName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name[0] != '_' && !char.IsLetter(name[0])) return false;
        for (var i = 1; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '.' && c != '\u00B7'
                && (c < '\u0300' || c > '\u036F') && (c < '\u203F' || c > '\u2040'))
                return false;
        }
        // NCName cannot contain colons
        return !name.Contains(':');
    }
}
