using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The order of a run is a total order: for nodes of two stores with the same tree ordinal and a node
/// with no store whose relatives are in the run's store, the comparison is antisymmetric and
/// transitive, a sort does not fail, "same node" is exactly "compares equal", the nodes of one store
/// stay together, and the node with no store sorts inside its own tree by its id.
/// </summary>
public class NodeOrderPropertiesTests
{
    private static List<XdmNode> TreeOf(XdmDocumentStore store, string xml, string uri)
    {
        var doc = store.LoadFromString(xml, uri);
        var nodes = new List<XdmNode> { doc };
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is XdmElement e) nodes.AddRange(e.Children.Select(id => store.GetNode(id)!));
            else if (nodes[i] is XdmDocument d) nodes.AddRange(d.Children.Select(id => store.GetNode(id)!));
        }
        foreach (var n in nodes) n.TreeOrdinal = 0;
        return nodes;
    }

    [Fact]
    public void The_order_of_two_stores_and_a_node_with_no_store_is_total_and_keeps_trees_together()
    {
        var storeA = new XdmDocumentStore();
        var storeB = new XdmDocumentStore();
        var a = TreeOf(storeA, "<r><x/><y/><z/></r>", "urn:test:oa");
        var b = TreeOf(storeB, "<r><x/><y/><z/></r>", "urn:test:ob");
        a.Select(n => n.Id).Should().BeEquivalentTo(b.Select(n => n.Id));
        // A node the run made and left without a store: its relatives are in the run's store A.
        var lone = new XdmElement
        {
            Id = new NodeId(a.Max(n => n.Id.Value) + 50),
            Document = a[0].Document,
            Parent = a[1].Id,
            Namespace = NamespaceId.None,
            LocalName = "w",
            Attributes = [],
            Children = [],
            NamespaceDeclarations = [],
        };
        lone.TreeOrdinal = 0;
        var identity = new NodeIdentity(storeA);
        var all = a.Concat(b).Append(lone).ToList();

        foreach (var p in all)
        {
            foreach (var q in all)
            {
                Math.Sign(identity.Compare(p, q)).Should().Be(-Math.Sign(identity.Compare(q, p)));
                identity.Same(p, q).Should().Be(identity.Compare(p, q) == 0);
                foreach (var r in all)
                {
                    if (identity.Compare(p, q) <= 0 && identity.Compare(q, r) <= 0)
                        identity.Compare(p, r).Should().BeLessThanOrEqualTo(0);
                }
            }
        }

        var sorted = all.ToList();
        sorted.Reverse();
        var sort = () => sorted.Sort(identity.Compare);
        sort.Should().NotThrow();

        // One tree's nodes together: the owner changes once in the sorted list.
        var inA = sorted.Select(n => !b.Contains(n)).ToList();
        inA.Zip(inA.Skip(1)).Count(t => t.First != t.Second).Should().Be(1);
        // The node with no store is in A's part, placed by its id.
        var partA = sorted.Where(n => !b.Contains(n)).ToList();
        partA.Should().Contain(lone);
        partA.Select(n => n.Id.Value).Should().BeInAscendingOrder();
    }

    // The trees of two stores are in the order the stores were made, whichever is met first.
    [Fact]
    public void The_trees_of_two_stores_are_in_the_order_the_stores_were_made()
    {
        var first = new XdmDocumentStore();
        var second = new XdmDocumentStore();
        var b = TreeOf(second, "<r/>", "urn:test:made2")[1];
        var a = TreeOf(first, "<r/>", "urn:test:made1")[1];
        var identity = new NodeIdentity(null);
        identity.Compare(b, a).Should().BeGreaterThan(0);
        identity.Compare(a, b).Should().BeLessThan(0);
    }

    /// <summary>A store of a host: not one of the engine's, so it has no number of its own.</summary>
    private sealed class HostStore : IXdmNodeStore
    {
        public XdmNode? GetNode(NodeId id) => null;
        public string? GetNamespaceUri(NamespaceId id) => null;
        public bool TryGetNamespaceId(string uri, out NamespaceId id) { id = NamespaceId.None; return false; }
    }

    // A host's store is ordered with the engine's stores, stably, and its nodes stay together.
    [Fact]
    public void A_host_store_is_ordered_with_the_engine_stores_and_keeps_its_nodes_together()
    {
        var ours = new XdmDocumentStore();
        var a = TreeOf(ours, "<r><x/></r>", "urn:test:ours");
        var host = new HostStore();
        XdmNode Hosted(ulong id)
        {
            var n = new XdmElement
            {
                Id = new NodeId(id), Document = new DocumentId(0), Namespace = NamespaceId.None, LocalName = "h",
                Attributes = [], Children = [], NamespaceDeclarations = [],
            };
            n.AttachStore(host);
            n.TreeOrdinal = 0;
            return n;
        }
        var h = new List<XdmNode> { Hosted(a[1].Id.Value), Hosted(a[2].Id.Value) };
        var identity = new NodeIdentity(ours);
        var all = a.Concat(h).ToList();
        var once = all.OrderBy(n => n, Comparer<XdmNode>.Create(identity.Compare)).ToList();
        var again = Enumerable.Reverse(all).OrderBy(n => n, Comparer<XdmNode>.Create(identity.Compare)).ToList();
        again.Should().Equal(once);
        var isHost = once.Select(n => h.Contains(n)).ToList();
        isHost.Zip(isHost.Skip(1)).Count(t => t.First != t.Second).Should().Be(1);
    }
}
