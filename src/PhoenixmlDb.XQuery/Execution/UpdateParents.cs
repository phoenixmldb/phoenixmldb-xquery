using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// The parent of an update target as its store lists it. A node's <see cref="XdmNode.Parent"/> is set by
/// every tree this library builds; a host that builds a tree itself (<see cref="IUpdatableNodeStore.AddNode"/>,
/// <see cref="IUpdatableNodeStore.AppendChild"/>) may leave it unset while the parent lists the node. Then an
/// insert before or after and a replace node were dropped with no error, or refused as if the node had no
/// parent (XUDY0029, XUDY0009), and a delete removed the node while its parent still listed it.
/// </summary>
/// <remarks>
/// With <see cref="XdmNode.Parent"/> set, that is the parent, at no cost. Without it, the nodes of the store
/// are read once for the node (<see cref="InMemoryUpdatableNodeStore"/> and <see cref="XdmDocumentStore"/>;
/// another store is not read, and the node has no parent). A node that two parents list is
/// <c>phx:XUDY9002</c>: the store is not a tree, and nothing is changed. The parent of an attribute is the element
/// whose Attributes list it; two such elements are phx:XUDY9002 too.
/// <para>
/// An <see cref="XdmDocumentStore"/> is changed by id, so there the parent is that of the node the store holds
/// under the node's id, read once for each id and kept for the whole list: an update applied earlier in the list
/// does not change the parent a later one uses. The parents are found before the first change.
/// </para>
/// </remarks>
internal sealed class UpdateParents
{
    private readonly Dictionary<(object Store, NodeId Id), NodeId?> _found = [];

    /// <summary>The parent of <paramref name="node"/> in <paramref name="store"/>, or <c>null</c> when it has none.</summary>
    internal NodeId? Of(XdmNode node, IUpdatableNodeStore? store)
    {
        if (store is XdmDocumentStore documents)
        {
            var heldKey = ((object)store, node.Id);
            if (!_found.TryGetValue(heldKey, out var heldParent))
            {
                var held = documents.GetNode(node.Id) ?? node;
                heldParent = UpdateTargets.HasParent(held) ? held.Parent : Find(held, store);
                _found[heldKey] = heldParent;
            }
            return heldParent;
        }
        if (UpdateTargets.HasParent(node))
            return node.Parent;
        if (store is null)
            return null;
        var key = ((object)store, node.Id);
        if (!_found.TryGetValue(key, out var parent))
        {
            parent = Find(node, store);
            _found[key] = parent;
        }
        return parent;
    }

    /// <summary>The parent of a node whose <see cref="XdmNode.Parent"/> is not set: the node that lists it among its children (an attribute: among its attributes).</summary>
    internal static NodeId? Find(XdmNode node, IUpdatableNodeStore? store)
    {
        IEnumerable<XdmNode>? nodes = store switch
        {
            InMemoryUpdatableNodeStore memory => memory.AllNodes,
            XdmDocumentStore documents => documents.HeldNodes,
            _ => null,
        };
        if (nodes is null)
            return null;
        NodeId? parent = null;
        foreach (var candidate in nodes)
        {
            var lists = node is XdmAttribute
                ? candidate is XdmElement element && element.Attributes.Contains(node.Id)
                : candidate is XdmElement or XdmDocument && candidate.Id != node.Id && store!.GetChildren(candidate.Id).Contains(node.Id);
            if (!lists)
                continue;
            if (parent is { } first && first != candidate.Id)
            {
                throw new XQueryRuntimeException("XUDY9002",
                    $"The store lists node {node.Id.Value} ({node.NodeKind} node) under two nodes ({first.Value} and {candidate.Id.Value}); "
                    + "it is not a tree, and nothing was changed")
                {
                    ErrorNamespaceUri = PendingUpdateApplicator.PhxErrorNamespace,
                    ErrorPrefix = "phx",
                };
            }
            parent = candidate.Id;
        }
        return parent;
    }
}
