using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery;

/// <summary>
/// The document order of the documents loaded with a document order key
/// (<see cref="LoadFromString(string, string?, ReadOnlySpan{byte})"/>): the keyed trees.
/// </summary>
/// <remarks>
/// <para>
/// At its first keyed load the store takes one tree ordinal, <c>K</c>, from the counter of all
/// stores, and every node of every keyed tree gets it. No other store or tree has <c>K</c>, so a
/// keyed node and any other node are ordered by their ordinals alone. This store answers every
/// pair of nodes with <c>K</c>, by the key (the document order key's bytes, the document's
/// <see cref="DocumentId"/>, the node's id). The key is unique per node, so the order is total.
/// Within one tree it is the order of the ids, as for a document loaded without a key.
/// </para>
/// <para>
/// Core asks the store only when one of the two nodes is marked (<see cref="XdmNode.AskStoreForOrder"/>;
/// this store marks its own nodes, <see cref="IXdmStoreMarksOrder"/>), and compares two unmarked
/// nodes by id. So the store keeps this rule: every node object with ordinal <c>K</c> and this
/// store as its <see cref="XdmNode.Store"/> is marked. An unmarked node with <c>K</c> would be
/// compared by id with another, and by key with a marked one, and the order could form a cycle.
/// A store with no keyed load marks nothing, and Core never asks it.
/// </para>
/// </remarks>
public sealed partial class XdmDocumentStore : IXdmDocumentOrder, IXdmStoreMarksOrder
{
    // K: the tree ordinal of every keyed tree of this store; 0 until the first keyed load.
    private ulong _keyedTreeOrdinal;

    // The document order key of each keyed load, by the DocumentId the load gave its document.
    private Dictionary<DocumentId, byte[]>? _documentOrderKeys;

    /// <summary>
    /// Registers the parsed nodes of a keyed load: ordinal <c>K</c>, this store, marked. The key is
    /// recorded before any node is registered, so a node is never registered without one.
    /// </summary>
    private void RegisterKeyedNodes(IEnumerable<XdmNode> nodes, DocumentId document, byte[] documentOrderKey)
    {
        if (_keyedTreeOrdinal == 0)
            _keyedTreeOrdinal = TreeOrdinalAllocator.NextParseOrdinal();
        (_documentOrderKeys ??= [])[document] = documentOrderKey;
        foreach (var node in nodes)
        {
            node.TreeOrdinal = _keyedTreeOrdinal;
            node.AskStoreForOrder();
            node.AttachStore(this);
            _nodes[node.Id] = node;
        }
    }

    // The keyed tree of each node an update put into one, where the node's Document is another
    // tree: a copy keeps the Document of the node it copies, and a constructed node has its own.
    private Dictionary<NodeId, DocumentId>? _keyedTreeOfAddedNode;

    /// <summary>
    /// The keyed tree a node with ordinal <c>K</c> is in: the tree an update put it into, else the
    /// document of its load. A namespace node is in its element's tree (its id is made up).
    /// </summary>
    private DocumentId KeyedTreeOf(XdmNode node)
    {
        if (_keyedTreeOfAddedNode is { } added)
        {
            if (added.TryGetValue(node.Id, out var tree))
                return tree;
            if (node is XdmNamespace { Parent: { } element } && added.TryGetValue(element, out tree))
                return tree;
        }
        return node.Document;
    }

    /// <summary>
    /// After an update linked <paramref name="child"/> under <paramref name="parent"/>: when the
    /// parent is in a keyed tree, the child and its attributes and descendants are put into that
    /// tree. Each takes ordinal <c>K</c> (in place of the construction epoch, or the ordinal of the
    /// tree it was copied from), is marked, and records the tree when its Document is another.
    /// Within the tree, nodes are in the order of their ids, as in a tree loaded without a key, so
    /// the new nodes come after the nodes that were there.
    /// </summary>
    private void AddToKeyedTree(NodeId parent, NodeId child)
    {
        var keyed = _keyedTreeOrdinal;
        if (keyed == 0 || _nodes.GetValueOrDefault(parent) is not { } parentNode || parentNode.TreeOrdinal != keyed)
            return;
        var tree = KeyedTreeOf(parentNode);
        var seen = new HashSet<NodeId>();
        var pending = new Stack<NodeId>();
        pending.Push(child);
        while (pending.TryPop(out var id))
        {
            if (!seen.Add(id) || _nodes.GetValueOrDefault(id) is not { } node)
                continue;
            if (node.Document != tree)
                (_keyedTreeOfAddedNode ??= [])[node.Id] = tree;
            else
                _keyedTreeOfAddedNode?.Remove(node.Id);
            node.TreeOrdinal = keyed;
            node.AskStoreForOrder();
            switch (node)
            {
                case XdmElement element:
                    foreach (var attribute in element.Attributes)
                        pending.Push(attribute);
                    foreach (var grandchild in element.Children)
                        pending.Push(grandchild);
                    break;
                case XdmDocument document:
                    foreach (var grandchild in document.Children)
                        pending.Push(grandchild);
                    break;
            }
        }
    }

    private byte[] DocumentOrderKeyOf(DocumentId tree, XdmNode node)
        => _documentOrderKeys is not null && _documentOrderKeys.TryGetValue(tree, out var key)
            ? key
            : throw new InvalidOperationException(
                $"Node {node.Id.Value} ({node.NodeKind}) has the tree ordinal of this store's keyed documents, "
                + $"but document {tree.Value} was not loaded with a document order key. Its document order is unknown.");

    /// <summary>
    /// The order of two nodes with ordinal <c>K</c>: by the document order key's bytes (unsigned,
    /// a shorter prefix first), then the document's <see cref="DocumentId"/> (the order of the
    /// loads), then the node's id. <c>false</c> for any other ordinal: their ids give the order.
    /// </summary>
    /// <remarks>
    /// Reads only; safe on several threads at once while the store is not changed. Never calls
    /// <see cref="XdmNode.CompareDocumentOrder"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// A node has ordinal <c>K</c>, and its document was not loaded with a key (a broken rule of
    /// this store, never an order made up).
    /// </exception>
    bool IXdmDocumentOrder.TryCompareDocumentOrder(XdmNode a, XdmNode b, out int result)
    {
        var keyed = _keyedTreeOrdinal;
        if (keyed == 0 || a.TreeOrdinal != keyed || b.TreeOrdinal != keyed)
        {
            result = 0;
            return false;
        }
        var treeA = KeyedTreeOf(a);
        var treeB = KeyedTreeOf(b);
        var keyA = DocumentOrderKeyOf(treeA, a);
        var keyB = DocumentOrderKeyOf(treeB, b);
        if (treeA != treeB)
        {
            result = keyA.AsSpan().SequenceCompareTo(keyB);
            if (result == 0)
                result = treeA.Value.CompareTo(treeB.Value);
            return true;
        }
        result = a.Id.CompareTo(b.Id);
        return true;
    }
}
