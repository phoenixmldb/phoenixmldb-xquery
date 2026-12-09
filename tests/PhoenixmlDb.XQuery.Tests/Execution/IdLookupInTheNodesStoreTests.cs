using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// fn:id and fn:element-with-id search the tree of the given node in the node's own store. They
/// searched the query's store: a node of another store found the tree of the query's store that
/// had the same ids, and with no store for the query a node of a store had no document (FODC0001).
/// </summary>
public class IdLookupInTheNodesStoreTests
{
    // Both stores number their nodes the same way, so the ids of one tree name nodes of the other.
    private static (XdmDocumentStore Query, XdmElement Foreign) Stores()
    {
        var query = new XdmDocumentStore();
        query.LoadFromString("<y><z xml:id='a'/></y>", "urn:test:query");
        var foreign = new XdmDocumentStore();
        var document = foreign.LoadFromString("<r><e xml:id='a'/></r>", "urn:test:foreign");
        return (query, (XdmElement)foreign.GetNode(document.DocumentElement!.Value)!);
    }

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

    [Theory]
    [InlineData("string-join(id('a', $n) ! name(), ' ')")]
    [InlineData("string-join($n/id('a') ! name(), ' ')")]
    [InlineData("string-join(element-with-id('a', $n) ! name(), ' ')")]
    [InlineData("string-join($n/element-with-id('a') ! name(), ' ')")]
    public async Task A_node_of_another_store_is_searched_in_its_own_tree(string query)
    {
        var (store, foreign) = Stores();

        (await RunAsync(new QueryEngine(nodeProvider: store, documentResolver: store), query, foreign)).Should().Be("e");
    }

    [Theory]
    [InlineData("string-join(id('a', $n) ! name(), ' ')")]
    [InlineData("string-join(element-with-id('a', $n) ! name(), ' ')")]
    public async Task A_node_of_a_store_is_searched_when_the_query_has_no_store(string query)
    {
        var (_, foreign) = Stores();

        (await RunAsync(new QueryEngine(), query, foreign)).Should().Be("e");
    }

    [Fact]
    public async Task An_id_argument_node_of_another_store_gives_its_own_text()
    {
        var (store, foreign) = Stores();
        var other = new XdmDocumentStore();
        var idText = other.LoadFromString("<v>a</v>", "urn:test:ids");
        var v = (XdmElement)other.GetNode(idText.DocumentElement!.Value)!;
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile("declare variable $n external; declare variable $v external; string-join(id($v, $n) ! name(), ' ')");
        compiled.Success.Should().BeTrue();
        using var context = engine.CreateContext();
        context.SetExternalVariable("n", foreign);
        context.SetExternalVariable("v", v);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);

        string.Join(" ", items.Select(i => i?.ToString())).Should().Be("e");
    }
}
