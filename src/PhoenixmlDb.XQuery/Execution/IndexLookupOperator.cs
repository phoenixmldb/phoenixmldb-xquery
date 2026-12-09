using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// Physical operator that produces nodes by consulting an indexer rather than
/// scanning the input. The optimizer emits this when an index covers the path
/// shape. Runtime dispatch is delegated via <see cref="LookupAsync"/> — the
/// adapter in <c>PhoenixmlDb.Indexing</c> wires the actual indexer invocation.
/// </summary>
public sealed class IndexLookupOperator : PhysicalOperator
{
    /// <summary>The index name returned by <see cref="Optimizer.IndexCoverage.IndexName"/>.</summary>
    public required string IndexName { get; init; }

    /// <summary>The predicate to resolve against the index (equality or range).</summary>
    public required IndexPredicate Predicate { get; init; }

    /// <summary>
    /// The fraction of the container's nodes this lookup is estimated to match
    /// (0..1), as supplied by the index catalog (e.g. from a value histogram).
    /// When set, the cost model multiplies it by the container node count to
    /// estimate cardinality instead of using a predicate-shape constant. Null
    /// means "no value-specific estimate" — the cost model falls back to the
    /// constant for the predicate shape.
    /// </summary>
    public double? EstimatedSelectivity { get; init; }

    /// <summary>
    /// Runtime callback that dispatches to the indexing layer. Returns the
    /// matching items (typically <c>XdmNode</c> instances). When unset, the context's
    /// <see cref="QueryExecutionContext.IndexLookupResolver"/> is used, and with neither the
    /// operator throws. The <c>object</c> argument is the <see cref="Predicate"/>.
    /// </summary>
    public Func<string, object, QueryExecutionContext, IAsyncEnumerable<object?>>? LookupAsync { get; init; }

    /// <summary>
    /// The element steps of the path that the planner matched, root first, each with its namespace URI.
    /// When it and <see cref="ExpectedAttribute"/> are set, every item that the index returns must be an
    /// element that the path selects: its name, the names of its ancestors up to a document node, and
    /// an attribute with the name of <see cref="ExpectedAttribute"/>. Any other item is
    /// <c>phx:XPDY9003</c>, raised before the item is returned, so it is never a result or an update
    /// target. When neither is set (an operator that a host makes), nothing is checked; setting only
    /// one of them is an <see cref="ArgumentException"/> when the lookup starts.
    /// </summary>
    public IReadOnlyList<Optimizer.IndexPathStep>? ExpectedElementPath { get; init; }

    /// <summary>
    /// The attribute of the path that the planner matched, with its namespace URI (see
    /// <see cref="ExpectedElementPath"/>).
    /// </summary>
    public Optimizer.IndexPathStep? ExpectedAttribute { get; init; }

    public override async IAsyncEnumerable<object?> ExecuteAsync(QueryExecutionContext context)
    {
        if ((ExpectedElementPath is null) != (ExpectedAttribute is null))
        {
            throw new ArgumentException(
                $"The index lookup on '{IndexName}' has only one of ExpectedElementPath and ExpectedAttribute; "
                + "set both to check the nodes that the index returns, or neither.",
                ExpectedElementPath is null ? nameof(ExpectedElementPath) : nameof(ExpectedAttribute));
        }

        QueryExecutionContext.Trace(context, this);
        // A predicate slot may carry a VariableComparand sentinel (when the
        // optimizer recognized `@attr = $var`) instead of a plan-time literal.
        // Resolve it to the variable's bound CLR value now, before dispatch, so
        // the indexing layer sees the same literal shape a `@attr = "lit"` query
        // would have produced. A pure-literal predicate reconstructs identically.
        var resolved = ResolvePredicate(Predicate, context);

        // Inline delegate wins — keeps unit tests free to wire a mock without
        // standing up an IIndexLookupResolver. Production callers attach a
        // resolver to the context; tests that just inspect plan shape neither.
        var stream = LookupAsync != null
            ? LookupAsync(IndexName, resolved, context)
            : context.IndexLookupResolver?.ResolveAsync(IndexName, resolved, context);

        if (stream == null)
        {
            // This yielded nothing. An index lookup with no way to consult the index has no
            // correct result, and an empty one reads as "no document matches": a host whose
            // optimizer planned index lookups but whose execution path never attached a
            // resolver answered count(collection() ! /book[@isbn='x']) with 0 when indexing
            // was on and 1 when it was off (xquery#23). The same shape as the element
            // constructor without an INodeBuilder: fail on the wiring, not on the data.
            throw new InvalidOperationException(
                $"An index lookup on '{IndexName}' was planned, but neither the operator nor the "
                + "execution context supplies a way to consult the index (LookupAsync / "
                + "QueryExecutionContext.IndexLookupResolver). A host that plans index lookups "
                + "must attach a resolver to every context that executes them.");
        }

        await foreach (var item in stream)
        {
            if (ExpectedElementPath is { } path && ExpectedAttribute is { } attribute && !IsSelected(item, path, attribute, context))
            {
                throw new XQueryRuntimeException("XPDY9003",
                    $"The index '{IndexName}' returned {Describe(item)}, which the path {PathText(path, attribute)} "
                    + "does not select; nothing was changed")
                {
                    ErrorNamespaceUri = PendingUpdateApplicator.PhxErrorNamespace,
                    ErrorPrefix = "phx",
                };
            }
            yield return item;
        }
    }

