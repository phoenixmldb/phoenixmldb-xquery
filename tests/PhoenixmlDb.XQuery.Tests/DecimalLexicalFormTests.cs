using AwesomeAssertions;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// A string is an xs:decimal only in the XSD lexical form: an optional sign, digits and one decimal point,
/// with surrounding whitespace (XSD 1.1 §3.3.3; XPath 3.1 §19.2). The cast and the xs:decimal constructor
/// also took a group separator and a trailing sign, so "1,000" became 1000 and "5-" became -5.
/// </summary>
public class DecimalLexicalFormTests
{
    // The result as its string value, or "CODE=<code>" for an error, static or dynamic.
    private static async Task<string> Eval(string query)
    {
        var store = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile(query);
        if (!compiled.Success)
        {
            var errors = string.Join("; ", compiled.Errors);
            return "CODE=" + (errors.Contains("FORG0001", StringComparison.Ordinal) ? "FORG0001" : errors);
        }
        try
        {
            var items = new List<object?>();
            await foreach (var i in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext()))
                items.Add(i);
            return string.Join(",", items.Select(i => i?.ToString() ?? ""));
        }
        catch (Exception e) when (e is XQueryRuntimeException or PhoenixmlDb.XQuery.Functions.XQueryException)
        {
            return "CODE=" + (e is XQueryRuntimeException r ? r.ErrorCode : ((PhoenixmlDb.XQuery.Functions.XQueryException)e).ErrorCode);
        }
    }

    [Fact]
    public async Task A_group_separator_is_not_a_decimal_for_the_constructor()
        => (await Eval("xs:decimal('1,000')")).Should().Be("CODE=FORG0001");

    [Fact]
    public async Task A_group_separator_is_not_a_decimal_for_the_cast()
        => (await Eval("xs:untypedAtomic('1,000') cast as xs:decimal")).Should().Be("CODE=FORG0001");

    [Fact]
    public async Task A_trailing_sign_is_not_a_decimal_for_the_constructor()
        => (await Eval("xs:decimal('5-')")).Should().Be("CODE=FORG0001");

    [Fact]
    public async Task A_trailing_sign_is_not_a_decimal_for_the_cast()
        => (await Eval("xs:untypedAtomic('5-') cast as xs:decimal")).Should().Be("CODE=FORG0001");

    // ---- Unchanged ----

    [Fact]
    public async Task Parentheses_are_not_a_decimal_for_the_constructor()
        => (await Eval("xs:decimal('(5)')")).Should().Be("CODE=FORG0001");

    [Fact]
    public async Task Parentheses_are_not_a_decimal_for_the_cast()
        => (await Eval("xs:untypedAtomic('(5)') cast as xs:decimal")).Should().Be("CODE=FORG0001");

    [Theory]
    [InlineData("+5", "5")]
    [InlineData(" 5 ", "5")]
    [InlineData(".5", "0.5")]
    [InlineData("5.", "5")]
    [InlineData("-0.0", "0")]
    public async Task The_decimal_lexical_form_is_a_decimal(string text, string expected)
    {
        (await Eval($"string(xs:decimal('{text}'))")).Should().Be(expected);
        (await Eval($"string(xs:untypedAtomic('{text}') cast as xs:decimal)")).Should().Be(expected);
    }
}
