using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Selects the actual allocation provider. No provider is inferred from
/// the type, target, or presence of a release operation.
/// </summary>
internal enum MirAllocationProvider
{
	/// <summary>
	/// The allocation acquires storage through an explicit hosted allocator.
	/// </summary>
	Hosted,

	/// <summary>
	/// The allocation addresses static storage without a runtime acquisition.
	/// </summary>
	Static,

	/// <summary>
	/// The allocation borrows storage owned elsewhere.
	/// </summary>
	Borrowed,

	/// <summary>
	/// The allocation represents zero-size sentinel backing with no storage.
	/// </summary>
	Sentinel
}

/// <summary>
/// Records whether one allocation plan is a faulting creation or a
/// recoverable fallible creation. Synthetic entries are admitted only for
/// extension-schema evidence and are not emitted as real heap formations.
/// </summary>
internal enum MirAllocationMode
{
	/// <summary>
	/// The plan exists only as extension-schema evidence, not a real heap formation.
	/// </summary>
	Synthetic,

	/// <summary>
	/// Allocation failure terminates the path without recovery.
	/// </summary>
	FailFast,

	/// <summary>
	/// Allocation failure routes to an explicit recoverable failure successor.
	/// </summary>
	Fallible
}

/// <summary>
/// Stable recoverable allocation failure categories. The numeric values
/// are part of the internal lowering contract shared with the public
/// library error surface.
/// </summary>
internal enum MirAllocationFailureKind
{
	/// <summary>
	/// The allocator reported memory exhaustion.
	/// </summary>
	OutOfMemory = 1,

	/// <summary>
	/// The requested element size or count is invalid.
	/// </summary>
	InvalidSize = 2,

	/// <summary>
	/// The checked byte-length computation overflowed.
	/// </summary>
	SizeOverflow = 3,

	/// <summary>
	/// The requested alignment is unsupported by the target allocator.
	/// </summary>
	UnsupportedAlignment = 4
}

/// <summary>
/// Defines the approved hosted allocator contract and builds stable
/// identities for allocation plans and acquired allocator instances.
/// </summary>
internal static class MirAllocationContract
{
	internal const string DefaultAllocatorProvider = "runtime.allocator.v1";
	internal const string DefaultDeallocatorProvider = "runtime.deallocator.v1";

	/// <summary>
	/// Validates that hosted allocations declare the approved allocator
	/// provider and returns the diagnostic reason on failure.
	/// </summary>
	internal static string? ValidateHostedProvider(string? identity, MirAllocationMode mode)
	{
		if (string.IsNullOrWhiteSpace(identity))
			return "Hosted allocation requires an explicit provider identity.";

		if (mode != MirAllocationMode.Synthetic && !string.Equals(identity, DefaultAllocatorProvider, StringComparison.Ordinal))
			return "Real hosted allocation must select the approved runtime allocator provider.";

		return null;
	}

	/// <summary>
	/// Stable identity of the acquired allocator instance for one exact
	/// graph reservation. Identity follows the owner and is never inferred
	/// from a physical pointer comparison.
	/// </summary>
	internal static string InstanceIdentity(HirLocalId local, MirPlaceId reservation)
	{
		return $"allocator.instance:{local.Ordinal}:{reservation.Block.Ordinal}:{reservation.Ordinal}";
	}

	/// <summary>
	/// Exact allocation-plan identity bound into cleanup obligations and
	/// final proof facts. Any revision, reservation, layout or provider
	/// change produces a different identity.
	/// </summary>
	internal static string PlanIdentity(MirAllocationPlan plan)
	{
		var descriptor = plan.Descriptor;
		var local = plan.Local?.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none";
		var reservation = plan.Reservation is { } place
			? $"{place.Block.Ordinal}:{place.Ordinal}"
			: "none";

		return $"plan:{local}:{reservation}:{plan.Mode}:{descriptor.Provider}:{descriptor.ProviderIdentity ?? "none"}:"
			+ $"{descriptor.Type.ToDebugString()}:{descriptor.ElementType.ToDebugString()}:"
			+ $"{descriptor.ElementCount}:{descriptor.ElementSize}:{descriptor.ElementStride}:{descriptor.ElementAlignment}:"
			+ $"{descriptor.LayoutProvenance ?? "none"}:{descriptor.DynamicElementCount}:{plan.AllocatorInstanceIdentity ?? "none"}";
	}
}

