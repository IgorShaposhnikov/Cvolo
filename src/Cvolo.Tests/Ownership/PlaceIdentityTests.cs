using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Ownership;

public sealed class PlaceIdentityTests : CompilerTestBase
{
	[Fact]
	public void SameNamedNestedLocalsHaveDistinctStorageAndOwnerIds()
	{
		var revision = new HirBodyRevision();
		var outer = new HirLocalId(revision, 0);
		var inner = new HirLocalId(revision, 1);
		var outerPlace = PlaceKey.Local(outer, TypeSymbol.Int.Identity);
		var innerPlace = PlaceKey.Local(inner, TypeSymbol.Int.Identity);

		Assert.NotEqual(outerPlace.StorageId, innerPlace.StorageId);
		Assert.NotEqual(outerPlace.OwnerId, innerPlace.OwnerId);
		Assert.NotEqual(outerPlace.ResourceId, innerPlace.ResourceId);
		Assert.NotEqual(outerPlace, innerPlace);
		Assert.False(OverlapAnalysis.Relate(outerPlace, innerPlace).SameLogicalPlace);
	}

	[Fact]
	public void GeneratedTemporariesDoNotCollideWithSourceLocals()
	{
		var revision = new HirBodyRevision();
		var source = PlaceKey.Local(new HirLocalId(revision, 0), TypeSymbol.Int.Identity);
		var generated = PlaceKey.Local(new HirLocalId(revision, 1), TypeSymbol.Int.Identity);

		Assert.NotEqual(source.StorageId, generated.StorageId);
		Assert.NotEqual(source.OwnerId, generated.OwnerId);
		Assert.NotEqual(source.ResourceId, generated.ResourceId);
		Assert.NotEqual(source, generated);
		var relation = OverlapAnalysis.Relate(source, generated);
		Assert.True(relation.ProvenDisjoint);
		Assert.False(relation.SameLogicalPlace);
	}

