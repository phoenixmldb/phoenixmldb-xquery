using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A rename gives the node the namespace of the new name's URI in the store that holds the node. The
/// node got the namespace id that the query's store had for the URI, which is another namespace in
/// another store, or none when the query has no store that builds nodes.
/// </summary>
public class RenameNamespaceAcrossStoresTests
{
    private const string Doc = "urn:test:a";
    private const string Xml = "http://www.w3.org/XML/1998/namespace";

    // urn:q and the xml namespace of the query's store have the ids of urn:p and urn:t in the
    // target's store, which does not have urn:q or the xml namespace.
    private static (XdmDocumentStore Query, XdmDocumentStore Target, XdmElement Root) Stores()
    {
        var target = new XdmDocumentStore();
        target.LoadFromString("<x xmlns='urn:one'/>");
        target.LoadFromString("<r xmlns:p='urn:p' xmlns:t='urn:t'><a k='1'/></r>", Doc);

        var query = new XdmDocumentStore();
        query.LoadFromString("<y xmlns='urn:two' xmlns:q='urn:q'/>");

        query.ResolveNamespace("urn:q").Should().Be(target.ResolveNamespace("urn:p"));
        query.ResolveNamespace(Xml).Should().Be(target.ResolveNamespace("urn:t"));
        return (query, target, (XdmElement)target.GetNode(target.ResolveDocument(Doc)!.DocumentElement!.Value)!);
    }

    private static async Task<List<object?>> RunAsync(XdmDocumentStore? store, string query, XdmElement? root = null)
    {
        var engine = store is null ? new QueryEngine() : new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext();
        if (root is not null)
            context.SetExternalVariable("n", root);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return items;
    }

    // The name in the store, and in the document read back from its serialization
    private static async Task RequireNameAsync(XdmDocumentStore target, string path, string name)
    {
        var items = await RunAsync(target,
            $"string-join(for $r in (doc('{Doc}')/r, parse-xml(serialize(doc('{Doc}')/r))/r) return name({path}) || '=' || namespace-uri({path}), '|')");
        string.Concat(items.Select(i => i?.ToString())).Should().Be($"{name}|{name}");
    }

