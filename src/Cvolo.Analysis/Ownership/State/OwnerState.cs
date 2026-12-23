namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Responsibility disposition of an owner identity. Transferred and
/// Discharged are analysis history obligations, not runtime tags.
/// </summary>
internal enum OwnerDisposition
{
	Absent,
	Held,
	PendingCleanup,
	Transferred,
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
	internal bool IsHeld => Disposition == OwnerDisposition.Held;

	internal static OwnerState Held(OwnerId owner, PlaceKey place, ResourceId? resource = null)
	{
		return new OwnerState(owner, OwnerDisposition.Held, place, resource);
	}

	internal static OwnerState PendingCleanup(OwnerId owner, PlaceKey place, int transaction,
		ResourceId? resource = null)
	{
		return new OwnerState(owner, OwnerDisposition.PendingCleanup, place, resource, transaction);
	}

	internal static OwnerState Transferred(OwnerId owner, PlaceKey? destination = null,
		ResourceId? resource = null)
	{
		return new OwnerState(owner, OwnerDisposition.Transferred, destination, resource);
	}

	internal static OwnerState Discharged(OwnerId owner, PlaceKey place, ResourceId? resource = null)
	{
		return new OwnerState(owner, OwnerDisposition.Discharged, place, resource);
	}
}
