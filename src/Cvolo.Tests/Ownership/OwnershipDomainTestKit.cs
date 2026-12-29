using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Builds canonical place fixtures from deterministic local, field, array and
/// variant ordinals. No test identity depends on a spelling or physical layout.
/// </summary>
internal sealed class OwnershipDomainFixture
{
	private readonly HirBodyRevision _revision = new();
	private int _nextLocal;

	internal PlaceKey Root()
	{
		return PlaceKey.Local(new HirLocalId(_revision, _nextLocal++), TypeSymbol.Int.Identity);
	}

	internal PlaceKey Field(PlaceKey owner, int ordinal)
	{
		return owner.Append(PlaceProjection.Field(ordinal, TypeSymbol.Int.Identity, TypeSymbol.Int.Identity));
	}

	internal PlaceKey ArrayIndex(PlaceKey array, int index)
	{
		return array.Append(PlaceProjection.FixedIndex(index, TypeSymbol.Int.Identity));
	}

	internal PlaceKey VariantPayload(PlaceKey owner, int variantOrdinal, TypeIdentity? ownerType = null)
	{
		return owner.Append(PlaceProjection.VariantPayload(
			new VariantId(ownerType ?? TypeSymbol.Int.Identity, variantOrdinal), TypeSymbol.Int.Identity));
	}

	internal static OwnershipDomainState Live(PlaceKey place)
	{
		return OwnershipDomainState.Empty.Initialize(place);
	}
}
