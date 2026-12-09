using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A node of another store that the modify clause of a copy modify expression inserts, or replaces
/// a node with, keeps its names. The source of the copy clause was imported into the query's store,
/// but the content of the modify clause kept the namespace ids of its own store.
/// </summary>
public class CopyModifyContentAcrossStoresTests
{
    private const string Prolog = "declare variable $f external; declare variable $l external; ";

    // urn:p and urn:q of the other store have the ids of urn:s and urn:t in the query's store.
    private static (XdmDocumentStore Query, XdmDocument Local, XdmDocument Foreign) Stores()
    {
        var foreignStore = new XdmDocumentStore();
        foreignStore.LoadFromString("<x xmlns='urn:one'/>");
        var foreign = foreignStore.LoadFromString(
            "<r xmlns:p='urn:p' xmlns:q='urn:q'><p:e p:k='1'><p:g q:h='2'/></p:e></r>");

        var query = new XdmDocumentStore();
        query.LoadFromString("<y xmlns='urn:two'/>");
        var local = query.LoadFromString("<r xmlns:s='urn:s' xmlns:t='urn:t'><old a='0'/></r>");

        Declared(query, local).Should().Equal(Declared(foreignStore, foreign));
        return (query, local, foreign);
    }

    private static List<NamespaceId> Declared(XdmDocumentStore store, XdmDocument document)
        => ((XdmElement)store.GetNode(document.DocumentElement!.Value)!).NamespaceDeclarations
            .OrderBy(b => b.Prefix, StringComparer.Ordinal).Select(b => b.Namespace).ToList();

