using System.Collections.Immutable;
using System.Runtime.InteropServices;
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
/// A change of a tree's children or attributes records the tree's root under its tree ordinal, and marks
/// the tree's nodes, so that <see cref="XdmNode.CompareDocumentOrder"/> asks this store for them
/// (<see cref="IXdmStoreMarksOrder"/>). A tree that no update changed is not recorded, its nodes are not
/// marked, and they are compared by id, as before. Node ids do not change.
/// </para>
/// <para>
/// A node is PLACED in a recorded tree when the tree's root reaches it through the stored child and
/// attribute lists, where each listed node is in the node table and its stored Parent is the node that
/// lists it (the first entry counts when a list has a node two times). Its key is (the root's id, its
/// place in a walk: a node, its attributes, its children); every other node has the key (its id, 0) and
/// comes before the placed nodes of a root with that id. Only stored nodes are read, so two objects of
/// one node have one key. The rule that keeps the order total: every node object whose id is placed is
/// marked (a record, <see cref="Placed"/>, <see cref="Execution.NodeReplacement"/> and a new object for an id mark
/// them), so an unmarked node has the key (id, 0), and its comparison by id agrees with the keys.
/// </para>
/// <para>
/// The keys are found in two ways that give the same order. A comparison compares the paths of the two
/// nodes to their root (their places in the stored lists, attributes before children). When this work in
/// one part of an ordinal reaches the cost of a walk of that part, a walk computes the part's keys, and
/// each key is then one lookup, until the next change of the part. An ordinal has two parts: its trees,
/// and the subtrees that an update took out of them (a host can still hold one), so that a walk of the
/// trees does not also walk the subtrees removed before.
/// </para>
/// <para>
/// Threads: the store is changed on one thread, with no reads at the same time. A reader writes only a
/// complete index (with <see cref="Volatile.Write{T}(ref T, T)"/>), the work of a part
/// (<see cref="Interlocked.Add(ref long, long)"/>) and the size that a walk counted; a lost count
/// changes when the index is built, never a result.
/// </para>
/// </remarks>
public sealed partial class XdmDocumentStore : IXdmDocumentOrder, IXdmStoreMarksOrder
{
    // Work units, measured: a node of a walk; a step to a parent; an entry that a scan of a list
    // examined (a vectorized span scan), and one that the scan of another list type examined; and the
    // fixed cost of a key that a comparison finds by its path (half of the fixed cost of one comparison).
    private const long WalkedNode = 100, ParentStep = 15, SpanEntry = 1, LoopEntry = 6, PathKey = 6;

    // The trees whose order an update changed, by tree ordinal. Null until an update changes one.
    private Dictionary<ulong, ChangedTrees>? _changedTrees;

    // The roots of subtrees that an update took out of a recorded tree; not in the node table, as a rule.
    private Dictionary<NodeId, XdmNode>? _detached;

    // The part found for the parent of the last placed node: used again only for the next placed node of
    // the same parent, with no other change between them.
    private (NodeId Parent, Part? Part) _lastPlaced;

    /// <summary>Tests only: 1 builds the index at the first comparison, 2 compares the paths only.</summary>
    internal int OrderModeForTests { get; set; }

    /// <summary>Tests only: the counted sizes of an ordinal's two parts, and if their indexes are built.</summary>
    internal (long Live, long Detached, bool LiveBuilt, bool DetachedBuilt)? OrderStateForTests(ulong treeOrdinal)
        => _changedTrees?.GetValueOrDefault(treeOrdinal) is { } t
            ? (t.Live.Size, t.Detached.Size, t.Live.Order is not null, t.Detached.Order is not null) : null;

    private sealed class ChangedTrees
    {
        public readonly Part Live = new();
        public readonly Part Detached = new();
    }

    private sealed class Part
    {
        // Only roots that are tops: a root that a list puts under a node is removed.
        public readonly HashSet<NodeId> Roots = [];
        // The keys of the part's placed nodes, from a walk; null until built after the last change.
        public Dictionary<NodeId, (NodeId Root, int Position)>? Order;
        // The placed nodes (counted when they join and when they leave; exact after a walk), and the
        // work of the comparisons since the last change.
        public long Size;
        public long Work;
    }

    // ---- Reads (several threads at once, while the store is not changed) ----

