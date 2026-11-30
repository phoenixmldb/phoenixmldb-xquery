using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// In XPath 1.0 backwards-compatible mode, only a static function call has the 1.0 argument
/// conversions: not a dynamic call, a partial application or a call that a higher-order function
/// makes (XPath 3.1 §3.1.5.2).
/// </summary>
public sealed class BackwardsCompatibleCallKindTests
{
    [Theory]
    // A static call converts
    [InlineData("substring('abcd', '2')", "bcd")]
    // A dynamic call, the placeholder and the fixed value of a partial application do not
    [InlineData("try { let $f := substring#2 return $f('abcd', '2') } catch * { local-name-from-QName($err:code) }", "XPTY0004")]
    [InlineData("try { substring('abcd', ?)('2') } catch * { local-name-from-QName($err:code) }", "XPTY0004")]
    [InlineData("try { substring(?, '2')('abcd') } catch * { local-name-from-QName($err:code) }", "XPTY0004")]
    [InlineData("try { let $f := substring#2 return $f(?, '2')('abcd') } catch * { local-name-from-QName($err:code) }", "XPTY0004")]
    // A call that a higher-order function makes does not
    [InlineData("try { for-each('2', substring('abcd', ?)) } catch * { local-name-from-QName($err:code) }", "XPTY0004")]
    // A number needs no 1.0 conversion
    [InlineData("let $f := substring#2 return $f('abcd', 2)", "bcd")]
    [InlineData("substring('abcd', ?)(2)", "bcd")]
    public async Task Only_a_static_call_has_the_1_0_conversions(string query, string expected)
    {
        var engine = new PhoenixmlDb.XQuery.Execution.QueryEngine();
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue();
        var context = engine.CreateContext();
        context.BackwardsCompatible = true;
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        items.Select(i => i?.ToString()).Should().Equal(expected);
    }
}