	[Fact]
	public void MemberIdentitySurvivesFieldReordering()
	{
		var revision = new HirBodyRevision();
		var ownerType = TypeSymbol.Int.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), ownerType);
		var shape = new HirStructShape(ownerType,
			[new HirStorageField("first", TypeSymbol.Int.Identity), new HirStorageField("second", TypeSymbol.Int.Identity)]);
		var renamed = shape with
		{
			Fields = [new HirStorageField("renamed", TypeSymbol.Int.Identity), new HirStorageField("other", TypeSymbol.Int.Identity)]
		};
		var left = root.Append(PlaceProjection.Field(shape.MemberIdentity(0), shape.Fields[0].Type));
		var right = root.Append(PlaceProjection.Field(renamed.MemberIdentity(0), renamed.Fields[0].Type));
		var sibling = root.Append(PlaceProjection.Field(renamed.MemberIdentity(1), renamed.Fields[1].Type));

		Assert.Equal(left, right);
		Assert.Equal(shape.MemberIdentity(0), renamed.MemberIdentity(0));
		Assert.NotEqual(left, sibling);
		Assert.Equal(new PlaceMemberId(ownerType, 0), shape.MemberIdentity(0));
	}

	[Fact]
	public void DynamicIndexPlaceRetainsEvaluatedValueAndDependencyVersion()
	{
		var body = Lower("MirEmission/DetachedArrayBoundsTrap.cvl", "Read");
		var block = Assert.Single(body.Blocks, candidate => candidate.Instructions.OfType<MirIndexAddress>().Any());
		var index = Assert.Single(block.Instructions.OfType<MirIndexAddress>());
		var place = new MirPlaceId(block.Id, block.Instructions.IndexOf(index));
		var key = Assert.IsType<PlaceKey>(MirDirectPlace.ResolvePlace(body, place));
		var projection = Assert.Single(key.Projections);

		Assert.Equal(PlaceProjectionKind.DynamicIndex, projection.Kind);
		Assert.Equal(index.Index, projection.EvaluatedIndex);
		Assert.Equal(3, projection.Extent);
		Assert.Equal(index.Type, projection.ResultType);
		Assert.NotEmpty(projection.Dependencies);
		Assert.Contains(projection.Dependencies, dependency => dependency.Value == index.Index);

		var evaluated = Assert.IsType<MirValueId>(projection.EvaluatedIndex);
		var bumped = projection.Dependencies
			.Select(dependency => dependency.Kind == PlaceDependencyKind.IndexEvaluation
				? dependency with { Version = dependency.Version + 1 }
				: dependency)
			.ToImmutableArray();
		var changedVersion = PlaceProjection.DynamicIndex(evaluated, projection.ResultType, bumped, projection.Extent);
		Assert.NotEqual(projection, changedVersion);
	}

	[Fact]
	public void DistinctZeroSizedLogicalPlacesRemainDistinct()
	{
		var revision = new HirBodyRevision();
		var zeroType = TypeSymbol.Void.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), zeroType);
		var first = root.Append(PlaceProjection.Field(new PlaceMemberId(zeroType, 0), zeroType));
		var second = root.Append(PlaceProjection.Field(new PlaceMemberId(zeroType, 1), zeroType));

		Assert.NotEqual(first, second);
		Assert.False(OverlapAnalysis.Relate(first, second).SameLogicalPlace);
		Assert.True(OverlapAnalysis.Relate(first, second).ProvenDisjoint);
		Assert.Equal(2, PlaceSet.Of(first, second).Count);
	}

	[Fact]
	public void GlobalParameterAndDerivedRootsRemainDistinctFromLocals()
	{
		var revision = new HirBodyRevision();
		var localId = new HirLocalId(revision, 0);
		var local = PlaceKey.Local(localId, TypeSymbol.Int.Identity);
		var parameter = PlaceKey.Parameter(localId, TypeSymbol.Int.Identity);
		var global = PlaceKey.Global(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity);
		var derived = PlaceKey.Derived(local.StorageId, TypeSymbol.Int.Identity);

		Assert.NotEqual(local.StorageId, parameter.StorageId);
		Assert.NotEqual(local.StorageId, global.StorageId);
		Assert.NotEqual(local.StorageId, derived.StorageId);
		Assert.NotEqual(parameter.StorageId, global.StorageId);
		Assert.NotEqual(local, parameter);
		Assert.NotEqual(local, global);
		Assert.NotEqual(local, derived);
		Assert.True(OverlapAnalysis.Relate(parameter, global).ProvenDisjoint);
		var derivedRelation = OverlapAnalysis.Relate(local, derived);
		Assert.True(derivedRelation.MayOverlap);
		Assert.False(derivedRelation.ProvenDisjoint);
		Assert.False(derivedRelation.MustAlias);
	}

	[Fact]
	public void ActiveVariantPayloadIsAddressableOnlyUnderVariantIdentity()
	{
		var revision = new HirBodyRevision();
		var ownerType = TypeSymbol.Int.Identity;
		var payloadType = TypeSymbol.Int.Identity;
		var root = PlaceKey.Local(new HirLocalId(revision, 0), ownerType);
		var someVariant = new VariantId(ownerType, 0);
		var noneVariant = new VariantId(ownerType, 1);
		var some = root.Append(PlaceProjection.VariantPayload(someVariant, payloadType));
		var none = root.Append(PlaceProjection.VariantPayload(noneVariant, payloadType));

		Assert.Null(root.ProjectedVariant);
		Assert.Equal(someVariant, some.ProjectedVariant);
		Assert.NotEqual(some, none);
		Assert.True(some.IsAddressableUnderVariant(someVariant));
		Assert.False(some.IsAddressableUnderVariant(noneVariant));
		Assert.True(none.IsAddressableUnderVariant(noneVariant));
		Assert.False(none.IsAddressableUnderVariant(someVariant));
		var relation = OverlapAnalysis.Relate(some, none);
		Assert.True(relation.MayOverlap);
		Assert.False(relation.ProvenDisjoint);
		Assert.False(relation.SameLogicalPlace);
	}

	[Fact]
	public void StaticSiteDoesNotProveRuntimeSingleton()
	{
		var graphRevision = new MirGraphRevision();
		var point = MirProgramPoint.Operation(new MirBlockId(graphRevision, 0), 0);
		var first = PlaceKey.Allocated(point, TypeSymbol.Int.Identity);
		var second = PlaceKey.Allocated(point, TypeSymbol.Int.Identity);

		Assert.Equal(first.StorageId, second.StorageId);
		Assert.True(first.IsInstanceFamily);
		var relation = OverlapAnalysis.Relate(first, second);
		Assert.True(relation.SameLogicalPlace);
		Assert.True(relation.MayOverlap);
		Assert.False(relation.MustAlias);
		Assert.False(relation.ProvenDisjoint);
		Assert.False(relation.CanProveRuntimeSingleton);
		Assert.NotEqual(PlaceOverlapConfidence.ProvenEqual, relation.Confidence);
		Assert.False(StorageState.Valid(first.StorageId).CanProveStrongUpdate);
	}

	private MirBody Lower(string file, string function)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}
}
