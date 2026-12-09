using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The text of a copy that a copy modify expression returned, after a later update changes it in the
/// query's store. The copies read their text from the lists of the store the modify clause ran in,
/// which no later update changes: a copy kept its old text, and each copy kept that whole store.
/// </summary>
public class CopyResultTextTests
{
    private const string Uri = "urn:test:copy-text";
    private const string C = "declare variable $c external; ";
    private const string A = "declare variable $a external; ";

    private static XdmDocumentStore Stored()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a>y</a></r>", Uri);
        return store;
    }

    // Runs a query, and returns its items as they are (a node's text is not read) or its error code.
    private static async Task<(List<object?> Items, string? Error)> Run(QueryEngine engine, string query,
        params (string Name, object? Value)[] variables)
    {
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        foreach (var (name, value) in variables)
            context.SetExternalVariable(name, value);
        var items = new List<object?>();
        try
        {
            await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
                items.Add(item);
        }
#pragma warning disable CA1031 // the test records any error by its code
        catch (Exception e)
#pragma warning restore CA1031
        {
            return (items, e is XQueryRuntimeException q ? q.ErrorCode : e.GetType().Name);
        }
        return (items, null);
    }

    private static async Task<XdmElement> Copy(QueryEngine engine, string query, params (string Name, object? Value)[] variables)
    {
        var (items, error) = await Run(engine, query, variables);
        error.Should().BeNull();
        return items.Should().ContainSingle().Which.Should().BeOfType<XdmElement>().Subject;
    }

    private const string CopyOfR = $"copy $x := doc('{Uri}')/r modify () return $x";

    // G1: after an insert into the copy, the object the query returned and the store's current
    // object both read the current text.
    [Fact]
    public async Task A_copy_reads_its_text_after_a_later_insert()
    {
        var store = Stored();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var c = await Copy(engine, CopyOfR);
        var (_, error) = await Run(engine, C + "insert node <z>Q</z> into $c", ("c", c));
        var current = store.GetNode(c.Id)!;
        $"{error ?? "ok"}|{c.StringValue}|{current.StringValue}".Should().Be("ok|yQ|yQ");
    }

    // G2: a deleted child keeps its text, also after a new node is made in the store; the copy reads
    // its text without it.
    [Fact]
    public async Task A_deleted_child_of_a_copy_keeps_its_text_and_the_copy_reads_without_it()
    {
        var store = Stored();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var c = await Copy(engine, CopyOfR);
        var a = store.GetNode(c.Children[0])!;
        var (_, deleted) = await Run(engine, A + "delete node $a", ("a", a));
        var (_, inserted) = await Run(engine, C + "insert node <n>stranger</n> into $c", ("c", store.GetNode(c.Id)));
        var current = store.GetNode(c.Id)!;
        $"{deleted ?? "ok"}|{inserted ?? "ok"}|{a.StringValue}|{current.StringValue}".Should().Be("ok|ok|y|stranger");
    }

    // A deleted node keeps its subtree, and its text is the current text of that subtree: when a later
    // update deletes the subtree's only child, the text is "". The old text is the text the copy kept.
    [Fact]
    public async Task A_deleted_node_does_not_read_a_child_deleted_after_it()
    {
        var store = Stored();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var c = await Copy(engine, CopyOfR);
        var a = (XdmElement)store.GetNode(c.Children[0])!;
        var y = store.GetNode(a.Children[0])!;
        var (_, first) = await Run(engine, A + "delete node $a", ("a", a));
        var (_, second) = await Run(engine, A + "delete node $a", ("a", y));
        $"{first ?? "ok"}|{second ?? "ok"}|[{a.StringValue}]".Should().Be("ok|ok|[]");
    }

    // The modify clause's change is in the copy, read in the query and after it.
    [Fact]
    public async Task The_modify_clause_s_change_is_the_copy_s_text()
    {
        var store = Stored();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var (items, error) = await Run(engine,
            $"let $c := copy $x := doc('{Uri}')/r modify replace value of node $x/a with 'm' return $x return ($c, string($c))");
        $"{error ?? "ok"}|{items[1]}|{((XdmNode)items[0]!).StringValue}".Should().Be("ok|m|m");
    }

    // No store of the query builds nodes: a later update cannot reach the copy (the copy is in no
    // store, and the query's store cannot be updated), and the copy keeps its text.
    [Fact]
    public async Task A_copy_of_a_query_with_no_builder_cannot_be_updated_later()
    {
        var store = new XdmDocumentStore();
        var doc = store.LoadFromString("<r><a>y</a></r>", Uri);
        var root = store.GetNode(doc.DocumentElement!.Value)!;
        var engine = new QueryEngine(nodeProvider: new ReadOnlyNodes(store));
        var c = await Copy(engine, "declare variable $r external; copy $x := $r modify () return $x", ("r", root));
        var (_, error) = await Run(engine, C + "rename node $c as 'n'", ("c", c));
        $"{error ?? "ok"}|{c.LocalName}|{c.StringValue}".Should().Be("XUDY9001|r|y");
    }

    // After the query, the store the modify clause ran in holds no nodes: the copies' text is read
    // in the query's store, and that store only kept them in memory.
    [Fact]
    public async Task The_store_of_the_modify_clause_is_emptied_after_the_query()
    {
        var store = Stored();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var c = await Copy(engine, CopyOfR);
        var copyStore = c.StringValueResolver!.Target.Should().BeOfType<InMemoryUpdatableNodeStore>().Subject;
        $"{copyStore.AllNodes.Count()}|{c.StringValue}".Should().Be("0|y");
    }

    private sealed class ReadOnlyNodes(XdmDocumentStore store) : INodeProvider
    {
        public XdmNode? GetNode(NodeId nodeId) => store.GetNode(nodeId);
    }
}