    [Theory]
    [InlineData(true, "$n/a as 'q:k'", "$r/*", "q:k=urn:q")]
    [InlineData(true, "$n/a as QName('urn:q', 'q:k')", "$r/*", "q:k=urn:q")]
    [InlineData(true, "$n/a as QName('urn:q', 'k')", "$r/*", "k=urn:q")]
    [InlineData(true, "$n/a/@k as 'q:k'", "$r/*/@*", "q:k=urn:q")]
    [InlineData(true, "$n/a/@k as QName('urn:q', 'q:k')", "$r/*/@*", "q:k=urn:q")]
    [InlineData(true, "$n/a/@k as 'xml:k'", "$r/*/@*", "xml:k=" + Xml)]
    [InlineData(true, "$n/a as 'k'", "$r/*", "k=")]
    [InlineData(false, "$n/a as 'q:k'", "$r/*", "q:k=urn:q")]
    [InlineData(false, "$n/a as QName('urn:q', 'q:k')", "$r/*", "q:k=urn:q")]
    [InlineData(false, "$n/a as QName('urn:q', 'k')", "$r/*", "k=urn:q")]
    [InlineData(false, "$n/a/@k as 'q:k'", "$r/*/@*", "q:k=urn:q")]
    [InlineData(false, "$n/a/@k as QName('urn:q', 'q:k')", "$r/*/@*", "q:k=urn:q")]
    [InlineData(false, "$n/a/@k as 'xml:k'", "$r/*/@*", "xml:k=" + Xml)]
    [InlineData(false, "$n/a as 'k'", "$r/*", "k=")]
    public async Task The_new_name_has_its_namespace_in_the_store_of_the_node(bool queryStore, string rename, string path, string name)
    {
        var (query, target, root) = Stores();

        await RunAsync(queryStore ? query : null,
            "declare namespace q = 'urn:q'; declare variable $n external; rename node " + rename, root);

        await RequireNameAsync(target, path, name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_later_query_finds_the_node_by_its_new_name(bool queryStore)
    {
        var (query, target, root) = Stores();

        await RunAsync(queryStore ? query : null,
            "declare namespace q = 'urn:q'; declare variable $n external; rename node $n/a as 'q:k'", root);

        (await RunAsync(target, $"string(count(doc('{Doc}')/r/Q{{urn:q}}k))")).Should().Equal("1");
    }

    [Fact]
    public async Task One_list_uses_the_ids_of_each_store()
    {
        var (query, first, firstRoot) = Stores();
        var second = new XdmDocumentStore();
        second.LoadFromString("<r><a/></r>", Doc);
        var secondRoot = (XdmElement)second.GetNode(second.ResolveDocument(Doc)!.DocumentElement!.Value)!;
        using var context = new QueryEngine().CreateContext();
        var updates = Renames(query, first.GetNode(firstRoot.Children[0])!, second.GetNode(secondRoot.Children[0])!);

        PendingUpdateApplicator.ApplyUpdates(updates, context);

        updates.HasUpdates.Should().BeFalse();
        first.ResolveNamespace("urn:q").Should().NotBe(second.ResolveNamespace("urn:q"));
        await RequireNameAsync(first, "$r/*", "q:k=urn:q");
        await RequireNameAsync(second, "$r/*", "q:k=urn:q");
    }

    [Fact]
    public async Task When_a_store_refuses_the_namespace_the_list_stays_and_no_store_is_changed()
    {
        var (query, target, root) = Stores();
        var refusing = new RefusingStore();
        var other = new XdmElement
        {
            Id = new NodeId(1), Document = new DocumentId(9), Namespace = NamespaceId.None, LocalName = "a",
            Attributes = XdmElement.EmptyAttributes, Children = XdmElement.EmptyChildren,
            NamespaceDeclarations = XdmElement.EmptyNamespaceDeclarations,
        };
        other.AttachStore(refusing);
        using var context = new QueryEngine().CreateContext();
        var updates = Renames(query, target.GetNode(root.Children[0])!, other);

        var act = () => PendingUpdateApplicator.ApplyUpdates(updates, context);

        act.Should().Throw<NotSupportedException>().Which.Should().BeSameAs(refusing.Refusal);
        updates.Primitives.Should().HaveCount(2);
        refusing.Changes.Should().Be(0);
        await RequireNameAsync(target, "$r/*", "a=");
    }

    // Renames each node to q:k, in this order, with the namespace id of the query's store
    private static PendingUpdateList Renames(XdmDocumentStore query, params XdmNode[] nodes)
    {
        var updates = new PendingUpdateList();
        foreach (var node in nodes)
            updates.AddRename(node, new QName(query.ResolveNamespace("urn:q"), "k", "q") { RuntimeNamespace = "urn:q" });
        return updates;
    }

    [Fact]
    public async Task A_list_that_is_applied_to_a_store_directly_uses_the_URI()
    {
        var (query, target, root) = Stores();
        var updates = Renames(query, target.GetNode(root.Children[0])!);

        PendingUpdateApplicator.Apply(updates, target).Should().Be(1);

        await RequireNameAsync(target, "$r/*", "q:k=urn:q");
    }

    [Fact]
    public async Task A_name_with_no_URI_keeps_its_namespace_id()
    {
        var (_, target, root) = Stores();
        var updates = new PendingUpdateList();
        updates.AddRename(target.GetNode(root.Children[0])!, new QName(target.ResolveNamespace("urn:p"), "k", "p"));

        PendingUpdateApplicator.Apply(updates, target).Should().Be(1);

        await RequireNameAsync(target, "$r/*", "p:k=urn:p");
    }

    // A store that can be changed and builds nodes, but has no id for any namespace
    private sealed class RefusingStore : IXdmNodeStore, IUpdatableNodeStore, INodeBuilder
    {
        public NotSupportedException Refusal { get; } = new("No namespace can be registered.");

        public int Changes { get; private set; }

        public NamespaceId InternNamespace(string uri) => throw Refusal;

        public XdmNode? GetNode(NodeId id) => null;

        public string? GetNamespaceUri(NamespaceId id) => null;

        public bool TryGetNamespaceId(string uri, out NamespaceId id)
        {
            id = NamespaceId.None;
            return false;
        }

        public IEnumerable<XdmAttribute> GetAttributes(XdmElement element) => [];

        public NodeId AllocateId() => new(++_lastId);

        public void RegisterNode(XdmNode node) => Changes++;

        public NodeId AddNode(XdmNode node)
        {
            Changes++;
            return node.Id;
        }

        public void RemoveNode(NodeId id) => Changes++;

        public void InsertChild(NodeId parent, NodeId child, int position) => Changes++;

        public void AppendChild(NodeId parent, NodeId child) => Changes++;

        public void RemoveChild(NodeId parent, NodeId child) => Changes++;

        public IReadOnlyList<NodeId> GetChildren(NodeId parent) => [];

        public void SetValue(NodeId node, string value) => Changes++;

        public void RenameNode(NodeId node, string localName, NamespaceId ns) => Changes++;

        private ulong _lastId = 1;
    }
}
