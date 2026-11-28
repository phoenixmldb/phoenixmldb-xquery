using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery;

/// <summary>
/// The document order of the trees of this store that an update changed (<see cref="IXdmDocumentOrder"/>).
/// </summary>
/// <remarks>
/// <para>
/// An update gives the nodes it puts into a tree new ids, higher than all ids of the tree, and
/// <see cref="XdmNode.CompareDocumentOrder"/> compared ids: after
/// <c>insert node &lt;h&gt;15&lt;/h&gt; after $d/r/h[1]</c>, <c>$d//h</c> gave the new node after
/// every old one, while the children lists, and so the serialization, had it in its place.
/// </para>
/// <para>
/// A change of a tree's children or attributes records the tree's root under its tree ordinal. The
/// order of the nodes of a recorded tree is computed when it is first asked for, by a walk of the
/// tree in document order (a node, its attributes, its children), and it is forgotten at the next
/// change of the store's trees. Node ids do not change. A tree ordinal with no recorded tree is not
/// answered (<c>false</c>), and its nodes are compared by id as before.
/// </para>
/// <para>
/// For a tree ordinal with recorded trees, the key of a node in one of them is its tree's root and
/// its place in the walk; the key of another node with that ordinal (another tree that shares the
/// ordinal, as constructed trees do, or a node an update removed) is its own id, before the nodes
/// of a tree whose root has a higher id. The trees keep their order by root, and each tree is
/// together.
/// </para>
/// </remarks>
public sealed partial class XdmDocumentStore : IXdmDocumentOrder
{
    // The trees whose order an update changed, by tree ordinal. Null until an update changes one.
    private Dictionary<ulong, ChangedTrees>? _changedTrees;

    private sealed class ChangedTrees
    {
        public readonly HashSet<NodeId> Roots = [];

        // The place of each node of the trees in the walk, by node id; null when it has not been
        // computed since the last change. Built whole, then published.
        public Dictionary<NodeId, (NodeId Root, int Position)>? Order;
    }

    bool IXdmDocumentOrder.TryCompareDocumentOrder(XdmNode a, XdmNode b, out int result)
    {
        result = 0;
        if (_changedTrees is not { } changed || !changed.TryGetValue(a.TreeOrdinal, out var trees))
            return false;
        var order = Volatile.Read(ref trees.Order) ?? ComputeOrder(trees);
        var (rootA, positionA) = OrderKey(order, a);
        var (rootB, positionB) = OrderKey(order, b);
        result = rootA != rootB ? rootA.CompareTo(rootB) : positionA.CompareTo(positionB);
        return true;
    }

    private static (ulong Root, long Position) OrderKey(Dictionary<NodeId, (NodeId Root, int Position)> order, XdmNode node)
        => order.TryGetValue(node.Id, out var at) ? (at.Root.Value, at.Position + 1L) : (node.Id.Value, 0L);

    private Dictionary<NodeId, (NodeId Root, int Position)> ComputeOrder(ChangedTrees trees)
    {
        var order = new Dictionary<NodeId, (NodeId Root, int Position)>();
        var pending = new Stack<NodeId>();
        foreach (var recorded in trees.Roots)
        {
            // A recorded root that a later change put under another node is walked from its root.
            var root = RootOf(recorded);
            if (order.ContainsKey(root) || !_nodes.ContainsKey(root))
                continue;
            var position = 0;
            pending.Push(root);
            while (pending.Count > 0)
            {
                var id = pending.Pop();
                if (_nodes.GetValueOrDefault(id) is not { } node || !order.TryAdd(id, (root, position++)))
                    continue;
                IReadOnlyList<NodeId> children;
                switch (node)
                {
                    case XdmElement element:
                        foreach (var attribute in element.Attributes)
                        {
                            if (_nodes.ContainsKey(attribute))
                                order.TryAdd(attribute, (root, position++));
                        }
                        children = element.Children;
                        break;
                    case XdmDocument document:
                        children = document.Children;
                        break;
                    default:
                        continue;
                }
                for (var i = children.Count - 1; i >= 0; i--)
                    pending.Push(children[i]);
            }
        }
        Volatile.Write(ref trees.Order, order);
        return order;
    }

    // The root of the tree that holds the node: the last ancestor this store holds.
    private NodeId RootOf(NodeId id)
    {
        var root = id;
        for (var node = _nodes.GetValueOrDefault(id); node?.Parent is { } parent && parent != NodeId.None && _nodes.ContainsKey(parent);
             node = _nodes.GetValueOrDefault(parent))
            root = parent;
        return root;
    }

    /// <summary>
    /// Records that the order of the tree that holds <paramref name="node"/> is not the order of its
    /// ids: an update put a node into it. A copy modify expression calls it for each copy it changed
    /// once the copies are in this store.
    /// </summary>
    internal void TreeOrderChanged(XdmNode node)
    {
        var root = RootOf(node.Id);
        var ordinal = (_nodes.GetValueOrDefault(root) ?? node).TreeOrdinal;
        _changedTrees ??= [];
        if (!_changedTrees.TryGetValue(ordinal, out var trees))
            _changedTrees[ordinal] = trees = new ChangedTrees();
        trees.Roots.Add(root);
        trees.Order = null;
    }

    // A change of the store's trees (a node removed, or the children or attributes of one changed):
    // an order computed before it is not used again.
    private void ForgetOrder()
    {
        if (_changedTrees is null)
            return;
        foreach (var trees in _changedTrees.Values)
            trees.Order = null;
    }

    /// <summary>
    /// A node an update puts under <paramref name="parent"/>, with its attributes and descendants,
    /// takes the tree ordinal of the parent's tree: it was made for the update, with the ordinal of
    /// the constructed nodes, and with it sorted after every node of a parsed document.
    /// </summary>
    private void JoinTree(NodeId child, NodeId parent)
    {
        if (_nodes.GetValueOrDefault(parent) is not { } parentNode || _nodes.GetValueOrDefault(child) is not { } childNode
            || childNode.TreeOrdinal == parentNode.TreeOrdinal)
            return;
        var ordinal = parentNode.TreeOrdinal;
        var pending = new Stack<XdmNode>();
        pending.Push(childNode);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.TreeOrdinal == ordinal)
                continue;
            node.TreeOrdinal = ordinal;
            if (node is not XdmElement element)
                continue;
            foreach (var attribute in element.Attributes)
            {
                if (_nodes.GetValueOrDefault(attribute) is { } a)
                    a.TreeOrdinal = ordinal;
            }
            foreach (var id in element.Children)
            {
                if (_nodes.GetValueOrDefault(id) is { } c)
                    pending.Push(c);
            }
        }
    }
}
