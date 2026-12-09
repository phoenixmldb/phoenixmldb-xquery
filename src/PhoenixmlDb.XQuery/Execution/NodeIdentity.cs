using System.Runtime.CompilerServices;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// Node identity and document order of one run, for nodes that may come from more than one store.
/// Every node has an owner: its store, or for a node with no store, the run's node provider (the
/// store that holds its relatives). The key of a node is (tree ordinal, the owner's number, the
/// node's place in its owner): within one owner, identity is the tree ordinal and id and order is
/// Core's <see cref="XdmNode.CompareDocumentOrder"/>, as before; two owners are two sets of trees,
/// ordered by their numbers, so the nodes of one tree are never mixed with another's.
/// </summary>
/// <remarks>
/// A node with no store takes the run's provider as owner: a provider that is not a node store can
/// give a new object for each read of one node, and those objects are one node. A host that gives
/// nodes of two such providers to one query attaches a store to them (XdmNode.AttachStore).
/// One object per run, made from the run's context, never kept in a plan (plans are shared).
/// </remarks>
internal sealed class NodeIdentity
{
    private static readonly ConditionalWeakTable<object, StrongBox<long>> s_ownerNumbers = new();
    private static long s_nextOwnerNumber;

    /// <summary>The owner of nodes with no store when the run has no node provider.</summary>
    private static readonly object s_noProvider = new();

    /// <summary>For a context with no provider, and for callers with no query context.</summary>
    internal static readonly NodeIdentity WithoutProvider = new(null);

    private readonly object _contextOwner;

    internal NodeIdentity(INodeProvider? provider)
    {
        _contextOwner = (object?)provider ?? s_noProvider;
        Nodes = new NodeComparer(this);
        Items = new ItemComparer(this);
    }

    /// <summary>The identity of the run of <paramref name="context"/>.</summary>
    internal static NodeIdentity For(Ast.ExecutionContext? context)
        => (context as QueryExecutionContext)?.Identity ?? WithoutProvider;

    /// <summary>The next owner number (one counter for all owners, so the order stays total).</summary>
    internal static long NextOwnerNumber() => Interlocked.Increment(ref s_nextOwnerNumber);

    /// <summary>
    /// The number of an owner: the engine's stores took theirs when they were made (<see cref="IOrderedOwner"/>);
    /// any other owner gets one the first time it is met, the same for the whole process.
    /// </summary>
    internal static long OwnerNumber(object owner)
        => owner is IOrderedOwner ordered
            ? ordered.OwnerNumber
            : s_ownerNumbers.GetValue(owner, static _ => new StrongBox<long>(NextOwnerNumber())).Value;

    private object OwnerOf(XdmNode node) => (object?)node.Store ?? _contextOwner;

    /// <summary>The same node (`is`).</summary>
    internal bool Same(XdmNode a, XdmNode b)
        => ReferenceEquals(a, b) || (a.DocumentOrderKey == b.DocumentOrderKey && ReferenceEquals(OwnerOf(a), OwnerOf(b)));

    /// <summary>Document order: tree ordinal, then owner, then Core's order within the owner.</summary>
    internal int Compare(XdmNode a, XdmNode b)
    {
        var byOrdinal = a.TreeOrdinal.CompareTo(b.TreeOrdinal);
        if (byOrdinal != 0) return byOrdinal;
        var oa = OwnerOf(a);
        var ob = OwnerOf(b);
        if (!ReferenceEquals(oa, ob))
            return OwnerNumber(oa).CompareTo(OwnerNumber(ob));
        return XdmNode.CompareDocumentOrder(a, b);
    }

    /// <summary>Nodes compared by <see cref="Same"/>: the path-step and sort sets, which compared the key.</summary>
    internal IEqualityComparer<XdmNode> Nodes { get; }

    /// <summary>
    /// Items compared as nodes by <see cref="Same"/>, other items by reference. A namespace node (its id is made
    /// up per element, so two elements' namespace nodes can share one) and a node with no id are compared by
    /// reference, as the set operators did.
    /// </summary>
    internal IEqualityComparer<object> Items { get; }

    private static bool Keyed(object item, out XdmNode node)
    {
        node = (item as XdmNode)!;
        return node is not null and not XdmNamespace && node.Id.Value != 0;
    }

    private sealed class NodeComparer(NodeIdentity identity) : IEqualityComparer<XdmNode>
    {
        public bool Equals(XdmNode? x, XdmNode? y) => x is not null && y is not null ? identity.Same(x, y) : ReferenceEquals(x, y);
        public int GetHashCode(XdmNode obj) => obj.DocumentOrderKey.GetHashCode();
    }

    private sealed class ItemComparer(NodeIdentity identity) : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y)
            => x is not null && y is not null && Keyed(x, out var a) && Keyed(y, out var b) ? identity.Same(a, b) : ReferenceEquals(x, y);

        // The key alone: equal nodes have equal keys (the owner only separates nodes that share one).
        public int GetHashCode(object obj)
            => Keyed(obj, out var n) ? n.DocumentOrderKey.GetHashCode() : RuntimeHelpers.GetHashCode(obj);
    }
}
