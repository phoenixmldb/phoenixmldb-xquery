using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// Two nodes of two stores with the same tree ordinal and the same id: a host can give such nodes
/// (the tree ordinal has a public setter, and a node no store registered keeps 0). They are two
/// nodes, for `is`, the set operators, path steps, fn:innermost, fn:generate-id and document order
/// alike. Within one store, and for nodes with no store, nothing changes.
/// </summary>
public class IdentityKeyAcrossStoresTests
{
    private static async Task<string> RunAsync(INodeProvider provider, XdmDocumentStore resolver, string query, XdmNode a, XdmNode b)
    {
        var engine = new QueryEngine(nodeProvider: provider, documentResolver: resolver);
        var compiled = engine.Compile("declare variable $a external; declare variable $b external; " + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        context.SetExternalVariable("a", a);
        context.SetExternalVariable("b", b);
        var items = new List<string>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item?.ToString() ?? "");
        return string.Join(",", items);
    }

    private static (XdmDocumentStore StoreA, XdmNode A, XdmNode B) TwoStores()
    {
        var storeA = new XdmDocumentStore();
        var storeB = new XdmDocumentStore();
        var a = storeA.GetNode(storeA.LoadFromString("<r>a</r>", "urn:test:ka").DocumentElement!.Value)!;
        var b = storeB.GetNode(storeB.LoadFromString("<r>b</r>", "urn:test:kb").DocumentElement!.Value)!;
        a.Id.Should().Be(b.Id);
        a.TreeOrdinal = 0;
        b.TreeOrdinal = 0;
        return (storeA, a, b);
    }

    [Theory]
    [InlineData("string($a is $b)", "false")]
    [InlineData("string(count(($a | $b)))", "2")]
    [InlineData("string(count($a intersect $b))", "0")]
    [InlineData("string(count($a except $b))", "1")]
    [InlineData("string(generate-id($a) = generate-id($b))", "false")]
    [InlineData("let $x := $a << $b, $y := $a << $b return string($x = $y and $x != ($b << $a))", "true")]
    [InlineData("string(count(($a, $b)/self::*))", "2")]
    [InlineData("string(count(innermost(($a, $b))))", "2")]
    [InlineData("string(count(outermost(($a, $b))))", "2")]
    public async Task Two_nodes_of_two_stores_with_the_same_key_are_two_nodes(string query, string expected)
    {
        var (storeA, a, b) = TwoStores();
        (await RunAsync(storeA, storeA, query, a, b)).Should().Be(expected);
    }

    // Within one store nothing changes.
    [Theory]
    [InlineData("string($a is $b/..)", "true")]
    [InlineData("string(count(($a, $b/.., $a/x)))", "3")]
    [InlineData("string(count(($a | $b/..)))", "1")]
    [InlineData("string($a/x << $b)", "true")]
    [InlineData("string(count(($a, $b/.., $a)/x))", "1")]
    public async Task Within_one_store_identity_and_order_are_as_before(string query, string expected)
    {
        var store = new XdmDocumentStore();
        var r = (XdmElement)store.GetNode(store.LoadFromString("<r><x/><y/></r>", "urn:test:one").DocumentElement!.Value)!;
        var y = store.GetNode(r.Children[1])!;
        (await RunAsync(store, store, query, r, y)).Should().Be(expected);
    }

    [Fact]
    public async Task The_generated_id_of_a_node_of_the_query_store_is_as_before()
    {
        var store = new XdmDocumentStore();
        var r = store.GetNode(store.LoadFromString("<r/>", "urn:test:gid").DocumentElement!.Value)!;
        (await RunAsync(store, store, "generate-id($a)", r, r)).Should().Be($"N{r.TreeOrdinal:X}n{r.Id.Value:X}");
    }

    /// <summary>A host provider that is not a node store and makes a new object for each read of a node.</summary>
    private sealed class FreshObjectProvider : INodeProvider
    {
        public XdmNode? GetNode(NodeId nodeId) => Read(nodeId);

        internal static XdmElement Read(NodeId id) => new()
        {
            Id = id,
            Document = new DocumentId(0),
            Namespace = NamespaceId.None,
            LocalName = "e",
            Attributes = [],
            Children = [],
            NamespaceDeclarations = [],
            StringValueResolver = static _ => "",
        };
    }

    // Two reads of one node with no store are one node.
    [Theory]
    [InlineData("string($a is $b)", "true")]
    [InlineData("string(count(($a | $b)))", "1")]
    [InlineData("string(generate-id($a) = generate-id($b))", "true")]
    [InlineData("string(($a << $b) or ($b << $a))", "false")]
    public async Task Two_reads_of_one_node_with_no_store_are_one_node(string query, string expected)
    {
        var x = FreshObjectProvider.Read(new NodeId(77));
        var y = FreshObjectProvider.Read(new NodeId(77));
        ReferenceEquals(x, y).Should().BeFalse();
        (await RunAsync(new FreshObjectProvider(), new XdmDocumentStore(), query, x, y)).Should().Be(expected);
    }
}
