namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Logical value availability. Destroying and Replacing are explicit
/// transaction intervals; they are not ordinary live or unavailable owners.
/// </summary>
internal enum Availability
{
	/// <summary>
	/// No value has been initialized in the storage yet.
	/// </summary>
	Uninitialized,

	/// <summary>
	/// The value is initialized and available for use.
	/// </summary>
	Live,

	/// <summary>
	/// The value has been moved out of its previous storage.
	/// </summary>
	Moved,

	/// <summary>
	/// The value has been destroyed and is no longer available.
	/// </summary>
	Destroyed,

	/// <summary>
	/// The value is inside an active destruction transaction interval.
	/// </summary>
	Destroying,

	/// <summary>
	/// The value is inside an active replacement transaction interval.
	/// </summary>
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
	/// <summary>
	/// Indicates whether the value is live.
	/// </summary>
	internal bool IsLive => Value == Availability.Live;

	/// <summary>
	/// Indicates whether the current availability state still requires cleanup.
	/// </summary>
	internal bool RequiresCleanup => Value is Availability.Live or Availability.Destroying or Availability.Replacing;
}
