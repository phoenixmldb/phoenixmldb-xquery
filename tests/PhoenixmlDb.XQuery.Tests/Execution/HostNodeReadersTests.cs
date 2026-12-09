using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// Nodes a host gives to a query: a node with no store of its own, under a host provider that is
/// not a node store (a provider that builds its nodes per lookup, whose nodes the query cannot
/// check), and a node of another store. Each is read where its nodes are.
/// </summary>
public class HostNodeReadersTests
{
    /// <summary>A host's provider and builder over a store, which is not itself a node store of Core.</summary>
    private sealed class HostBuilder(XdmDocumentStore store) : INodeBuilder
    {
        private readonly INodeBuilder _inner = store;
        public XdmNode? GetNode(NodeId nodeId) => _inner.GetNode(nodeId);
        public string? GetNamespaceUri(NamespaceId id) => _inner.GetNamespaceUri(id);
        public IEnumerable<XdmAttribute> GetAttributes(XdmElement element) => _inner.GetAttributes(element);
        public NodeId AllocateId() => _inner.AllocateId();
        public void RegisterNode(XdmNode node) => _inner.RegisterNode(node);
        public NamespaceId InternNamespace(string uri) => _inner.InternNamespace(uri);
        public NamespaceId InternNamespace(string uri, NamespaceId preferredId) => _inner.InternNamespace(uri, preferredId);
    }

    private static async Task<string> RunAsync(INodeProvider provider, XdmDocumentStore store, string query,
        params (string Name, object? Value)[] variables)
    {
        var engine = new QueryEngine(nodeProvider: provider, documentResolver: store);
        var prolog = string.Concat(variables.Select(v => $"declare variable ${v.Name} external; "));
        var compiled = engine.Compile(prolog + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        foreach (var (name, value) in variables)
            context.SetExternalVariable(name, value);
        var items = new List<string>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item?.ToString() ?? "");
        return string.Join(",", items);
    }

    private static XdmElement Root(XdmDocumentStore store, XdmDocument doc) => (XdmElement)store.GetNode(doc.DocumentElement!.Value)!;

    /// <summary>An element with no store, no string value and no resolver, over the given children.</summary>
    private static XdmElement Storeless(NodeId id, params NodeId[] children) => new()
    {
        Id = id,
        Document = new DocumentId(0),
        Namespace = NamespaceId.None,
        LocalName = "e",
        Attributes = [],
        Children = children,
        NamespaceDeclarations = [],
    };

    // A: switch atomizes its operand with the query's nodes, as data() does.
    [Fact]
    public async Task Switch_reads_the_string_value_of_a_host_element()
    {
        var store = new XdmDocumentStore();
        var root = Root(store, store.LoadFromString("<q>abc</q>", "urn:test:a"));
        var host = new HostBuilder(store);
        var e = Storeless(new NodeId(90_001), root.Children[0]);
        (await RunAsync(host, store, """switch ($e) case "abc" return "hit" default return "miss" """, ("e", e))).Should().Be("hit");
        (await RunAsync(host, store, "string(data($e))", ("e", e))).Should().Be("abc");
    }

    // C: a copy of a node with no store reads its children through the host's builder; a child the
    // builder does not have is an error, not a copy without the child.
    [Fact]
    public async Task A_host_element_whose_children_the_builder_has_is_copied()
    {
        var store = new XdmDocumentStore();
        var root = Root(store, store.LoadFromString("<q>abc</q>", "urn:test:c1"));
        var e = Storeless(new NodeId(90_002), root.Children[0]);
        (await RunAsync(new HostBuilder(store), store, "serialize(<r>{$e}</r>)", ("e", e))).Should().Be("<r><e>abc</e></r>");
    }

    [Fact]
    public async Task A_host_element_whose_child_no_store_has_is_not_copied_without_it()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<q>no</q>", "urn:test:c2");
        var e = Storeless(new NodeId(90_003), new NodeId(90_004));
        var act = () => RunAsync(new HostBuilder(store), store, "serialize(<r>{$e}</r>)", ("e", e));
        (await act.Should().ThrowAsync<XQueryRuntimeException>()).Which.ErrorCode.Should().Be("FODC0002");
    }

    // D: a node of another store, read in its own store.
    private static (XdmDocumentStore Query, XdmElement Foreign) TwoStores(string queryXml, string foreignXml)
    {
        var query = new XdmDocumentStore();
        var foreign = new XdmDocumentStore();
        var q = Root(query, query.LoadFromString(queryXml, "urn:test:q"));
        var f = Root(foreign, foreign.LoadFromString(foreignXml, "urn:test:f"));
        q.Id.Should().Be(f.Id);
        return (query, (XdmElement)foreign.GetNode(f.Children[0])!);
    }

    [Fact]
    public async Task Serialize_writes_a_node_of_another_store_from_that_store()
    {
        var (query, b) = TwoStores("<a><b>one</b></a>", "<a><b>two</b></a>");
        (await RunAsync(query, query, "serialize($b)", ("b", b))).Should().Be("<b>two</b>");
    }

    [Fact]
    public async Task The_in_scope_namespaces_of_a_node_of_another_store_are_its_own()
    {
        var (query, b) = TwoStores("<a xmlns:p='urn:one'><b/></a>", "<a xmlns:p='urn:two'><b/></a>");
        (await RunAsync(query, query, "namespace-uri-for-prefix('p', $b)", ("b", b))).Should().Be("urn:two");
        (await RunAsync(query, query, "string-join(sort(in-scope-prefixes($b)), ' ')", ("b", b))).Should().Be("p xml");
    }
}