    bool IXdmDocumentOrder.TryCompareDocumentOrder(XdmNode a, XdmNode b, out int result)
    {
        result = 0;
        if (_changedTrees is not { } changed || !changed.TryGetValue(a.TreeOrdinal, out var trees))
            return false;
        // Once the index of the live trees is built: both keys from it, (root, place + 1) or (id, 0), when
        // both nodes are in it or no subtree was taken out. This is the same order as the general way.
        if (OrderModeForTests != 2 && Volatile.Read(ref trees.Live.Order) is { } live)
        {
            var (majorA, placeA) = node(a);
            var (majorB, placeB) = node(b);
            if ((placeA > 0 && placeB > 0) || trees.Detached.Roots.Count == 0)
            {
                result = majorA != majorB ? majorA.CompareTo(majorB) : placeA.CompareTo(placeB);
                return true;
            }

            (ulong, long) node(XdmNode n) => n.AsksStoreForOrder && live.TryGetValue(n.Id, out var at) ? (at.Root.Value, at.Position + 1L) : (n.Id.Value, 0L);
        }
        var x = Locate(a, trees);
        var y = Locate(b, trees);
        result = x.Major != y.Major ? x.Major.CompareTo(y.Major)
            : x.Part is null || y.Part is null ? (x.Part is null ? 0 : 1) - (y.Part is null ? 0 : 1)
            : x.Position >= 0 && y.Position >= 0 ? x.Position.CompareTo(y.Position)
            // One key from the index and one from the path: another thread built the index between them.
            : ComparePaths(x.Node ?? Stored(a.Id)!, y.Node ?? Stored(b.Id)!, x.Part);
        return true;
    }

    // Major is the root's id for a placed node (Part not null), else the node's id. Position is the
    // place in the walk, or -1 when the part's index is not built; Node is then the stored node.
    private (ulong Major, long Position, XdmNode? Node, Part? Part) Locate(XdmNode node, ChangedTrees trees)
    {
        (ulong, long, XdmNode?, Part?) notPlaced = (node.Id.Value, -1, null, null);
        if (!node.AsksStoreForOrder)
            return notPlaced;
        var live = Index(trees.Live);
        if (live is not null && live.TryGetValue(node.Id, out var at))
            return (at.Root.Value, at.Position, null, trees.Live);
        var detached = trees.Detached.Roots.Count > 0 ? Index(trees.Detached) : null;
        if (detached is not null && detached.TryGetValue(node.Id, out at))
            return (at.Root.Value, at.Position, null, trees.Detached);
        if (live is not null && (detached is not null || trees.Detached.Roots.Count == 0))
            return notPlaced;
        // The path of the stored node. Its work counts for a part whose index is not built.
        if (Stored(node.Id) is not { } stored)
            return notPlaced;
        long work = PathKey;
        var placed = PathToTop(stored, out var root, ref work);
        var charged = live is null ? trees.Live : trees.Detached;
        Interlocked.Add(ref charged.Work, work);
        var part = !placed ? null : trees.Live.Roots.Contains(root) ? trees.Live : trees.Detached.Roots.Contains(root) ? trees.Detached : null;
        return part is null ? notPlaced : (root.Value, -1, stored, part);
    }

    // The part's index: built once the comparisons since the part's last change did the work of a walk.
    private Dictionary<NodeId, (NodeId Root, int Position)>? Index(Part part)
    {
        if (OrderModeForTests == 2)
            return null;
        if (Volatile.Read(ref part.Order) is { } order)
            return order;
        if (OrderModeForTests == 0 && Interlocked.Read(ref part.Work) < Interlocked.Read(ref part.Size) * WalkedNode)
            return null;
        return Build(part);
    }

    // The walk of a part's roots, in its own method: a lambda in Index made its closure at each call.
    private Dictionary<NodeId, (NodeId Root, int Position)> Build(Part part)
    {
        var order = new Dictionary<NodeId, (NodeId Root, int Position)>();
        foreach (var root in part.Roots)
        {
            long ignored = 0;
            if (Stored(root) is not { } rootNode || !PathToTop(rootNode, out var top, ref ignored) || top != root)
                continue;
            var position = 0;
            Visit(rootNode, node => order.TryAdd(node.Id, (root, position++)));
        }
        Interlocked.Exchange(ref part.Size, order.Count);
        Volatile.Write(ref part.Order, order);
        return order;
    }

    // Two placed nodes of one root: the first step where their paths differ decides; an ancestor first.
    private int ComparePaths(XdmNode a, XdmNode b, Part part)
    {
        if (a.Id == b.Id)
            return 0;
        int depthA = Depth(a), depthB = Depth(b), result;
        long work = (depthA + depthB) * ParentStep;
        XdmNode x = a, y = b;
        for (var d = depthA; d > depthB; d--)
            x = Up(x)!;
        for (var d = depthB; d > depthA; d--)
            y = Up(y)!;
        if (x.Id == y.Id)
            result = depthA > depthB ? 1 : -1;
        else
        {
            while (Up(x)!.Id != Up(y)!.Id)
            {
                x = Up(x)!;
                y = Up(y)!;
            }
            var parent = Up(x)!;
            result = IndexIn(parent, x, ref work).CompareTo(IndexIn(parent, y, ref work));
        }
        Interlocked.Add(ref part.Work, work);
        return result;

        int Depth(XdmNode node)
        {
            var depth = 0;
            for (var n = Up(node); n is not null; n = Up(n))
                depth++;
            return depth;
        }
    }