/// <summary>
/// Logical allocation descriptor. Size/count/stride/alignment describe
/// logical elements and authoritative allocation stride, not a byte-to-element
/// shortcut. Zero-sized element sequences retain their logical count and use
/// an explicit sentinel backing.
/// </summary>
internal sealed record MirAllocationDescriptor(
	TypeIdentity Type,
	TypeIdentity ElementType,
	MirAllocationProvider Provider,
	string? ProviderIdentity,
	long ElementCount,
	long ElementSize,
	long ElementStride,
	long ElementAlignment = 0,
	string? LayoutProvenance = null,
	bool DynamicElementCount = false)
{
	private const long MaxAlignment = 1L << 28;

	internal long ByteLength => checked(ElementCount * ElementStride);

	internal bool IsZeroByte => DynamicElementCount
		? ElementStride == 0
		: ElementStride == 0 || ElementCount == 0 || ElementSize == 0;

	/// <summary>
	/// Checks that descriptor fields, zero-byte rules, alignment and
	/// provider identity form a valid allocation description.
	/// </summary>
	internal bool IsValid()
	{
		if (Type is null)
		{
			return false;
		}

		if (ElementType is null)
		{
			return false;
		}

		if (ElementCount < 0)
		{
			return false;
		}

		if (ElementSize < 0)
		{
			return false;
		}

		if (ElementStride < 0)
		{
			return false;
		}

		if (ElementAlignment < 0)
		{
			return false;
		}

		if (Type.Equals(TypeSymbol.Void.Identity))
		{
			return false;
		}

		if (ElementType.Equals(TypeSymbol.Void.Identity))
		{
			return false;
		}

		if (DynamicElementCount)
		{
			if (ElementCount != 0)
			{
				return false;
			}
		}

		if (ElementAlignment > 0)
		{
			if (!IsPowerOfTwo(ElementAlignment))
			{
				return false;
			}

			if (ElementAlignment > MaxAlignment)
			{
				return false;
			}
		}

		if (ElementSize == 0)
		{
			if (ElementStride != 0)
			{
				return false;
			}
		}

		if (ElementSize > 0)
		{
			if (ElementStride < ElementSize)
			{
				return false;
			}

			var requiredAlignment = ElementAlignment > 0 ? ElementAlignment : 1;
			if (ElementStride % requiredAlignment != 0)
			{
				return false;
			}
		}

		if (!DynamicElementCount)
		{
			try
			{
				_ = ByteLength;
			}
			catch (OverflowException)
			{
				return false;
			}
		}

		if (Provider == MirAllocationProvider.Hosted)
		{
			return HasValidHostedShape();
		}

		if (Provider is MirAllocationProvider.Static or MirAllocationProvider.Borrowed)
		{
			return true;
		}

		return HasValidSentinelShape();
	}

	/// <summary>
	/// Validates hosted storage identity, non-zero extent and positive
	/// stride rules for fixed or dynamic element counts.
	/// </summary>
	private bool HasValidHostedShape()
	{
		if (string.IsNullOrWhiteSpace(ProviderIdentity))
		{
			return false;
		}

		if (IsZeroByte)
		{
			return false;
		}

		if (DynamicElementCount)
		{
			return ElementStride > 0;
		}

		if (ElementStride <= 0)
		{
			return false;
		}

		return ElementCount > 0;
	}

	/// <summary>
	/// Validates that sentinel storage has no provider identity, element
	/// size or allocation stride.
	/// </summary>
	private bool HasValidSentinelShape()
	{
		if (Provider != MirAllocationProvider.Sentinel)
		{
			return false;
		}

		if (!string.IsNullOrWhiteSpace(ProviderIdentity))
		{
			return false;
		}

		if (ElementSize != 0)
		{
			return false;
		}

		return ElementStride == 0;
	}

	/// <summary>
	/// Checks whether a positive alignment value is an exact power of two.
	/// </summary>
	private static bool IsPowerOfTwo(long value)
	{
		if (value <= 0)
		{
			return false;
		}

		return (value & (value - 1)) == 0;
	}

	/// <summary>
	/// Verifies that descriptor size, alignment, allocation stride and
	/// provenance agree with the shared target layout authority.
	/// </summary>
	internal bool MatchesLayout(TypeLayout layout, string provenance)
	{
		if (string.IsNullOrWhiteSpace(provenance))
		{
			return false;
		}

		if (!string.Equals(LayoutProvenance, provenance, StringComparison.Ordinal))
		{
			return false;
		}

		if (ElementSize != layout.Size)
		{
			return false;
		}

		if (ElementStride != layout.AuthoritativeAllocationStride)
		{
			return false;
		}

		if (ElementAlignment != layout.Alignment)
		{
			return false;
		}

		if (layout.Size == 0)
		{
			if (Provider != MirAllocationProvider.Sentinel)
			{
				return false;
			}

			return ElementStride == 0;
		}

		return Provider != MirAllocationProvider.Sentinel;
	}
}

