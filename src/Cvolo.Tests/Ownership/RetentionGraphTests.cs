using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

public sealed class RetentionGraphTests
{
	/// <summary>
	/// Cycles cannot self-validate a lifetime obligation.
	/// </summary>
	[Fact]
	public void CycleCannotSelfValidate()
	{
		var first = RetentionNode.Value(0);
		var second = RetentionNode.Value(1);
		var graph = RetentionGraph.Empty
			.Bind(first, ProvenanceFact.FromDependencies([second]))
			.Bind(second, ProvenanceFact.FromDependencies([first]));

		Assert.False(graph.Validate(first));
		Assert.False(graph.Validate(second));
	}

	/// <summary>
	/// A missing root or unknown fact never proves validity.
	/// </summary>
	[Fact]
	public void MissingRootFails()
	{
		var missing = RetentionNode.Value(7);
		var dependent = RetentionNode.Value(8);
		var graph = RetentionGraph.Empty.Bind(dependent, ProvenanceFact.FromDependencies([missing]));

		Assert.Equal(ProvenanceClassification.Unknown, graph.FactOf(missing).Classification);
		Assert.False(graph.Validate(missing));
		Assert.False(graph.Validate(dependent));
	}

	/// <summary>
	/// A copied alias retains the shared dependency and is invalidated with it.
	/// </summary>
	[Fact]
	public void AliasCopyRetainsDependency()
	{
		var revision = new HirBodyRevision();
		var local = new HirLocalId(revision, 0);
		var localNode = RetentionNode.Local(local);
		var storage = RetentionNode.ForStorage(StorageId.Local(local, TypeSymbol.Int.Identity));
		var first = RetentionNode.Value(0);
		var alias = RetentionNode.Value(1);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(storage)
			.Bind(storage, ProvenanceFact.Static)
			.Bind(localNode, ProvenanceFact.Static)
			.Bind(first, ProvenanceFact.FromDependencies([localNode, storage]))
			.Bind(alias, ProvenanceFact.FromDependencies([localNode, storage]));

		Assert.Contains(storage, graph.RequiredClosure([alias]));
		Assert.True(graph.Validate(alias));
		var invalidated = graph.Invalidate([storage]);
		Assert.False(invalidated.Validate(first));
		Assert.False(invalidated.Validate(alias));
		Assert.True(invalidated.IsExpired(alias));
	}

	/// <summary>
	/// Rebind removes only the overwritten handle, leaving independent aliases live.
	/// </summary>
	[Fact]
	public void RebindRemovesOnlyOverwrittenHandle()
	{
		var identity = RetentionNode.Value(0);
		var copy = RetentionNode.Value(1);
		var replacement = RetentionNode.Value(2);
		var tracked = ImmutableHashSet.Create(identity, copy);
		var rebound = BorrowCapabilityRules.RebindOnlyReplaced(tracked, identity);

		Assert.DoesNotContain(identity, rebound);
		Assert.Contains(copy, rebound);

		var graph = RetentionGraph.Empty
			.Bind(identity, ProvenanceFact.Static)
			.Bind(copy, ProvenanceFact.FromDependencies([identity]))
			.Bind(replacement, ProvenanceFact.Static);
		Assert.Contains(identity, graph.RequiredClosure([copy]));
		Assert.DoesNotContain(identity, graph.RequiredClosure([replacement]));
	}

