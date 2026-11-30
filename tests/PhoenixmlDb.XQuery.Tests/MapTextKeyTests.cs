using AwesomeAssertions;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Functions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// op:same-key: an xs:string, xs:anyURI or xs:untypedAtomic key equals another one with the same
/// text. xs:anyURI and xs:untypedAtomic did not equal each other, but both equal xs:string.
/// </summary>
public class MapTextKeyTests
{
    private static object[] Keys(string text)
        => [text, new XsTypedString(text, "NCName"), new XsAnyUri(text), new XsUntypedAtomic(text)];

    [Fact]
    public void Text_keys_of_every_type_are_equal_and_have_one_hash_code()
    {
        var comparer = XdmMapKeyComparer.Instance;
        foreach (var x in Keys("a"))
        {
            foreach (var y in Keys("a"))
            {
                comparer.Equals(x, y).Should().BeTrue($"{x.GetType().Name} and {y.GetType().Name}");
                comparer.GetHashCode(x).Should().Be(comparer.GetHashCode(y));
            }
            foreach (var other in Keys("b"))
                comparer.Equals(x, other).Should().BeFalse($"{x.GetType().Name} and {other.GetType().Name}");
        }
    }

    /// <summary>
    /// A stored xs:string subtype is not here: a map with another comparer finds it only by a key
    /// of the same type.
    /// </summary>
    [Fact]
    public void A_map_with_another_comparer_finds_and_removes_a_string_URI_or_untyped_key()
    {
        foreach (var stored in new object[] { "a", new XsAnyUri("a"), new XsUntypedAtomic("a") })
        {
            foreach (var key in Keys("a"))
            {
                var map = new Dictionary<object, object?> { [stored] = 1 };
                var reason = $"{key.GetType().Name} in a map with {stored.GetType().Name}";
                MapKeyHelper.ContainsKey(map, key).Should().BeTrue(reason);
                MapKeyHelper.TryGetValue(map, key, out var value).Should().BeTrue(reason);
                value.Should().Be(1);
                MapKeyHelper.RemoveByKey(map, key).Should().BeTrue(reason);
                map.Should().BeEmpty();
            }
            foreach (var other in Keys("b"))
                MapKeyHelper.ContainsKey(new Dictionary<object, object?> { [stored] = 1 }, other).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("string(map:size(map:merge((map{xs:anyURI('a'):1}, map{xs:untypedAtomic('a'):2}))))", "1")]
    [InlineData("string(map:size(map:merge((map{xs:untypedAtomic('a'):1}, map{xs:anyURI('a'):2}))))", "1")]
    [InlineData("string(map{xs:anyURI('a'):1}(xs:untypedAtomic('a')))", "1")]
    [InlineData("string(map{xs:untypedAtomic('a'):1}(xs:anyURI('a')))", "1")]
    [InlineData("string(map:contains(map{xs:untypedAtomic('a'):1}, xs:anyURI('a')))", "true")]
    [InlineData("string(map:size(map:remove(map{xs:anyURI('a'):1}, xs:untypedAtomic('a'))))", "0")]
    [InlineData("string(map:size(map:put(map{xs:anyURI('a'):1}, xs:untypedAtomic('a'), 2)))", "1")]
    [InlineData("string(map{xs:NCName('a'):1}(xs:untypedAtomic('a')))", "1")]
    [InlineData("string(atomic-equal(xs:anyURI('a'), xs:untypedAtomic('a')))", "true")]
    [InlineData("string(map:size(map:merge((map{xs:anyURI('a'):1}, map{xs:untypedAtomic('b'):2}))))", "2")]
    [InlineData("try { string(map:size(map{xs:anyURI('a'):1, xs:untypedAtomic('a'):2})) } catch * { local-name-from-QName($err:code) }", "XQDY0137")]
    [InlineData("try { string(map:size(map:merge((map{xs:anyURI('a'):1}, map{xs:untypedAtomic('a'):2}), map{'duplicates':'reject'}))) } catch * { local-name-from-QName($err:code) }", "FOJS0003")]
    public async Task A_map_has_one_key_for_one_text(string query, string expected)
        => (await new XQueryFacade().EvaluateAsync(query)).Should().Be(expected);
}
