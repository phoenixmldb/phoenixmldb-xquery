using AwesomeAssertions;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A function that makes nodes needs a node store that builds them, as a node constructor does
/// (<see cref="ConstructorNodeBuilderTests"/>). With none it raises phx:XPDY9004. fn:parse-xml and
/// fn:parse-xml-fragment returned a System.Xml.Linq.XDocument, fn:analyze-string a System.Xml
/// element, and fn:json-to-xml raised FOJS0001, the error for text that is not JSON.
/// </summary>
public class NoNodeStoreTests
{
    private const string NoStore = "a call that makes nodes with no store that builds them raises phx:XPDY9004";
    private const string WithStore = "with a store that builds nodes the call gives an XDM node";

    public static TheoryData<string> Calls() => new()
    {
        "parse-xml('<a/>')",
        "parse-xml-fragment('<a/>')",
        "parse-xml-fragment('')",
        "analyze-string('ab', 'a')",
        "json-to-xml('{\"a\":1}')",
        "json-to-xml('{\"a\":1}', map { 'liberal': false() })",
    };

    private static async Task<List<object?>> RunAsync(QueryEngine engine, string query)
    {
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        using var context = engine.CreateContext();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return items;
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_call_with_no_node_store_raises_XPDY9004(string query)
    {
        var error = await Record.ExceptionAsync(() => RunAsync(new QueryEngine(), query)).ConfigureAwait(true);
        var raised = error.Should().BeOfType<XQueryRuntimeException>(NoStore).Subject;
        raised.ErrorCode.Should().Be("XPDY9004", NoStore);
        raised.ErrorNamespaceUri.Should().Be(PhoenixmlDb.XQuery.Analysis.WellKnownNamespaces.PhxUri, NoStore);
        raised.Message.Should().Contain("requires a node store implementing INodeBuilder, but the host supplied no node store.", NoStore);
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_call_with_a_node_store_gives_a_node(string query)
    {
        var store = new XdmDocumentStore();
        var items = await RunAsync(new QueryEngine(nodeProvider: store, documentResolver: store), query).ConfigureAwait(true);
        items.Should().ContainSingle(WithStore).Which.Should().BeAssignableTo<Xdm.Nodes.XdmNode>(WithStore);
    }
}