/// <summary>
/// Ordered partial-array cleanup. Element destruction runs on the live
/// initialized prefix in reverse logical order, and allocator release is
/// scheduled only after all element obligations complete.
/// </summary>
internal sealed record MirAllocationLivePrefixCleanup(
	MirBlockId LivePrefixCheck,
	MirBlockId DestroyElement,
	MirBlockId NextElement,
	MirBlockId ReleaseAllocator,
	int InitializedExtent);

/// <summary>
/// Explicit synthetic allocation plan. Success and failure are distinct
/// evaluated edges; zero-byte sentinel backings have no allocator call and
/// no release step. Hosted allocations own their allocator identity and
/// perform any partial live-prefix cleanup before allocator release.
/// </summary>
internal sealed record MirAllocationPlan(
	HirOrigin Origin,
	MirAllocationDescriptor Descriptor,
	MirBlockId Allocate,
	MirBlockId Success,
	MirBlockId Failure,
	MirBlockId? InitializeInPlace,
	MirAllocationLivePrefixCleanup? LivePrefix)
{
	internal MirAllocationMode Mode { get; init; } = MirAllocationMode.Synthetic;

	internal MirPlaceId? Reservation { get; init; }

	internal HirLocalId? Local { get; init; }

	internal MirValueId? Allocator { get; init; }

	/// <summary>
	/// Exact acquired allocator instance identity for hosted storage. It is
	/// carried by value with the owning resource and survives owner moves.
	/// Non-hosted providers never acquire an instance.
	/// </summary>
	internal string? AllocatorInstanceIdentity { get; init; }

	internal bool HasAllocatorCall => Descriptor.Provider == MirAllocationProvider.Hosted;

	internal bool HasRelease => Descriptor.Provider == MirAllocationProvider.Hosted;

	/// <summary>
	/// Gets whether hosted storage has multiple positive-size elements
	/// whose initialized prefix may need partial cleanup.
	/// </summary>
	internal bool MayHavePartialElements
	{
		get
		{
			if (Descriptor.Provider != MirAllocationProvider.Hosted)
			{
				return false;
			}

			if (Descriptor.ElementCount <= 1)
			{
				return false;
			}

			return Descriptor.ElementSize > 0;
		}
	}
}

