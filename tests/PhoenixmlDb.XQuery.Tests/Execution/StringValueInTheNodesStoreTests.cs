using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The string value of an element or a document that has to be computed from its text nodes is
/// computed in the node's own store. It was computed in the query's store, which has other nodes
/// under the same ids, and with no store for the query it was empty.
/// </summary>
public class StringValueInTheNodesStoreTests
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

    [Theory]
    [InlineData(true, "string($n)")]
    [InlineData(true, "string($n/..)")]
    [InlineData(true, "string(data($n) = 'ab')")]
    [InlineData(false, "string($n)")]
    [InlineData(false, "string($n/..)")]
    public async Task The_text_of_a_node_of_another_store_is_its_own(bool queryStore, string query)
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<q><s>other</s><t>text</t></q>");
        var foreign = new XdmDocumentStore();
        var document = foreign.LoadFromString("<r><x>a</x><y>b</y></r>");
        var r = (XdmElement)foreign.GetNode(document.DocumentElement!.Value)!;
        var engine = queryStore ? new QueryEngine(nodeProvider: store, documentResolver: store) : new QueryEngine();

        (await RunAsync(engine, query, r)).Should().Be(query.StartsWith("string(data", StringComparison.Ordinal) ? "true" : "ab");
    }
}