    // ---- The rule of placed nodes, the same in both ways ----

    // The walk of a subtree through consistent links (a node, its attributes, its children). visit says
    // whether the node is new; the walk does not go below a node that is not new. Returns the visits.
    // A list that holds a node more than once: the index walk keeps the first entry, but a counting walk
    // (visit always true) counts the node and its subtree once for each entry, so a counted size can be
    // larger than the placed nodes. The limit: each walk stops after as many visits as there are stored
    // nodes and taken-out roots, and the next index build sets the exact size.
    private long Visit(XdmNode subtree, Func<XdmNode, bool> visit)
    {
        long count = 0, limit = _nodes.Count + (_detached?.Count ?? 0) + 1;
        var pending = new Stack<XdmNode>();
        pending.Push(subtree);
        while (pending.Count > 0 && count <= limit)
        {
            var node = pending.Pop();
            if (!visit(node))
                continue;
            count++;
            IReadOnlyList<NodeId> children;
            switch (node)
            {
                case XdmElement element:
                    foreach (var id in element.Attributes)
                    {
                        if (Listed(id, node) is XdmAttribute attribute && visit(attribute))
                            count++;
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
                if (Listed(children[i], node) is { } child and not XdmAttribute)
                    pending.Push(child);
            }
        }
        return count;
    }

    // A listed node that a walk visits: in the node table, its Parent the list's owner, and not the root
    // of a subtree that an update took out.
    private XdmNode? Listed(NodeId id, XdmNode owner)
        => _nodes.GetValueOrDefault(id) is { } node && node.Parent == owner.Id && _detached?.ContainsKey(id) != true ? node : null;

    // The stored parent of a node, or null at a top: no parent, a parent not stored, or a taken-out root.
    private XdmNode? Up(XdmNode node)
        => node.Parent is { } parent && parent != NodeId.None && _detached?.ContainsKey(node.Id) != true ? Stored(parent) : null;

    // Walks up to the top. False when a link is not consistent (the parent does not list the node) or
    // the parents make a cycle: the node is then not placed.
    private bool PathToTop(XdmNode node, out NodeId root, ref long work)
    {
        for (var steps = 0; Up(node) is { } up; steps++)
        {
            work += ParentStep;
            if (steps > _nodes.Count || IndexIn(up, node, ref work) < 0)
            {
                root = default;
                return false;
            }
            node = up;
        }
        root = node.Id;
        return true;
    }

    // The place of a node in its parent's lists, attributes first; -1 when not listed.
    private static long IndexIn(XdmNode parent, XdmNode node, ref long work)
    {
        if (node is XdmAttribute)
            return parent is XdmElement e ? Find(e.Attributes, node.Id, ref work) : -1;
        var children = parent switch { XdmElement e => e.Children, XdmDocument d => d.Children, _ => null };
        var at = children is null ? -1 : Find(children, node.Id, ref work);
        return at < 0 ? -1 : (1L << 32) + at;
    }

    // The first entry of id. The list types of this store's nodes are scanned as spans (vectorized).
    private static int Find(IReadOnlyList<NodeId> list, NodeId id, ref long work)
    {
        var (at, entry) = list switch
        {
            List<NodeId> l => (CollectionsMarshal.AsSpan(l).IndexOf(id), SpanEntry),
            ImmutableArray<NodeId> a => (a.AsSpan().IndexOf(id), SpanEntry),
            NodeId[] a => (a.AsSpan().IndexOf(id), SpanEntry),
            _ => (Loop(list, id), LoopEntry),
        };
        work += entry * (at < 0 ? list.Count : at + 1);
        return at;

        static int Loop(IReadOnlyList<NodeId> list, NodeId id)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] == id)
                    return i;
            }
            return -1;
        }
    }

    private XdmNode? Stored(NodeId id) => _nodes.GetValueOrDefault(id) ?? _detached?.GetValueOrDefault(id);

    // The part whose recorded root a node's path leads to, or null when the node is not placed.
    private Part? PartOf(XdmNode node)
    {
        long ignored = 0;
        if (_changedTrees?.GetValueOrDefault(node.TreeOrdinal) is not { } trees || !PathToTop(node, out var root, ref ignored))
            return null;
        return trees.Live.Roots.Contains(root) ? trees.Live : trees.Detached.Roots.Contains(root) ? trees.Detached : null;
    }

    // ---- Updates (one thread, with no reads at the same time) ----

    /// <summary>
    /// Records that the order of the tree that holds <paramref name="node"/> is not the order of its
    /// ids. A copy modify expression calls it for each copy, once the copies are in this store.
    /// </summary>
    internal void TreeOrderChanged(XdmNode node)
    {
        _lastPlaced = default;
        Record(Stored(node.Id) ?? node, out _);
    }

    // The part of the tree that holds a placed node, recorded when it was not; its order is forgotten.
    private Part? Record(XdmNode node, out bool recorded)
    {
        recorded = false;
        long ignored = 0;
        if (!PathToTop(node, out var root, ref ignored) || Stored(root) is not { } rootNode)
            return null;
        _changedTrees ??= [];
        if (!_changedTrees.TryGetValue(rootNode.TreeOrdinal, out var trees))
            _changedTrees[rootNode.TreeOrdinal] = trees = new ChangedTrees();
        var part = trees.Detached.Roots.Contains(root) ? trees.Detached : trees.Live;
        Forget(part);
        if (part.Roots.Add(root))
        {
            recorded = true;
            part.Size += Mark(rootNode);
        }
        return part;
    }

    // Marks a subtree's nodes, so that CompareDocumentOrder asks this store for them; returns their number.
    private long Mark(XdmNode subtree) => Visit(subtree, static node => { node.AskStoreForOrder(); return true; });

    // A node an update put under a parent: it joins the parent's tree, which is recorded, and is marked.
    private void Placed(NodeId child, NodeId parent)
    {
        if (_nodes.GetValueOrDefault(child) is { AsksStoreForOrder: true } existing
            && _changedTrees?.GetValueOrDefault(existing.TreeOrdinal) is { } old)
        {
            // A marked node may be placed already (a host's list): its old keys are not used again, and a
            // root that a list puts under a node is a root no more.
            _lastPlaced = default;
            Forget(old.Live);
            Forget(old.Detached);
            if (old.Live.Roots.Contains(child) || old.Detached.Roots.Contains(child))
            {
                var was = old.Live.Roots.Remove(child) ? old.Live : old.Detached;
                old.Detached.Roots.Remove(child);
                _detached?.Remove(child);
                was.Size = Math.Max(0, was.Size - Visit(existing, static _ => true));
            }
        }
        JoinTree(child, parent);
        if (_nodes.GetValueOrDefault(child) is not { } childNode || _nodes.GetValueOrDefault(parent) is not { } parentNode)
            return;
        Part? part;
        var recorded = false;
        if (_lastPlaced.Parent == parent && _lastPlaced.Part is { } same)
            Forget(part = same);
        else
            _lastPlaced = (parent, part = Record(parentNode, out recorded));
        var count = Mark(childNode);
        if (part is not null && !recorded)
            part.Size += count;
    }

    // Called before a node leaves its parent's list or the node table (delete, replace node, replace
    // value of an element, replace attribute, the merge of text nodes). When it was placed, its subtree
    // leaves the part; an element or document with children is then the root of a taken-out subtree,
    // which keeps its order for a host that holds it. Only the parts of the node's ordinal are forgotten.
    private void Detach(NodeId id)
    {
        _lastPlaced = default;
        if (_changedTrees is null || _nodes.GetValueOrDefault(id) is not { } node || _detached?.ContainsKey(id) == true
            || PartOf(node) is not { } part)
            return;
        Forget(part);
        var count = Visit(node, static _ => true);
        part.Size = Math.Max(0, part.Size - count);
        if (node is not (XdmElement { Children.Count: > 0 } or XdmDocument { Children.Count: > 0 }))
            return;
        var detached = _changedTrees[node.TreeOrdinal].Detached;
        (_detached ??= [])[id] = node;
        detached.Roots.Add(id);
        detached.Size += count;
        Forget(detached);
    }

    // A new object for an id that the store holds (a host's RegisterNode), now in the node table: its
    // lists can differ. The old and the new object are marked also when no tree is recorded yet, so that a
    // host's old object keeps the place of its node when its tree is recorded later. When trees are
    // recorded, the new object's subtree is marked and the parts of its ordinal are forgotten.
    private void Reregister(XdmNode old, XdmNode replacement)
    {
        old.AskStoreForOrder();
        replacement.AskStoreForOrder();
        if (_changedTrees is null)
            return;
        _lastPlaced = default;
        if (PartOf(old) is { } before)
            before.Size = Math.Max(0, before.Size - Visit(old, static _ => true));
        foreach (var ordinal in new[] { old.TreeOrdinal, replacement.TreeOrdinal })
        {
            if (_changedTrees!.GetValueOrDefault(ordinal) is { } trees)
            {
                Forget(trees.Live);
                Forget(trees.Detached);
            }
        }
        var count = Mark(replacement);
        if (PartOf(replacement) is { } after)
            after.Size += count;
    }

    private static void Forget(Part part)
    {
        part.Order = null;
        part.Work = 0;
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
