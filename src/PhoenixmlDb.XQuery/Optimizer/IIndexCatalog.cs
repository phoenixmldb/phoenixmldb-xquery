using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Execution;

namespace PhoenixmlDb.XQuery.Optimizer;

/// <summary>
/// Queries the optimizer can make against the indexing layer to discover what
/// indexes cover a given path/predicate shape. Returned values are opaque
/// handles consumed by the runtime index lookup operator.
/// </summary>
public interface IIndexCatalog
{
    /// <summary>
    /// Returns coverage if a value index exists for an attribute predicate against the given
    /// absolute child-axis element path (local names, root-first) + attribute. Returns null when
    /// no index covers the path. The single-step case passes a one-element list.
    /// <para>
    /// The matched <paramref name="predicate"/> (<see cref="IndexEquality"/> or
    /// <see cref="IndexRange"/>) lets the catalog compute a value-specific selectivity (e.g. from
    /// a histogram). A predicate carrying a <see cref="VariableComparand"/> has no plan-time value,
    /// so the catalog falls back to a path-level/placeholder selectivity (or null).
    /// </para>
    /// <para>
    /// <see cref="IndexAwareQueryPlanOptimizer"/> no longer calls this method: local names do not
    /// tell <c>item</c> from <c>p:item</c>. It calls the overload that takes <see cref="IndexPathStep"/>s.
    /// </para>
    /// </summary>
    IndexCoverage? LookupValueIndex(ContainerId container, IReadOnlyList<string> elementPath, string attributeName, IndexPredicate predicate);

    /// <summary>
    /// Returns coverage if a value index exists for an attribute predicate against the given
    /// absolute child-axis element path (root-first) + attribute, each step with its namespace URI.
    /// Returns null when no index covers the path: an index covers it only when it holds exactly the
    /// elements and attributes of these expanded names. A namespace URI the catalog does not know
    /// cannot be covered.
    /// <para>
    /// The default returns null, so a catalog that does not implement this method gets no index
    /// plans, and the query reads the context document's tree instead.
    /// </para>
    /// <para>
    /// The <see cref="IndexLookupOperator"/> planned from the coverage checks every node that the
    /// index returns against this path and attribute, and raises <c>phx:XPDY9003</c> for a node
    /// that the path does not select.
    /// </para>
    /// </summary>
    IndexCoverage? LookupValueIndex(ContainerId container, IReadOnlyList<IndexPathStep> elementPath, IndexPathStep attribute, IndexPredicate predicate)
        => null;
}

/// <summary>
/// Describes an index that covers a query shape. Carries the identifier the
/// runtime index lookup uses to dispatch into the indexing layer.
/// </summary>
public sealed record IndexCoverage(string IndexName, double EstimatedSelectivity);

/// <summary>
/// One name of an indexed path: an element step or the attribute.
/// </summary>
/// <param name="NamespaceUri">The namespace URI of the name; null for a name in no namespace.</param>
/// <param name="LocalName">The local name.</param>
public sealed record IndexPathStep(string? NamespaceUri, string LocalName);
