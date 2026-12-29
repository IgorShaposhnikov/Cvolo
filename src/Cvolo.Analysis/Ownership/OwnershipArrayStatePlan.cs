using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Logical state transport for a directly owned fixed array. A slot's
/// availability belongs to the owner, independently of its payload bytes.
/// This contract does not select a physical ABI or authorize a new boundary.
/// </summary>
public sealed record OwnershipArrayStatePlan(TypeIdentity Type, TypeIdentity Element, int Extent)
{
	/// <summary>
	/// Both bound and lowered consuming operations must preserve the exact
	/// logical slot domain; a non-array move carries no array state plan.
	/// </summary>
	internal static bool Matches(OwnershipArrayStatePlan? plan, HirStorageShape? shape)
	{
		if (shape is not HirArrayShape array)
			return plan is null;

		if (plan is null)
			return false;

		if (!plan.Type.Equals(array.Type))
			return false;

		if (!plan.Element.Equals(array.Element))
			return false;

		return plan.Extent == array.Extent && plan.Extent > 0;
	}

	/// <summary>
	/// Builds the canonical root place for this array owner. The root keeps
	/// its storage origin and type; no element field identity is synthesized
	/// from physical stride or layout.
	/// </summary>
	internal PlaceKey RootPlace(StorageId storage)
	{
		var rootKind = storage.Kind switch
		{
			StorageOriginKind.Parameter => PlaceRootKind.Parameter,
			StorageOriginKind.Global => PlaceRootKind.Global,
			StorageOriginKind.Allocation => PlaceRootKind.Allocated,
			StorageOriginKind.Derived => PlaceRootKind.Derived,
			StorageOriginKind.RawUnknown => PlaceRootKind.RawUnknown,
			_ => PlaceRootKind.Local
		};

		return PlaceKey.FromStorage(storage, Type, rootKind,
			capability: PlaceCapability.Read | PlaceCapability.Write | PlaceCapability.Move
				| PlaceCapability.Borrow | PlaceCapability.Own | PlaceCapability.Destroy);
	}

	/// <summary>
	/// Canonical fixed-index slot place inside this array owner.
	/// </summary>
	internal PlaceKey SlotPlace(StorageId storage, int slot)
	{
		return RootPlace(storage).Append(PlaceProjection.FixedIndex(slot, Element));
	}

	/// <summary>
	/// Enumerates the finite logical slot domain when the selected slot is
	/// unknown. A statically selected slot contributes exactly one place;
	/// an invalid/unknown extent remains explicit unknown rather than empty.
	/// </summary>
	internal PlaceSet SlotPlaces(StorageId storage, int? selected = null)
	{
		if (selected is { } index)
		{
			return PlaceSet.Of(SlotPlace(storage, index));
		}

		if (Extent <= 0)
		{
			return PlaceSet.Unknown;
		}

		var builder = ImmutableArray.CreateBuilder<PlaceKey>(Extent);

		for (var slotIndex = 0; slotIndex < Extent; slotIndex++)
		{
			builder.Add(SlotPlace(storage, slotIndex));
		}

		return PlaceSet.Of(builder.ToImmutable());
	}
}
