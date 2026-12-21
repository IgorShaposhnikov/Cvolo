namespace Cvolo.Analysis;

/// <summary>
/// Lifecycle state of a monomorphized specialization. The detailed states publish each
/// committed fact separately; the compatibility projection keeps earlier consumers working.
/// <para>
/// <c>Absent</c> means no entry exists. <c>DefinitionRegistered</c> records a canonical
/// instance before signature work, <c>SignatureComputing</c> and <c>SignatureReady</c> cover
/// declaration publication, <c>BodyComputing</c>, <c>BodyBound</c> and <c>Verified</c> cover
/// body validation and publication, <c>Failed</c> is a retained rejection, and <c>Cancelled</c>
/// is a retriable interruption. Legacy <c>Pending</c>, <c>Ready</c>, <c>Rejected</c> and
/// <c>Invalidated</c> remain as compatibility projections.
/// </para>
/// </summary>
public enum MonomorphizationState
{
	Absent = 0,
	Pending = 1,
	Ready = 2,
	Rejected = 3,
	Invalidated = 4,
	DefinitionRegistered = 5,
	SignatureComputing = 6,
	SignatureReady = 7,
	BodyComputing = 8,
	BodyBound = 9,
	Verified = 10,
	Failed = 11,
	Cancelled = 12,
}

/// <summary>
/// Projects detailed interpretation states to the established five-state vocabulary.
/// </summary>
public static class MonomorphizationStateProjection
{
	/// <summary>
	/// Returns the compatibility state observed by name- and symbol-based callers.
	/// </summary>
	public static MonomorphizationState ToCompatibility(MonomorphizationState state)
	{
		return state switch
		{
			MonomorphizationState.Verified or MonomorphizationState.BodyBound => MonomorphizationState.Ready,
			MonomorphizationState.DefinitionRegistered or MonomorphizationState.SignatureComputing
				or MonomorphizationState.SignatureReady or MonomorphizationState.BodyComputing => MonomorphizationState.Pending,
			MonomorphizationState.Failed => MonomorphizationState.Rejected,
			MonomorphizationState.Cancelled => MonomorphizationState.Invalidated,
			_ => state
		};
	}

	/// <summary>
	/// Returns true when a state is a successful published body that may be emitted.
	/// </summary>
	public static bool IsPublished(MonomorphizationState state)
	{
		return state is MonomorphizationState.Verified or MonomorphizationState.BodyBound;
	}

	/// <summary>
	/// Returns true when a state is terminal failure or cancellation and cannot satisfy a caller.
	/// </summary>
	public static bool IsFailed(MonomorphizationState state)
	{
		return state is MonomorphizationState.Rejected or MonomorphizationState.Failed
			or MonomorphizationState.Invalidated or MonomorphizationState.Cancelled;
	}
}
