using Antlr4.Runtime;
using PhoenixmlDb.XQuery.Functions;
using PhoenixmlDb.XQuery.Parser.Grammar;

namespace PhoenixmlDb.XQuery.Parser;

/// <summary>
/// An <see cref="ITokenSource"/> adapter that wraps <see cref="XQueryLexer"/> to manage
/// lexer mode transitions for XQuery direct element constructors.
/// </summary>
/// <remarks>
/// <para>
/// ANTLR4 lexer rules each support a single mode action (<c>pushMode</c>, <c>popMode</c>, or <c>mode</c>).
/// XQuery direct element constructors require multi-step mode transitions that cannot be expressed
/// in a single lexer action. This adapter intercepts tokens from the lexer and performs the
/// additional mode stack manipulations needed for correct parsing:
/// </para>
/// <list type="bullet">
///   <item><description><c>LESS_THAN</c> followed by a name-start character pushes <c>START_TAG</c> mode.</description></item>
///   <item><description><c>RBRACE</c> while inside element content pops back from <c>DEFAULT_MODE</c> to <c>ELEM_CONTENT</c>.</description></item>
///   <item><description><c>END_TAG_CLOSE</c> pops both <c>END_TAG</c> (done by the lexer) and <c>ELEM_CONTENT</c> (done here).</description></item>
/// </list>
/// </remarks>
internal sealed class XQueryLexerAdapter : ITokenSource
{
    private readonly XQueryLexer _lexer;

    /// <summary>
    /// Tracks element nesting depth so we know when <c>RBRACE</c> should pop back to ELEM_CONTENT
    /// vs. being a normal brace in default mode.
    /// </summary>
    private int _elemDepth;

    /// <summary>
    /// One entry per open <c>{</c>: <c>true</c> when it opened an enclosed expression whose
    /// <c>}</c> must pop back to the mode it came from (element content, an attribute value, a
    /// string constructor), <c>false</c> for a brace within an expression (a map, a computed
    /// constructor, document { }). A single nesting counter shared by every level let the
    /// <c>}</c> of &lt;e&gt;{1}&lt;/e&gt; inside document { } inside element content close the
    /// wrong brace (QT3 K2-ConDocNode-29).
    /// </summary>
    private readonly Stack<bool> _braces = new();

    /// <summary>
    /// When a LESS_THAN_SLASH token is split into LESS_THAN + SLASH, this holds the
    /// deferred SLASH token to be returned on the next call.
    /// </summary>
    private IToken? _deferredToken;

    /// <summary>
    /// The type of the last non-whitespace token — used to disambiguate &lt; between
    /// comparison operator and direct element constructor start.
    /// </summary>
    private int _lastTokenType = -1;

    /// <summary>
    /// The most recently emitted token. Used to detect a numeric literal immediately
    /// followed — with no intervening whitespace or comment — by a name (NCName or an
    /// operator keyword such as <c>mod</c>/<c>div</c>/<c>idiv</c>), which the XPath/XQuery
    /// grammar forbids (XPST0003). ANTLR discards whitespace, so <c>10mod 3</c> would
    /// otherwise lex identically to <c>10 mod 3</c>; this token-adjacency check restores
    /// the spec-required separation.
    /// </summary>
    private IToken? _previousToken;

    /// <summary>
    /// The text is XPath, which has no direct constructors: a <c>&lt;</c> is always an operator.
    /// </summary>
    public bool XPath { get; init; }

    public XQueryLexerAdapter(XQueryLexer lexer)
    {
        _lexer = lexer;
    }

    public int Line => _lexer.Line;
    public int Column => _lexer.Column;
    public ICharStream InputStream => (ICharStream)_lexer.InputStream;
    public string SourceName => _lexer.SourceName;

    public ITokenFactory TokenFactory
    {
        get => _lexer.TokenFactory;
        set => _lexer.TokenFactory = value;
    }

