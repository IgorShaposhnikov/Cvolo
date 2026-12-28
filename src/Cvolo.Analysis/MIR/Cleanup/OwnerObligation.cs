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
	/// <summary>
	/// Creates the stable identity for the owner obligation rooted at a local.
	/// </summary>
	internal static OwnerObligationId ForLocal(HirLocalId local)
	{
		return new OwnerObligationId($"owner:local:{local.Ordinal}");
	}

	/// <summary>
	/// Derives the identity of a child obligation covered by a parent owner.
	/// </summary>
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
	/// <summary>
	/// Creates the stable identity for an allocation obligation bound to a local and reservation.
	/// </summary>
	internal static AllocationObligationId ForLocal(HirLocalId local, MirPlaceId? reservation)
	{
		var suffix = reservation is { } place ? place.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none";

		return new AllocationObligationId($"allocation:local:{local.Ordinal}:{suffix}");
	}
}

/// <summary>
/// Required outcome for an owner obligation at a graph exit or replacement edge.
/// </summary>
internal enum OwnerRequiredDisposition
{
	/// <summary>
	/// The owner value must be destroyed before the exit completes.
	/// </summary>
	Destroyed,

	/// <summary>
	/// Ownership moves out through a return or other transfer.
	/// </summary>
	Transferred,

	/// <summary>
	/// The backing resource is released without destroying an owner value.
	/// </summary>
	Released,

	/// <summary>
	/// No cleanup action is required for the obligation.
	/// </summary>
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
	private const string HeapAllocatorName = "heap.allocator";
	private const string DefaultAllocatorTypeName = "default(A)";
	private const string DefaultAllocatorInstanceName = "default.allocator";

	/// <summary>
	/// Stable identity of the selected allocation plan that acquired this
	/// obligation, including the exact graph revision and reservation.
	/// </summary>
	internal string? PlanIdentity { get; init; }

	/// <summary>
	/// Identity of the allocator object acquired for one hosted allocation.
	/// Sentinel, borrowed and static backings never carry an allocator instance.
	/// </summary>
	internal string? AllocatorInstanceIdentity { get; init; }

	/// <summary>
	/// Exact reservation place and local bound to this allocation.
	/// </summary>
	internal MirPlaceId? Reservation { get; init; }
	internal HirLocalId? Local { get; init; }

	/// <summary>
	/// Original layout and element shape facts used to release the backing.
	/// </summary>
	internal TypeIdentity? ElementType { get; init; }
	internal long ElementStride { get; init; }
	internal long ElementAlignment { get; init; }
	internal string? LayoutProvenance { get; init; }
	internal bool DynamicElementCount { get; init; }

	/// <summary>
	/// Initialized live-prefix extent, when partial element construction is
	/// represented by the selected allocation plan. Null means whole backing.
	/// </summary>
	internal int? InitializedExtent { get; init; }

	internal bool RequiresProviderCall => Provider == MirAllocationProvider.Hosted && ByteLength > 0;

	/// <summary>
	/// Checks whether every required identity, size fact and provider fact is consistent for this allocation.
	/// </summary>
	internal bool IsValid()
	{
		if (Type is null)
			return false;

		if (string.IsNullOrWhiteSpace(Type.ToDebugString()))
			return false;

		if (Owner is null || Id is null)
			return false;

		if (ByteLength < 0)
			return false;

		if (ElementCount < 0)
			return false;

		if (ElementSize < 0)
			return false;

		if (ElementStride < 0)
			return false;

		if (ElementAlignment < 0)
			return false;

		return Provider switch
		{
			MirAllocationProvider.Hosted => IsValidHostedAllocation(),
			MirAllocationProvider.Static or MirAllocationProvider.Borrowed => IsValidBorrowedAllocation(),
			MirAllocationProvider.Sentinel => IsValidSentinelAllocation(),
			_ => false
		};
	}

	/// <summary>
	/// Checks hosted-allocation facts: positive sizes plus a non-placeholder allocator and instance identity.
	/// </summary>
	private bool IsValidHostedAllocation()
	{
		if (ByteLength <= 0)
			return false;

		if (ElementSize <= 0)
			return false;

		if (ElementStride <= 0)
			return false;

		if (string.IsNullOrWhiteSpace(AllocatorIdentity))
			return false;

		if (string.Equals(AllocatorIdentity, HeapAllocatorName, StringComparison.Ordinal))
			return false;

		if (string.Equals(AllocatorIdentity, DefaultAllocatorTypeName, StringComparison.Ordinal))
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(AllocatorInstanceIdentity))
		{
			return false;
		}

		if (string.Equals(AllocatorInstanceIdentity, HeapAllocatorName, StringComparison.Ordinal))
		{
			return false;
		}

		if (string.Equals(AllocatorInstanceIdentity, DefaultAllocatorTypeName, StringComparison.Ordinal))
		{
			return false;
		}

