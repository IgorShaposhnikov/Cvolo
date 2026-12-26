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
	Hosted,
	Static,
	Borrowed,
	Sentinel
}

/// <summary>
/// Records whether one allocation plan is a faulting creation or a
/// recoverable fallible creation. Synthetic entries are admitted only for
/// extension-schema evidence and are not emitted as real heap formations.
/// </summary>
internal enum MirAllocationMode
{
	Synthetic,
	FailFast,
	Fallible
}

/// <summary>
/// Stable recoverable allocation failure categories. The numeric values
/// are part of the internal lowering contract shared with the public
/// library error surface.
/// </summary>
internal enum MirAllocationFailureKind
{
	OutOfMemory = 1,
	InvalidSize = 2,
	SizeOverflow = 3,
	UnsupportedAlignment = 4
}

internal static class MirAllocationContract
{
	internal const string DefaultAllocatorProvider = "runtime.allocator.v1";
	internal const string DefaultDeallocatorProvider = "runtime.deallocator.v1";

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
	internal long ByteLength => checked(ElementCount * ElementStride);

	internal bool IsZeroByte => DynamicElementCount
		? ElementStride == 0
		: ElementStride == 0 || ElementCount == 0 || ElementSize == 0;

	internal bool IsValid()
	{
		if (Type is null || ElementType is null || ElementCount < 0 || ElementSize < 0 || ElementStride < 0
			|| ElementAlignment < 0
			|| Type.Equals(TypeSymbol.Void.Identity) || ElementType.Equals(TypeSymbol.Void.Identity))
			return false;

		if (DynamicElementCount && ElementCount != 0)
			return false;

		if (ElementAlignment > 0 && (!IsPowerOfTwo(ElementAlignment) || ElementAlignment > MaxAlignment))
			return false;

		if (ElementSize == 0 && ElementStride != 0)
			return false;

		if (ElementSize > 0)
		{
			if (ElementStride < ElementSize)
				return false;

			var requiredAlignment = ElementAlignment > 0 ? ElementAlignment : 1;
			if (ElementStride % requiredAlignment != 0)
				return false;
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
			return !string.IsNullOrWhiteSpace(ProviderIdentity) && !IsZeroByte
				&& (DynamicElementCount ? ElementStride > 0 : ElementStride > 0 && ElementCount > 0);

		if (Provider is MirAllocationProvider.Static or MirAllocationProvider.Borrowed)
			return true;

		return Provider == MirAllocationProvider.Sentinel
			&& string.IsNullOrWhiteSpace(ProviderIdentity)
			&& ElementSize == 0
			&& ElementStride == 0;
	}

	private const long MaxAlignment = 1L << 28;

	private static bool IsPowerOfTwo(long value)
	{
		return value > 0 && (value & (value - 1)) == 0;
	}

	/// <summary>
	/// Verifies that descriptor size, alignment, allocation stride and
	/// provenance agree with the shared target layout authority.
	/// </summary>
	internal bool MatchesLayout(TypeLayout layout, string provenance)
	{
		if (string.IsNullOrWhiteSpace(provenance)
			|| !string.Equals(LayoutProvenance, provenance, StringComparison.Ordinal))
			return false;

		if (ElementSize != layout.Size
			|| ElementStride != layout.AuthoritativeAllocationStride
			|| ElementAlignment != layout.Alignment)
			return false;

		if (layout.Size == 0)
			return Provider == MirAllocationProvider.Sentinel && ElementStride == 0;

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

	internal bool MayHavePartialElements => Descriptor.Provider == MirAllocationProvider.Hosted
		&& Descriptor.ElementCount > 1 && Descriptor.ElementSize > 0;
}

/// <summary>
/// Validates synthetic allocation plans against the graph blocks and the
/// explicit provider/release ownership rules.
/// </summary>
internal static class MirAllocationPlanValidator
{
	internal static bool IsValid(MirBody body, MirAllocationPlan plan)
	{
		if (plan is null || plan.Descriptor is null || !plan.Descriptor.IsValid()
			|| !OriginValid(body, plan.Origin))
			return false;

		if (plan.Descriptor.Provider == MirAllocationProvider.Hosted
			&& MirAllocationContract.ValidateHostedProvider(plan.Descriptor.ProviderIdentity, plan.Mode) is not null)
			return false;

		if (plan.Mode != MirAllocationMode.Synthetic && !ValidInstanceState(plan))
			return false;

		if (!Exists(body, plan.Allocate) || !Exists(body, plan.Success) || !Exists(body, plan.Failure)
			|| plan.Success == plan.Failure
			|| plan.Success == plan.Allocate && !(plan.Mode != MirAllocationMode.Synthetic && plan.ProviderIsSentinel()))
			return false;

		if (plan.Mode != MirAllocationMode.Synthetic
			&& !ValidateRealShape(body, plan))
			return false;

		if (plan.ProviderIsSentinel())
		{
			return plan.Descriptor.Provider == MirAllocationProvider.Sentinel
				&& plan.Descriptor.IsZeroByte
				&& plan.Descriptor.ElementSize == 0
				&& plan.InitializeInPlace is null
				&& plan.LivePrefix is null;
		}

		if (!plan.HasAllocatorCall)
			return plan.Descriptor.Provider is MirAllocationProvider.Static or MirAllocationProvider.Borrowed
				&& plan.LivePrefix is null
				&& (plan.InitializeInPlace is null || Exists(body, plan.InitializeInPlace.Value));

		if (plan.Descriptor.Provider != MirAllocationProvider.Hosted || plan.Descriptor.IsZeroByte)
			return false;

		if (plan.InitializeInPlace is { } initialize && !Exists(body, initialize))
			return false;

		if (plan.LivePrefix is not { } cleanup)
			return true;

		if (!plan.MayHavePartialElements)
			return false;

		if (cleanup.InitializedExtent < 0 || cleanup.InitializedExtent > plan.Descriptor.ElementCount
			|| !Exists(body, cleanup.LivePrefixCheck) || !Exists(body, cleanup.DestroyElement)
			|| !Exists(body, cleanup.NextElement) || !Exists(body, cleanup.ReleaseAllocator))
			return false;

		if (cleanup.LivePrefixCheck == cleanup.DestroyElement || cleanup.DestroyElement == cleanup.NextElement
			|| cleanup.DestroyElement == cleanup.ReleaseAllocator || cleanup.NextElement == cleanup.ReleaseAllocator)
			return false;

		return cleanup.LivePrefixCheck.Ordinal < cleanup.DestroyElement.Ordinal
			&& cleanup.DestroyElement.Ordinal < cleanup.ReleaseAllocator.Ordinal
			&& cleanup.NextElement.Ordinal < cleanup.ReleaseAllocator.Ordinal;
	}

	/// <summary>
	/// Validates descriptor layout provenance and checked byte arithmetic
	/// against the shared layout service for concrete semantic element types.
	/// </summary>
	internal static bool IsValid(MirBody body, MirAllocationPlan plan, TypeLayoutService layoutService,
		IReadOnlyDictionary<TypeIdentity, TypeSymbol> types)
	{
		if (!IsValid(body, plan) || !types.TryGetValue(plan.Descriptor.ElementType, out var elementType))
			return false;

		if (!layoutService.TryGetLayout(elementType, out var elementLayout)
			|| !plan.Descriptor.MatchesLayout(elementLayout, layoutService.Target.LayoutProvenance))
			return false;

		if (!plan.Descriptor.DynamicElementCount)
		{
			if (!layoutService.TryComputeAllocationLayout(elementType, plan.Descriptor.ElementCount,
				out var computed, out _))
				return false;

			if (computed.ByteLength != plan.Descriptor.ByteLength
				|| computed.IsZeroByte != plan.Descriptor.IsZeroByte)
				return false;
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
		if (plan.Reservation is not { } reservation || plan.Local is not { } local
			|| reservation.Block != plan.Allocate || !Exists(body, reservation.Block)
			|| reservation.Block.Ordinal < 0 || reservation.Block.Ordinal >= body.Blocks.Length)
			return false;

		var allocateBlock = body.Blocks[plan.Allocate.Ordinal];
		if (reservation.Ordinal < 0 || reservation.Ordinal >= allocateBlock.Instructions.Length
			|| allocateBlock.Instructions[reservation.Ordinal] is not MirHeapReserve reserve
			|| reserve.Local != local || !Equals(reserve.Descriptor, plan.Descriptor)
			|| reserve.Origin != plan.Origin)
			return false;

		if (!IsReachable(body, plan.Allocate) || !IsReachable(body, plan.Success))
			return false;

		if (plan.ProviderIsSentinel())
			return plan.Success == plan.Allocate
				&& body.Blocks[plan.Failure.Ordinal].Terminator is MirTrap { Kind: MirTrapKind.AllocationFailure };

		if (!IsReachable(body, plan.Failure) || plan.InitializeInPlace != plan.Success)
			return false;

		var successBlock = body.Blocks[plan.Success.Ordinal];
		if (reserve.Kind == HirHeapKind.Array
			&& !successBlock.Instructions.OfType<MirHeapInitializeElements>().Any(elements => elements.Allocation == reservation))
			return false;

		if (reserve.Kind == HirHeapKind.Object
			&& !successBlock.Instructions.Any(instruction => instruction is MirHeapInitializeField { Allocation: var target } && target == reservation
				|| instruction is MirConstruct { Destination: var constructed } && constructed == reservation))
			return false;

		if (allocateBlock.Terminator is not MirBranch branch
			|| branch.WhenTrue.Target != plan.Success || branch.WhenFalse.Target != plan.Failure
			|| !ConditionIsAllocationResult(body, branch.Condition, reservation))
			return false;

		var failure = body.Blocks[plan.Failure.Ordinal];
		if (plan.Mode == MirAllocationMode.FailFast)
			return failure.Terminator is MirTrap { Kind: MirTrapKind.AllocationFailure };

		return plan.Mode == MirAllocationMode.Fallible
			&& failure.Terminator is not MirTrap
			&& MirControlFlow.Successors(failure.Terminator).Any();
	}

	private static bool ConditionIsAllocationResult(MirBody body, MirValueId condition, MirPlaceId reservation)
	{
		if (condition.Block.Ordinal < 0 || condition.Block.Ordinal >= body.Blocks.Length)
			return false;

		var block = body.Blocks[condition.Block.Ordinal];
		return condition.Ordinal >= 0 && condition.Ordinal < block.Instructions.Length
			&& block.Instructions[condition.Ordinal] is MirAllocationSucceeded succeeded
			&& succeeded.Allocation == reservation;
	}

	private static bool IsReachable(MirBody body, MirBlockId target)
	{
		if (!Exists(body, target))
			return false;

		var seen = new HashSet<MirBlockId>();
		var pending = new Stack<MirBlockId>();
		pending.Push(body.Entry);
		while (pending.Count > 0)
		{
			var current = pending.Pop();
			if (!Exists(body, current) || !seen.Add(current))
				continue;

			if (current == target)
				return true;

			foreach (var edge in MirControlFlow.Successors(body.Blocks[current.Ordinal].Terminator))
				pending.Push(edge.Target);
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
		if (plan.Descriptor.Provider == MirAllocationProvider.Hosted)
		{
			return !string.IsNullOrWhiteSpace(instance)
				&& !string.Equals(instance, "heap.allocator", StringComparison.Ordinal)
				&& !string.Equals(instance, "default(A)", StringComparison.Ordinal)
				&& !string.Equals(instance, "default.allocator", StringComparison.Ordinal);
		}

		return string.IsNullOrWhiteSpace(instance);
	}

	private static bool OriginValid(MirBody body, HirOrigin origin)
	{
		return origin is not null && body.Scopes.Any(scope => scope.Origin.FilePath == origin.FilePath);
	}

	private static bool Exists(MirBody body, MirBlockId id)
	{
		return ReferenceEquals(id.Revision, body.Revision)
			&& id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
	}
}

internal static class MirAllocationPlanExtensions
{
	internal static bool ProviderIsSentinel(this MirAllocationPlan plan)
	{
		return plan.Descriptor.Provider == MirAllocationProvider.Sentinel;
	}
}
