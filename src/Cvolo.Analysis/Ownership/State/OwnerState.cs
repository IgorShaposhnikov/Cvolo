namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Responsibility disposition of an owner identity. Transferred and
/// Discharged are analysis history obligations, not runtime tags.
/// </summary>
internal enum OwnerDisposition
{
	/// <summary>
	/// No owner responsibility has been established.
	/// </summary>
	Absent,

	/// <summary>
	/// The owner currently holds responsibility for the resource.
	/// </summary>
	Held,

	/// <summary>
	/// Cleanup is pending while a transaction interval is active.
	/// </summary>
	PendingCleanup,

	/// <summary>
	/// Responsibility has been transferred away from the previous owner.
	/// </summary>
	Transferred,

	/// <summary>
	/// Responsibility has been discharged after cleanup or destruction.
	/// </summary>
	Discharged
}

/// <summary>
/// Owner responsibility state tied to a canonical place and optional resource
/// lineage. A pending cleanup remains distinct from an ordinary live owner.
/// </summary>
internal sealed record OwnerState(
	OwnerId Owner,
	OwnerDisposition Disposition,
	PlaceKey? Place = null,
	ResourceId? Resource = null,
	int? Transaction = null)
{
	/// <summary>
	/// Indicates whether the owner currently holds responsibility.
	/// </summary>
	internal bool IsHeld => Disposition == OwnerDisposition.Held;

	/// <summary>
	/// Creates a held owner state bound to a canonical place.
	/// </summary>
	internal static OwnerState Held(OwnerId owner, PlaceKey place, ResourceId? resource = null)
	{
		return new OwnerState(owner, OwnerDisposition.Held, place, resource);
	}

	/// <summary>
	/// Creates a pending-cleanup owner state for the active transaction interval.
	/// </summary>
	internal static OwnerState PendingCleanup(
		OwnerId owner,
		PlaceKey place,
		int transaction,
		ResourceId? resource = null)
	{
		return new OwnerState(owner, OwnerDisposition.PendingCleanup, place, resource, transaction);
	}

	/// <summary>
	/// Creates a transferred owner state optionally pointing at the destination place.
	/// </summary>
	internal static OwnerState Transferred(
		OwnerId owner,
		PlaceKey? destination = null,
		ResourceId? resource = null)
	{
		return new OwnerState(owner, OwnerDisposition.Transferred, destination, resource);
	}

	/// <summary>
	/// Creates a discharged owner state after responsibility ends.
	/// </summary>
	internal static OwnerState Discharged(OwnerId owner, PlaceKey place, ResourceId? resource = null)
	{
		return new OwnerState(owner, OwnerDisposition.Discharged, place, resource);
	}
}
