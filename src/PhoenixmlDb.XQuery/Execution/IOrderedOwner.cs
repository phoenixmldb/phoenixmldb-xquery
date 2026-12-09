namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// A store of the engine that took its number among owners (<see cref="NodeIdentity"/>) when it was made, so the
/// order between the trees of two stores is the order the stores were made in.
/// </summary>
internal interface IOrderedOwner
{
    /// <summary>The number from <see cref="NodeIdentity.NextOwnerNumber"/>, taken in the constructor.</summary>
    long OwnerNumber { get; }
}
