using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// A call of a partial application converts its arguments for its target. It used the built-in with
/// the target's name and the number of placeholders: parse-json('{"a":1}', ?)(map{}) was FOTY0013.
/// </summary>
public class PartialApplicationConversionTests
{
    private readonly XQueryFacade _facade = new();

    [Theory]
    // Another built-in has the name and the number of placeholders
    [InlineData("string(parse-json('{\"a\":1}', ?)(map{})?a)", "1")]
    [InlineData("string-join(array:flatten(array:sort([3, 1], ?)('http://www.w3.org/2005/xpath-functions/collation/codepoint')) ! string(.), ',')", "1,3")]
    // A partial application of a partial application
    [InlineData("let $f := parse-json(?, ?) let $g := $f('{\"a\":1}', ?) return string($g(map{})?a)", "1")]
    [InlineData("let $p := array:sort([1, 3, 2], ?, ?) let $q := $p(?, function($x) { -$x }) return string-join(array:flatten($q('http://www.w3.org/2005/xpath-functions/collation/codepoint')) ! string(.), ',')", "3,2,1")]
    // Function coercion wraps it
    [InlineData("(function($g as function(map(*)) as map(*)) { string($g(map{})?a) })(parse-json('{\"a\":1}', ?))", "1")]
    // The target's conversion atomizes an array
    [InlineData("substring(?, 2)(['abc'])", "bc")]
    [InlineData("let $f := substring(?, ?) return $f(?, 2)(['abc'])", "bc")]
    [InlineData("try { substring(?, 2)(map{}) } catch * { local-name-from-QName($err:code) }", "FOTY0013")]
    // Not changed
    [InlineData("string-join(?, '-')(('a', 'b'))", "a-b")]
    [InlineData("try { string(parse-json('{\"a\":1}', ?)('x')?a) } catch * { local-name-from-QName($err:code) }", "XPTY0004")]
    [InlineData("declare function local:add($a as xs:integer, $b as xs:integer) { $a + $b }; string(local:add(?, 1)(2))", "3")]
    [InlineData("declare function local:add($a as xs:integer, $b as xs:integer) { $a + $b }; try { string(local:add(?, 1)('x')) } catch * { local-name-from-QName($err:code) }", "XPTY0004")]
    public async Task A_partial_application_converts_for_its_target(string query, string expected)
        => (await _facade.EvaluateAsync(query)).Should().Be(expected);
}