    /// <summary>
    /// True when <paramref name="item"/> is an element that <paramref name="path"/> and
    /// <paramref name="attributeName"/> select: the last element step's name, the earlier steps' names on
    /// its ancestors with a document node above the first, and an attribute named
    /// <paramref name="attributeName"/>. The parent of a node is the one its store lists it under when
    /// its Parent is not set (<see cref="UpdateTargets.ParentOf"/>; a host can build a tree that way).
    /// </summary>
    private static bool IsSelected(object? item, IReadOnlyList<Optimizer.IndexPathStep> path, Optimizer.IndexPathStep attributeName,
        QueryExecutionContext context)
    {
        if (item is not XdmElement element || path.Count == 0)
            return false;
        var hasAttribute = false;
        foreach (var id in element.Attributes)
        {
            if (context.LoadNode(element, id) is XdmAttribute a && HasName(a, a.Namespace, a.LocalName, attributeName, context))
            {
                hasAttribute = true;
                break;
            }
        }
        if (!hasAttribute)
            return false;
        XdmNode current = element;
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (current is not XdmElement e || !HasName(e, e.Namespace, e.LocalName, path[i], context))
                return false;
            if (UpdateTargets.ParentOf(current, context) is not { } parent)
                return false;
            current = parent;
        }
        return current is XdmDocument;
    }

    /// <summary>
    /// True when the name (<paramref name="ns"/>, <paramref name="localName"/>) is <paramref name="step"/>'s.
    /// No namespace is NamespaceId.None on the node and null or "" in the step; a namespace id that the
    /// node's store does not know matches no step.
    /// </summary>
    private static bool HasName(XdmNode node, NamespaceId ns, string localName, Optimizer.IndexPathStep step, QueryExecutionContext context)
    {
        if (localName != step.LocalName)
            return false;
        var expected = step.NamespaceUri ?? "";
        var actual = ns == NamespaceId.None ? "" : context.NamespaceUriOf(node, ns);
        return actual is not null && actual == expected;
    }

    private static string Describe(object? item) => item switch
    {
        XdmNode n => $"node {n.Id.Value} ({n.NodeKind} node)",
        null => "an empty item",
        _ => $"a {item.GetType().Name}",
    };

    private static string PathText(IReadOnlyList<Optimizer.IndexPathStep> path, Optimizer.IndexPathStep attribute)
    {
        static string Name(Optimizer.IndexPathStep s) => s.NamespaceUri is null ? s.LocalName : $"Q{{{s.NamespaceUri}}}{s.LocalName}";
        var steps = string.Concat(path.Select(s => "/" + Name(s)));
        return $"{steps}[@{Name(attribute)}]";
    }

    /// <summary>
    /// Reconstructs <paramref name="predicate"/> with any <see cref="VariableComparand"/>
    /// slot replaced by the variable's resolved CLR value. A predicate whose slots are
    /// all literals is reconstructed identically, so the literal path is unaffected.
    /// </summary>
    private static IndexPredicate ResolvePredicate(IndexPredicate predicate, QueryExecutionContext context) => predicate switch
    {
        IndexEquality eq => new IndexEquality(ResolveSlot(eq.Value, context)!),
        IndexRange r => new IndexRange(
            ResolveSlot(r.Lower, context), r.LowerInclusive,
            ResolveSlot(r.Upper, context), r.UpperInclusive),
        _ => predicate,
    };

    /// <summary>
    /// Passes a literal slot through untouched; resolves a <see cref="VariableComparand"/>
    /// to the variable's bound CLR value (throwing if unbound — never a silent null).
    /// </summary>
    private static object? ResolveSlot(object? slot, QueryExecutionContext context)
    {
        if (slot is not VariableComparand v) return slot;
        return ResolveVariableToClr(v.Name, context);
    }

    /// <summary>
    /// Resolves a variable to the boxed CLR comparand the indexing layer expects — the
    /// same shape (<c>string</c> / <c>long</c>-or-<c>BigInteger</c> / <c>decimal</c> /
    /// <c>double</c> / <c>bool</c>) a plan-time literal would have produced. Mirrors
    /// <see cref="VariableOperator"/>'s scope lookup, with the external-variable fallback
    /// for bindings supplied before the matching <c>declare variable … external</c> runs.
    /// Throws <see cref="XQueryRuntimeException"/> (XPST0008) if the variable is unbound —
    /// returning null would silently yield empty results and mask the error.
    /// </summary>
    private static object? ResolveVariableToClr(QName name, QueryExecutionContext context)
    {
        if (!context.TryGetVariable(name, out var value)
            && !context.TryGetExternalVariable(name, out value))
        {
            throw new XQueryRuntimeException("XPST0008", $"Variable ${name} not bound");
        }
        return UnwrapAtomic(value);
    }

    /// <summary>
    /// Unwraps an atomic XDM wrapper to its raw CLR value so the comparand matches the
    /// shape a literal produced (e.g. <c>XsUntypedAtomic("Acme")</c> -> <c>"Acme"</c>).
    /// Raw CLR values and anything else pass through unchanged.
    /// </summary>
    private static object? UnwrapAtomic(object? value) => value switch
    {
        Xdm.XsUntypedAtomic ua => ua.Value,
        Xdm.XsAnyUri uri => uri.Value,
        Xdm.XsTypedString ts => ts.Value,
        Xdm.XsTypedInteger ti => ti.Value,
        _ => value,
    };
}
