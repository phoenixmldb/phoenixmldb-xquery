using System.Numerics;
using AwesomeAssertions;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// <c>idiv</c> gives the xs:integer the quotient truncates to (F&amp;O 3.1 §4.2.5), also when that
/// integer is outside the long range: xs:integer here is not limited to it. A long or decimal
/// operand and a double operand both gave FOAR0002 for such a result.
/// </summary>
public class IntegerDivideRangeTests
{
    private const string ResultIsAnInteger = "an integer division whose result is an xs:integer gives that integer";

    private readonly XQueryFacade _facade = new();

    [Fact]
    public async Task The_smallest_long_divided_by_minus_one_is_an_integer()
    {
        var act = () => _facade.EvaluateAsync("""
            let $r := xs:integer("-9223372036854775808") idiv -1
            return string($r instance of xs:integer) || "|" || string($r)
            """);

        var result = (await act.Should().NotThrowAsync(ResultIsAnInteger)).Subject;
        result.Should().StartWith("true|", "the result of idiv is an xs:integer");
        result.Should().Be("true|9223372036854775808");
    }

    [Fact]
    public async Task A_decimal_quotient_outside_the_long_range_is_an_integer()
    {
        var act = () => _facade.EvaluateAsync("string(100000000000000000000.0 idiv 1)");

        (await act.Should().NotThrowAsync(ResultIsAnInteger)).Subject.Should().Be("100000000000000000000");
    }

    [Fact]
    public async Task A_double_quotient_outside_the_long_range_is_an_integer()
    {
        var act = () => _facade.EvaluateAsync("string(1e20 idiv 1.0e0)");

        (await act.Should().NotThrowAsync(ResultIsAnInteger)).Subject.Should().Be("100000000000000000000");
    }

    [Fact]
    public async Task The_smallest_long_divided_by_one_is_unchanged()
    {
        (await _facade.EvaluateAsync("""string(xs:integer("-9223372036854775808") idiv 1)"""))
            .Should().Be("-9223372036854775808");
    }

    private static async Task<List<object?>> ItemsAsync(string query)
    {
        var env = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: env, documentResolver: env);
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(query);
        using var ctx = engine.CreateContext();
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(ctx)) items.Add(item);
        return items;
    }

    // The .NET type a host receives is the point: numerically, BigInteger(3) equals 3, so a
    // string or an XQuery value comparison cannot see the difference. count() keeps the operands
    // out of compile-time folding, which already gave a long.
    [Theory]
    [InlineData("count((1, 2, 3, 4, 5, 6, 7)) idiv 2", 3L)]
    [InlineData("-count((1, 2, 3, 4, 5, 6, 7)) idiv 2", -3L)]
    [InlineData("""xs:decimal("7.5") idiv count((1, 2))""", 3L)]
    [InlineData("1e3 idiv 1.0e0", 1000L)]
    [InlineData("""xs:integer("99999999999999999999") mod 7""", 1L)]
    public async Task An_integer_result_in_the_long_range_is_a_long(string query, long expected)
    {
        var items = await ItemsAsync(query);

        items.Should().ContainSingle().Which.Should().BeOfType<long>(query).Which.Should().Be(expected);
    }

    [Fact]
    public async Task An_integer_result_outside_the_long_range_stays_a_BigInteger()
    {
        var items = await ItemsAsync("""xs:integer("-9223372036854775808") idiv -1""");

        items.Should().ContainSingle().Which.Should().BeOfType<BigInteger>()
            .Which.Should().Be(BigInteger.Parse("9223372036854775808", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("""xs:double("NaN") idiv 1""", "FOAR0002")]
    [InlineData("""1 idiv xs:double("NaN")""", "FOAR0002")]
    [InlineData("1 idiv 0", "FOAR0001")]
    [InlineData("1.5 idiv 0.0", "FOAR0001")]
    public async Task NaN_and_a_zero_divisor_are_still_errors(string query, string code)
    {
        var act = () => _facade.EvaluateAsync(query);

        (await act.Should().ThrowAsync<XQueryRuntimeException>()).Which.ErrorCode.Should().Be(code);
    }
}