/// <summary>
/// Validates synthetic allocation plans against the graph blocks and the
/// explicit provider/release ownership rules.
/// </summary>
internal static class MirAllocationPlanValidator
{
	/// <summary>
	/// Validates one allocation plan against the graph blocks and the
	/// explicit provider, sentinel and cleanup routing rules.
	/// </summary>
	internal static bool IsValid(MirBody body, MirAllocationPlan plan)
	{
		if (plan is null)
		{
			return false;
		}

		if (plan.Descriptor is null)
		{
			return false;
		}

		if (!plan.Descriptor.IsValid())
		{
			return false;
		}

		if (!OriginValid(body, plan.Origin))
		{
			return false;
		}

		if (plan.Descriptor.Provider == MirAllocationProvider.Hosted)
		{
			var validationError = MirAllocationContract.ValidateHostedProvider(plan.Descriptor.ProviderIdentity, plan.Mode);
			if (validationError is not null)
			{
				return false;
			}
		}

		if (plan.Mode != MirAllocationMode.Synthetic)
		{
			if (!ValidInstanceState(plan))
			{
				return false;
			}
		}

		if (!Exists(body, plan.Allocate))
		{
			return false;
		}

		if (!Exists(body, plan.Success))
		{
			return false;
		}

		if (!Exists(body, plan.Failure))
		{
			return false;
		}

		if (plan.Success == plan.Failure)
		{
			return false;
		}

		if (plan.Success == plan.Allocate)
		{
			if (plan.Mode == MirAllocationMode.Synthetic)
			{
				return false;
			}

			if (!plan.ProviderIsSentinel())
			{
				return false;
			}
		}

		if (plan.Mode != MirAllocationMode.Synthetic)
		{
			if (!ValidateRealShape(body, plan))
			{
				return false;
			}
		}

		if (plan.ProviderIsSentinel())
		{
			return IsValidSentinelPlan(plan);
		}

		if (!plan.HasAllocatorCall)
		{
			return IsValidBorrowedOrStaticPlan(body, plan);
		}

		if (plan.Descriptor.Provider != MirAllocationProvider.Hosted)
		{
			return false;
		}

		if (plan.Descriptor.IsZeroByte)
		{
			return false;
		}

		if (plan.InitializeInPlace is { } initialize)
		{
			if (!Exists(body, initialize))
			{
				return false;
			}
		}

		if (plan.LivePrefix is not { } cleanup)
		{
			return true;
		}

		if (!plan.MayHavePartialElements)
		{
			return false;
		}

		if (cleanup.InitializedExtent < 0)
		{
			return false;
		}

		if (cleanup.InitializedExtent > plan.Descriptor.ElementCount)
		{
			return false;
		}

		if (!Exists(body, cleanup.LivePrefixCheck))
		{
			return false;
		}

		if (!Exists(body, cleanup.DestroyElement))
		{
			return false;
		}

		if (!Exists(body, cleanup.NextElement))
		{
			return false;
		}

		if (!Exists(body, cleanup.ReleaseAllocator))
		{
			return false;
		}

		if (cleanup.LivePrefixCheck == cleanup.DestroyElement)
		{
			return false;
		}

		if (cleanup.DestroyElement == cleanup.NextElement)
		{
			return false;
		}

		if (cleanup.DestroyElement == cleanup.ReleaseAllocator)
		{
			return false;
		}

		if (cleanup.NextElement == cleanup.ReleaseAllocator)
		{
			return false;
		}

		if (cleanup.LivePrefixCheck.Ordinal >= cleanup.DestroyElement.Ordinal)
		{
			return false;
		}

		if (cleanup.DestroyElement.Ordinal >= cleanup.ReleaseAllocator.Ordinal)
		{
			return false;
		}

		return cleanup.NextElement.Ordinal < cleanup.ReleaseAllocator.Ordinal;
	}

