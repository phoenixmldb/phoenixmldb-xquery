using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// <c>rename node</c> of an attribute to a name with a namespace URI and no prefix gives the name a
/// prefix, as a computed attribute constructor does (XQuery 3.1 §3.9.3.2, which XQUF 3.0 §5.4
/// follows for the new name): one the parent binds to that URI, else one that is free on the parent
/// and not taken by another rename of the same query.
/// </summary>
public class RenameAttributePrefixTests
{
    private static readonly string[] TwoNamespaces = ["urn:p", "urn:q"];

    private readonly XQueryFacade _facade = new();

    private Task<string> RenameAsync(string source, string updates)
        => _facade.EvaluateAsync($$"""
            let $r := copy $c := {{source}} modify ({{updates}}) return $c
            return string-join(for $a in $r/@* return prefix-from-QName(node-name($a)) || "=" || namespace-uri($a), " ")
            """);

    [Fact]
    public async Task An_attribute_renamed_into_a_namespace_gets_a_prefix()
    {
        var result = await RenameAsync("""<e a="1"/>""", """rename node $c/@a as QName("urn:x","b")""");

        result.Should().NotStartWith("=", "a renamed attribute in a namespace gets a prefix");
        result.Should().Be("ns0=urn:x");
        (await _facade.EvaluateAsync("""
            serialize(copy $c := <e a="1"/> modify rename node $c/@a as QName("urn:x","b") return $c)
            """)).Should().Be("""<e ns0:b="1" xmlns:ns0="urn:x"/>""");
    }

    [Fact]
    public async Task A_prefix_the_parent_binds_to_another_namespace_is_not_chosen()
    {
        var result = await RenameAsync("""<e xmlns:ns0="urn:other" a="1"/>""", """rename node $c/@a as QName("urn:x","b")""");

        result.Should().NotStartWith("=", "a renamed attribute in a namespace gets a prefix");
        result.Should().NotStartWith("ns0=", "the parent binds ns0 to urn:other");
        result.Should().EndWith("=urn:x");
    }

    [Fact]
    public async Task Two_attributes_renamed_into_two_namespaces_get_two_prefixes()
    {
        var result = await RenameAsync("""<e a="1" b="2"/>""",
            """rename node $c/@a as QName("urn:p","a"), rename node $c/@b as QName("urn:q","b")""");

        var parts = result.Split(' ');
        parts.Should().HaveCount(2);
        parts.Should().NotContain(p => p.StartsWith('='), "a renamed attribute in a namespace gets a prefix");
        parts.Select(p => p.Split('=')[0]).Should().OnlyHaveUniqueItems("two namespaces need two prefixes on one element");
        parts.Select(p => p.Split('=')[1]).Should().BeEquivalentTo(TwoNamespaces);
    }

    [Fact]
    public async Task A_prefix_the_parent_binds_to_the_namespace_is_used()
    {
        var result = await RenameAsync("""<e xmlns:px="urn:x" a="1"/>""", """rename node $c/@a as QName("urn:x","b")""");

        result.Should().NotStartWith("=", "a renamed attribute in a namespace gets a prefix");
        result.Should().Be("px=urn:x");
    }

    [Fact]
    public async Task A_new_name_with_a_prefix_keeps_it()
    {
        var result = await RenameAsync("""<e a="1"/>""", """rename node $c/@a as QName("urn:x","p:b")""");

        result.Should().Be("p=urn:x");
    }
}
