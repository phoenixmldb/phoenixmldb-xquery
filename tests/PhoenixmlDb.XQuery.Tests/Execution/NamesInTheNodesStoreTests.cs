using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The namespace of a node's name, and the namespaces in scope on an element, are read in the
/// node's own store. A name test compared namespace ids by number when the query had no namespace
/// resolver, and the in-scope namespaces of an element of another store were read from the
/// ancestors of the query's store that had the same ids.
/// </summary>
public class NamesInTheNodesStoreTests
{
    private static XdmElement Root(XdmDocumentStore store, XdmDocument document)
        => (XdmElement)store.GetNode(document.DocumentElement!.Value)!;

    private static async Task<string> RunAsync(QueryEngine engine, string query, XdmNode node, string prolog = "")
    {
        var compiled = engine.Compile(prolog + "declare variable $n external; " + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext();
        context.SetExternalVariable("n", node);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return string.Join(" ", items.Select(i => i?.ToString()));
    }

    // An element with attributes in twenty namespaces: each id up to twenty names one of them.
    private static XdmElement ManyNamespaces()
    {
        var store = new XdmDocumentStore();
        var declarations = string.Concat(Enumerable.Range(1, 20).Select(i => $" xmlns:a{i}='urn:a{i}' a{i}:k='{i}'"));
        return Root(store, store.LoadFromString($"<r{declarations}/>", "urn:test:many"));
    }

    [Theory]
    [InlineData("count($n/@q:*)")]
    [InlineData("count($n/@q:k)")]
    [InlineData("count($n/attribute(q:k))")]
    [InlineData("count($n/self::q:*)")]
    public async Task A_name_test_compares_the_namespace_uri_of_a_stored_node(string query)
    {
        var r = ManyNamespaces();

        (await RunAsync(new QueryEngine(), query, r, "declare namespace q = 'urn:q'; ")).Should().Be("0");
    }

    [Fact]
    public async Task A_name_test_still_matches_the_namespace_of_a_stored_node()
    {
        var r = ManyNamespaces();

        (await RunAsync(new QueryEngine(), "string($n/@q:k)", r, "declare namespace q = 'urn:a7'; ")).Should().Be("7");
    }

    // Both stores number their nodes the same way: the parent id of the foreign e names y.
    private static (XdmDocumentStore Query, XdmElement Foreign) Stores()
    {
        var query = new XdmDocumentStore();
        query.LoadFromString("<y xmlns:a='urn:qa'><z/></y>", "urn:test:query");
        var foreign = new XdmDocumentStore();
        var r = Root(foreign, foreign.LoadFromString("<r xmlns:b='urn:fb'><e/></r>", "urn:test:foreign"));
        return (query, (XdmElement)foreign.GetNode(r.Children[0])!);
    }

    [Theory]
    [InlineData("string-join(sort(in-scope-prefixes($n)), ' ')", "b xml")]
    [InlineData("string(namespace-uri-for-prefix('b', $n))", "urn:fb")]
    [InlineData("string-join(sort(map:keys(in-scope-namespaces($n))), ' ')", "b xml")]
    [InlineData("string(namespace-uri-from-QName(resolve-QName('b:x', $n)))", "urn:fb")]
    public async Task The_namespaces_in_scope_on_an_element_of_another_store_are_its_own(string query, string expected)
    {
        var (store, e) = Stores();

        (await RunAsync(new QueryEngine(nodeProvider: store, documentResolver: store), query, e)).Should().Be(expected);
    }
}
