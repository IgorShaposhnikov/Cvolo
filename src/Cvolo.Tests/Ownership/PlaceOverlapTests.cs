using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

public sealed class PlaceOverlapTests
{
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

	[Fact]
	public void DistinctAndIdenticalFixedIndices()
	{
		var revision = new HirBodyRevision();
		var arrayType = TypeSymbol.Int.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), arrayType);
		var first = root.Append(PlaceProjection.FixedIndex(0, TypeSymbol.Int.Identity));
		var same = root.Append(PlaceProjection.FixedIndex(0, TypeSymbol.Int.Identity));
		var second = root.Append(PlaceProjection.FixedIndex(1, TypeSymbol.Int.Identity));

		Assert.True(OverlapAnalysis.Relate(first, same).SameLogicalPlace);
		Assert.True(OverlapAnalysis.Relate(first, same).MustAlias);
		var distinct = OverlapAnalysis.Relate(first, second);
		Assert.True(distinct.ProvenDisjoint);
		Assert.False(distinct.MayOverlap);
		Assert.Equal(distinct, OverlapAnalysis.Relate(second, first) with
		{
			LeftContainsRight = distinct.RightContainsLeft,
			RightContainsLeft = distinct.LeftContainsRight
		});
	}

	[Fact]
	public void ParentChildContainsOverlap()
	{
		var revision = new HirBodyRevision();
		var ownerType = TypeSymbol.Int.Identity;
		var parent = PlaceKey.Local(new HirLocalId(revision, 0), ownerType);
		var child = parent.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 0), TypeSymbol.Int.Identity));
		var relation = OverlapAnalysis.Relate(parent, child);

		Assert.True(relation.LeftContainsRight);
		Assert.False(relation.RightContainsLeft);
		Assert.True(relation.ContainsLogicalPlace);
		Assert.True(relation.MayOverlap);
		Assert.False(relation.SameLogicalPlace);
		Assert.True(OverlapAnalysis.Contains(parent, child));
		Assert.False(OverlapAnalysis.Contains(child, parent));
	}

	[Fact]
	public void DerivedReferenceMayOverlapLocalBacking()
	{
		var revision = new HirBodyRevision();
		var backing = PlaceKey.Local(new HirLocalId(revision, 0), TypeSymbol.Int.Identity);
		var other = PlaceKey.Local(new HirLocalId(revision, 1), TypeSymbol.Int.Identity);
		var derived = PlaceKey.Derived(backing.StorageId, TypeSymbol.Int.Identity);
		var otherDerived = PlaceKey.Derived(other.StorageId, TypeSymbol.Int.Identity);
		var relation = OverlapAnalysis.Relate(backing, derived);

		Assert.NotEqual(backing.StorageId, derived.StorageId);
		Assert.True(relation.MayOverlap);
		Assert.False(relation.ProvenDisjoint);
		Assert.False(relation.MustAlias);
		Assert.Equal(PlaceOverlapConfidence.ExplicitMay, relation.Confidence);
		Assert.True(OverlapAnalysis.Relate(backing, otherDerived).ProvenDisjoint);
	}

	[Fact]
	public void UnknownRawWriteInvalidatesReachableProof()
	{
		var revision = new HirBodyRevision();
		var local = PlaceKey.Local(new HirLocalId(revision, 0), TypeSymbol.Int.Identity);
		var point = MirProgramPoint.Operation(new MirBlockId(new MirGraphRevision(), 0), 0);
		var raw = PlaceKey.RawUnknown(PlaceDependency.At(PlaceDependencyKind.Authority, point), TypeSymbol.Int.Identity);
		var relation = OverlapAnalysis.Relate(local, raw);

		Assert.True(relation.MayOverlap);
		Assert.True(relation.MayInvalidate);
		Assert.False(relation.ProvenDisjoint);
		Assert.False(relation.MustAlias);
		Assert.Equal(PlaceOverlapConfidence.Unknown, relation.Confidence);
		Assert.True(OverlapAnalysis.Invalidates(raw, local));
	}

	[Fact]
	public void ZstFieldsHaveLogicalNotPhysicalOverlap()
	{
		var revision = new HirBodyRevision();
		var zeroType = TypeSymbol.Void.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), zeroType);
		var first = root.Append(PlaceProjection.Field(new PlaceMemberId(zeroType, 0), zeroType));
		var second = root.Append(PlaceProjection.Field(new PlaceMemberId(zeroType, 1), zeroType));
		var relation = OverlapAnalysis.Relate(first, second);

		Assert.False(relation.SameLogicalPlace);
		Assert.True(relation.ProvenDisjoint);
		Assert.False(relation.MayOverlap);
		Assert.Equal(2, PlaceSet.Of(first, second).Count);
		Assert.False(PlaceSet.Of(first, second).Contains(root));
	}

	[Fact]
	public void FinitePlaceRelationsAreSymmetricMonotoneAndOrderIndependent()
	{
		var revision = new HirBodyRevision();
		var ownerType = TypeSymbol.Int.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), ownerType);
		var field0 = root.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 0), TypeSymbol.Int.Identity));
		var field1 = root.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 1), TypeSymbol.Int.Identity));
		var nested = field0.Append(PlaceProjection.Field(new PlaceMemberId(ownerType, 0), TypeSymbol.Int.Identity));
		var index0 = root.Append(PlaceProjection.FixedIndex(0, TypeSymbol.Int.Identity));
		var index1 = root.Append(PlaceProjection.FixedIndex(1, TypeSymbol.Int.Identity));
		var union0 = root.Append(PlaceProjection.VariantPayload(new VariantId(ownerType, 0), TypeSymbol.Int.Identity));
		var union1 = root.Append(PlaceProjection.VariantPayload(new VariantId(ownerType, 1), TypeSymbol.Int.Identity));
		var unknown = PlaceKey.RawUnknown(PlaceDependency.At(PlaceDependencyKind.Authority,
			MirProgramPoint.Operation(new MirBlockId(new MirGraphRevision(), 0), 2)), ownerType);
		var places = new[] { root, field0, field1, nested, index0, index1, union0, union1, unknown };

		foreach (var left in places)
		{
			Assert.True(OverlapAnalysis.Relate(left, left).MayOverlap);
			foreach (var right in places)
			{
				var forward = OverlapAnalysis.Relate(left, right);
				var reverse = OverlapAnalysis.Relate(right, left);
				Assert.Equal(forward.MayOverlap, reverse.MayOverlap);
				Assert.Equal(forward.ProvenDisjoint, reverse.ProvenDisjoint);
				Assert.Equal(forward.LeftContainsRight, reverse.RightContainsLeft);

				var weak = OverlapAnalysis.Relate(left, right, new PlaceOverlapContext(UnknownAlias: true));
				if (forward.MayOverlap)
				{
					Assert.True(weak.MayOverlap);
				}

				if (forward.ProvenDisjoint)
				{
					Assert.False(weak.ProvenDisjoint);
				}
			}
		}

		Assert.True(OverlapAnalysis.Contains(root, nested));
		Assert.True(OverlapAnalysis.Contains(field0, nested));
		Assert.False(OverlapAnalysis.Contains(nested, root));
	}
}