	/// <summary>
	/// Validates descriptor layout provenance and checked byte arithmetic
	/// against the shared layout service for concrete semantic element types.
	/// </summary>
	internal static bool IsValid(MirBody body, MirAllocationPlan plan, TypeLayoutService layoutService,
		IReadOnlyDictionary<TypeIdentity, TypeSymbol> types)
	{
		if (!IsValid(body, plan))
		{
			return false;
		}

		if (!types.TryGetValue(plan.Descriptor.ElementType, out var elementType))
		{
			return false;
		}

		if (!layoutService.TryGetLayout(elementType, out var elementLayout))
		{
			return false;
		}

		if (!plan.Descriptor.MatchesLayout(elementLayout, layoutService.Target.LayoutProvenance))
		{
			return false;
		}

		if (!plan.Descriptor.DynamicElementCount)
		{
			var hasComputedLayout = layoutService.TryComputeAllocationLayout(
				elementType,
				plan.Descriptor.ElementCount,
				out var computed,
				out _);

			if (!hasComputedLayout)
			{
				return false;
			}

			if (computed.ByteLength != plan.Descriptor.ByteLength)
			{
				return false;
			}

			if (computed.IsZeroByte != plan.Descriptor.IsZeroByte)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Verifies that a real allocation plan names its exact reservation,
	/// branches on the allocation result and routes failure only through its
	/// declared recoverable or non-returning failure successor.
	/// </summary>
	private static bool ValidateRealShape(MirBody body, MirAllocationPlan plan)
	{
		if (plan.Reservation is not { } reservation)
		{
			return false;
		}

		if (plan.Local is not { } local)
		{
			return false;
		}

		if (reservation.Block != plan.Allocate)
		{
			return false;
		}

		if (!Exists(body, reservation.Block))
		{
			return false;
		}

		if (reservation.Block.Ordinal < 0 || reservation.Block.Ordinal >= body.Blocks.Length)
		{
			return false;
		}

		var allocateBlock = body.Blocks[plan.Allocate.Ordinal];
		if (reservation.Ordinal < 0 || reservation.Ordinal >= allocateBlock.Instructions.Length)
		{
			return false;
		}

		if (allocateBlock.Instructions[reservation.Ordinal] is not MirHeapReserve reserve)
		{
			return false;
		}

		if (reserve.Local != local)
		{
			return false;
		}

		if (!Equals(reserve.Descriptor, plan.Descriptor))
		{
			return false;
		}

		if (reserve.Origin != plan.Origin)
		{
			return false;
		}

		if (!IsReachable(body, plan.Allocate))
		{
			return false;
		}

		if (!IsReachable(body, plan.Success))
		{
			return false;
		}

		if (plan.ProviderIsSentinel())
		{
			if (plan.Success != plan.Allocate)
			{
				return false;
			}

			return body.Blocks[plan.Failure.Ordinal].Terminator is MirTrap { Kind: MirTrapKind.AllocationFailure };
		}

		if (!IsReachable(body, plan.Failure))
		{
			return false;
		}

		if (plan.InitializeInPlace != plan.Success)
		{
			return false;
		}

		var successBlock = body.Blocks[plan.Success.Ordinal];

		if (reserve.Kind == HirHeapKind.Array)
		{
			var hasElementInitialization = successBlock.Instructions
				.OfType<MirHeapInitializeElements>()
				.Any(elements => elements.Allocation == reservation);
			if (!hasElementInitialization)
			{
				return false;
			}
		}

		if (reserve.Kind == HirHeapKind.Object)
		{
			var hasFieldInitialization = successBlock.Instructions
				.Any(instruction => IsObjectInitializationInstruction(instruction, reservation));
			if (!hasFieldInitialization)
			{
				return false;
			}
		}

		if (allocateBlock.Terminator is not MirBranch branch)
		{
			return false;
		}

		if (branch.WhenTrue.Target != plan.Success || branch.WhenFalse.Target != plan.Failure)
		{
			return false;
		}

		if (!ConditionIsAllocationResult(body, branch.Condition, reservation))
		{
			return false;
		}

		var failure = body.Blocks[plan.Failure.Ordinal];

		if (plan.Mode == MirAllocationMode.FailFast)
		{
			return failure.Terminator is MirTrap { Kind: MirTrapKind.AllocationFailure };
		}

		if (plan.Mode != MirAllocationMode.Fallible)
		{
			return false;
		}

		if (failure.Terminator is MirTrap)
		{
			return false;
		}

		return MirControlFlow.Successors(failure.Terminator).Any();
	}

	/// <summary>
	/// Checks that an object initialization instruction writes the exact
	/// reservation through field initialization or construction.
	/// </summary>
	private static bool IsObjectInitializationInstruction(MirInstruction instruction, MirPlaceId reservation)
	{
		if (instruction is MirHeapInitializeField { Allocation: var target })
		{
			return target == reservation;
		}

		if (instruction is MirConstruct { Destination: var constructed })
		{
			return constructed == reservation;
		}

		return false;
	}

	/// <summary>
	/// Checks that a branch condition refers to the allocation success flag
	/// of the exact reservation.
	/// </summary>
	private static bool ConditionIsAllocationResult(MirBody body, MirValueId condition, MirPlaceId reservation)
	{
		if (condition.Block.Ordinal < 0 || condition.Block.Ordinal >= body.Blocks.Length)
		{
			return false;
		}

		var block = body.Blocks[condition.Block.Ordinal];
		if (condition.Ordinal < 0 || condition.Ordinal >= block.Instructions.Length)
		{
			return false;
		}

		if (block.Instructions[condition.Ordinal] is not MirAllocationSucceeded succeeded)
		{
			return false;
		}

		return succeeded.Allocation == reservation;
	}

	/// <summary>
	/// Checks whether a block is reachable from the graph entry through
	/// explicit control-flow successors.
	/// </summary>
	private static bool IsReachable(MirBody body, MirBlockId target)
	{
		if (!Exists(body, target))
		{
			return false;
		}

		var seen = new HashSet<MirBlockId>();
		var pending = new Stack<MirBlockId>();
		pending.Push(body.Entry);

		while (pending.Count > 0)
		{
			var current = pending.Pop();
			if (!Exists(body, current))
			{
				continue;
			}

			var addedCurrent = seen.Add(current);
			if (!addedCurrent)
			{
				continue;
			}

			if (current == target)
			{
				return true;
			}

			foreach (var edge in MirControlFlow.Successors(body.Blocks[current.Ordinal].Terminator))
			{
				pending.Push(edge.Target);
			}
		}

		return false;
	}

	/// <summary>
	/// A real hosted plan owns one non-placeholder acquired allocator
	/// instance. Borrowed, static and sentinel backings never acquire an
	/// allocator instance and therefore cannot carry one.
	/// </summary>
	private static bool ValidInstanceState(MirAllocationPlan plan)
	{
		var instance = plan.AllocatorInstanceIdentity;

		if (plan.Descriptor.Provider != MirAllocationProvider.Hosted)
		{
			return string.IsNullOrWhiteSpace(instance);
		}

		if (string.IsNullOrWhiteSpace(instance))
		{
			return false;
		}

		if (string.Equals(instance, "heap.allocator", StringComparison.Ordinal))
		{
			return false;
		}

		if (string.Equals(instance, "default(A)", StringComparison.Ordinal))
		{
			return false;
		}

		return !string.Equals(instance, "default.allocator", StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks that the plan origin belongs to a scope file of the body.
	/// </summary>
	private static bool OriginValid(MirBody body, HirOrigin origin)
	{
		if (origin is null)
		{
			return false;
		}

		return body.Scopes.Any(scope => scope.Origin.FilePath == origin.FilePath);
	}

	/// <summary>
	/// Checks that a block identifier belongs to this revision and lies
	/// within the body block array.
	/// </summary>
	private static bool Exists(MirBody body, MirBlockId id)
	{
		if (!ReferenceEquals(id.Revision, body.Revision))
		{
			return false;
		}

		return id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
	}

	/// <summary>
	/// Checks that a sentinel plan has no allocator initialization or
	/// partial-prefix cleanup and describes zero-size sentinel storage.
	/// </summary>
	private static bool IsValidSentinelPlan(MirAllocationPlan plan)
	{
		if (plan.Descriptor.Provider != MirAllocationProvider.Sentinel)
		{
			return false;
		}

		if (!plan.Descriptor.IsZeroByte)
		{
			return false;
		}

		if (plan.Descriptor.ElementSize != 0)
		{
			return false;
		}

		if (plan.InitializeInPlace is not null)
		{
			return false;
		}

		return plan.LivePrefix is null;
	}

	/// <summary>
	/// Checks that a non-hosted plan uses static or borrowed storage with no
	/// partial cleanup and, when present, an existing initialization block.
	/// </summary>
	private static bool IsValidBorrowedOrStaticPlan(MirBody body, MirAllocationPlan plan)
	{
		if (plan.Descriptor.Provider is not (MirAllocationProvider.Static or MirAllocationProvider.Borrowed))
		{
			return false;
		}

		if (plan.LivePrefix is not null)
		{
			return false;
		}

		if (plan.InitializeInPlace is null)
		{
			return true;
		}

		return Exists(body, plan.InitializeInPlace.Value);
	}
}

/// <summary>
/// Provides allocation-plan predicates shared by validation and cleanup
/// binding code.
/// </summary>
internal static class MirAllocationPlanExtensions
{
	/// <summary>
	/// Checks whether the plan represents zero-size sentinel backing.
	/// </summary>
	internal static bool ProviderIsSentinel(this MirAllocationPlan plan)
	{
		return plan.Descriptor.Provider == MirAllocationProvider.Sentinel;
	}
}
