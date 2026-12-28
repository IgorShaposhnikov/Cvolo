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
	/// <summary>
	/// No specialization entry exists for the requested callable.
	/// </summary>
	Absent = 0,

	/// <summary>
	/// Compatibility projection for a specialization whose body is still in progress.
	/// </summary>
	Pending = 1,

	/// <summary>
	/// Compatibility projection for a specialization whose body is published.
	/// </summary>
	Ready = 2,

	/// <summary>
	/// Compatibility projection for a specialization that was rejected.
	/// </summary>
	Rejected = 3,

	/// <summary>
	/// Compatibility projection for a specialization that was invalidated by cancellation.
	/// </summary>
	Invalidated = 4,

	/// <summary>
	/// The canonical instance identity is registered before signature work begins.
	/// </summary>
	DefinitionRegistered = 5,

	/// <summary>
	/// The monomorphized signature is currently being computed.
	/// </summary>
	SignatureComputing = 6,

	/// <summary>
	/// The monomorphized signature is published before any body facts are claimed.
	/// </summary>
	SignatureReady = 7,

	/// <summary>
	/// The substituted body is currently being validated.
	/// </summary>
	BodyComputing = 8,

	/// <summary>
	/// The body is bound and awaits dependency-closure verification.
	/// </summary>
	BodyBound = 9,

	/// <summary>
	/// The body passed verification and may be emitted.
	/// </summary>
	Verified = 10,

	/// <summary>
	/// The specialization failed and remains retained as a rejected entry.
	/// </summary>
	Failed = 11,

	/// <summary>
	/// The specialization was interrupted by cancellation and may be retried.
	/// </summary>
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
