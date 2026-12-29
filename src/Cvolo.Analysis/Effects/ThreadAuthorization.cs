using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Operation context that may require thread authorization. This domain is
/// deliberately independent from refvar, Shared policy, mutability and NoAlias.
/// </summary>
internal enum ThreadOperationContext
{
	/// <summary>
	/// The operation runs locally within the current verified body.
	/// </summary>
	LocalOperation,

	/// <summary>
	/// The operation invokes a callback synchronously on the same thread.
	/// </summary>
	SynchronousCallback,

	/// <summary>
	/// The operation accesses state owned by another thread.
	/// </summary>
	CrossThreadAccess,

	/// <summary>
	/// The operation retains state across a thread boundary.
	/// </summary>
	CrossThreadRetention,

	/// <summary>
	/// The operation may run concurrently with another invocation.
	/// </summary>
	ConcurrentInvocation,

	/// <summary>
	/// The operation crosses a foreign runtime or FFI boundary.
	/// </summary>
	ForeignBoundary
}

/// <summary>
/// Authority carried by the operation when thread authorization is considered.
/// Borrowing policy or readonly capability never establishes cross-thread access.
/// </summary>
internal enum ThreadEffectAuthority
{
	/// <summary>
	/// Authority comes from a locally verified semantic body.
	/// </summary>
	LocalVerified,

	/// <summary>
	/// Authority comes from an exclusive borrow of the state.
	/// </summary>
	ExclusiveBorrow,

	/// <summary>
	/// Authority comes from a readonly borrow of the state.
	/// </summary>
	ReadOnlyBorrow,

	/// <summary>
	/// Authority comes from an explicit unsafe raw operation.
	/// </summary>
	UnsafeRaw,

	/// <summary>
	/// Authority comes from a foreign boundary contract.
	/// </summary>
	ForeignBoundary,

	/// <summary>
	/// The authority is unknown and remains conservative.
	/// </summary>
	Unknown
}

/// <summary>
/// Visibility of the region in which an operation accesses state.
/// </summary>
internal enum ThreadRegionVisibility
{
	/// <summary>
	/// The region is the local scope of the currently verified body.
	/// </summary>
	LocalScope,

	/// <summary>
	/// The region is a captured region shared with a closure.
	/// </summary>
	CaptureRegion,

	/// <summary>
	/// The region may be shared with other threads.
	/// </summary>
	SharedRegion,

	/// <summary>
	/// The region belongs to a foreign runtime or FFI boundary.
	/// </summary>
	ForeignRegion,

	/// <summary>
	/// The region visibility is unknown and remains conservative.
	/// </summary>
	Unknown
}

/// <summary>
/// Established authorization state attached to a set of thread requirements.
/// </summary>
internal enum ThreadAuthorizationOutcome
{
	/// <summary>
	/// Thread authorization has not been established for the requirements.
	/// </summary>
	NotEstablished,

	/// <summary>
	/// Thread authorization has been established for the requirements.
	/// </summary>
	Established
}

/// <summary>
/// One requirement over operation context, authority, region and callback
/// visibility. Current language behavior leaves every cross-thread domain
/// not established and conservative.
/// </summary>
internal sealed record ThreadAuthorizationRequirement(
	ThreadOperationContext Context,
	ThreadEffectAuthority Authority,
	ThreadRegionVisibility Visibility,
	bool RetainsBeyondInvocation)
{
	internal bool IsClosed
	{
		get
		{
			if (!Enum.IsDefined(Context))
			{
				return false;
			}

			if (!Enum.IsDefined(Authority))
			{
				return false;
			}

			return Enum.IsDefined(Visibility);
		}
	}
}

