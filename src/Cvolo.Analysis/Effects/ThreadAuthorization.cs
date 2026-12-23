using System.Collections.Immutable;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Operation context that may require thread authorization. This domain is
/// deliberately independent from refvar, Shared policy, mutability and NoAlias.
/// </summary>
internal enum ThreadOperationContext
{
	LocalOperation,
	SynchronousCallback,
	CrossThreadAccess,
	CrossThreadRetention,
	ConcurrentInvocation,
	ForeignBoundary
}

/// <summary>
/// Authority carried by the operation when thread authorization is considered.
/// Borrowing policy or readonly capability never establishes cross-thread access.
/// </summary>
internal enum ThreadEffectAuthority
{
	LocalVerified,
	ExclusiveBorrow,
	ReadOnlyBorrow,
	UnsafeRaw,
	ForeignBoundary,
	Unknown
}

internal enum ThreadRegionVisibility
{
	LocalScope,
	CaptureRegion,
	SharedRegion,
	ForeignRegion,
	Unknown
}

internal enum ThreadAuthorizationOutcome
{
	NotEstablished,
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
	internal bool IsClosed => Enum.IsDefined(Context) && Enum.IsDefined(Authority) && Enum.IsDefined(Visibility);
}

/// <summary>
/// Explicit thread-authorization requirements attached to an effect summary.
/// No metadata absence, borrow mode or mutable policy may imply authorization.
/// </summary>
internal sealed record ThreadAuthorizationRequirements(
	ImmutableArray<ThreadAuthorizationRequirement> Requirements,
	ThreadAuthorizationOutcome Outcome)
{
	internal static ThreadAuthorizationRequirements NotEstablished { get; } =
		new([new ThreadAuthorizationRequirement(ThreadOperationContext.LocalOperation, ThreadEffectAuthority.LocalVerified, ThreadRegionVisibility.LocalScope, false)],
			ThreadAuthorizationOutcome.NotEstablished);

	internal bool IsClosed => !Requirements.IsDefault && Requirements.All(requirement => requirement.IsClosed)
		&& Enum.IsDefined(Outcome);

	internal bool RequiresAuthorization => Requirements.Any(requirement =>
		requirement.Context is not ThreadOperationContext.LocalOperation
		|| requirement.Visibility is not ThreadRegionVisibility.LocalScope
		|| requirement.RetainsBeyondInvocation);

	internal bool IsEstablished => Outcome == ThreadAuthorizationOutcome.Established && !RequiresAuthorization;
}

/// <summary>
/// Current approval probe and future thread-authorization seam. No source
/// syntax, runtime lock, atomic, GC or cross-thread permission is introduced.
/// </summary>
internal static class ThreadAuthorization
{
	internal const bool CrossThreadAuthorized = false;

	internal static ThreadAuthorizationRequirements CurrentRequirements(ThreadOperationContext context, ThreadEffectAuthority authority,
		ThreadRegionVisibility visibility, bool retainsBeyondInvocation)
	{
		return new ThreadAuthorizationRequirements(
			[new ThreadAuthorizationRequirement(context, authority, visibility, retainsBeyondInvocation)],
			ThreadAuthorizationOutcome.NotEstablished);
	}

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