    // The offset of the first '&' that begins no entity or character reference, or -1.
    private static int RawAmpersand(string literal)
    {
        for (var i = literal.IndexOf('&', StringComparison.Ordinal); i >= 0; i = literal.IndexOf('&', i + 1))
        {
            var rest = literal.AsSpan(i + 1);
            if (rest.StartsWith("lt;") || rest.StartsWith("gt;") || rest.StartsWith("amp;") || rest.StartsWith("quot;") || rest.StartsWith("apos;"))
                continue;
            if (rest.StartsWith("#x") && HexDigits(rest[2..]) is > 0 and var h && rest.Length > 2 + h && rest[2 + h] == ';')
                continue;
            if (rest.StartsWith("#") && DecimalDigits(rest[1..]) is > 0 and var d && rest.Length > 1 + d && rest[1 + d] == ';')
                continue;
            return i;
        }
        return -1;

        static int HexDigits(ReadOnlySpan<char> s) { var n = 0; while (n < s.Length && char.IsAsciiHexDigit(s[n])) n++; return n; }
        static int DecimalDigits(ReadOnlySpan<char> s) { var n = 0; while (n < s.Length && char.IsAsciiDigit(s[n])) n++; return n; }
    }

    /// <summary>The token read ahead after a colon, returned by the next call.</summary>
    private IToken? _peeked;

    /// <summary>The last two tokens returned on the default channel, the latest first.</summary>
    private IToken? _last, _beforeLast;

    /// <summary>
    /// Whether <see cref="_last"/> is the local part of a QName (<c>b</c> in <c>a:b</c>) or of a
    /// wildcard (<c>b</c> in <c>*:b</c>): a colon directly after it cannot begin another QName.
    /// </summary>
    private bool _lastIsLocalPart;

    /// <summary>Token types that can be an NCName: NCName itself and every keyword.</summary>
    private static readonly bool[] s_nameTokens = NameTokens();

    private static bool[] NameTokens()
    {
        var vocabulary = XQueryLexer.DefaultVocabulary;
        var max = XQueryLexer._ATN.maxTokenType;
        var names = new bool[max + 1];
        for (var type = 1; type <= max; type++)
            names[type] = type == XQueryLexer.NCName
                || vocabulary.GetSymbolicName(type)?.StartsWith("KW_", StringComparison.Ordinal) == true;
        return names;
    }

    private static bool IsNameToken(IToken token)
        => token.Type > 0 && token.Type < s_nameTokens.Length && s_nameTokens[token.Type];

    /// <summary>
    /// The next token. A colon with a name directly before it and directly after it, with no
    /// whitespace or comment, is the colon of a prefixed name (XQuery 3.1 A.2.4: a QName is one
    /// token) and is returned as <c>QNAME_COLON</c>; every other colon stays <c>COLON</c>, the map
    /// separator or a wildcard's. In <c>a:b:c</c> the first colon makes the QName <c>a:b</c>, and the
    /// second, after its local part, is a separator; in <c>z:b:z:b</c> the third begins a QName again. The parser then tells a prefixed name from an
    /// unprefixed one by its second token. It used to decide with a predicate on the adjacency,
    /// which ANTLR evaluates only after reading as far as both readings stay possible: to the end of
    /// the expression, for every prefixed name (xquery#363).
    /// </summary>
    public IToken NextToken()
    {
        var token = _peeked ?? Lex();
        _peeked = null;
        if (token.Type == XQueryLexer.COLON && token is CommonToken colon
            && _last is { } prefix && IsNameToken(prefix) && prefix.StopIndex + 1 == colon.StartIndex
            && !_lastIsLocalPart)
        {
            var local = Lex();
            _peeked = local;
            if (IsNameToken(local) && colon.StopIndex + 1 == local.StartIndex)
                colon.Type = XQueryLexer.QNAME_COLON;
        }
        if (token.Channel == TokenConstants.DefaultChannel)
        {
            // A name directly after a QName's colon, or after the colon of *:, is a local part.
            _lastIsLocalPart = IsNameToken(token) && _last is { } colonBefore
                && colonBefore.StopIndex + 1 == token.StartIndex
                && (colonBefore.Type == XQueryLexer.QNAME_COLON
                    || (colonBefore.Type == XQueryLexer.COLON && _beforeLast is { Type: XQueryLexer.STAR } star
                        && star.StopIndex + 1 == colonBefore.StartIndex));
            _beforeLast = _last;
            _last = token;
        }
        return token;
    }

