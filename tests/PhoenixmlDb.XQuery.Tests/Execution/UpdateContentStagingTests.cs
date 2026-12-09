using System.Text;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The content of a query's insert or replace node for a target in an <see cref="XdmDocumentStore"/> is
/// copied into a new store of that update, and imported into the target's store when the list is
/// applied. It was copied into the query's store when the update was evaluated: a list that was then
/// refused left the copies there, registered with no parent, one set more for each refused run.
/// </summary>
public class UpdateContentStagingTests
{
    private const string Uri = "urn:test:staging";
    private const int Repeats = 5;

    private static async Task<string> Run(QueryEngine engine, QueryExecutionContext context, string query,
        params (string Name, object? Value)[] variables)
    {
        context.ResetForReuse();
        var compiled = engine.Compile(query);
        if (!compiled.Success)
            return "compile " + string.Join("; ", compiled.Errors.Select(e => e.Message));
        foreach (var (name, value) in variables)
            context.SetExternalVariable(name, value);
        var items = new List<string>();
        try
        {
            await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
                items.Add(item?.ToString() ?? "()");
        }
#pragma warning disable CA1031 // the test records any error by its code
        catch (Exception e)
#pragma warning restore CA1031
        {
            return "error " + (e is XQueryRuntimeException q ? q.ErrorCode : e.GetType().Name);
        }
        return string.Join(",", items);
    }

    private const string View = $"string-join(doc('{Uri}')//node() ! (if (. instance of element()) then local-name() else string()), '|')";

    // Five refused runs in one reused context on one store, then the same insert with no rename. The
    // record is in the message of a failing assertion.
    [Fact]
    public async Task A_refused_list_leaves_no_copy_in_the_query_s_store()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a>y</a></r>", Uri);
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var context = engine.CreateContext();
        const string refused = $"insert node doc('{Uri}')/r/a into doc('{Uri}')/r, "
            + $"rename node doc('{Uri}')/r/a as 'b', rename node doc('{Uri}')/r/a as 'c'";

        var before = await Run(engine, context, View);
        var nodes0 = store.NodeCount;
        var record = new StringBuilder();
        var expected = new StringBuilder();
        for (var i = 1; i <= Repeats; i++)
        {
            var outcome = await Run(engine, context, refused);
            var seen = await Run(engine, context, View);
            record.Append($"#{i} {outcome} nodes+{store.NodeCount - nodes0} view={seen}\n");
            expected.Append($"#{i} error XUDY0015 nodes+0 view={before}\n");
        }
        // Last: after it, r/a is two nodes.
        var nodes1 = store.NodeCount;
        var control = await Run(engine, context, $"insert node doc('{Uri}')/r/a into doc('{Uri}')/r");
        var seenControl = await Run(engine, context, View);
        record.Append($"control [{control}] nodes+{store.NodeCount - nodes1} view={seenControl}\n");
        expected.Append($"control [] nodes+2 view={before}|a|y\n");

        record.ToString().Should().Be(expected.ToString(), "the record was:\n{0}", record);
    }

    // The same with a query whose store does not build nodes: the content had a store of its update
    // already, and the target's store is unchanged by refused runs.
    [Fact]
    public async Task A_refused_list_of_a_query_with_no_builder_leaves_the_target_as_it_was()
    {
        var store = new XdmDocumentStore();
        var doc = store.LoadFromString("<r><a>y</a></r>", Uri);
        var r = (XdmElement)store.GetNode(doc.DocumentElement!.Value)!;
        var a = store.GetNode(r.Children[0])!;
        var engine = new QueryEngine(nodeProvider: new ReadOnlyNodes(store));
        var context = engine.CreateContext();
        context.NodeStore.Should().NotBeAssignableTo<INodeBuilder>();
        const string prolog = "declare variable $t external; declare variable $a external; ";

        var nodes0 = store.NodeCount;
        var record = new StringBuilder();
        var expected = new StringBuilder();
        for (var i = 1; i <= Repeats; i++)
        {
            var outcome = await Run(engine, context, prolog + "insert node $a into $t, rename node $a as 'b', rename node $a as 'c'",
                ("t", r), ("a", a));
            record.Append($"#{i} {outcome} nodes+{store.NodeCount - nodes0}\n");
            expected.Append($"#{i} error XUDY0015 nodes+0\n");
        }
        var nodes1 = store.NodeCount;
        var control = await Run(engine, context, prolog + "insert node $a into $t", ("t", r), ("a", a));
        record.Append($"control [{control}] nodes+{store.NodeCount - nodes1}\n");
        expected.Append("control [] nodes+2\n");

        record.ToString().Should().Be(expected.ToString(), "the record was:\n{0}", record);
    }

    private const string Content = "<p:e xmlns:p='urn:p' p:k='1'><f>1</f><g>2</g></p:e>";
    private const string Read = $"let $e := doc('{Uri}')/r/*:e return string-join((namespace-uri($e), "
        + "namespace-uri($e/@*), string($e/@*), string-join($e/* ! local-name(), ','), string($e), "
        + "string-join(doc('" + Uri + "')/r/* ! local-name(), ',')), '|')";

    // A successful insert: names, namespaces, values and order as the query made them.
    [Fact]
    public async Task An_applied_insert_has_the_content_as_made()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a>y</a></r>", Uri);
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var context = engine.CreateContext();
        (await Run(engine, context, $"insert node {Content} into doc('{Uri}')/r")).Should().Be("");
        (await Run(engine, context, Read)).Should().Be("urn:p|urn:p|1|f,g|12|a,e");
    }

    // A successful replace node: the same.
    [Fact]
    public async Task An_applied_replace_has_the_content_as_made()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a>y</a><b/></r>", Uri);
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var context = engine.CreateContext();
        (await Run(engine, context, $"replace node doc('{Uri}')/r/a with {Content}")).Should().Be("");
        (await Run(engine, context, Read)).Should().Be("urn:p|urn:p|1|f,g|12|e,b");
    }

    // B1: a copy modify result of a query with no builder (no store; ids of the copy store, from
    // 1 000 000 000) and a node of the provider with the same id are two nodes, in one order each time.
    [Fact]
    public async Task A_copy_of_a_query_with_no_builder_and_a_provider_node_with_its_id_are_two_nodes()
    {
        var e = new XdmElement
        {
            Id = new NodeId(1_000_000_000), Document = new DocumentId(1), Namespace = NamespaceId.None, LocalName = "e",
            Attributes = [], Children = [], NamespaceDeclarations = [],
        };
        var engine = new QueryEngine(nodeProvider: new OneNode(e));
        var context = engine.CreateContext();
        context.NodeStore.Should().NotBeAssignableTo<INodeBuilder>();
        const string query = "declare variable $e external; "
            + "let $c := copy $x := $e modify () return $x "
            + "return string-join((string($c is $e), string(count(($c, $e) | ())), string($c << $e), string($e << $c), "
            + "string(($c, $e)[1] is (($c, $e) | ())[1])), ',')";
        var first = await Run(engine, context, query, ("e", e));
        var second = await Run(engine, context, query, ("e", e));
        first.Should().StartWith("false,2,");
        first.Should().MatchRegex("^false,2,(true,false|false,true),(true|false)$");
        second.Should().Be(first);
    }

    private sealed class ReadOnlyNodes(XdmDocumentStore store) : INodeProvider
    {
        public XdmNode? GetNode(NodeId nodeId) => store.GetNode(nodeId);
    }

    private sealed class OneNode(XdmNode node) : INodeProvider
    {
        public XdmNode? GetNode(NodeId nodeId) => nodeId == node.Id ? node : null;
    }
}
