namespace PhoenixmlDb.XQuery;

/// <summary>
/// Tree ordinals for node stores that a host implements.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Xdm.Nodes.XdmNode.CompareDocumentOrder"/> orders nodes by
/// <see cref="Xdm.Nodes.XdmNode.TreeOrdinal"/> first, and node identity (<c>is</c>, the removal of
/// duplicates, <c>fn:generate-id</c>) uses the pair of the ordinal and the node's id. A store must
/// therefore give its trees ordinals that no other store gives to its nodes (see
/// <see cref="Xdm.Nodes.IXdmDocumentOrder"/>). The library's own stores take theirs from one
/// counter for the process; <see cref="NextHostOrdinal"/> gives a host's store a value of the same
/// counter.
/// </para>
/// </remarks>
public static class XdmTreeOrdinals
{
    /// <summary>
    /// A tree ordinal that this process has not given to anything else and will not give again:
    /// the next value of the counter that <see cref="XdmDocumentStore"/>, the XSLT engine's stores
    /// and construction epochs use.
    /// </summary>
    /// <returns>
    /// Never 0. Its high bit, which marks the ordinals of constructed trees, is clear: trees with
    /// this ordinal sort before all constructed trees, and among parsed trees by when the ordinal
    /// was taken.
    /// </returns>
    /// <remarks>Safe on several threads at once.</remarks>
    public static ulong NextHostOrdinal() => TreeOrdinalAllocator.NextParseOrdinal();
}
