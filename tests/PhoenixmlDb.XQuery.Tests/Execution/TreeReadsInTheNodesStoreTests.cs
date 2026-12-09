using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// fn:root, fn:base-uri and fn:xml-to-json read the tree of a node of another store in that
/// store. They read it in the query's store, which has other nodes under the same ids, or not at
/// all when the query had no node provider.
/// </summary>
public class TreeReadsInTheNodesStoreTests
{
    private static async Task<string> RunAsync(QueryEngine engine, string query, XdmNode node)
    {
        var compiled = engine.Compile("declare variable $n external; " + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext();
        context.SetExternalVariable("n", node);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return string.Join(" ", items.Select(i => i?.ToString()));
    }

    // The query's store has a tree with the same ids, other names, another base and no JSON.
    private static QueryEngine Engine(bool queryStore)
    {
        if (!queryStore)
            return new QueryEngine();
        var store = new XdmDocumentStore();
        store.LoadFromString("<q xml:base='http://q.example/'><s><t/></s></q>", "http://q.example/doc.xml");
        return new QueryEngine(nodeProvider: store, documentResolver: store);
    }

    private static XdmElement Child(string xml, string uri)
    {
        var store = new XdmDocumentStore();
        var document = store.LoadFromString(xml, uri);
        var root = (XdmElement)store.GetNode(document.DocumentElement!.Value)!;
        return (XdmElement)store.GetNode(root.Children[0])!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_root_of_a_node_of_another_store_is_its_own(bool queryStore)
    {
        var e = Child("<r><e/></r>", "urn:test:root");

        (await RunAsync(Engine(queryStore), "name(root($n)/*)", e)).Should().Be("r");
    }

    [Theory]
    [InlineData(true, "string(base-uri($n))")]
    [InlineData(true, "string($n/base-uri())")]
    [InlineData(false, "string(base-uri($n))")]
    public async Task The_base_uri_of_a_node_of_another_store_comes_from_its_own_ancestors(bool queryStore, string query)
    {
        var e = Child("<r xml:base='http://r.example/dir/'><e/></r>", "http://r.example/doc.xml");

        (await RunAsync(Engine(queryStore), query, e)).Should().Be("http://r.example/dir/");
    }

    [Fact]
    public async Task Xml_to_json_with_options_reads_a_node_of_another_store_in_its_own_tree()
    {
        var store = new XdmDocumentStore();
        var document = store.LoadFromString(
            "<map xmlns='http://www.w3.org/2005/xpath-functions'><string key='k'>v</string></map>", "urn:test:json");

        (await RunAsync(Engine(true), "xml-to-json($n, map{'indent': false()})", document)).Should().Be("{\"k\":\"v\"}");
    }
}