/// <summary>
/// Explicit thread-authorization requirements attached to an effect summary.
/// No metadata absence, borrow mode or mutable policy may imply authorization.
/// </summary>
internal sealed record ThreadAuthorizationRequirements(
	ImmutableArray<ThreadAuthorizationRequirement> Requirements,
	ThreadAuthorizationOutcome Outcome)
{
	internal static ThreadAuthorizationRequirements NotEstablished { get; } = new(
		[new ThreadAuthorizationRequirement(
			ThreadOperationContext.LocalOperation,
			ThreadEffectAuthority.LocalVerified,
			ThreadRegionVisibility.LocalScope,
			false)],
		ThreadAuthorizationOutcome.NotEstablished);

	internal bool IsClosed
	{
		get
		{
			if (Requirements.IsDefault)
			{
				return false;
			}

			if (!Requirements.All(requirement => requirement.IsClosed))
			{
				return false;
			}

			return Enum.IsDefined(Outcome);
		}
	}

	internal bool RequiresAuthorization
	{
		get
		{
			return Requirements.Any(IsAuthorizationRequired);
		}
	}

	internal bool IsEstablished => Outcome == ThreadAuthorizationOutcome.Established && !RequiresAuthorization;

	/// <summary>
	/// Checks whether one requirement crosses a thread-authorization boundary.
	/// </summary>
	/// <param name="requirement">
	/// The requirement to classify; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the requirement is not purely local or retains
	/// state beyond the invocation.
	/// </returns>
	private static bool IsAuthorizationRequired(ThreadAuthorizationRequirement requirement)
	{
		if (requirement.Context is not ThreadOperationContext.LocalOperation)
		{
			return true;
		}

		if (requirement.Visibility is not ThreadRegionVisibility.LocalScope)
		{
			return true;
		}

		return requirement.RetainsBeyondInvocation;
	}
}

/// <summary>
/// Current approval probe and future thread-authorization seam. No source
/// syntax, runtime lock, atomic, GC or cross-thread permission is introduced.
/// </summary>
internal static class ThreadAuthorization
{
	internal const bool CrossThreadAuthorized = false;

	/// <summary>
	/// Builds the conservative not-established requirements for one operation context.
	/// </summary>
	/// <param name="context">
	/// The operation context that may require thread authorization.
	/// </param>
	/// <param name="authority">
	/// The authority carried by the operation.
	/// </param>
	/// <param name="visibility">
	/// The visibility of the accessed region.
	/// </param>
	/// <param name="retainsBeyondInvocation">
	/// Whether the operation retains state after the invocation returns.
	/// </param>
	/// <returns>
	/// Requirements carrying the single supplied operation fact with the
	/// authorization outcome left not established.
	/// </returns>
	internal static ThreadAuthorizationRequirements CurrentRequirements(ThreadOperationContext context, ThreadEffectAuthority authority,
		ThreadRegionVisibility visibility, bool retainsBeyondInvocation)
	{
		return new ThreadAuthorizationRequirements(
			[new ThreadAuthorizationRequirement(context, authority, visibility, retainsBeyondInvocation)],
			ThreadAuthorizationOutcome.NotEstablished);
	}

	/// <summary>
	/// Checks whether cross-thread authorization is permitted for the requirements.
	/// </summary>
	/// <param name="requirements">
	/// The requirements to evaluate; read but not mutated.
	/// </param>
	/// <returns>
	/// Always <see langword="false"/> while cross-thread authorization remains disabled.
	/// </returns>
	internal static bool IsPermitted(ThreadAuthorizationRequirements requirements)
	{
		ArgumentNullException.ThrowIfNull(requirements);

		return CrossThreadAuthorized && requirements.IsEstablished;
	}

	/// <summary>
	/// Captures operation facts without granting authorization. Unknown context
	/// or visibility stays conservative.
	/// </summary>
	internal static ThreadAuthorizationRequirements Analyze(ThreadOperationContext context, ThreadEffectAuthority authority,
		ThreadRegionVisibility visibility, bool retainsBeyondInvocation)
	{
		return CurrentRequirements(context, authority, visibility, retainsBeyondInvocation);
	}

	internal static bool IsThreadAuthorizationThreadSafe
	{
		get
		{
			return false;
		}
	}
}
