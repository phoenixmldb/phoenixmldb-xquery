using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Functions;

/// <summary>
/// fn:innermost and fn:outermost over nodes of two stores. Two stores give the same node ids,
/// and the ancestor test compared ids: a node of one store whose parent had the id of a node of
/// the other store was taken for that node's descendant. outermost((r of A, x of B)) dropped x,
/// and innermost dropped r, although neither node is an ancestor of the other.
/// </summary>
public class InnermostOutermostAcrossStoresTests
{
    private readonly XdmDocumentStore _storeA = new();
    private readonly XdmDocumentStore _storeB = new();
    private readonly XdmNode _rA, _xA, _rB, _xB;

    public InnermostOutermostAcrossStoresTests()
    {
        var docA = _storeA.LoadFromString("<r><x>a</x></r>", "urn:test:a");
        var docB = _storeB.LoadFromString("<r><x>b</x></r>", "urn:test:b");
        _rA = Element(_storeA, docA.DocumentElement!.Value);
        _xA = Element(_storeA, ((XdmElement)_rA).Children[0]);
        _rB = Element(_storeB, docB.DocumentElement!.Value);
        _xB = Element(_storeB, ((XdmElement)_rB).Children[0]);
    }

    private static XdmNode Element(XdmDocumentStore store, NodeId id) => store.GetNode(id)!;

    private async Task<string> RunAsync(string function, params XdmNode[] nodes)
    {
        var engine = new QueryEngine(nodeProvider: _storeA, documentResolver: _storeA);
        var compiled = engine.Compile($"declare variable $nodes external; {function}($nodes) ! (name() || '=' || string())");
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        context.SetExternalVariable("nodes", nodes.Cast<object?>().ToArray());
        var items = new List<string>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item?.ToString() ?? "");
        return string.Join(",", items);
    }

    [Fact]
    public void The_two_stores_give_the_same_ids()
    {
        _rA.Id.Should().Be(_rB.Id);
        _xB.Parent.Should().Be(_rA.Id);
    }

    [Fact]
    public async Task A_node_whose_parent_has_the_id_of_a_node_of_another_store_is_kept()
    {
        (await RunAsync("outermost", _rA, _xB)).Should().Be("r=a,x=b");
        (await RunAsync("innermost", _rA, _xB)).Should().Be("r=a,x=b");
        (await RunAsync("outermost", _xB, _rA)).Should().Be("r=a,x=b");
        (await RunAsync("innermost", _xB, _rA)).Should().Be("r=a,x=b");
    }

    [Fact]
    public async Task An_ancestor_in_the_same_store_still_counts()
    {
        (await RunAsync("outermost", _rA, _xA, _xB)).Should().Be("r=a,x=b");
        (await RunAsync("innermost", _rA, _xA, _xB)).Should().Be("x=a,x=b");
        (await RunAsync("outermost", _rA, _xA, _rB, _xB)).Should().Be("r=a,r=b");
        (await RunAsync("innermost", _rA, _xA, _rB, _xB)).Should().Be("x=a,x=b");
    }

    // The test walks every ancestor, not only the parent.
    [Fact]
    public async Task A_grandparent_in_the_set_counts()
    {
        var store = new XdmDocumentStore();
        var doc = store.LoadFromString("<g><p><c>c</c></p></g>", "urn:test:g");
        var g = (XdmElement)store.GetNode(doc.DocumentElement!.Value)!;
        var c = store.GetNode(((XdmElement)store.GetNode(g.Children[0])!).Children[0])!;
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        async Task<string> Run(string function)
        {
            var compiled = engine.Compile($"declare variable $nodes external; {function}($nodes) ! name()");
            var context = engine.CreateContext();
            context.SetExternalVariable("nodes", new object?[] { c, g });
            var items = new List<string>();
            await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
                items.Add(item?.ToString() ?? "");
            return string.Join(",", items);
        }

        (await Run("outermost")).Should().Be("g");
        (await Run("innermost")).Should().Be("c");
    }

    [Fact]
    public async Task Nodes_with_the_same_id_in_two_stores_are_two_nodes()
    {
        (await RunAsync("outermost", _rA, _rB)).Should().Be("r=a,r=b");
        (await RunAsync("innermost", _xA, _xB)).Should().Be("x=a,x=b");
    }

    // A node of a store gets its parent only from that store. Here the node's store does not know
    // its parent id, and the query's store has a node with that id, which is in the input: the walk
    // ends at the node, and does not take the query's node for its parent.
    [Fact]
    public async Task A_parent_id_that_the_node_s_own_store_does_not_know_is_not_read_in_the_query_s_store()
    {
        var store = new NodesOnlyStore();
        var y = store.Add(new XdmElement
        {
            Id = new NodeId(_rA.Id.Value + 1000),
            Document = new DocumentId(0),
            TreeOrdinal = _rA.TreeOrdinal + 1,
            Parent = _rA.Id,
            Namespace = NamespaceId.None,
            LocalName = "y",
            Attributes = new List<NodeId>(),
            Children = new List<NodeId>(),
            NamespaceDeclarations = new List<NamespaceBinding>(),
        });
        store.GetNode(_rA.Id).Should().BeNull();
        _storeA.GetNode(_rA.Id).Should().BeSameAs(_rA);

        (await RunAsync("outermost", _rA, y)).Should().Be("r=a,y=");
        (await RunAsync("innermost", _rA, y)).Should().Be("r=a,y=");
        (await RunAsync("outermost", y, _rA)).Should().Be("r=a,y=");
        (await RunAsync("innermost", y, _rA)).Should().Be("r=a,y=");
    }

    // A store that holds only the nodes added to it.
    private sealed class NodesOnlyStore : IXdmNodeStore
    {
        private readonly Dictionary<NodeId, XdmNode> _nodes = new();

        public XdmNode Add(XdmNode node)
        {
            node.AttachStore(this);
            _nodes[node.Id] = node;
            return node;
        }

        public XdmNode? GetNode(NodeId id) => _nodes.GetValueOrDefault(id);

        public string? GetNamespaceUri(NamespaceId id) => id == NamespaceId.None ? "" : null;

        public bool TryGetNamespaceId(string uri, out NamespaceId id)
        {
            id = NamespaceId.None;
            return uri.Length == 0;
        }
    }
}
