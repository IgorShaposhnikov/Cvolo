using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Acceptance coverage for canonical logical place identity and overlap
/// classification used by ownership, borrow, and cleanup decisions.
/// </summary>
public sealed class PlaceIdentityAndOverlapAcceptanceTests
{
	/// <summary>
	/// Locals in distinct scopes and body revisions keep distinct storage
	/// identities and are not treated as proven aliases.
	/// </summary>
	[Fact]
	public void ScopedStorageIdentity()
	{
		var revision = new HirBodyRevision();
		var first = PlaceKey.Local(new HirLocalId(revision, 0), TypeSymbol.Int.Identity);
		var second = PlaceKey.Local(new HirLocalId(revision, 1), TypeSymbol.Int.Identity);
		var relation = OverlapAnalysis.Relate(first, second);
		Assert.True(relation.ProvenDisjoint);
		Assert.False(relation.MayOverlap);
		Assert.False(relation.SameLogicalPlace);

		var foreign = PlaceKey.Local(new HirLocalId(new HirBodyRevision(), 0), TypeSymbol.Int.Identity);
		var crossRevision = OverlapAnalysis.Relate(first, foreign);
		Assert.Equal(PlaceOverlapConfidence.Unknown, crossRevision.Confidence);
		Assert.True(crossRevision.MayOverlap);
		Assert.False(crossRevision.ProvenDisjoint);
	}

	/// <summary>
	/// Field members are identified by stable member identity, not by
	/// physical source ordering or local spelling.
	/// </summary>
	[Fact]
	public void FieldProjectionPhysicalReorder()
	{
		var revision = new HirBodyRevision();
		var ownerType = TypeSymbol.Int.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), ownerType);
		var original = root.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 0), TypeSymbol.Int.Identity));
		var renamed = root.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 0), TypeSymbol.Int.Identity));
		var sibling = root.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 1), TypeSymbol.Int.Identity));

		Assert.Equal(original, renamed);
		Assert.True(OverlapAnalysis.Relate(original, renamed).SameLogicalPlace);
		var relation = OverlapAnalysis.Relate(original, sibling);
		Assert.True(relation.ProvenDisjoint);
		Assert.False(relation.MayOverlap);
	}

	/// <summary>
	/// Distinct union payload projections may overlap at runtime but are not
	/// equal logical places.
	/// </summary>
	[Fact]
	public void UnionPayloadOverlap()
	{
		var revision = new HirBodyRevision();
		var ownerType = TypeSymbol.Int.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), ownerType);
		var first = root.Append(PlaceProjection.VariantPayload(new VariantId(ownerType, 0), TypeSymbol.Int.Identity));
		var second = root.Append(PlaceProjection.VariantPayload(new VariantId(ownerType, 1), TypeSymbol.Int.Identity));
		var relation = OverlapAnalysis.Relate(first, second);

		Assert.False(relation.SameLogicalPlace);
		Assert.False(relation.ProvenDisjoint);
		Assert.True(relation.MayOverlap);
		Assert.Equal(PlaceOverlapConfidence.ExplicitMay, relation.Confidence);
	}

	/// <summary>
	/// Incomplete provenance keeps alias possibility and invalidates dependent
	/// proofs conservatively.
	/// </summary>
	[Fact]
	public void AliasUnknownInvalidatesProof()
	{
		var revision = new HirBodyRevision();
		var local = PlaceKey.Local(new HirLocalId(revision, 0), TypeSymbol.Int.Identity);
		var incomplete = PlaceKey.Derived(new PlaceOrigin(PlaceOriginKind.Derived,
			ImmutableArray.Create(PlaceDependency.Provenance(local.StorageId)), ProvenanceComplete: false),
			TypeSymbol.Int.Identity);
		var relation = OverlapAnalysis.Relate(local, incomplete);

		Assert.True(relation.MayOverlap);
		Assert.True(relation.MayInvalidate);
		Assert.False(relation.ProvenDisjoint);
		Assert.Equal(PlaceOverlapConfidence.Unknown, relation.Confidence);
		Assert.True(OverlapAnalysis.Invalidates(incomplete, local));
	}

	/// <summary>
	/// Proven disjoint projections neither overlap nor invalidate each other.
	/// </summary>
	[Fact]
	public void ProvenDisjointProjection()
	{
		var revision = new HirBodyRevision();
		var ownerType = TypeSymbol.Int.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), ownerType);
		var first = root.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 0), TypeSymbol.Int.Identity));
		var second = root.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 1), TypeSymbol.Int.Identity));
		var relation = OverlapAnalysis.Relate(first, second);

		Assert.True(relation.ProvenDisjoint);
		Assert.False(relation.MayOverlap);
		Assert.False(relation.MayInvalidate);
		Assert.Equal(PlaceOverlapConfidence.ProvenDisjoint, relation.Confidence);
		Assert.False(OverlapAnalysis.Invalidates(first, second));
	}
}
