using AwesomeAssertions;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// Integer arithmetic at the limits of the long range gives the exact xs:integer. Two long literals
/// were folded at compile time with unchecked arithmetic (9223372036854775807 + 1 was
/// -9223372036854775808), the negation of long.MinValue wrapped to itself, also at run time, and
/// long.MinValue idiv or mod -1 raised a .NET exception, not an XQuery error.
/// </summary>
public class IntegerConstantRangeTests
{
    private const string Exact = "integer arithmetic gives the exact integer";

    private readonly XQueryFacade _facade = new();

    [Theory]
    [InlineData("9223372036854775807 + 1", "9223372036854775808")]
    [InlineData("9223372036854775807 * 2", "18446744073709551614")]
    [InlineData("-9223372036854775807 - 2", "-9223372036854775809")]
    [InlineData("-(-9223372036854775807 - 1)", "9223372036854775808")]
    [InlineData("(-9223372036854775807 - 1) idiv -1", "9223372036854775808")]
    [InlineData("(-9223372036854775807 - 1) mod -1", "0")]
    [InlineData("""let $m := xs:integer("-9223372036854775808") return -$m""", "9223372036854775808")]
    [InlineData("""xs:integer("-9223372036854775808") mod -1""", "0")]
    public async Task Integer_arithmetic_at_the_long_limits_is_exact(string query, string expected)
    {
        var act = () => _facade.EvaluateAsync(query);

        (await act.Should().NotThrowAsync(Exact)).Subject.Should().Be(expected, Exact);
    }

    [Fact]
    public void A_constant_sum_in_the_long_range_is_still_folded()
    {
        var root = Compile("1 + 2");

        root.Should().BeOfType<ConstantOperator>().Which.Value.Should().Be(3L);
    }

    [Fact]
    public void A_constant_sum_outside_the_long_range_is_left_to_run_time()
    {
        var root = Compile("9223372036854775807 + 1");

        root.Should().NotBeOfType<ConstantOperator>("a sum outside the long range is not folded");
    }

    private static PhysicalOperator Compile(string query)
    {
        var store = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors));
        return compiled.ExecutionPlan!.Root;
    }
}
