using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;

namespace PhoenixmlDb.XQuery.Functions;

/// <summary>fn:innermost($nodes as node()*) as node()*</summary>
public sealed class InnermostFunction : XQueryFunction
{
    public override QName Name => new(FunctionNamespaces.Fn, "innermost");
    public override XdmSequenceType ReturnType => XdmSequenceType.ZeroOrMoreItems;
    public override IReadOnlyList<FunctionParameterDef> Parameters =>
        [new() { Name = new QName(NamespaceId.None, "nodes"), Type = XdmSequenceType.ZeroOrMoreNodes }];

    public override ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, Ast.ExecutionContext context)
    {
        // Return nodes that have no descendants in the set, in document order
        var nodes = arguments[0] is IList<object?> list ? list : arguments[0] is IEnumerable<object?> seq ? seq.ToList() : [arguments[0]];

        // Type check: all items must be nodes
        foreach (var item in nodes)
        {
            if (item != null && item is not XdmNode)
                throw context.Error("XPTY0004", $"Argument to fn:innermost contains a non-node item of type {item.GetType().Name}");
        }

        if (nodes.Count <= 1) return ValueTask.FromResult(arguments[0]);

        var qec = context as Execution.QueryExecutionContext;
        // Deduplicate by document-order key, preserving first occurrence. Keying on
        // DocumentOrderKey (not bare NodeId) keeps distinct cross-store nodes that share a
        // NodeId from collapsing into one (issue #188).
        var seen = new HashSet<XdmNode>(PhoenixmlDb.XQuery.Execution.NodeIdentity.For(context).Nodes);
        var nodeList = new List<XdmNode>();
        foreach (var n in nodes.OfType<XdmNode>())
        {
            if (seen.Add(n))
                nodeList.Add(n);
        }
        // The ancestor test compares nodes, by the key that identifies a node, not ids: the nodes
        // can be of two stores, and two stores give the same ids. With ids, a node of one store
        // whose parent had the id of a node of the other store was taken for that node's
        // descendant, and that node was dropped. Each parent is read in the store of the node
        // below it.
        var result = new List<XdmNode>();
        foreach (var node in nodeList)
        {
            bool hasDescendantInSet = false;
            // Check if any other node in the set has this node as an ancestor
            foreach (var other in nodeList)
            {
                if (ReferenceEquals(other, node)) continue;
                for (var current = other; current.Parent is { } parentId && parentId != NodeId.None;)
                {
                    if (ParentOf(current, parentId, qec, context) is not XdmNode parent)
                        break;
                    if (PhoenixmlDb.XQuery.Execution.NodeIdentity.For(context).Same(parent, node))
                    {
                        hasDescendantInSet = true;
                        break;
                    }
                    current = parent;
                }
                if (hasDescendantInSet) break;
            }
            if (!hasDescendantInSet)
                result.Add(node);
        }
        // Sort by document order (NodeId)
        result.Sort(PhoenixmlDb.XQuery.Execution.NodeIdentity.For(context).Compare);
        // Return as object?[] (sequence), not List<object?> (which means XDM array)
        return ValueTask.FromResult<object?>(result.Count == 0 ? null
            : result.Count == 1 ? (object?)result[0] : result.Cast<object?>().ToArray());
    }

    // A node of a store gets its parent only from that store. Only a node that no store holds is
    // read in the query's stores: with a fallback to the query's store, a parent id that the node's
    // own store did not know named a node of another tree there.
    private static XdmNode? ParentOf(XdmNode current, NodeId parentId, Execution.QueryExecutionContext? qec, Ast.ExecutionContext context)
        => qec != null ? qec.LoadNode(current, parentId)
            : current.Store is { } own ? own.GetNode(parentId)
            : context.NodeStore?.GetNode(parentId);
}
