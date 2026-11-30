using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// map:merge with duplicates="combine" (xquery#457): the values of a key in the order of the
/// maps, the last key object, and the position of the key's last occurrence.
/// </summary>
public class MapMergeCombineTests
{
    private readonly XQueryFacade _facade = new();

    [Theory]
    // Sequences are joined in order
    [InlineData("string-join(map:merge((map{'a':(1,2)}, map{'a':3}, map{'a':(4,5)}), map{'duplicates':'combine'})?a ! string(.), ',')", "1,2,3,4,5")]
    // An array is one item, and its members stay in it
    [InlineData("string-join(map:merge((map{'a':[1,2]}, map{'a':[3]}), map{'duplicates':'combine'})?a ! string(array:size(.)), ',')", "2,1")]
    // A key that occurs once keeps its value
    [InlineData("string-join(map:merge(map{'a':(1,2)}, map{'duplicates':'combine'})?a ! string(.), ',')", "1,2")]
    [InlineData("string(map:size(map:merge((), map{'duplicates':'combine'})))", "0")]
    // The position of the last occurrence
    [InlineData("string-join(map:keys(map:merge((map{'a':1,'b':2,'c':3}, map{'a':4}, map{'b':5}), map{'duplicates':'combine'})), ',')", "c,a,b")]
    [InlineData("string-join(map:keys(map:merge((map{'a':1,'b':2}, map{'a':3,'b':4}, map{'a':5}), map{'duplicates':'combine'})), ',')", "b,a")]
    // The last key object
    [InlineData("string(map:keys(map:merge((map{1:'x'}, map{xs:double(1):'y'}), map{'duplicates':'combine'})) instance of xs:double)", "true")]
    // The map's own key rules: NaN is one key, a time with a timezone is not one without
    [InlineData("string(map:size(map:merge((map{xs:double('NaN'):1}, map{xs:float('NaN'):2}), map{'duplicates':'combine'})))", "1")]
    [InlineData("string(map:size(map:merge((map{xs:time('10:00:00'):1}, map{xs:time('10:00:00Z'):2}), map{'duplicates':'combine'})))", "2")]
    // The input maps do not change
    [InlineData("let $m := map{'a':(1,2)} let $r := map:merge(($m, $m, map{'a':3}), map{'duplicates':'combine'}) return string-join(($m?a, $r?a) ! string(.), ',')", "1,2,1,2,1,2,3")]
    // An empty value adds no item
    [InlineData("string(count(map:merge((map{'a':()}, map{'a':1}), map{'duplicates':'combine'})?a))", "1")]
    [InlineData("string(count(map:merge((map{'a':1}, map{'a':()}), map{'duplicates':'combine'})?a))", "1")]
    [InlineData("string(count(map:merge((map{'a':()}, map{'a':()}), map{'duplicates':'combine'})?a))", "0")]
    [InlineData("string-join(map:merge((map{'a':1}, map{'a':()}, map{'a':2}), map{'duplicates':'combine'})?a ! string(.), ',')", "1,2")]
    [InlineData("string-join(map:for-each(map:merge((map{'a':()}, map{'a':1}), map{'duplicates':'combine'}), function($k, $v) { string(count($v)) }), ',')", "1")]
    [InlineData("serialize(map:merge((map{'a':()}, map{'a':1}), map{'duplicates':'combine'}), map{'method':'json'})", "{\"a\":1}")]
    [InlineData("string(empty(map:get(map:merge((map{'a':()}, map{'a':()}), map{'duplicates':'combine'}), 'a')))", "true")]
    [InlineData("string(map:contains(map:merge((map{'a':()}, map{'a':()}), map{'duplicates':'combine'}), 'a'))", "true")]
    // Text keys of different types are one key, and no value is lost
    [InlineData("string-join(map:merge((map{xs:anyURI('a'):1}, map{xs:untypedAtomic('a'):2}, map{'a':3}), map{'duplicates':'combine'})?a ! string(.), ',')", "1,2,3")]
    public async Task Combine_joins_the_values_of_a_key(string query, string expected)
        => (await _facade.EvaluateAsync(query)).Should().Be(expected);

    [Theory]
    [InlineData("use-first", "a=1,b=2")]
    [InlineData("use-last", "b=2,a=3")]
    [InlineData("use-any", "b=2,a=3")]
    public async Task The_other_policies_do_not_change(string policy, string expected)
        => (await _facade.EvaluateAsync(
            $"string-join(map:for-each(map:merge((map{{'a':1,'b':2}}, map{{'a':3}}), map{{'duplicates':'{policy}'}}), function($k, $v) {{ $k || '=' || $v }}), ',')"))
            .Should().Be(expected);

    [Fact]
    public async Task Reject_still_raises_its_error()
        => (await _facade.EvaluateAsync(
            "try { string(map:size(map:merge((map{'a':1}, map{'a':2}), map{'duplicates':'reject'}))) } catch * { local-name-from-QName($err:code) }"))
            .Should().Be("FOJS0003");
}