	/// <summary>
	/// Ending or invalidating an origin expires every dependent fact.
	/// </summary>
	[Fact]
	public void ExpiryInvalidatesDependent()
	{
		var local = RetentionNode.Local(new HirLocalId(new HirBodyRevision(), 0));
		var value = RetentionNode.Value(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(local)
			.Bind(local, ProvenanceFact.Static)
			.Bind(value, ProvenanceFact.FromDependencies([local]));

		Assert.True(graph.Validate(value));
		var invalidated = graph.Invalidate([local]);
		Assert.True(invalidated.IsExpired(value));
		Assert.False(invalidated.Validate(value));
	}

	/// <summary>
	/// Unknown calls conservatively invalidate reachable proofs.
	/// </summary>
	[Fact]
	public void UnknownEffectRequiresConservativeInvalidation()
	{
		var storage = RetentionNode.ForStorage(StorageId.LegacyCompatibility("storage", TypeSymbol.Int.Identity));
		var value = RetentionNode.Value(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(storage)
			.Bind(storage, ProvenanceFact.Static)
			.Bind(value, ProvenanceFact.FromDependencies([storage]));
		var changed = BorrowCapabilityRules.InvalidateUnknownCall(graph, [storage]);

		Assert.True(graph.Validate(value));
		Assert.False(changed.Validate(value));
		Assert.True(changed.IsExpired(value));
	}

	/// <summary>
	/// Aggregate projection retains only the selected component's dependencies.
	/// </summary>
	[Fact]
	public void AggregateProjectionJoinsAlternatives()
	{
		var local = RetentionNode.Local(new HirLocalId(new HirBodyRevision(), 0));
		var components = ImmutableDictionary<int, ProvenanceFact>.Empty
			.Add(0, ProvenanceFact.Static)
			.Add(1, ProvenanceFact.FromDependencies([local]));
		var aggregate = ProvenanceFact.Composite(components);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(local)
			.Bind(local, ProvenanceFact.Static)
			.Bind(RetentionNode.Value(0), aggregate);

		Assert.True(aggregate.Select(0).IsStaticProvenance);
		Assert.Contains(local, aggregate.Select(1).Dependencies);
		Assert.Equal(ProvenanceClassification.Unknown, aggregate.Select(2).Classification);
		Assert.True(ProvenanceFact.Static.Join(ProvenanceFact.FromDependencies([local])).IsComplete);
	}

	/// <summary>
	/// Variant payload projection retains active-subject dependencies.
	/// </summary>
	[Fact]
	public void VariantPayloadRetainsActiveIdentity()
	{
		var storage = RetentionNode.ForStorage(StorageId.LegacyCompatibility("union", TypeSymbol.Int.Identity));
		var components = ImmutableDictionary<int, ProvenanceFact>.Empty
			.Add(0, ProvenanceFact.FromDependencies([storage]))
			.Add(1, ProvenanceFact.Static);
		var aggregate = ProvenanceFact.Composite(components);

		Assert.Contains(storage, aggregate.Select(0).Dependencies);
		Assert.True(aggregate.Select(1).IsStaticProvenance);
		Assert.DoesNotContain(storage, aggregate.Select(1).Dependencies);
	}

	/// <summary>
	/// A parameter-derived fact must retain a valid parameter origin.
	/// </summary>
	[Fact]
	public void ParameterDerivedBorrowRetainsOrigin()
	{
		var parameter = RetentionNode.Parameter(0);
		var value = RetentionNode.Value(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(parameter)
			.Bind(parameter, ProvenanceFact.Static)
			.Bind(value, ProvenanceFact.FromDependencies([parameter], parameterDerived: true));

		Assert.True(graph.RetainsParameterOrigin(value));
		Assert.True(graph.Validate(value));

		var missingOrigin = RetentionGraph.Empty.Bind(value, new ProvenanceFact(
			ProvenanceClassification.KnownDependencies, [RetentionNode.Static(1)], true, false, true));
		Assert.False(missingOrigin.Validate(value));
	}

	/// <summary>
	/// Projection, indexing and view-like wrappers preserve dependencies.
	/// </summary>
	[Fact]
	public void ProjectedViewRetainsOrigin()
	{
		var backing = RetentionNode.Backing(3);
		var view = ProvenanceFact.FromDependencies([backing]);
		var projected = view.Select(0);
		var graph = RetentionGraph.Empty.MarkValidRoot(backing).Bind(backing, ProvenanceFact.Static);

		Assert.True(view.IsComplete);
		Assert.Contains(backing, graph.RequiredClosure([backing]));
		Assert.Contains(backing, view.Dependencies);
		Assert.False(projected.IsStaticProvenance);
	}

	/// <summary>
	/// Existing MIR origin snapshots project into the canonical retention graph.
	/// </summary>
	[Fact]
	public void MirReferenceOriginsProjectToCanonicalGraph()
	{
		var local = new HirLocalId(new HirBodyRevision(), 0);
		var origins = MirReferenceOrigins.Empty with
		{
			Locals = ImmutableDictionary<HirLocalId, MirOriginFact>.Empty.Add(local, new MirOriginFact([local]))
		};

		var graph = origins.ToRetentionGraph();

		Assert.Contains(RetentionNode.Local(local), graph.RequiredClosure([RetentionNode.Local(local)]));
		Assert.Equal(ProvenanceClassification.KnownDependencies, graph.FactOf(RetentionNode.Local(local)).Classification);
	}
}
