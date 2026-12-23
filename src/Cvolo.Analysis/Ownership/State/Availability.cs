namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Logical value availability. Destroying and Replacing are explicit
/// transaction intervals; they are not ordinary live or unavailable owners.
/// </summary>
internal enum Availability
{
	Uninitialized,
	Live,
	Moved,
	Destroyed,
	Destroying,
	Replacing
}

/// <summary>
/// Availability fact with its separate owner and resource lineage.
/// Option.None is a live initialized value, not unavailable storage.
/// </summary>
internal readonly record struct AvailabilityFact(
	Availability Value,
	OwnerId? Owner = null,
	ResourceId? Resource = null,
	int? Transaction = null)
{
	internal bool IsLive => Value == Availability.Live;

	internal bool RequiresCleanup => Value is Availability.Live or Availability.Destroying or Availability.Replacing;
}