    private static async Task<string> TextAsync(XdmDocumentStore store, string query, object? foreign, XdmDocument local,
        INodeProvider? pushed = null)
    {
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compilation = engine.Compile(Prolog + query);
        compilation.Success.Should().BeTrue(string.Join("; ", compilation.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        context.SetExternalVariable("f", foreign);
        context.SetExternalVariable("l", local);
        if (pushed != null)
            context.PushNodeProvider(pushed);
        var results = new List<object?>();
        await foreach (var item in compilation.ExecutionPlan!.ExecuteAsync(context))
            results.Add(item);
        return string.Concat(results.Select(i => i?.ToString()));
    }

    private const string Tree = "($c/*:e, $c/*:e/@*, $c/*:e/*, $c/*:e/*/@*) ! namespace-uri(.)";

    [Theory]
    [InlineData("insert node $f/r/* into $c", Tree, "urn:p|urn:p|urn:p|urn:q")]
    [InlineData("insert node $f/r/* before $c/old", Tree, "urn:p|urn:p|urn:p|urn:q")]
    [InlineData("replace node $c/old with $f/r/*", Tree, "urn:p|urn:p|urn:p|urn:q")]
    [InlineData("insert node $f/r/*/@* into $c/old", "namespace-uri($c/old/@*:k)", "urn:p")]
    [InlineData("replace node $c/old/@a with $f/r/*/@*", "namespace-uri($c/old/@*:k)", "urn:p")]
    // Declared on the parent of the inserted element
    [InlineData("insert node $f/r/* into $c", "namespace-uri-for-prefix('p', $c/*:e)", "urn:p")]
    public async Task Content_of_the_modify_clause_keeps_its_names(string update, string result, string expected)
    {
        var (query, local, foreign) = Stores();
        (await TextAsync(query, $"string-join((copy $c := $l/r modify {update} return {result}) ! string(.), '|')", foreign, local))
            .Should().Be(expected);
    }

    [Fact]
    public async Task A_pushed_provider_is_not_asked_for_the_nodes_of_the_import()
    {
        var (query, local, foreign) = Stores();
        // The nodes of the query's document have smaller ids; those of the import are greater. So
        // are those of the copies, but the copies' own store is asked for them first.
        var last = ((INodeBuilder)query).AllocateId();
        var other = new XdmText { Id = last, Document = new DocumentId(9), Value = "other" };
        var pushed = new DelegateNodeProvider(id => id.Value > last.Value ? other : null);

        (await TextAsync(query,
            $"string-join((copy $c := $l/r modify insert node $f/r/* into $c return {Tree}) ! string(.), '|')",
            foreign, local, pushed)).Should().Be("urn:p|urn:p|urn:p|urn:q");
    }

    // The state of an update whose target store is the main provider, outside a modify clause
    [Fact]
    public void Content_for_a_main_provider_that_can_be_updated_keeps_its_names()
    {
        var (_, _, foreign) = Stores();
        var from = foreign.Store!;
        var source = from.GetNode(((XdmElement)from.GetNode(foreign.DocumentElement!.Value)!).Children[0]);
        var host = new InMemoryUpdatableNodeStore();
        host.InternNamespace("urn:s");
        using var context = new QueryExecutionContext(ContainerId.None, nodeProvider: host);

        var before = host.AllocateId().Value;
        var copy = (XdmElement)context.CopyUpdateContent([source], contentStore: null)[0]!;
        var after = host.AllocateId().Value;

        Enumerable.Range(0, (int)(after - before)).Count(i => host.GetNode(new NodeId(before + (ulong)i)) != null)
            .Should().Be(4, "the copy is two elements with an attribute each, and the import does not stay");
        host.GetNode(copy.Id).Should().BeSameAs(copy);
        host.GetNamespaceUri(copy.Namespace).Should().Be("urn:p");
        host.GetNamespaceUri(((XdmAttribute)host.GetNode(copy.Attributes[0])!).Namespace).Should().Be("urn:p");
        var child = (XdmElement)host.GetNode(copy.Children[0])!;
        host.GetNamespaceUri(child.Namespace).Should().Be("urn:p");
        host.GetNamespaceUri(((XdmAttribute)host.GetNode(child.Attributes[0])!).Namespace).Should().Be("urn:q");
    }

    [Fact]
    public void Content_of_the_query_s_own_store_is_not_imported()
    {
        var (query, local, _) = Stores();
        var ids = (INodeBuilder)query;
        var source = query.GetNode(((XdmElement)query.GetNode(local.DocumentElement!.Value)!).Children[0]);
        using var context = new QueryExecutionContext(ContainerId.None, nodeProvider: query);
        context.ModifyClauseStore = new InMemoryUpdatableNodeStore(ids);

        var before = ids.AllocateId().Value;
        context.CopyUpdateContent([source], contentStore: null);

        (ids.AllocateId().Value - before).Should().Be(3UL, "the copy takes two ids: the element's and its attribute's");
    }

    [Fact]
    public async Task A_namespace_id_that_the_content_s_store_does_not_know_is_FODC0002()
    {
        var (query, local, _) = Stores();
        var attribute = new XdmAttribute
        {
            Id = new NodeId(1), Document = new DocumentId(9), Namespace = new NamespaceId(777),
            LocalName = "k", Prefix = "z", Value = "1",
        };
        attribute.AttachStore(new NodesAndOneNamespace());

        var act = () => TextAsync(query, "copy $c := $l/r modify insert node $f into $c/old return string(count($c/old/@*))", attribute, local);

        (await act.Should().ThrowAsync<XQueryRuntimeException>()).Which.ErrorCode.Should().Be("FODC0002");
    }

    // The parent binds the prefix p to an id its store does not know; the element binds p itself
    [Theory]
    [InlineData("copy $c := $l/r modify insert node $f into $c return string(namespace-uri($c/*:e))")]
    [InlineData("copy $c := $f modify () return string(namespace-uri($c))")]
    [InlineData("string(namespace-uri(<w>{$f}</w>/*))")]
    public async Task A_declaration_that_a_nearer_one_hides_is_not_read(string expression)
    {
        var (query, local, _) = Stores();
        var element = Element(2, "e", NodesAndOneNamespace.Known, [], new NamespaceBinding("p", NodesAndOneNamespace.Known));
        element.Parent = new NodeId(1);
        var parent = Element(1, "r", NamespaceId.None, [element.Id], new NamespaceBinding("p", new NamespaceId(777)));
        var store = new NodesAndOneNamespace(parent, element);
        parent.AttachStore(store);
        element.AttachStore(store);

        (await TextAsync(query, expression, element, local)).Should().Be("urn:p");
    }

    private static XdmElement Element(ulong id, string name, NamespaceId ns, NodeId[] children, NamespaceBinding declaration) => new()
    {
        Id = new NodeId(id), Document = new DocumentId(9), Namespace = ns, LocalName = name,
        Prefix = ns == NamespaceId.None ? null : "p", Attributes = XdmElement.EmptyAttributes, Children = children,
        NamespaceDeclarations = [declaration], StringValueResolver = _ => "",
    };

    private sealed class NodesAndOneNamespace(params XdmNode[] nodes) : IXdmNodeStore
    {
        public static readonly NamespaceId Known = new(500);

        public XdmNode? GetNode(NodeId id) => Array.Find(nodes, n => n.Id == id);

        public string? GetNamespaceUri(NamespaceId id) => id == Known ? "urn:p" : null;

        public bool TryGetNamespaceId(string uri, out NamespaceId id)
        {
            id = uri == "urn:p" ? Known : NamespaceId.None;
            return uri == "urn:p";
        }
    }
}
