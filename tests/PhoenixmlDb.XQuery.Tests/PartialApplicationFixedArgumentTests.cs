using AwesomeAssertions;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// The fixed arguments of a partial function application are converted to their parameter types
/// when the partially applied function is made (XQuery 3.1 §3.1.5.1), by the static and the dynamic
/// route and for built-in, declared and partially applied targets; the other arguments at each call.
/// They were converted at each call: a fixed argument of the wrong type was an error only when the
/// function was called, and not at all when it was not.
/// </summary>
public class PartialApplicationFixedArgumentTests
{
    private const string AtCreation = "a fixed argument of a partial application is converted when the partial is made";

    private readonly XQueryFacade _facade = new();

    [Theory]
    [InlineData("""count(substring(?, "x"))""")]
    [InlineData("""let $g := substring#2 return count($g(?, "x"))""")]
    [InlineData("""
        declare function local:f($a as xs:integer, $b as xs:string) as xs:string { $b };
        count(local:f(?, 1))
        """)]
    [InlineData("""let $f := substring(?, "x") return try { $f("abc") } catch * { "caught" }""")]
    [InlineData("""count(substring(?, ?)(?, "x"))""")]
    [InlineData("""
        declare variable $p := local:g(?, "x");
        declare function local:g($a as xs:string, $b as xs:integer) as xs:string { $a };
        count($p)
        """)]
    public async Task A_fixed_argument_of_the_wrong_type_is_an_error_when_the_partial_is_made(string query)
    {
        var act = () => _facade.EvaluateAsync(query);

        var error = (await act.Should().ThrowAsync<Exception>(AtCreation)).Which;
        ErrorCodeOf(error).Should().Be("XPTY0004", AtCreation);
    }

    [Theory]
    [InlineData("""substring(?, xs:untypedAtomic("2"))("abc")""", "bc")]
    [InlineData("""substring(?, ?)(?, xs:untypedAtomic("2"))("abc")""", "bc")]
    [InlineData("""let $f := concat(?, 1, ?) return $f("a", "b") || $f("c", "d")""", "a1bc1d")]
    public async Task A_converted_fixed_argument_gives_the_same_value_at_each_call(string query, string expected)
    {
        (await _facade.EvaluateAsync(query)).Should().Be(expected);
    }

    [Fact]
    public async Task An_argument_of_the_call_is_still_converted_at_the_call()
    {
        var act = () => _facade.EvaluateAsync("""string(substring(?, 2)(1))""");

        ErrorCodeOf((await act.Should().ThrowAsync<Exception>()).Which).Should().Be("XPTY0004");
    }

    // A compile error and a run-time error both reach the facade as XQueryRuntimeException; a
    // built-in raises PhoenixmlDb.XQuery.Functions.XQueryException.
    private static string? ErrorCodeOf(Exception error) => error switch
    {
        XQueryRuntimeException runtime => runtime.ErrorCode,
        PhoenixmlDb.XQuery.Functions.XQueryException query => query.ErrorCode,
        _ => null,
    };
}
