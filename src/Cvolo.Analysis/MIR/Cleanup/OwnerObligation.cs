using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Stable identity of one live ownership obligation carried by a local,
/// call result, staged value or destructor child.
/// </summary>
internal sealed record OwnerObligationId(string Value)
{
	internal static OwnerObligationId ForLocal(HirLocalId local)
	{
		return new OwnerObligationId($"owner:local:{local.Ordinal}");
	}

	internal static OwnerObligationId ForChild(OwnerObligationId parent, int slot, TypeIdentity type)
	{
		return new OwnerObligationId($"{parent.Value}/child:{slot}:{type.ToDebugString()}");
	}
}

/// <summary>
/// Stable identity of one allocation backing attached to an owning resource.
/// </summary>
internal sealed record AllocationObligationId(string Value)
{
	internal static AllocationObligationId ForLocal(HirLocalId local, MirPlaceId? reservation)
	{
		var suffix = reservation is { } place ? place.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none";
		return new AllocationObligationId($"allocation:local:{local.Ordinal}:{suffix}");
	}
}

internal enum OwnerRequiredDisposition
{
	Destroyed,
	Transferred,
	Released,
	NoAction
}

/// <summary>
/// One authoritative ownership obligation. A parent obligation lists its
/// covered children instead of creating duplicate child destruction actions.
/// </summary>
internal sealed record OwnerObligation(
	OwnerObligationId Id,
	HirLocalId? Local,
	HirRegionId Scope,
	TypeIdentity Type,
	OwnerRequiredDisposition Disposition,
	ImmutableArray<OwnerObligationId> ChildCoverage)
{
	internal bool IsConditional { get; init; }
	internal bool MayBeUnavailable { get; init; }
	internal MirPlaceId? Place { get; init; }
	internal MirPlaceId? Reservation { get; init; }
}

/// <summary>
/// One allocation obligation bound to the exact provider that acquired the
/// backing and the exact allocator identity that may release it.
/// </summary>
internal sealed record AllocationObligation(
	AllocationObligationId Id,
	OwnerObligationId Owner,
	TypeIdentity Type,
	MirAllocationProvider Provider,
	string? AllocatorIdentity,
	long ByteLength,
	int ElementCount,
	int ElementSize)
{
	internal bool RequiresProviderCall => Provider == MirAllocationProvider.Hosted && ByteLength > 0;

	internal bool IsValid()
	{
		if (string.IsNullOrWhiteSpace(Type.ToDebugString()) || ByteLength < 0 || ElementCount < 0 || ElementSize < 0)
		{
			return false;
		}

		return Provider switch
		{
			MirAllocationProvider.Hosted => ByteLength > 0 && !string.IsNullOrWhiteSpace(AllocatorIdentity),
			MirAllocationProvider.Static or MirAllocationProvider.Borrowed => true,
			MirAllocationProvider.Sentinel => ByteLength == 0 && string.IsNullOrWhiteSpace(AllocatorIdentity),
			_ => false
		};
	}
}

internal enum CleanupActionKind
{
	DropExactOwner,
	FreeExactBacking,
	Conditional,
	ExecuteRegisteredDefer,
	ExecuteFinally,
	EndStorage,
	NoAction
}

internal enum NoActionReason
{
	None,
	Moved,
	Unavailable,
	Transferred,
	NotActivated,
	Borrowed,
	Static,
	Sentinel,
	Uninitialized,
	InactiveVariant,
	PartialCustomOwner
}

internal enum CleanupActivationCondition
{
	Always,
	IfValueLive,
	IfBackingAcquired,
	IfRegistrationActive,
	IfFinallyActive,
	IfVariantActive
}

/// <summary>
/// One typed cleanup action bound to exact owner, allocation and dependency
/// identities. Action identity is stable only for the proof revision.
/// </summary>
internal sealed record CleanupAction(
	OwnerObligationId Owner,
	CleanupActionKind Kind,
	CleanupActivationCondition Condition,
	HirRegionId Scope,
	HirOrigin Origin)
{
	internal int Ordinal { get; init; }
	internal string ActionId { get; init; } = string.Empty;
	internal AllocationObligationId? Allocation { get; init; }
	internal string? AllocatorIdentity { get; init; }
	internal long ByteLength { get; init; }
	internal NoActionReason Reason { get; init; }
	internal OwnerRequiredDisposition RequiredDisposition { get; init; }
	internal ImmutableArray<OwnerObligationId> ChildCoverage { get; init; } = [];
	internal ImmutableArray<string> Dependencies { get; init; } = [];
	internal ImmutableArray<MirDropStepKind> RecipeSteps { get; init; } = [];
	internal MirPlaceId? Place { get; init; }
	internal HirLocalId? Local { get; init; }
	internal HirOperationId? RegisteredAction { get; init; }
}

/// <summary>
/// Complete ordered cleanup plan for one graph exit or replacement edge.
/// ProofRevision must equal the exact frozen graph revision.
/// </summary>
internal sealed record ExitActionPlan(
	MirExitSite Edge,
	ImmutableArray<CleanupAction> OrderedActions,
	MirBlockId? Continuation,
	MirGraphRevision ProofRevision)
{
	internal bool IsFor(MirBody body, MirExitSite edge)
	{
		return ReferenceEquals(ProofRevision, body.Revision) && Edge == edge;
	}
}

/// <summary>
/// Complete ownership and allocation facts for a graph and every cleanup
/// site. The set is immutable and bound to one exact graph revision.
/// </summary>
internal sealed record MirCleanupFactSnapshot(
	MirGraphRevision Revision,
	MirBodyInstanceId? Instance,
	ImmutableDictionary<OwnerObligationId, OwnerObligation> Owners,
	ImmutableDictionary<AllocationObligationId, AllocationObligation> Allocations,
	ImmutableDictionary<MirExitSite, ExitActionPlan> Plans)
{
	internal bool Matches(MirBody body)
	{
		return ReferenceEquals(Revision, body.Revision) && body.BodyInstanceId is not null
			&& Equals(Instance, body.BodyInstanceId);
	}
}
