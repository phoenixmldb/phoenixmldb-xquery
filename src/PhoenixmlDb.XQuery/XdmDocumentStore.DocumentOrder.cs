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
/// ordinal, as constructed trees and the copies of one copy modify expression do) is its own id,
/// before the nodes of a tree whose root has a higher id. The trees keep their order by root, and
/// each tree is together.
/// </para>
/// <para>
/// <see cref="XdmNode.CompareDocumentOrder"/> asks this store only for a node it marked
/// (<see cref="IXdmStoreMarksOrder"/>), so a comparison of nodes of trees that no update changed
/// costs no more than before. The rule this store keeps: every node object whose id the walk
/// orders is marked. The walk that records a tree marks all its nodes before any comparison can
/// use the record; a node an update puts into a tree is marked; and a replacement marks both the
/// old and the new object, so that an object a host kept from before the change is marked too.
/// An unmarked node then has the key (its id, 0), its id compares as its key does, and the order is
/// one total order (see <see cref="XdmNode.CompareDocumentOrder"/>).
/// </para>
/// <para>
/// A node that an update took out of a recorded tree (delete, replace node, replace value of an
/// element) is the root of its subtree, which stays in the store but is no longer reached by the
/// walk of its tree. It is recorded as a tree of its own, by the node object, as it is no longer in
/// the node table, so its subtree keeps its order.
/// </para>
/// </remarks>
public sealed partial class XdmDocumentStore : IXdmDocumentOrder, IXdmStoreMarksOrder
{
    // The trees whose order an update changed, by tree ordinal. Null until an update changes one.
    private Dictionary<ulong, ChangedTrees>? _changedTrees;

    // The roots of subtrees that an update took out of a recorded tree, by id. They are no longer in
    // the node table; their descendants are (the store keeps the descendants of a removed node), so
    // this holds one node object for each such subtree.
    private Dictionary<NodeId, XdmNode>? _detached;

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
        var pending = new Stack<XdmNode>();
        foreach (var recorded in trees.Roots)
        {
            // A recorded root that a later change put under another node is walked from its root.
            var root = RootOf(recorded);
            if (order.ContainsKey(root) || NodeOrDetached(root) is not { } rootNode)
                continue;
            var position = 0;
            pending.Push(rootNode);
            while (pending.Count > 0)
            {
                var node = pending.Pop();
                if (!order.TryAdd(node.Id, (root, position++)))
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
                {
                    if (_nodes.GetValueOrDefault(children[i]) is { } child)
                        pending.Push(child);
                }
            }
        }
        Volatile.Write(ref trees.Order, order);
        return order;
    }

    // The root of the tree that holds the node: the last ancestor this store holds, or the root of
    // a subtree that an update took out of its tree.
    private NodeId RootOf(NodeId id)
    {
        var root = id;
        var node = _nodes.GetValueOrDefault(id);
        while (node?.Parent is { } parent && parent != NodeId.None)
        {
            if (_nodes.TryGetValue(parent, out var above))
            {
                root = parent;
                node = above;
                continue;
            }
            if (_detached?.ContainsKey(parent) == true)
                root = parent;
            break;
        }
        return root;
    }

    private XdmNode? NodeOrDetached(NodeId id) => _nodes.GetValueOrDefault(id) ?? _detached?.GetValueOrDefault(id);

    /// <summary>
    /// Records that the order of the tree that holds <paramref name="node"/> is not the order of its
    /// ids: an update put a node into it. A copy modify expression calls it for each copy it changed
    /// once the copies are in this store.
    /// </summary>
    /// <returns><c>true</c> when the tree was not recorded before: its nodes are now marked.</returns>
    internal bool TreeOrderChanged(XdmNode node)
    {
        var root = RootOf(node.Id);
        var rootNode = NodeOrDetached(root) ?? node;
        _changedTrees ??= [];
        if (!_changedTrees.TryGetValue(rootNode.TreeOrdinal, out var trees))
            _changedTrees[rootNode.TreeOrdinal] = trees = new ChangedTrees();
        trees.Order = null;
        if (!trees.Roots.Add(root))
            return false;
        // Before the record can be used: the store is asked only for marked nodes.
        Mark(rootNode);
        return true;
    }

    // Marks the node, its attributes and its descendants: CompareDocumentOrder asks this store
    // for their order.
    private void Mark(XdmNode subtree)
    {
        var pending = new Stack<XdmNode>();
        pending.Push(subtree);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            node.AskStoreForOrder();
            IReadOnlyList<NodeId> children;
            switch (node)
            {
                case XdmElement element:
                    foreach (var attribute in element.Attributes)
                        _nodes.GetValueOrDefault(attribute)?.AskStoreForOrder();
                    children = element.Children;
                    break;
                case XdmDocument document:
                    children = document.Children;
                    break;
                default:
                    continue;
            }
            foreach (var id in children)
            {
                if (_nodes.GetValueOrDefault(id) is { } child)
                    pending.Push(child);
            }
        }
    }

    // A node an update put under a parent: it joins the parent's tree, whose order is then not the
    // order of its ids, and it is marked.
    private void Placed(NodeId child, NodeId parent)
    {
        JoinTree(child, parent);
        if (_nodes.GetValueOrDefault(parent) is { } parentNode && !TreeOrderChanged(parentNode)
            && _nodes.GetValueOrDefault(child) is { } childNode)
            Mark(childNode);
    }

    // Called before the store removes a node from its node table (delete, replace node, replace
    // value of an element). Its subtree stays in the store. When the node was in a recorded tree,
    // the subtree may not be in the order of its ids: it is recorded as a tree of its own, and its
    // nodes keep their marks.
    private void Detach(NodeId id)
    {
        if (_changedTrees is not { } changed || _nodes.GetValueOrDefault(id) is not { } node || node is not (XdmElement or XdmDocument)
            || !changed.TryGetValue(node.TreeOrdinal, out var trees) || !trees.Roots.Contains(RootOf(id)))
            return;
        (_detached ??= [])[id] = node;
        trees.Roots.Add(id);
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