    private IToken Lex()
    {
        if (_deferredToken != null)
        {
            var deferred = _deferredToken;
            _deferredToken = null;
            return deferred;
        }

        var token = _lexer.NextToken();

        // XPST0003: a NumericLiteral must not be immediately followed by a name with no
        // intervening whitespace or comment. The grammar requires separation between a
        // numeric literal and a following NCName/operator-keyword (e.g. `10mod 3`,
        // `10div 3`, `10idiv 3`). ANTLR has already discarded whitespace, so we detect
        // the violation by token adjacency: the current token starts at exactly the
        // character after the previous numeric literal ends.
        if (_previousToken is { } prev
            && prev.Channel == TokenConstants.DefaultChannel
            && IsNumericLiteral(prev.Type)
            && token.StartIndex == prev.StopIndex + 1
            && StartsWithNameStartChar(token))
        {
            throw new XQueryException("XPST0003",
                $"A numeric literal must be separated by whitespace from the following name '{token.Text}'");
        }

        // XPST0003: in XQuery a '&' in a string literal must begin a predefined entity or a
        // character reference. The lexer accepts any '&' there and this checks it: the predicate
        // that made the lexer refuse it kept every string literal out of the lexer's DFA, so each
        // character was matched by ATN simulation, a third of a stylesheet compile's allocation (#401).
        if (token.Type == XQueryLexer.StringLiteral && !_lexer.AllowRawAmpersand)
        {
            // CommonToken normally extracts Text from the input stream on every read. Cache this
            // one materialization on the token so the AST builder and diagnostics reuse it.
            var text = token.Text;
            if (token is CommonToken common)
                common.Text = text;
            var at = RawAmpersand(text);
            if (at >= 0)
            {
                // The position of the '&' itself, as the lexer reported it when it refused the token.
                var before = text.AsSpan(0, at);
                var newline = before.LastIndexOf('\n');
                var line = token.Line + before.Count('\n');
                var column = newline < 0 ? token.Column + at : at - newline - 1;
                throw new XQueryParseException([new ParseError(
                    $"XPST0003: A '&' in a string literal must begin an entity or character reference: {text[at..Math.Min(text.Length, at + 12)]}",
                    line, column)]);
            }
        }

        if (token.Channel == TokenConstants.DefaultChannel)
            _previousToken = token;

        switch (token.Type)
        {
            case XQueryLexer.LESS_THAN_SLASH:
                // Outside element content, '</' is not a closing tag — split into '<' + '/'.
                // Inside element content (elemDepth > 0), this is a genuine end tag opener.
                if (_elemDepth == 0)
                {
                    // Create a LESS_THAN token for '<' at the original position
                    var factory = _lexer.TokenFactory;
                    var lt = factory.Create(
                        XQueryLexer.LESS_THAN, "<");
                    if (lt is CommonToken ltc)
                    {
                        ltc.Line = token.Line;
                        ltc.Column = token.Column;
                        ltc.StartIndex = token.StartIndex;
                        ltc.StopIndex = token.StartIndex;
                        ltc.TokenIndex = -1;
                    }
                    // Defer a SLASH token for '/' at position + 1
                    var slash = factory.Create(
                        XQueryLexer.SLASH, "/");
                    if (slash is CommonToken slashc)
                    {
                        slashc.Line = token.Line;
                        slashc.Column = token.Column + 1;
                        slashc.StartIndex = token.StartIndex + 1;
                        slashc.StopIndex = token.StartIndex + 1;
                        slashc.TokenIndex = -1;
                    }
                    _deferredToken = slash;
                    return lt;
                }
                break;

            case XQueryLexer.LESS_THAN:
                // If the next character is a name-start char and we're in a position where a
                // direct element constructor is valid, push START_TAG mode.
                // After tokens like ), ], NCName, literals, *, etc. the '<' is a comparison operator.
                if (!XPath && IsNameStartChar(_lexer.InputStream.LA(1)) && !IsOperatorPosition(_lastTokenType))
                {
                    _lexer.PushMode(XQueryLexer.START_TAG);
                    _elemDepth++;
                }
                break;

            case XQueryLexer.START_TAG_CLOSE:
                // The lexer rule already did mode(ELEM_CONTENT), replacing START_TAG.
                // No additional action needed here.
                break;

            case XQueryLexer.START_TAG_EMPTY_CLOSE:
                // Self-closing tag: the lexer did popMode (leaves START_TAG).
                // Decrease depth since no ELEM_CONTENT was entered.
                _elemDepth--;
                break;

            case XQueryLexer.ELEM_CONTENT_OPEN_TAG:
                // Nested element in content: lexer pushed START_TAG.
                _elemDepth++;
                break;

            case XQueryLexer.ELEM_CONTENT_LBRACE:
            case XQueryLexer.STRING_CONSTRUCTOR_INTERPOLATION_OPEN:
            case XQueryLexer.ATTR_DQ_LBRACE:
            case XQueryLexer.ATTR_SQ_LBRACE:
                // An enclosed expression: the lexer rule pushed DEFAULT_MODE; its '}' pops it.
                _braces.Push(true);
                break;

            case XQueryLexer.LBRACE:
                _braces.Push(false);
                break;

            case XQueryLexer.RBRACE:
                if (_braces.TryPop(out var opensMode) && opensMode)
                    _lexer.PopMode();
                break;

            case XQueryLexer.END_TAG_CLOSE:
                // The lexer rule did popMode (pops END_TAG, returning to ELEM_CONTENT).
                // We need one more popMode to leave ELEM_CONTENT and return to the parent mode.
                _lexer.PopMode();
                if (_elemDepth > 0) _elemDepth--;
                break;
        }

        _lastTokenType = token.Type;
        return token;
    }

