namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// The node builder a node constructor needs: the query's node store, when it implements
/// <see cref="INodeBuilder"/>.
/// </summary>
internal static class NodeConstruction
{
    /// <summary>
    /// The query's node builder, or <c>phx:XPDY9004</c> (an <see cref="XQueryRuntimeException"/>)
    /// that names the constructor and the host's store. Every node constructor, and every function
    /// that makes nodes, asks here, so each one fails in the same way when the host gives no store
    /// that builds nodes.
    /// </summary>
    /// <remarks>
    /// A text, comment, processing-instruction, attribute or namespace constructor with no builder
    /// made a node with the id 0, which is <see cref="Core.NodeId.None"/>: every such node had the
    /// same id, and no store could find it. The element and document constructors then threw an
    /// <see cref="InvalidOperationException"/>, and fn:parse-xml, fn:parse-xml-fragment and
    /// fn:analyze-string returned a .NET XML object, which is not an XDM item.
    /// </remarks>
    /// <param name="context">The query's context.</param>
    /// <param name="constructor">The constructor or function, as the message starts: "A text constructor".</param>
    /// <param name="node">The kind of node it makes: "text node".</param>
    internal static INodeBuilder RequireBuilder(Ast.ExecutionContext context, string constructor, string node)
        => context.NodeStore as INodeBuilder ?? throw NoBuilder(context, constructor, node);

    /// <summary>
    /// <c>phx:XPDY9004</c> for <paramref name="constructor"/>, with the message of <see cref="RequireBuilder"/>.
    /// </summary>
    internal static XQueryRuntimeException NoBuilder(Ast.ExecutionContext context, string constructor, string node)
        => NoBuilder(
            $"{constructor} requires a node store implementing INodeBuilder, but the "
            + $"host supplied {context.NodeStore?.GetType().Name ?? "no node store"}. "
            + $"Without one no {node} can be constructed.");

    /// <summary>
    /// <c>phx:XPDY9004</c>: no node store that builds nodes, with <paramref name="message"/>.
    /// </summary>
    internal static XQueryRuntimeException NoBuilder(string message)
        => new("XPDY9004", message)
        {
            ErrorNamespaceUri = PhoenixmlDb.XQuery.Analysis.WellKnownNamespaces.PhxUri,
            ErrorPrefix = "phx",
        };
}