		return !string.Equals(AllocatorInstanceIdentity, DefaultAllocatorInstanceName, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks borrowed and static backing facts, which forbid an allocator instance and a placeholder allocator name.
	/// </summary>
	private bool IsValidBorrowedAllocation()
	{
		if (!string.IsNullOrWhiteSpace(AllocatorInstanceIdentity))
			return false;

		return !string.Equals(AllocatorIdentity, HeapAllocatorName, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks sentinel allocation facts, which require zero size and no allocator identity.
	/// </summary>
	private bool IsValidSentinelAllocation()
	{
		if (ByteLength != 0)
			return false;

		if (ElementSize != 0)
			return false;

		if (ElementStride != 0)
			return false;

		if (!string.IsNullOrWhiteSpace(AllocatorIdentity))
			return false;

		return string.IsNullOrWhiteSpace(AllocatorInstanceIdentity);
	}
}

/// <summary>
/// Kind of action emitted in a cleanup plan for one owner or backing obligation.
/// </summary>
internal enum CleanupActionKind
{
	/// <summary>
	/// Destroys the exact owner value bound to the obligation.
	/// </summary>
	DropExactOwner,

	/// <summary>
	/// Releases the exact allocation backing bound to the obligation.
	/// </summary>
	FreeExactBacking,

	/// <summary>
	/// Guards a conditional cleanup action behind its activation condition.
	/// </summary>
	Conditional,

	/// <summary>
	/// Executes a defer action registered by the source program.
	/// </summary>
	ExecuteRegisteredDefer,

	/// <summary>
	/// Executes a finally body at the end of its protected scope.
	/// </summary>
	ExecuteFinally,

	/// <summary>
	/// Ends lexical storage for the local associated with the action.
	/// </summary>
	EndStorage,

	/// <summary>
	/// Records that no runtime cleanup work is required.
	/// </summary>
	NoAction
}

/// <summary>
/// Reason an owner or backing obligation requires no runtime cleanup action.
/// </summary>
internal enum NoActionReason
{
	/// <summary>
	/// No explicit no-action reason was supplied.
	/// </summary>
	None,

	/// <summary>
	/// Ownership moved to another storage location.
	/// </summary>
	Moved,

	/// <summary>
	/// The owner value is unavailable at this exit.
	/// </summary>
	Unavailable,

	/// <summary>
	/// Ownership transferred out through a return or equivalent edge.
	/// </summary>
	Transferred,

	/// <summary>
	/// The action registration was never activated on this path.
	/// </summary>
	NotActivated,

	/// <summary>
	/// The backing is borrowed and must not be released.
	/// </summary>
	Borrowed,

	/// <summary>
	/// The backing is statically allocated and must not be released.
	/// </summary>
	Static,

	/// <summary>
	/// The allocation uses the zero-size sentinel backing.
	/// </summary>
	Sentinel,

	/// <summary>
	/// The value was never initialized on this path.
	/// </summary>
	Uninitialized,

	/// <summary>
	/// The active tagged union variant does not own the backing.
	/// </summary>
	InactiveVariant,

	/// <summary>
	/// A custom owner was only partially constructed.
	/// </summary>
	PartialCustomOwner
}

/// <summary>
/// Condition governing whether a cleanup action executes for a given exit path.
/// </summary>
internal enum CleanupActivationCondition
{
	/// <summary>
	/// Executes unconditionally on the selected path.
	/// </summary>
	Always,

	/// <summary>
	/// Executes only when the owner value is live.
	/// </summary>
	IfValueLive,

	/// <summary>
	/// Executes only when the backing allocation was acquired.
	/// </summary>
	IfBackingAcquired,

	/// <summary>
	/// Executes only when the counted or stacked registration is active.
	/// </summary>
	IfRegistrationActive,

	/// <summary>
	/// Executes only when the finally activation flag is set.
	/// </summary>
	IfFinallyActive,

	/// <summary>
	/// Executes only when the tagged union variant is active.
	/// </summary>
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
	internal string? AllocatorInstanceIdentity { get; init; }
	internal string? PlanIdentity { get; init; }
	internal long ByteLength { get; init; }
	internal int? InitializedExtent { get; init; }
	internal MirAllocationProvider? AllocationProvider { get; init; }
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
	/// <summary>
	/// Checks whether this plan belongs to the exact graph revision and exit edge.
	/// </summary>
	internal bool IsFor(MirBody body, MirExitSite edge)
	{
		if (!ReferenceEquals(ProofRevision, body.Revision))
			return false;

		return Edge == edge;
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
	/// <summary>
	/// Checks whether this snapshot was captured for the exact graph revision and body instance.
	/// </summary>
	internal bool Matches(MirBody body)
	{
		if (!ReferenceEquals(Revision, body.Revision))
			return false;

		if (body.BodyInstanceId is null)
			return false;

		return Equals(Instance, body.BodyInstanceId);
	}
}