    /// <summary>
    /// Returns <c>true</c> if the last token type indicates we are in an "operator position"
    /// where <c>&lt;</c> must be a comparison operator, not a direct element constructor.
    /// After these tokens, <c>&lt;</c> cannot start an element constructor per XQuery grammar.
    /// </summary>
    private static bool IsOperatorPosition(int tokenType)
    {
        return tokenType is XQueryLexer.RPAREN
            or XQueryLexer.RBRACKET
            or XQueryLexer.IntegerLiteral
            or XQueryLexer.DecimalLiteral
            or XQueryLexer.DoubleLiteral
            or XQueryLexer.StringLiteral
            or XQueryLexer.NCName
            or XQueryLexer.URIQualifiedName
            or XQueryLexer.DOT
            or XQueryLexer.DOTDOT
            or XQueryLexer.QUESTION;
    }

    /// <summary>
    /// Returns <c>true</c> if the token type is a numeric literal (integer, decimal, or double).
    /// </summary>
    private static bool IsNumericLiteral(int tokenType)
    {
        return tokenType is XQueryLexer.IntegerLiteral
            or XQueryLexer.DecimalLiteral
            or XQueryLexer.DoubleLiteral;
    }

    /// <summary>
    /// Returns <c>true</c> if the token's text begins with an XML NameStartChar — i.e. the
    /// token is an NCName or a keyword (such as <c>mod</c>/<c>div</c>/<c>idiv</c>/<c>eq</c>)
    /// that the lexer spells with letters. Such a token immediately abutting a numeric
    /// literal is the XPST0003 violation we want to reject.
    /// </summary>
    private static bool StartsWithNameStartChar(IToken token)
    {
        var text = token.Text;
        return text.Length > 0 && IsNameStartChar(text[0]);
    }

    /// <summary>
    /// Returns <c>true</c> if the character code point is an XML NameStartChar.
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
}
