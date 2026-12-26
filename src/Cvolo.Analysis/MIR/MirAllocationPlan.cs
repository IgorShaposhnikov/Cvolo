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

		if (!Exists(body, plan.Allocate) || !Exists(body, plan.Success) || !Exists(body, plan.Failure)
			|| plan.Success == plan.Failure || plan.Success == plan.Allocate)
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
