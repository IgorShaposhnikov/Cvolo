using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Statements;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;
using Cvolo.Tests.Ownership;

namespace Cvolo.Tests.MIR;

public sealed class MirBackingTests : CompilerTestBase
{
	/// <summary>
	/// Separates capture, independent graph proof and source projection
	/// for the descriptor regression. A failed publication is not
	/// sufficient evidence that the HIR or MIR stage was rejected.
	/// </summary>
	[Theory]
	[InlineData("PrivateDescriptorLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateDescriptorLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateDescriptorReplacementCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateDescriptorReplacementCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateNullableLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNullableLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateUnionLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateUnionLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateResultLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateResultLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateReturnedLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateReturnedLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateReturnedLoanCleanup", "ConfinedAlternatives", "unrelated,second,independent")]
	[InlineData("PrivateReturnedLoanCleanup", "MixedAlternatives", "unrelated")]
	public void DescriptorBackingReleaseHasIndependentVerifiedGraph(string fixture, string name, string expected)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true);
		var source = builder.Build(declaration, callable);
		Assert.True(source is not null, $"Provisional HIR capture for {name}: {builder.CaptureFailure}");
		var effects = MirCallEffects.Analyze(context);
		var verified = MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, source!.Body, effects, out var failure, out var dispositions);
		Assert.True(verified.HasValue, failure);
		var graph = verified.Value.Graph;
		var terminal = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var site = new MirExitSite(terminal.Id, null);
		var releases = verified.Value.Releases[site];
		Assert.Equal(expected, string.Join(",", releases.Where(step => step.ReleasesBacking).Select(step => source!.HeapOwners[step.Local].Name)));

		var owners = dispositions[site];
		Assert.Equal(source.HeapOwners.Count, owners.Length);
		Assert.Equal(expected, string.Join(",", owners.Where(owner => owner.Kind == MirBackingDispositionKind.Release)
			.Select(owner => source.HeapOwners[owner.Local].Name)));
		var unresolved = source.HeapOwners.Values.Select(owner => owner.Name).Except(expected.Split(',')).OrderBy(name => name, StringComparer.Ordinal);
		Assert.Equal(unresolved, owners.Where(owner => owner.Kind == MirBackingDispositionKind.Unresolved)
			.Select(owner => source.HeapOwners[owner.Local].Name).OrderBy(name => name, StringComparer.Ordinal));
		Assert.All(owners, owner =>
		{
			var reservation = Assert.IsType<MirHeapReserve>(graph.Blocks[owner.Reservation.Block.Ordinal].Instructions[owner.Reservation.Ordinal]);
			Assert.Equal(owner.Local, reservation.Local);
		});
		Assert.True(context.PrepareVerifiedHeapCleanupPlans().ContainsKey(declaration), "Independent MIR proof succeeded, but source cleanup projection was not published.");
	}

	/// <summary>
	/// A failed jointly checked owner must not discard a successfully
	/// proved independent release. The returned selection corresponds
	/// to the last successful whole-set verification, never to a union
	/// of incompatible individual trials.
	/// </summary>
	[Theory]
	[InlineData("all")]
	[InlineData("strict")]
	[InlineData("expanded")]
	[InlineData("incompatible")]
	[InlineData("unresolved")]
	[InlineData("none")]
	public void PrivateReleaseSelectionRetainsOneJointlyProvedProgram(string scenario)
	{
		var revision = new HirBodyRevision();
		var first = new HirLocalId(revision, 0);
		var second = new HirLocalId(revision, 1);
		var third = new HirLocalId(revision, 2);
		var fourth = new HirLocalId(revision, 3);
		var strict = ImmutableHashSet.Create(first, second);
		var expanded = strict.Add(third).Add(fourth);
		var allowUnresolved = scenario != "none";
		ImmutableHashSet<HirLocalId>? lastVerified = null;
		var attempts = 0;

		var selected = MirPrivateReleaseSelection.Select(strict, expanded, Verify, allowUnresolved);
		HirLocalId[]? expected = scenario switch
		{
			"all" => [first, second, third, fourth],
			"strict" => [first, third, fourth],
			"expanded" => [first, second, fourth],
			"incompatible" => [first, third],
			"unresolved" => [],
			_ => null
		};
		if (expected is null)
		{
			Assert.Null(selected);
			Assert.Null(lastVerified);
		}
		else
		{
			Assert.NotNull(selected);
			Assert.True(selected.SetEquals(expected));
			Assert.Same(lastVerified, selected);
		}

		Assert.InRange(attempts, 1, expanded.Count + 3);
		if (scenario == "all")
			Assert.Equal(1, attempts);

		bool Verify(ImmutableHashSet<HirLocalId> candidates, bool confined)
		{
			attempts++;
			Assert.True(confined || candidates.IsSubsetOf(strict));
			var accepted = scenario switch
			{
				"all" => true,
				"strict" => !candidates.Contains(second),
				"expanded" => !candidates.Contains(third),
				"incompatible" => !candidates.Contains(second) && !(candidates.Contains(third) && candidates.Contains(fourth)),
				"unresolved" => candidates.IsEmpty,
				_ => false
			};
			if (accepted)
				lastVerified = candidates;

			return accepted;
		}
	}

	/// <summary>
	/// Complete alternative backing roots may be disjoint without any
	/// must-singleton identity. Unknown and expired origins cannot
	/// establish the same isolation proof for an opaque scalar call.
	/// </summary>
	[Theory]
	[InlineData("disjoint", true)]
	[InlineData("overlap", false)]
	[InlineData("partial", false)]
	[InlineData("expired", false)]
	[InlineData("missing-backing", false)]
	[InlineData("external", true)]
	[InlineData("empty", false)]
	public void OpaqueScalarBoundaryRequiresCompleteDisjointMayOrigins(string scenario, bool expected)
	{
		var revision = new HirBodyRevision();
		var first = new HirLocalId(revision, 0);
		var second = new HirLocalId(revision, 1);
		var privateOwner = new HirLocalId(revision, 2);
		var roots = ImmutableHashSet.Create(first, second);
		var candidates = ImmutableHashSet.Create(privateOwner);
		var origin = new MirOriginFact(roots) { RequiredRoots = ImmutableHashSet<HirLocalId>.Empty };
		var fact = scenario switch
		{
			"overlap" => origin with { Roots = roots.Add(privateOwner) },
			"partial" => origin with { IsComplete = false },
			"expired" => origin with { MayBeExpired = true },
			"missing-backing" => origin with { HasCompleteBackingOrigins = false },
			"external" => MirOriginFact.External,
			"empty" => MirOriginFact.Independent,
			_ => origin
		};
		Assert.Equal(expected, MirCallEffects.IsDisjointScalarBacking(fact, candidates));
	}

	/// <summary>
	/// A checked partial program retains exact reservations and lexical
	/// exit order, even for owners without release authority. Corrupting
	/// either half of the receipt cannot authorize source cleanup.
	/// </summary>
	[Theory]
	[InlineData("reservation")]
	[InlineData("revision")]
	[InlineData("order")]
	[InlineData("transfer")]
	[InlineData("publication")]
	[InlineData("duplicate")]
	[InlineData("missing-release")]
	[InlineData("missing-terminal")]
	[InlineData("unresolved-value-drop")]
	[InlineData("non-owner-value-drop")]
	[InlineData("cleanup-order")]
	public void PartialBackingReceiptsRejectChangedEvidence(string fault)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateReturnedLoanCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Confined");
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true);
		var source = builder.Build(declaration, callable);
		Assert.True(source is not null, builder.CaptureFailure);
		var verified = MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, source!.Body, MirCallEffects.Analyze(context), out var failure, out var dispositions);
		Assert.True(verified.HasValue, failure);
		var graph = verified.Value.Graph;
		var obligations = verified.Value.Releases;
		var terminal = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var site = new MirExitSite(terminal.Id, null);
		Assert.True(MirBackingReceipts.MatchesPrivate(graph, obligations, dispositions));
		var owners = dispositions[site];
		var release = owners.First(owner => owner.Kind == MirBackingDispositionKind.Release);
		var index = owners.IndexOf(release);
		var unresolved = Assert.Single(owners, owner => owner.Kind == MirBackingDispositionKind.Unresolved);

		var changed = fault switch
		{
			"reservation" => owners.SetItem(index, release with { Reservation = unresolved.Reservation }),
			"revision" => owners.SetItem(index, release with { Reservation = new MirPlaceId(new MirBlockId(new MirGraphRevision(), release.Reservation.Block.Ordinal), release.Reservation.Ordinal) }),
			"order" => owners.Reverse().ToImmutableArray(),
			"transfer" => owners.SetItem(owners.IndexOf(unresolved), unresolved with { Kind = MirBackingDispositionKind.Transfer }),
			"publication" => owners.SetItem(index, release with { MayBeUnpublished = true }),
			"duplicate" => owners.Add(release),
			"missing-release" => owners.RemoveAt(index),
			_ => owners
		};
		var altered = fault == "missing-terminal" ? dispositions.Remove(site) : dispositions.SetItem(site, changed);
		var alteredObligations = fault switch
		{
			"missing-terminal" => obligations.Remove(site),
			"unresolved-value-drop" => obligations.SetItem(site, obligations[site].Add(new MirLocalCleanup(unresolved.Local, false))),
			"non-owner-value-drop" => obligations.SetItem(site, obligations[site].Add(new MirLocalCleanup(graph.Locals.First(local => !local.IsHeapAllocated).Id, false))),
			"cleanup-order" => obligations.SetItem(site, obligations[site].Reverse().ToImmutableArray()),
			_ => obligations
		};
		Assert.False(MirBackingReceipts.MatchesPrivate(graph, alteredObligations, altered));
	}

	/// <summary>
	/// Both physical conditional terminals must retain identical ordered
	/// partial obligations. Missing or differing evidence cannot publish
	/// a shared source program or mark either terminal covered.
	/// </summary>
	[Theory]
	[InlineData("PrivateConditionalDispositionCleanup", false)]
	[InlineData("PrivatePredecessorDispositionCleanup", true)]
	public void PrivateConditionalTerminalsRequireMatchingDispositions(string fixture, bool predecessor)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Build");
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true,
			splitConditionalReturns: !predecessor, splitPredecessorReturns: predecessor);
		var source = builder.Build(declaration, callable);
		Assert.True(source is not null, builder.CaptureFailure);
		var effects = MirCallEffects.Analyze(context);
		var verified = MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, source!.Body, effects, out var failure, out var dispositions);
		Assert.True(verified.HasValue, failure);
		var graph = verified.Value.Graph;
		var releases = verified.Value.Releases;
		var terminals = graph.Blocks.Where(block => block.Terminator is MirReturn)
			.Select(block => new MirExitSite(block.Id, null)).ToArray();
		Assert.Equal(2, terminals.Length);
		var projected = new HashSet<MirExitSite>();
		var projection = Cvolo.Analysis.BindingContext.ProjectPrivateTerminalDispositions(source, graph, releases, dispositions, projected);
		Assert.True(projection.HasValue);
		Assert.True(projected.SetEquals(terminals));
		var returned = predecessor ? Assert.Single(projection.Value.PredecessorReturns).Key : Assert.Single(projection.Value.SplitReturns);
		if (predecessor)
		{
			Assert.Empty(projection.Value.SplitReturns);
			Assert.Equal(2, projection.Value.PredecessorReturns[returned].Count);
			var sourceSites = source.HeapReturnSites.Values.Where(site => ReferenceEquals(site.Syntax, returned)).ToArray();
			Assert.Equal(2, sourceSites.Length);
			Assert.All(sourceSites, site => Assert.True(site.PredecessorStatements!.SequenceEqual(
				projection.Value.PredecessorReturns[returned], ReferenceEqualityComparer.Instance)));
		}
		else
		{
			Assert.Empty(projection.Value.PredecessorReturns);
		}

		Assert.Equal("unrelated", Assert.Single(projection.Value.Releases[returned]).Name);
		Assert.Equal(new[] { "second", "first" }, projection.Value.Unresolved[returned].Select(owner => owner.Name));

		projected.Clear();
		Assert.Null(Cvolo.Analysis.BindingContext.ProjectPrivateTerminalDispositions(source, graph,
			releases.Remove(terminals[0]), dispositions, projected));
		Assert.Empty(projected);
		var changed = dispositions.SetItem(terminals[0], dispositions[terminals[0]]
			.Where(owner => owner.Kind != MirBackingDispositionKind.Unresolved).ToImmutableArray());
		Assert.Null(Cvolo.Analysis.BindingContext.ProjectPrivateTerminalDispositions(source, graph, releases, changed, projected));
		Assert.Empty(projected);

		var plan = context.PrepareVerifiedHeapCleanupPlans()[declaration];
		if (predecessor)
		{
			Assert.Empty(plan.PartialSplitConditionalReturns!);
			var replay = Assert.Single(plan.PartialSplitPredecessorReturns!);
			Assert.Same(returned, replay.Key);
			Assert.True(replay.Value.SequenceEqual(projection.Value.PredecessorReturns[returned], ReferenceEqualityComparer.Instance));
			var block = declaration.Body!;
			var branchIndex = block.Statements.ToList().FindIndex(statement => statement is Cvolo.Core.AST.Statements.IfStatementSyntax);
			Assert.True(branchIndex >= 0);
			Assert.NotNull(Cvolo.Analysis.Ownership.HeapReturnSelection.FindPredecessorSuffix(block, branchIndex, _ => replay.Value));
			Assert.Null(Cvolo.Analysis.Ownership.HeapReturnSelection.FindPredecessorSuffix(block, branchIndex, _ => replay.Value.Reverse().ToArray()));
		}
		else
		{
			Assert.Empty(plan.PartialSplitPredecessorReturns!);
			Assert.Same(returned, Assert.Single(plan.PartialSplitConditionalReturns!));
		}

		Assert.Empty(plan.Returns);
		Assert.Equal("unrelated", Assert.Single(plan.PartialTerminalReleases![returned]).Name);
	}

	/// <summary>
	/// A verified graph with no releasable backing still identifies the
	/// active reservation. It cannot manufacture a transfer receipt.
	/// </summary>
	[Fact]
	public void UnresolvedOnlyExitRetainsActiveReservation()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateUnresolvedOnlyCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Build");
		Assert.Null(context.GetDirectHeapReturnPlan(declaration));
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true);
		var source = builder.Build(declaration, callable);
		Assert.True(source is not null, builder.CaptureFailure);
		var effects = MirCallEffects.Analyze(context);
		var verified = MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, source!.Body, effects, out var failure, out var dispositions);
		Assert.True(verified.HasValue, failure);
		var graph = verified.Value.Graph;
		var terminal = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var site = new MirExitSite(terminal.Id, null);
		Assert.Empty(verified.Value.Releases[site]);
		Assert.All(verified.Value.Releases.Values, owners => Assert.DoesNotContain(owners, owner => owner.ReleasesBacking));
		var unresolved = Assert.Single(dispositions[site]);
		Assert.Equal(MirBackingDispositionKind.Unresolved, unresolved.Kind);
		Assert.Equal("selected", source.HeapOwners[unresolved.Local].Name);
		var reservation = Assert.IsType<MirHeapReserve>(graph.Blocks[unresolved.Reservation.Block.Ordinal].Instructions[unresolved.Reservation.Ordinal]);
		Assert.Equal(unresolved.Local, reservation.Local);
		Assert.Empty(Assert.IsType<MirReturn>(terminal.Terminator).TransferredBackings);
	}

	/// <summary>
	/// A scope that releases nothing may still contain an active
	/// unresolved reservation. Omitting its source projection must not
	/// be mistaken for a checked empty administrative edge.
	/// </summary>
	[Fact]
	public void UnresolvedScopeRequiresSourceExitProjection()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateEmptyScopeReleaseCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Build");
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true);
		var source = builder.Build(declaration, callable);
		Assert.True(source is not null, builder.CaptureFailure);
		var effects = MirCallEffects.Analyze(context);
		var verified = MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, source!.Body, effects, out var failure, out var dispositions);
		Assert.True(verified.HasValue, failure);

		var graph = verified.Value.Graph;
		var releases = verified.Value.Releases;
		var scope = Assert.Single(graph.Blocks.SelectMany(block => MirControlFlow.Successors(block.Terminator)
			.Where(edge => edge.CompletedScope is not null)
			.Select(edge => new MirExitSite(block.Id, edge.Target))));
		Assert.Empty(releases[scope]);
		var owner = Assert.Single(dispositions[scope]);
		Assert.Equal(MirBackingDispositionKind.Unresolved, owner.Kind);
		Assert.Equal("exposed", source.HeapOwners[owner.Local].Name);

		var projected = dispositions.Keys.Where(site => !dispositions[site].IsEmpty || !releases[site].IsEmpty).ToHashSet();
		Assert.True(Cvolo.Analysis.BindingContext.CoversPrivateBackingExits(releases, dispositions, projected));
		Assert.True(projected.Remove(scope));
		Assert.False(Cvolo.Analysis.BindingContext.CoversPrivateBackingExits(releases, dispositions, projected));
		Assert.True(context.PrepareVerifiedHeapCleanupPlans().ContainsKey(declaration));
	}

	/// <summary>
	/// A safe slice subscript checks the captured original-width index and
	/// the same descriptor used by its projection. Iteration captures the
	/// descriptor and its extent once instead of checking a new source.
	/// </summary>
	[Fact]
	public void SliceAccessAndIterationRetainBackingAndBounds()
	{
		var (hir, graph) = Lower("Collections/BoundSlicePlaces.cvl", "SumSlice");
		var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSliceBoundsBranch>());
		var address = Assert.Single(graph.Blocks[guard.Valid.Target.Ordinal].Instructions.OfType<MirSliceAddress>());
		Assert.Equal(guard.Slice, address.Slice);
		Assert.Equal(guard.Index, address.Index);
		Assert.Equal(guard.Length, address.Length);
		Assert.Equal(TypeSymbol.Long.Identity, Assert.IsAssignableFrom<MirValueInstruction>(Instruction(graph, guard.Index)).Type);
		Assert.Equal(guard.Slice, Assert.IsType<MirSliceLength>(Instruction(graph, guard.Length)).Slice);
		Assert.Equal(MirTrapKind.Bounds, Assert.IsType<MirTrap>(graph.Blocks[guard.Invalid.Target.Ordinal].Terminator).Kind);

		var loop = Assert.Single(hir.Operations.OfType<HirForeach>());
		var iteration = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSliceIterationBranch>());
		var item = graph.Blocks[iteration.InRange.Target.Ordinal];
		var projection = Assert.Single(item.Instructions.OfType<MirSliceAddress>());
		Assert.Equal(iteration.Slice, projection.Slice);
		Assert.Equal(iteration.Index, projection.Index);
		Assert.Equal(iteration.Length, projection.Length);
		Assert.Equal(loop.Body.Id, item.Scope);
		Assert.Contains(loop.LoopScope, iteration.Exhausted.ExitedScopes);
		Assert.Equal(iteration.Slice, Assert.IsType<MirSliceLength>(Instruction(graph, iteration.Length)).Slice);

		var (_, caller) = Lower("Collections/BoundSlicePlaces.cvl", "RunSlice");
		var view = Assert.Single(caller.Blocks.SelectMany(block => block.Instructions.OfType<MirSliceView>()));
		Assert.Equal(3, view.Extent);
		var invoke = Assert.Single(caller.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		Assert.Same(view, Instruction(caller, invoke.Arguments[0]));
	}

	/// <summary>
	/// Ordinary scalar functions consume the same independently verified
	/// release program as exact heap returns, but claim no transfer.
	/// The original source declarations identify all selected owners.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapBody", "Calculate", "values,point")]
	[InlineData("BoundHeapDestructor", "Calculate", "resource")]
	[InlineData("BoundHeapLoops", "RunHeapObjectLoop", "point")]
	[InlineData("BoundHeapLoops", "RunHeapArrayLoop", "values")]
	[InlineData("VerifiedDetachedResultHeapCleanup", "SnapshotValue", "resource")]
	[InlineData("VerifiedDetachedResultHeapCleanup", "ResultValue", "resource")]
	public void OrdinaryHeapCleanupUsesVerifiedSourceProjection(string fixture, string function, string expectedOwners)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		Assert.Null(context.GetDirectHeapReturnPlan(declaration));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var dispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects, dispositions)).Body;
		Assert.All(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>(), returned =>
		{
			Assert.False(returned.HasExactBackingSelection);
			Assert.Empty(returned.TransferredBackings);
		});
		Assert.All(dispositions.Values.SelectMany(receipts => receipts), receipt => Assert.Equal(MirBackingDispositionKind.Release, receipt.Kind));

		var plan = context.PrepareVerifiedHeapCleanupPlans()[declaration];
		Assert.True(plan.IsCompleteOrdinaryCleanup);
		Assert.Null(plan.PartialTerminalReleases);
		Assert.NotEmpty(plan.Returns);
		Assert.All(plan.Returns.Values, selection =>
		{
			Assert.Empty(selection.Backings);
			Assert.NotNull(selection.ReleasedBackings);
		});
		var released = plan.Returns.Values.SelectMany(selection => selection.ReleasedBackings!)
			.Select(owner => owner.Name).Distinct().ToArray();
		Assert.Equal(expectedOwners.Split(','), released);
		Assert.False(context.PrepareVerifiedHeapReturnPlans().ContainsKey(declaration));

		var covered = graph.ExitCleanup.Where(pair => pair.Value.Any(owner => owner.ReleasesBacking)).Select(pair => pair.Key).ToHashSet();
		Assert.NotEmpty(covered);
		Assert.True(Cvolo.Analysis.BindingContext.CoversOrdinaryBackingExits(graph.ExitCleanup, covered));
		covered.Remove(covered.First());
		Assert.False(Cvolo.Analysis.BindingContext.CoversOrdinaryBackingExits(graph.ExitCleanup, covered));

		if (fixture == "BoundHeapLoops")
		{
			Assert.Single(plan.NormalScopeReleases);
			Assert.Contains(plan.DirectJumpReleases.Values, owners => owners.Count == 0);
			Assert.Contains(plan.DirectJumpReleases.Values, owners => owners.Any(owner => owner.Name == expectedOwners));
		}
	}

	/// <summary>
	/// Strict receipt admission binds release and transfer evidence to
	/// the final graph. Missing or changed reservation evidence is not
	/// authorized by a valid graph's revision alone.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapBody", "Calculate", false)]
	[InlineData("DirectHeapReturnCleanup", "Choose", true)]
	public void StrictBackingReceiptRejectsChangedDisposition(string fixture, string function, bool transfers)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var inspection = new Cvolo.Analysis.PreparedMirInspection(context);
		var inspected = inspection.Lower(input.Body);
		var graph = Assert.IsType<MirLoweredBody>(inspected.Result).Body;
		var proof = Assert.IsType<Cvolo.Analysis.PreparedMirProof>(inspection.FindCheckedProof(graph));
		Assert.Same(input.Body, proof.Source);
		Assert.Same(graph, proof.Graph);
		Assert.True(proof.MatchesGraph());
		Assert.Same(inspected.Dispositions, proof.Dispositions);
		Assert.Equal(transfers, proof.Dispositions.Values.SelectMany(owners => owners).Any(owner => owner.Kind == MirBackingDispositionKind.Transfer));

		var pair = proof.Dispositions.First(entry => entry.Value.Any(owner => owner.Kind == MirBackingDispositionKind.Release));
		var release = pair.Value.First(owner => owner.Kind == MirBackingDispositionKind.Release);
		var index = pair.Value.IndexOf(release);
		Assert.False((proof with { Dispositions = proof.Dispositions.Remove(pair.Key) }).MatchesGraph());
		Assert.False((proof with { Dispositions = proof.Dispositions.SetItem(pair.Key, pair.Value.RemoveAt(index)) }).MatchesGraph());
		var unresolved = release with { Kind = MirBackingDispositionKind.Unresolved };
		Assert.False((proof with { Dispositions = proof.Dispositions.SetItem(pair.Key, pair.Value.SetItem(index, unresolved)) }).MatchesGraph());
		var invalid = release with { Reservation = release.Reservation with { Ordinal = -1 } };
		Assert.False((proof with { Dispositions = proof.Dispositions.SetItem(pair.Key, pair.Value.SetItem(index, invalid)) }).MatchesGraph());
		Assert.Null(inspection.FindCheckedProof(graph with { }));
	}

	/// <summary>
	/// A fully mapped exact-transfer plan excludes additional heap
	/// releases on administrative source edges, while retaining the
	/// independently verified transfer and release sets.
	/// </summary>
	[Fact]
	public void ExactHeapCleanupUsesCompleteBackingProjection()
	{
		var (_, context) = AnalyzeProject("Memory/DirectHeapReturnCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var plan = context.PrepareVerifiedHeapCleanupPlans()[declaration];
		Assert.True(plan.IsCompleteExactCleanup);
		Assert.False(plan.IsCompleteOrdinaryCleanup);
		Assert.Null(plan.PartialTerminalReleases);
		Assert.Equal(2, plan.Returns.Count);
		Assert.Contains(plan.Returns.Values, selection => selection.Backings.Select(owner => owner.Name).SequenceEqual(new[] { "first" })
			&& selection.ReleasedBackings!.Select(owner => owner.Name).SequenceEqual(new[] { "unrelated", "second" }));
		Assert.Contains(plan.Returns.Values, selection => selection.Backings.Select(owner => owner.Name).SequenceEqual(new[] { "second" })
			&& selection.ReleasedBackings!.Select(owner => owner.Name).SequenceEqual(new[] { "unrelated", "first" }));
	}

	/// <summary>
	/// Explicit returns and normal root completion are independent
	/// checked programs, including a root with no heap obligations.
	/// </summary>
	[Theory]
	[InlineData("Complete", true, 1, "root", "nested,root")]
	[InlineData("OnlyImplicit", true, 0, "resource", "")]
	[InlineData("OnlyExplicit", false, 2, "", "resource")]
	[InlineData("NestedOnly", true, 0, "", "")]
	public void VoidHeapCleanupDistinguishesImplicitTerminal(string function, bool fallsThrough, int explicitCount, string rootOwners, string returnOwners)
	{
		var (_, context) = AnalyzeProject("Memory/VerifiedVoidHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, MirCallEffects.Analyze(context))).Body;
		var terminals = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(explicitCount, terminals.Count(block => ((MirReturn)block.Terminator).SourceReturn is not null));
		Assert.Equal(fallsThrough ? 1 : 0, terminals.Count(block => ((MirReturn)block.Terminator).SourceReturn is null));

		var plan = context.PrepareVerifiedHeapCleanupPlans()[declaration];
		Assert.Equal((bool?)fallsThrough, plan.HasVerifiedVoidFallthrough);
		Assert.Equal(explicitCount, plan.Returns.Count);
		Assert.All(plan.Returns.Values, selection =>
		{
			Assert.Empty(selection.Backings);
			Assert.Equal(returnOwners, string.Join(",", selection.ReleasedBackings!.Select(owner => owner.Name)));
		});

		if (fallsThrough)
		{
			var terminal = Assert.Single(terminals, block => ((MirReturn)block.Terminator).SourceReturn is null);
			var operations = ((MirReturn)terminal.Terminator).CleanupOperations;
			var releases = operations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).ToArray();
			Assert.Equal(rootOwners.Length == 0 ? 0 : 1, releases.Length);
			if (rootOwners.Length != 0)
			{
				var root = Assert.Single(plan.NormalScopeReleases, pair => pair.Key.Name == rootOwners);
				Assert.Same(root.Key, Assert.Single(root.Value.ReleasedBackings));
			}
			else
			{
				Assert.Single(plan.NormalScopeReleases);
			}
		}
		else
		{
			Assert.Empty(plan.NormalScopeReleases);
		}
	}

	/// <summary>
	/// Ordinary protected bodies retain the original frozen HIR while
	/// the actual rewritten callable owns the executable cleanup plan.
	/// All transfers remain empty; routed, error and lexical releases
	/// are selected by their independently verified physical edges.
	/// </summary>
	[Theory]
	[InlineData("WithDefer", 2, true, false, "root")]
	[InlineData("WithTry", 2, false, true, "root")]
	[InlineData("WithImplicitDefer", 0, false, false, "")]
	public void OrdinaryProtectedHeapCleanupUsesExecutableIdentities(string function, int returnCount, bool routed, bool error, string terminalOwners)
	{
		var (ast, context) = AnalyzeProject("Memory/VerifiedProtectedHeapCleanup.cvl", prepareExecution: true, lowerExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var source = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(source));
		var effects = MirCallEffects.Analyze(context);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		Assert.NotEmpty(graph.CleanupActions);
		Assert.All(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>(), returned =>
		{
			Assert.False(returned.HasExactBackingSelection);
			Assert.Empty(returned.TransferredBackings);
		});

		var executable = Assert.Single(ast!.SelectMany(unit => unit.NamespaceDeclaration?.Members ?? unit.Members)
			.OfType<Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax>(), declaration => declaration.Name == function);
		Assert.NotSame(source, executable);
		var plan = context.PrepareVerifiedHeapCleanupPlans()[executable];
		Assert.Null(context.GetDirectHeapReturnPlan(executable));
		Assert.Equal(returnCount, plan.Returns.Count);
		Assert.All(plan.Returns.Values, selection =>
		{
			Assert.Empty(selection.Backings);
			Assert.Equal(terminalOwners, string.Join(",", selection.ReleasedBackings!.Select(owner => owner.Name)));
		});
		Assert.NotEmpty(plan.NormalScopeReleases);
		if (routed)
			Assert.NotEmpty(plan.RoutedReleases);

		if (error)
			Assert.Contains(plan.DirectJumpReleases.Values, owners => owners.Any(owner => owner.Name == "temporary"));

		if (returnCount == 0)
			Assert.True(plan.HasVerifiedVoidFallthrough);
	}

	/// <summary>
	/// Indexed foreach retains exact source owner and jump identities
	/// through the real post-binding expansion, including the iteration
	/// scope's normal completion and both explicit jump edges.
	/// </summary>
	[Theory]
	[InlineData("Array", true)]
	[InlineData("Slice", false)]
	public void OrdinaryIndexedForeachUsesCompleteCleanup(string function, bool fixedArray)
	{
		var (ast, context) = AnalyzeProject("Memory/VerifiedIndexedForeachCleanup.cvl", prepareExecution: true, lowerExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var source = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(source));
		var loop = Assert.Single(input.Body.Operations.OfType<HirForeach>());
		Assert.Equal(fixedArray, loop.Selection.Extent.HasValue);
		Assert.Null(loop.Selection.Enumerator);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, MirCallEffects.Analyze(context))).Body;
		var executable = Assert.Single(ast!.SelectMany(unit => unit.NamespaceDeclaration?.Members ?? unit.Members)
			.OfType<Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax>(), declaration => declaration.Name == function);
		Assert.NotSame(source, executable);

		var plan = context.PrepareVerifiedHeapCleanupPlans()[executable];
		Assert.True(plan.IsCompleteOrdinaryCleanup);
		Assert.Equal(2, plan.Returns.Count);
		Assert.Contains(plan.Returns.Values, selection => selection.ReleasedBackings!.Select(owner => owner.Name).SequenceEqual(new[] { "iteration", "root" }));
		Assert.Contains(plan.Returns.Values, selection => selection.ReleasedBackings!.Select(owner => owner.Name).SequenceEqual(new[] { "root" }));
		Assert.All(plan.Returns.Values, selection => Assert.Empty(selection.Backings));
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.All(plan.DirectJumpReleases.Values, releases => Assert.Equal("iteration", Assert.Single(releases).Name));
		var completion = Assert.Single(plan.NormalScopeReleases).Value;
		Assert.Equal("iteration", Assert.Single(completion.ReleasedBackings).Name);
		Assert.Contains(graph.ExitCleanup, pair => pair.Value.Any(owner => owner.ReleasesBacking && loop.Body.OwnedCleanup.Contains(owner.Local)));
	}

	/// <summary>
	/// The structural iterator's independently checked lifetime is
	/// retained on the actual post-binding loop. Removing a mapped
	/// terminal edge cannot authorize hidden-owner cleanup.
	/// </summary>
	[Fact]
	public void OrdinaryStructuralForeachUsesVerifiedIteratorLifetime()
	{
		var (ast, context) = AnalyzeProject("Memory/VerifiedStructuralForeachCleanup.cvl", prepareExecution: true, lowerExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var source = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Run");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(source));
		var loop = Assert.Single(input.Body.Operations.OfType<HirForeach>());
		Assert.True(loop.RequiresIteratorCleanup);
		var iterator = loop.Iterator!.Value;
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, MirCallEffects.Analyze(context))).Body;
		var exits = graph.ExitCleanup.Keys.ToHashSet();
		Assert.True(Cvolo.Analysis.BindingContext.MatchesOrdinaryIteratorExits(graph, loop, iterator, exits));
		var terminal = Assert.Single(graph.ExitCleanup, pair => pair.Key.Target is null && pair.Value.Any(owner => owner.Local == iterator));
		exits.Remove(terminal.Key);
		Assert.False(Cvolo.Analysis.BindingContext.MatchesOrdinaryIteratorExits(graph, loop, iterator, exits));

		var executable = Assert.Single(ast!.SelectMany(unit => unit.NamespaceDeclaration?.Members ?? unit.Members)
			.OfType<Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax>(), declaration => declaration.Name == "Run");
		var plan = context.PrepareVerifiedHeapCleanupPlans()[executable];
		Assert.True(plan.IsCompleteOrdinaryCleanup);
		var contract = Assert.Single(plan.StructuralIterators);
		Assert.NotNull(contract.Key.ExecutionOrigin);
		Assert.True(contract.Value.RequiresDestruction);
		Assert.True(contract.Value.MatchesSelection(contract.Key));
		Assert.Equal(loop.Selection.Enumerator!.GetEnumerator.ReturnType, contract.Value.Type);
		Assert.Contains(plan.Returns.Values, selection => selection.ReleasedBackings!.Select(owner => owner.Name).SequenceEqual(new[] { "iteration", "root" }));
		Assert.All(plan.DirectJumpReleases.Values, owners => Assert.Equal("iteration", Assert.Single(owners).Name));
	}

	/// <summary>
	/// Exact escaping backing and hidden iterator destruction are
	/// distinct obligations. The selected destructor evidence and
	/// mapped terminal edge must both be present.
	/// </summary>
	[Fact]
	public void ExactStructuralForeachUsesVerifiedIteratorLifetime()
	{
		var (ast, context) = AnalyzeProject("Memory/ExactStructuralForeachCleanup.cvl", prepareExecution: true, lowerExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var source = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Run");
		Assert.True(context.HasInferredHeapReturnPlan(source));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(source));
		var loop = Assert.Single(input.Body.Operations.OfType<HirForeach>());
		Assert.True(loop.RequiresIteratorCleanup);
		var iterator = loop.Iterator!.Value;
		var effects = MirCallEffects.Analyze(context);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		var missingDestructor = MirCallEffects.Analyze(context, context.GetPublishedFunctionDeclarations());
		Assert.False(MirStructuralVerifier.IsValid(graph, missingDestructor));

		var exits = graph.ExitCleanup.Keys.ToHashSet();
		Assert.True(Cvolo.Analysis.BindingContext.MatchesOrdinaryIteratorExits(graph, loop, iterator, exits));
		var terminal = Assert.Single(graph.ExitCleanup, pair => pair.Key.Target is null && pair.Value.Any(owner => owner.Local == iterator));
		exits.Remove(terminal.Key);
		Assert.False(Cvolo.Analysis.BindingContext.MatchesOrdinaryIteratorExits(graph, loop, iterator, exits));

		var executable = Assert.Single(ast!.SelectMany(unit => unit.NamespaceDeclaration?.Members ?? unit.Members)
			.OfType<Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax>(), declaration => declaration.Name == "Run");
		var plan = context.PrepareVerifiedHeapCleanupPlans()[executable];
		Assert.True(plan.IsCompleteExactCleanup);
		Assert.False(plan.IsCompleteOrdinaryCleanup);
		var contract = Assert.Single(plan.StructuralIterators);
		Assert.NotNull(contract.Key.ExecutionOrigin);
		Assert.True(contract.Value.RequiresDestruction);
		Assert.Equal(loop.Selection.Enumerator!.GetEnumerator.ReturnType, contract.Value.Type);
		Assert.All(plan.Returns.Values, selection => Assert.Equal("selected", Assert.Single(selection.Backings).Name));
		Assert.Contains(plan.Returns.Values, selection => selection.ReleasedBackings!.Select(owner => owner.Name).SequenceEqual(new[] { "iteration", "root" }));
		Assert.Contains(plan.Returns.Values, selection => selection.ReleasedBackings!.Select(owner => owner.Name).SequenceEqual(new[] { "root" }));
		Assert.All(plan.DirectJumpReleases.Values, owners => Assert.Equal("iteration", Assert.Single(owners).Name));
	}

	/// <summary>
	/// The release-only query retains the hidden iterator drop on every
	/// mapped exit without certifying the opaque returned reservation.
	/// </summary>
	[Fact]
	public void PartialStructuralForeachRetainsIndependentIteratorCleanup()
	{
		var (ast, context) = AnalyzeProject("Memory/PartialStructuralForeachCleanup.cvl", prepareExecution: true, lowerExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Run");
		Assert.False(context.HasInferredHeapReturnPlan(declaration));
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true);
		var input = builder.Build(declaration, callable);
		Assert.True(input is not null, builder.CaptureFailure);
		var effects = MirCallEffects.Analyze(context);
		Assert.Null(MirLowerer.InferBackingTransfers(MirLegacyInferenceOptIn.Explicit, input!.Body, effects));
		var result = MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, input.Body, effects, out var failure, out var dispositions);
		Assert.True(result.HasValue, failure);
		var (graph, releases) = result!.Value;
		var loop = Assert.Single(input.Body.Operations.OfType<HirForeach>());
		var iterator = loop.Iterator!.Value;
		var terminal = Assert.Single(releases, pair => pair.Key.Target is null && pair.Value.Any(owner => owner.Local == iterator));
		var projected = releases.Keys.ToHashSet();
		var exhaustion = new HashSet<MirExitSite>();
		Assert.True(Cvolo.Analysis.BindingContext.MatchesOrdinaryIteratorExits(graph, loop, iterator, projected, releases, exhaustion));
		var completed = Assert.Single(exhaustion);
		Assert.Empty(dispositions[completed]);
		Assert.False(Assert.Single(releases[completed]).ReleasesBacking);
		Assert.True(MirBackingReceipts.MatchesPrivate(graph, releases, dispositions));
		projected.Remove(terminal.Key);
		Assert.False(Cvolo.Analysis.BindingContext.MatchesOrdinaryIteratorExits(graph, loop, iterator, projected, releases));
		Assert.False(Cvolo.Analysis.BindingContext.MatchesOrdinaryIteratorExits(graph, loop, iterator, releases.Keys.ToHashSet(), releases.Remove(completed)));
		var missingDrop = releases.SetItem(terminal.Key, terminal.Value.Where(owner => owner.Local != iterator).ToImmutableArray());
		Assert.False(Cvolo.Analysis.BindingContext.MatchesOrdinaryIteratorExits(graph, loop, iterator, releases.Keys.ToHashSet(), missingDrop));
		Assert.DoesNotContain(dispositions.Values.SelectMany(owners => owners), owner => owner.Kind == MirBackingDispositionKind.Transfer);
		var missing = MirCallEffects.Analyze(context, context.GetPublishedFunctionDeclarations());
		Assert.Null(MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, input.Body, missing));

		var executable = Assert.Single(ast!.SelectMany(item => item.NamespaceDeclaration?.Members ?? item.Members)
			.OfType<Cvolo.Core.AST.Declarations.FunctionDeclarationSyntax>(), candidate => candidate.Name == "Run");
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[executable];
		Assert.Empty(plan.Returns);
		Assert.False(plan.IsCompleteExactCleanup);
		Assert.False(plan.IsCompleteOrdinaryCleanup);
		var contract = Assert.Single(plan.StructuralIterators);
		Assert.NotNull(contract.Key.ExecutionOrigin);
		Assert.True(contract.Value.RequiresDestruction);
		Assert.Contains(plan.PartialTerminalReleases!.Values, owners => owners.Select(owner => owner.Name).SequenceEqual(new[] { "iteration", "root" }));
		Assert.Contains(plan.PartialTerminalReleases.Values, owners => owners.Select(owner => owner.Name).SequenceEqual(new[] { "root" }));
		Assert.All(plan.PartialTerminalUnresolved!.Values, owners => Assert.Equal("selected", Assert.Single(owners).Name));
	}

	/// <summary>
	/// The hidden iterator's value drop is part of the same lexical
	/// program as the heap releases. A corrupted value-only entry must
	/// not survive just because the backing receipt subsequence matches.
	/// </summary>
	[Theory]
	[InlineData("foreign-revision")]
	[InlineData("wrong-order")]
	[InlineData("heap-flag")]
	[InlineData("no-destruction")]
	[InlineData("conditional-backing")]
	[InlineData("conditional-value")]
	[InlineData("unpublished")]
	public void PartialIteratorCleanupRejectsInvalidValueObligations(string fault)
	{
		var (_, context) = AnalyzeProject("Memory/PartialStructuralForeachCleanup.cvl", prepareExecution: true, lowerExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Run");
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true);
		var input = builder.Build(declaration, callable);
		Assert.True(input is not null, builder.CaptureFailure);
		var result = MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, input!.Body, MirCallEffects.Analyze(context), out var failure, out var dispositions);
		Assert.True(result.HasValue, failure);
		var (graph, releases) = result!.Value;
		Assert.True(MirBackingReceipts.MatchesPrivate(graph, releases, dispositions));

		var iterator = Assert.Single(input.Body.Operations.OfType<HirForeach>()).Iterator!.Value;
		var terminal = Assert.Single(releases, pair => pair.Key.Target is null && pair.Value.Any(owner => owner.Local == iterator));
		var valueDrop = Assert.Single(terminal.Value, owner => owner.Local == iterator);
		var index = terminal.Value.IndexOf(valueDrop);
		Assert.False(valueDrop.ReleasesBacking);
		Assert.True(index < terminal.Value.Length - 1);

		var changed = fault switch
		{
			"foreign-revision" => valueDrop with { Local = new HirLocalId(new HirBodyRevision(), iterator.Ordinal) },
			"heap-flag" => valueDrop with { ReleasesBacking = true },
			"no-destruction" => valueDrop with { DestroysValue = false },
			"conditional-backing" => valueDrop with { ConditionalBacking = true },
			"conditional-value" => valueDrop with { ConditionalValue = true },
			"unpublished" => valueDrop with { MayBeUnpublished = true },
			_ => valueDrop
		};
		var altered = fault == "wrong-order" ? terminal.Value.RemoveAt(index).Add(valueDrop) : terminal.Value.SetItem(index, changed);
		Assert.False(MirBackingReceipts.MatchesPrivate(graph, releases.SetItem(terminal.Key, altered), dispositions));
	}

	/// <summary>
	/// Heap objects reserve backing storage before initializing fields.
	/// Heap arrays use the evaluated count, publish uninitialized elements,
	/// and both backing owners belong to reverse lexical exit cleanup.
	/// </summary>
	[Fact]
	public void HeapReservationAndPublicationRetainExactBackingOwners()
	{
		var (hir, graph) = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var declarations = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(2, declarations.Length);
		var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		var reserves = instructions.OfType<MirHeapReserve>().ToArray();
		Assert.Equal(2, reserves.Length);
		var objectReservation = Assert.Single(reserves, reserve => reserve.Kind == HirHeapKind.Object);
		var arrayReservation = Assert.Single(reserves, reserve => reserve.Kind == HirHeapKind.Array);
		Assert.Equal(declarations[0].Local, objectReservation.Local);
		Assert.Equal(declarations[1].Local, arrayReservation.Local);
		Assert.Null(objectReservation.Count);
		var fields = instructions.OfType<MirHeapInitializeField>().ToArray();
		Assert.Equal(new[] { 0, 1 }, fields.Select(field => field.FieldOrdinal));
		Assert.All(fields, field => Assert.Same(objectReservation, graph.Blocks[field.Allocation.Block.Ordinal].Instructions[field.Allocation.Ordinal]));
		var objectIndex = Array.IndexOf(instructions, objectReservation);
		Assert.All(fields, field => Assert.True(objectIndex < Array.IndexOf(instructions, Instruction(graph, field.Value))));
		var count = Assert.IsType<MirInvoke>(Instruction(graph, arrayReservation.Count!.Value));
		var selectedCount = Assert.IsType<HirCall>(hir.GetOperation(declarations[1].Operand));
		Assert.Same(selectedCount.Selection, count.Selection);
		Assert.True(Array.IndexOf(instructions, count) < Array.IndexOf(instructions, arrayReservation));
		var publications = instructions.OfType<MirHeapPublish>().ToArray();
		Assert.Equal(2, publications.Length);
		Assert.All(fields, field => Assert.True(Array.IndexOf(instructions, field) < Array.IndexOf(instructions, publications[0])));
		Assert.Equal(new[] { arrayReservation.Local, objectReservation.Local }, graph.Scopes.Single(scope => scope.Id == graph.RootScope).OwnedCleanup);
		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		var releases = returned.CleanupOperations.Where(operation => operation.Step.Kind == MirDropStepKind.ReleaseBacking).ToArray();
		Assert.Equal(new HirLocalId?[] { arrayReservation.Local, objectReservation.Local }, releases.Select(operation => operation.Local));
		foreach (var release in releases)
		{
			Assert.Equal(MirDropStepKind.GuardBacking, returned.CleanupOperations[release.Step.Parent].Step.Kind);
			var reservation = release.Reservation!.Value;
			Assert.Equal(release.Local, Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local);
		}
	}

	/// <summary>
	/// Final backing receipts bind the entire executable guard-release-
	/// discharge program. An independently valid reservation cannot be
	/// attached to altered physical cleanup instructions.
	/// </summary>
	[Theory]
	[InlineData("wrong-local")]
	[InlineData("wrong-parent")]
	[InlineData("wrong-discharge")]
	[InlineData("wrong-guard-local")]
	[InlineData("wrong-reservation")]
	[InlineData("extra-value")]
	[InlineData("changed-scope")]
	public void FinalBackingReceiptsRejectPhysicalCleanupMutation(string fault)
	{
		var (_, graph) = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var dispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		Assert.True(MirStructuralVerifier.IsValid(graph, null, dispositions));
		Assert.True(MirBackingReceipts.Matches(graph, dispositions));

		var block = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var returned = Assert.IsType<MirReturn>(block.Terminator);
		var operations = returned.CleanupOperations;
		var releases = operations.Select((step, index) => (step, index))
			.Where(entry => entry.step.Step.Kind == MirDropStepKind.ReleaseBacking).ToArray();
		Assert.Equal(2, releases.Length);
		var selected = releases[0];
		var alternate = releases[1];
		var guardIndex = selected.step.Step.Parent;
		var dischargeIndex = selected.index + 1;
		var altered = fault switch
		{
			"wrong-local" => operations.SetItem(selected.index, selected.step with { Local = alternate.step.Local }),
			"wrong-parent" => operations.SetItem(selected.index, selected.step with
			{
				Step = selected.step.Step with { Parent = -1 }
			}),
			"wrong-discharge" => operations.SetItem(dischargeIndex, operations[dischargeIndex] with
			{
				Step = operations[dischargeIndex].Step with { Parent = dischargeIndex }
			}),
			"wrong-guard-local" => operations.SetItem(guardIndex, operations[guardIndex] with { Local = alternate.step.Local }),
			"wrong-reservation" => operations.SetItem(selected.index, selected.step with { Reservation = alternate.step.Reservation }),
			"extra-value" => operations.SetItem(selected.index, selected.step with
			{
				Value = new MirValueId(selected.step.Reservation!.Value.Block, selected.step.Reservation.Value.Ordinal)
			}),
			"changed-scope" => operations.SetItem(selected.index, selected.step with { Scope = new HirRegionId(new HirBodyRevision(), 0) }),
			_ => operations
		};
		var changed = graph with
		{
			Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with
			{
				Terminator = returned with { CleanupOperations = altered }
			})
		};
		Assert.False(MirBackingReceipts.Matches(changed, dispositions));
	}

	/// <summary>
	/// The physical allocation triple must retain the exact owner,
	/// reservation, guard index, lexical scope and origin. The symbolic
	/// verifier is separate from transport admission; a mutated triple
	/// cannot borrow the release permission of another allocation.
	/// </summary>
	[Theory]
	[InlineData("reservation")]
	[InlineData("local")]
	[InlineData("guard-parent")]
	[InlineData("discharge-parent")]
	[InlineData("scope")]
	[InlineData("origin")]
	[InlineData("type")]
	[InlineData("value")]
	[InlineData("missing-discharge")]
	[InlineData("wrong-kind")]
	[InlineData("guard-slot")]
	[InlineData("release-callable")]
	[InlineData("all-scopes")]
	[InlineData("all-origins")]
	public void ScalarCleanupAdmissionRejectsSubstitutedHeapTriples(string fault)
	{
		var (_, graph) = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		var original = returned.CleanupOperations;
		Assert.True(MirScalarModulePlan.SupportsCleanup(graph, original));
		var releases = original.Select((step, index) => (step, index))
			.Where(entry => entry.step.Step.Kind == MirDropStepKind.ReleaseBacking).ToArray();
		Assert.Equal(2, releases.Length);
		var selected = releases[0];
		var other = releases[1];
		var guardIndex = selected.step.Step.Parent;
		var dischargeIndex = selected.index + 1;
		var changed = fault switch
		{
			"reservation" => original.SetItem(selected.index, selected.step with { Reservation = other.step.Reservation }),
			"local" => original.SetItem(selected.index, selected.step with { Local = other.step.Local }),
			"guard-parent" => original.SetItem(selected.index, selected.step with { Step = selected.step.Step with { Parent = -1 } }),
			"discharge-parent" => original.SetItem(dischargeIndex, original[dischargeIndex] with
			{
				Step = original[dischargeIndex].Step with { Parent = dischargeIndex }
			}),
			"scope" => original.SetItem(selected.index, selected.step with { Scope = new HirRegionId(new HirBodyRevision(), 0) }),
			"origin" => original.SetItem(selected.index, selected.step with
			{
				Origin = Cvolo.Analysis.HIR.HirOrigin.Written("forged.cvl",
					new Cvolo.Analysis.HIR.HirSnapshotRevision(new object()), selected.step.Origin.Span)
			}),
			"type" => original.SetItem(selected.index, selected.step with { Step = selected.step.Step with { Type = TypeSymbol.Int.Identity } }),
			"value" => original.SetItem(selected.index, selected.step with { Value = new MirValueId(selected.step.Reservation!.Value.Block, selected.step.Reservation.Value.Ordinal) }),
			"missing-discharge" => original.RemoveAt(dischargeIndex),
			"wrong-kind" => original.SetItem(guardIndex, original[guardIndex] with
			{
				Step = original[guardIndex].Step with { Kind = MirDropStepKind.ReleaseBacking }
			}),
			"guard-slot" => original.SetItem(guardIndex, original[guardIndex] with
			{
				Step = original[guardIndex].Step with { Slot = 0 }
			}),
			"release-callable" => original.SetItem(selected.index, selected.step with
			{
				Step = selected.step.Step with { Callable = TypeSymbol.Int.Identity }
			}),
			"all-scopes" => original.Select((operation, ordinal) => ordinal is >= 0 && ordinal <= 2
				? operation with { Scope = new HirRegionId(new HirBodyRevision(), 0) } : operation).ToImmutableArray(),
			"all-origins" => original.Select((operation, ordinal) => ordinal is >= 0 && ordinal <= 2
				? operation with
				{
					Origin = Cvolo.Analysis.HIR.HirOrigin.Written("other.cvl",
						new Cvolo.Analysis.HIR.HirSnapshotRevision(new object()), operation.Origin.Span)
				} : operation).ToImmutableArray(),
			_ => original
		};
		Assert.False(MirScalarModulePlan.SupportsCleanup(graph, changed));
	}

	/// <summary>
	/// Checked slice accesses in a legal reference-returning callable
	/// do not justify retaining an unrelated array. Returning an element
	/// of a local heap slice is still outside the source escape contract.
	/// </summary>
	[Theory]
	[InlineData("Object", true)]
	[InlineData("Incoming", false)]
	public void HeapSlicesAreReleasedOnIndependentReferenceReturns(string function, bool transfersObject)
	{
		var (hir, graph) = Lower("Memory/HeapSliceReturnCleanup.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirReturn);
		var returned = Assert.IsType<MirReturn>(block.Terminator);
		Assert.True(returned.HasExactBackingSelection);
		Assert.Equal(transfersObject ? 1 : 0, returned.TransferredBackings.Length);
		if (transfersObject)
		{
			var selected = Assert.Single(returned.TransferredBackings);
			var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]);
			Assert.Equal(owners[0].Local, owner.Local);
			Assert.Equal(HirHeapKind.Object, owner.Kind);

			var omitted = returned with { TransferredBackings = [] };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = omitted }) }, out _));
		}

		var releases = returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).ToArray();
		Assert.Equal(owners.Reverse().Where(item => !transfersObject || item.Local != owners[0].Local).Select(item => (HirLocalId?)item.Local),
			releases.Select(step => step.Local));
		var array = releases.First(step => owners.Any(owner => owner.Local == step.Local && owner.Kind == HirHeapKind.Array));
		var forged = returned with { TransferredBackings = [array.Reservation!.Value] };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = forged }) }, out _));

		var guards = graph.Blocks.Select(candidate => candidate.Terminator).OfType<MirSliceBoundsBranch>().ToArray();
		Assert.NotEmpty(guards);
		Assert.All(guards, guard => Assert.Equal(MirTrapKind.Bounds, Assert.IsType<MirTrap>(graph.Blocks[guard.Invalid.Target.Ordinal].Terminator).Kind));
	}

	/// <summary>
	/// The published slice descriptor and its checked address depend on
	/// the current backing activation. Releasing it expires an already
	/// evaluated descriptor; a new activation cannot revive that value.
	/// </summary>
	[Fact]
	public void PublishedHeapSliceOriginsExpireWithBacking()
	{
		var (_, graph) = Lower("Memory/HeapSliceReturnCleanup.cvl", "Object");
		var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSliceBoundsBranch>());
		var publicationBlock = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirHeapPublish>().Any(publish =>
			graph.Blocks[publish.Allocation.Block.Ordinal].Instructions[publish.Allocation.Ordinal] is MirHeapReserve { Kind: HirHeapKind.Array }));
		var publication = Assert.Single(publicationBlock.Instructions.OfType<MirHeapPublish>(), publish =>
			graph.Blocks[publish.Allocation.Block.Ordinal].Instructions[publish.Allocation.Ordinal] is MirHeapReserve { Kind: HirHeapKind.Array });
		var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[publication.Allocation.Block.Ordinal].Instructions[publication.Allocation.Ordinal]);
		var origins = MirReferenceOrigins.Empty.Apply(graph, publicationBlock, publicationBlock.Instructions.IndexOf(publication));
		Assert.Equal(owner.Local, Assert.Single(origins.Locals[owner.Local].Roots));
		Assert.True(origins.Locals[owner.Local].IsComplete);

		var readBlock = graph.Blocks[guard.Slice.Block.Ordinal];
		Assert.IsType<MirRead>(readBlock.Instructions[guard.Slice.Ordinal]);
		origins = origins.Apply(graph, readBlock, guard.Slice.Ordinal);
		var addressBlock = graph.Blocks[guard.Valid.Target.Ordinal];
		var address = Assert.Single(addressBlock.Instructions.OfType<MirSliceAddress>());
		var place = new MirPlaceId(addressBlock.Id, addressBlock.Instructions.IndexOf(address));
		Assert.Equal(owner.Local, Assert.Single(origins.Resolve(graph, place)!));

		var ended = ImmutableHashSet.Create(owner.Local);
		var expired = origins.EndStorage(ended, ended);
		Assert.True(expired.Values[guard.Slice].MayBeExpired);
		Assert.Null(expired.Resolve(graph, place));
		expired = expired.Apply(graph, publicationBlock, publicationBlock.Instructions.IndexOf(publication));
		Assert.True(expired.Values[guard.Slice].MayBeExpired);
		Assert.Null(expired.Resolve(graph, place));
	}

	/// <summary>
	/// Each return transfers its own published reservation. The final
	/// cleanup graph must release all other backing owners in reverse
	/// lexical order, and cannot silently omit a required transfer.
	/// </summary>
	[Fact]
	public void DirectReturnTransfersExactBacking()
	{
		var (hir, graph) = Lower("Memory/BoundHeapReturn.cvl", "Choose");
		var allocations = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, allocations.Length);
		var returns = hir.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(new HirLocalId?[] { allocations[0].Local, allocations[1].Local }, returns.Select(returned => (HirLocalId?)Assert.Single(returned.TransferredBackings)));

		var exits = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(2, exits.Length);
		foreach (var block in exits)
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var reservation = Assert.Single(returned.TransferredBackings);
			var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]);
			var borrow = Assert.IsType<MirBorrow>(Instruction(graph, returned.Value!.Value));
			var address = Assert.IsType<MirLocalAddress>(graph.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]);
			Assert.Equal(address.Local, owner.Local);
			var expected = allocations.Reverse().Where(allocation => allocation.Local != owner.Local).Select(allocation => (HirLocalId?)allocation.Local);
			Assert.Equal(expected, returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
			Assert.DoesNotContain(returned.CleanupOperations, step => step.Local == owner.Local);

			var wrong = graph.Blocks.SelectMany(candidate => candidate.Instructions.Select((instruction, ordinal) => (candidate, instruction, ordinal)))
				.Single(item => item.instruction is MirHeapReserve reserve && reserve.Local == allocations[2].Local);
			var invalid = returned with { TransferredBackings = [new MirPlaceId(wrong.candidate.Id, wrong.ordinal)] };
			var omitted = returned with { TransferredBackings = [] };
			foreach (var fault in new[] { invalid, omitted })
			{
				var changed = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = fault }) };
				Assert.False(MirStructuralVerifier.IsValid(changed));
			}
		}

		var first = returns[0];
		Assert.False(HirVerifier.IsValid(hir with { Operations = hir.Operations.SetItem(first.Id.Ordinal, first with { TransferredBackings = [allocations[2].Local] }) }));
	}

	/// <summary>
	/// Terminal cleanup is derived from converged origins and published
	/// reservations, independently of any previously elaborated plan.
	/// A forged claim must not publish even a partial exit plan.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapReturn", "Choose")]
	[InlineData("LoopRecoveredHeapReturnCleanup", "RunEarly")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "RetainSibling")]
	[InlineData("LexicalHeapReturnCleanup", "Absent")]
	public void ConvergedReturnCleanupChecksActualReservations(string fixture, string function)
	{
		var (_, graph) = Lower($"Memory/{fixture}.cvl", function);
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var dispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		Assert.True(MirCleanupActivationVerifier.TryAnalyze(graph, scopes, out var actual, backingDispositions: dispositions));
		Assert.Equal(graph.ExitCleanup.Count, actual.Count);
		Assert.All(graph.ExitCleanup, pair => Assert.Equal(pair.Value.ToArray(), actual[pair.Key].ToArray()));

		foreach (var block in graph.Blocks)
		{
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				var expected = edge.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)
					.Select(step => step.Reservation).ToArray();
				if (!dispositions.TryGetValue(new MirExitSite(block.Id, edge.Target), out var owners))
				{
					Assert.Empty(expected);
					continue;
				}

				Assert.All(owners, owner => Assert.Equal(MirBackingDispositionKind.Release, owner.Kind));
				Assert.Equal(expected, owners.Select(owner => (MirPlaceId?)owner.Reservation));
				Assert.Equal(owners.Length, owners.Select(owner => owner.Local).Distinct().Count());
				Assert.All(owners, owner =>
				{
					var reservation = Assert.IsType<MirHeapReserve>(graph.Blocks[owner.Reservation.Block.Ordinal].Instructions[owner.Reservation.Ordinal]);
					Assert.Equal(owner.Local, reservation.Local);
				});
			}
		}

		foreach (var block in graph.Blocks.Where(candidate => candidate.Terminator is MirReturn))
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var owners = dispositions[new MirExitSite(block.Id, null)];
			Assert.DoesNotContain(owners, owner => owner.Kind == MirBackingDispositionKind.Unresolved);
			Assert.Equal(owners.Length, owners.Select(owner => owner.Local).Distinct().Count());
			Assert.Equal(returned.TransferredBackings.OrderBy(place => place.Block.Ordinal).ThenBy(place => place.Ordinal),
				owners.Where(owner => owner.Kind == MirBackingDispositionKind.Transfer).Select(owner => owner.Reservation)
					.OrderBy(place => place.Block.Ordinal).ThenBy(place => place.Ordinal));
			Assert.Equal(returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Reservation),
				owners.Where(owner => owner.Kind == MirBackingDispositionKind.Release).Select(owner => (MirPlaceId?)owner.Reservation));

			var released = Assert.Single(returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Take(1));
			var reservation = released.Reservation!.Value;
			var forged = returned with { TransferredBackings = returned.TransferredBackings.Add(reservation) };
			var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = forged }) };
			var rejectedDispositions = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
			Assert.False(MirCleanupActivationVerifier.TryAnalyze(invalid, scopes, out var rejected, backingDispositions: rejectedDispositions));
			Assert.Empty(rejected);
			Assert.Empty(rejectedDispositions);
		}
	}

	/// <summary>
	/// A correct returned origin does not authorize an earlier store of
	/// the same descriptor into external storage. Exercise the actual
	/// activation analysis independently of the published cleanup plan.
	/// </summary>
	[Theory]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Replace")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "RetainSibling")]
	public void ExactTransferRejectsExternalDescriptorPublication(string fixture, string function)
	{
		var (_, graph) = Lower($"Memory/{fixture}.cvl", function);
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		Assert.True(MirCleanupActivationVerifier.TryAnalyze(graph, scopes, out _));
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirStore>().Any());
		var store = Assert.Single(block.Instructions.OfType<MirStore>());
		var place = store.Place;
		while (graph.Blocks[place.Block.Ordinal].Instructions[place.Ordinal] is MirFieldAddress field)
		{
			place = field.Receiver;
		}

		var addressBlock = graph.Blocks[place.Block.Ordinal];
		var address = Assert.IsType<MirLocalAddress>(addressBlock.Instructions[place.Ordinal]);
		var external = new MirGlobalAddress(address.Origin, address.Type, address.IsWritable, graph.Signature.Callable);
		var changed = addressBlock with { Instructions = addressBlock.Instructions.SetItem(place.Ordinal, external) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(addressBlock.Id.Ordinal, changed) };

		// Keep the actual return and selected backing unchanged. The
		// mutation affects only the destination of the earlier store.
		Assert.False(MirCleanupActivationVerifier.TryAnalyze(invalid, scopes, out _));
	}

	/// <summary>
	/// Returning an immutable descriptor reads its evaluated referent
	/// origin, not the descriptor's own local storage identity.
	/// </summary>
	[Fact]
	public void AliasReturnTransfersReferentNotDescriptor()
	{
		var (hir, graph) = Lower("Memory/BoundHeapReturn.cvl", "ChooseAlias");
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var returns = hir.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(new HirLocalId?[] { owners[0].Local, owners[1].Local }, returns.Select(returned => (HirLocalId?)Assert.Single(returned.TransferredBackings)));
		foreach (var block in graph.Blocks.Where(candidate => candidate.Terminator is MirReturn))
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var selected = Assert.Single(returned.TransferredBackings);
			var reserve = Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]);
			var read = Assert.IsType<MirRead>(Instruction(graph, returned.Value!.Value));
			var slot = Assert.IsType<MirLocalAddress>(graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]);
			Assert.NotEqual(reserve.Local, slot.Local);
			Assert.False(graph.Locals[slot.Local.Ordinal].IsHeapAllocated);
			Assert.Equal(owners.Reverse().Where(owner => owner.Local != reserve.Local).Select(owner => (HirLocalId?)owner.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

			// A different reservation of the same type is structurally
			// plausible but cannot pass actual origin verification.
			var wrong = graph.Blocks.SelectMany(candidate => candidate.Instructions.Select((instruction, ordinal) => (candidate, instruction, ordinal)))
				.Single(item => item.instruction is MirHeapReserve allocation && allocation.Local == owners[2].Local);
			var changed = returned with { TransferredBackings = [new MirPlaceId(wrong.candidate.Id, wrong.ordinal)] };
			var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = changed }) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(invalid, out _));
		}
	}

	/// <summary>
	/// Actual closed source implementations may modify scalar payloads
	/// without retaining or replacing their allocation. Missing leaf
	/// evidence must not authorize the same selected call signature.
	/// </summary>
	[Theory]
	[InlineData("CalledHeapReturnCleanup", "Update")]
	[InlineData("CallbackHeapReturnCleanup", "Increment")]
	[InlineData("ComputedHeapReturnCleanup", "Update")]
	public void ClosedHeapLoanCallsPreserveActualBacking(string fixture, string missingTarget)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var source = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var missing = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(candidate => candidate.Name != missingTarget));
		Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(source));
		Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(source, missing));
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(source, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(MirStructuralVerifier.IsValid(graph, missing));
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).ToArray();
		Assert.Equal(2, calls.Length);
		Assert.All(calls, call =>
		{
			Assert.True(effects.ProvesBackingPreservingCall(call.Selection));
			Assert.False(effects.ProvesNonRetainingLoanCall(call.Selection));
			Assert.False(missing.ProvesBackingPreservingCall(call.Selection));
		});

		var owners = source.Body.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		Assert.Equal(2, graph.Blocks.Count(block => block.Terminator is MirReturn));
		foreach (var block in graph.Blocks.Where(block => block.Terminator is MirReturn))
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var site = Assert.Single(returned.TransferredBackings);
			var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[site.Block.Ordinal].Instructions[site.Ordinal]);
			Assert.Contains(owner.Local, owners.Take(2).Select(item => item.Local));
			Assert.Equal(owners.Reverse().Where(item => item.Local != owner.Local).Select(item => (HirLocalId?)item.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
		}
	}

	/// <summary>
	/// An exact empty selection must still prove the transitive calls
	/// that precede it. Mixed Some/None exits also retain this contract.
	/// </summary>
	[Theory]
	[InlineData("Build", 2)]
	[InlineData("Absent", 1)]
	public void EmptyBackingSelectionRequiresClosedCallEvidence(string function, int returnCount)
	{
		var (_, context) = AnalyzeProject("Memory/EmptyHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var source = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var missing = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(candidate => candidate.Name != "Update"));
		var hirReturns = source.Body.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(returnCount, hirReturns.Length);
		Assert.All(hirReturns, returned => Assert.True(returned.HasExactBackingSelection));
		Assert.Single(hirReturns, returned => returned.TransferredBackings.IsEmpty);
		Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(source));
		Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(source, missing));

		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(source, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(MirStructuralVerifier.IsValid(graph, missing));
		Assert.False(MirStructuralVerifier.IsValid(graph));
		var returns = graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>().ToArray();
		Assert.Equal(returnCount, returns.Length);
		Assert.All(returns, returned => Assert.True(returned.HasExactBackingSelection));
		var absent = Assert.Single(returns, returned => returned.TransferredBackings.IsEmpty);
		var owners = source.Body.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(owners.Reverse().Select(owner => (HirLocalId?)owner.Local),
			absent.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
		if (returnCount == 2)
		{
			var present = Assert.Single(returns, returned => !returned.TransferredBackings.IsEmpty);
			var reservation = Assert.Single(present.TransferredBackings);
			Assert.Equal(owners[0].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local);
			Assert.Equal(owners.Skip(1).Reverse().Select(owner => (HirLocalId?)owner.Local),
				present.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
		}
	}

	/// <summary>
	/// An explicit Result error retains no successful payload backing.
	/// Each return must release the exact complement in lexical order.
	/// The verifier rejects borrowing a reservation from the other outcome.
	/// </summary>
	[Fact]
	public void ResultOutcomesDischargeExactHeapBackings()
	{
		var (hir, graph) = Lower("Memory/InferredResultHeapReturnCleanup.cvl", "Build");
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var exits = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(2, exits.Length);
		var err = Assert.Single(exits, block => Assert.IsType<MirReturn>(block.Terminator).TransferredBackings.IsEmpty);
		var ok = Assert.Single(exits, block => !Assert.IsType<MirReturn>(block.Terminator).TransferredBackings.IsEmpty);
		var error = Assert.IsType<MirReturn>(err.Terminator);
		var success = Assert.IsType<MirReturn>(ok.Terminator);
		Assert.True(error.HasExactBackingSelection);
		Assert.True(success.HasExactBackingSelection);
		var shape = Assert.IsType<HirResultShape>(hir.StorageShapes[hir.Signature.ReturnType]);
		Assert.Equal(shape.Err.Ordinal, Assert.IsType<MirResultValue>(Instruction(graph, error.Value!.Value)).VariantOrdinal);
		Assert.Equal(shape.Ok.Ordinal, Assert.IsType<MirResultValue>(Instruction(graph, success.Value!.Value)).VariantOrdinal);
		var selected = Assert.Single(success.TransferredBackings);
		Assert.Equal(owners[0].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]).Local);
		Assert.Equal(owners.Reverse().Select(owner => (HirLocalId?)owner.Local),
			error.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
		Assert.Equal(owners.Skip(1).Reverse().Select(owner => (HirLocalId?)owner.Local),
			success.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

		var forged = error with { TransferredBackings = [selected] };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(err.Id.Ordinal, err with { Terminator = forged }) }));
		var missing = success with { TransferredBackings = [] };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(ok.Id.Ordinal, ok with { Terminator = missing }) }));
	}

	/// <summary>
	/// Both checked outcomes discharge the success-region backing before
	/// finally completes. A return from the error handler preserves its
	/// staged backing while the normal path returns a different owner.
	/// </summary>
	[Fact]
	public void CheckedTryPreservesDistinctHeapReturnsThroughFinally()
	{
		var (_, context) = AnalyzeProject("Memory/InferredTryHeapReturnCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Build");
		Assert.True(context.HasInferredHeapReturnPlan(declaration));
		var source = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var lowered = MirLowerer.Lower(source, effects);
		Assert.True(lowered is MirLoweredBody, lowered is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(lowered).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		var attempt = Assert.Single(source.Body.Operations.OfType<HirTry>());
		var finallyRegion = Assert.IsType<HirRegion>(attempt.Finally);
		var action = Assert.Single(graph.CleanupActions);
		Assert.Null(action.Registration);
		Assert.Equal(finallyRegion.Id, action.Scope);
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var owners = source.Body.Root.Statements.Select(source.Body.GetOperation).OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var local = Assert.Single(attempt.Body.OwnedCleanup);
		var final = Assert.Single(finallyRegion.OwnedCleanup);
		var returns = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(2, returns.Length);
		var staged = Assert.Single(returns, block => Instruction(graph, ((MirReturn)block.Terminator).Value!.Value) is MirCleanupValue);
		foreach (var block in returns)
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			Assert.True(returned.HasExactBackingSelection);
			if (block == staged)
			{
				var resumed = Assert.IsType<MirCleanupValue>(Instruction(graph, returned.Value!.Value));
				Assert.Equal(action.Scope, Assert.IsType<MirEnterCleanup>(graph.Blocks[resumed.Invocation.Ordinal].Terminator).Action);
			}

			var backing = Assert.Single(returned.TransferredBackings);
			var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[backing.Block.Ordinal].Instructions[backing.Ordinal]).Local;
			Assert.Equal(owners[block == staged ? 1 : 0].Local, owner);
			Assert.Equal(owners.Reverse().Where(item => item.Local != owner).Select(item => (HirLocalId?)item.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
		}

		Assert.Contains(graph.ExitCleanup, pair => pair.Key.Target is not null && pair.Value.Any(step => step.Local == local && step.ReleasesBacking));
		Assert.Contains(graph.ExitCleanup, pair => pair.Key.Target is not null && pair.Value.Any(step => step.Local == final && step.ReleasesBacking));
		var resume = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>());
		Assert.True(resume.Routes.Length >= 2);
		Assert.All(resume.Routes, route =>
		{
			Assert.Equal(finallyRegion.Id, route.Continuation.CompletedScope);
			Assert.Equal(final, Assert.Single(route.Continuation.CleanupOperations, step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Local);
		});
		var missing = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(candidate => candidate.Name != "Check"));
		Assert.False(MirStructuralVerifier.IsValid(graph, missing));
		var forged = ((MirReturn)returns[0].Terminator) with { TransferredBackings = ((MirReturn)returns[1].Terminator).TransferredBackings };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(returns[0].Id.Ordinal, returns[0] with { Terminator = forged }) }, effects));
	}

	/// <summary>
	/// Staged reference origins survive both lexical defer continuations.
	/// Action-local backing is released on its own exit, not transferred
	/// with the return or cleaned again in the callable epilogue.
	/// </summary>
	[Fact]
	public void LexicalDeferPreservesStagedHeapReturn()
	{
		var (hir, graph) = Lower("Memory/InferredDeferHeapReturnCleanup.cvl", "Build", prepareExecution: true);
		var defers = hir.Operations.OfType<HirDefer>().ToArray();
		Assert.Equal(2, defers.Length);
		Assert.Equal(2, graph.CleanupActions.Length);
		var returnedBlock = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var returned = Assert.IsType<MirReturn>(returnedBlock.Terminator);
		Assert.True(returned.HasExactBackingSelection);
		var resumed = Assert.IsType<MirCleanupValue>(Instruction(graph, returned.Value!.Value));
		var last = Assert.IsType<MirEnterCleanup>(graph.Blocks[resumed.Invocation.Ordinal].Terminator);
		Assert.Equal(defers[0].Action.Id, last.Action);
		var earlier = Assert.IsType<MirCleanupValue>(Instruction(graph, last.Staged!.Value));
		var first = Assert.IsType<MirEnterCleanup>(graph.Blocks[earlier.Invocation.Ordinal].Terminator);
		Assert.Equal(defers[1].Action.Id, first.Action);
		Assert.IsType<MirRead>(Instruction(graph, first.Staged!.Value));

		var selected = Assert.Single(returned.TransferredBackings);
		var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]);
		var owners = hir.Root.Statements.Select(hir.GetOperation).OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(2, owners.Length);
		Assert.Equal(owners[0].Local, owner.Local);
		Assert.Equal(owners[1].Local, Assert.Single(returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)).Local);
		foreach (var defer in defers)
		{
			var local = Assert.Single(defer.Action.OwnedCleanup);
			Assert.Single(graph.ExitCleanup.Where(pair => pair.Key.Target is not null && pair.Value.Any(step => step.Local == local && step.ReleasesBacking)));
		}

		var omitted = returned with { TransferredBackings = [] };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(returnedBlock.Id.Ordinal, returnedBlock with { Terminator = omitted }) }));
	}

	/// <summary>
	/// Distinguishes failed provisional HIR capture, symbolic inference
	/// and strict lowering before checking the published transfer plan.
	/// </summary>
	[Theory]
	[InlineData("Memory/InferredDeferHeapReturnCleanup.cvl", "Build")]
	[InlineData("Memory/InferredTargetedDeferHeapReturnCleanup.cvl", "Counted")]
	[InlineData("Memory/InferredTargetedDeferHeapReturnCleanup.cvl", "Stacked")]
	public void DeferBackingInferencePassesEachVerificationBoundary(string fixture, string function)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true);
		var provisional = builder.Build(declaration, callable);
		Assert.True(provisional is not null, $"Provisional HIR capture failed for {function}.");
		var inferred = MirLowerer.InferBackingTransfers(MirLegacyInferenceOptIn.Explicit, provisional!.Body, out var failure);
		Assert.True(inferred.HasValue, failure);
		Assert.True(context.HasInferredHeapReturnPlan(declaration), $"Verified backing inference was not published for {function}.");
	}

	/// <summary>
	/// Counted and stacked targeted actions drain before the callable
	/// return, transporting the same staged reference through each pop.
	/// Their heap allocations belong to the action activation, not the
	/// returned descriptor or the outer function's cleanup list.
	/// </summary>
	[Theory]
	[InlineData("Counted", false, 1)]
	[InlineData("Stacked", true, 2)]
	public void TargetedDeferDrainPreservesStagedHeapReturn(string function, bool stacked, int actionCount)
	{
		var (hir, graph) = Lower("Memory/InferredTargetedDeferHeapReturnCleanup.cvl", function, prepareExecution: true);
		var owners = hir.Root.Statements.Select(hir.GetOperation).OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(2, owners.Length);
		var defers = hir.Operations.OfType<HirDefer>().ToArray();
		Assert.Equal(actionCount, defers.Length);
		Assert.All(defers, defer => Assert.True(defer.IsTargeted));
		Assert.Equal(actionCount, graph.CleanupActions.Length);
		Assert.All(graph.CleanupActions, action =>
		{
			Assert.Equal(stacked, action.IsStacked);
			Assert.Equal(!stacked, action.IsCounted);
		});

		var terminal = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var returned = Assert.IsType<MirReturn>(terminal.Terminator);
		Assert.True(returned.HasExactBackingSelection);
		var value = returned.Value!.Value;
		Assert.IsType<MirBlockParameter>(Instruction(graph, value));
		var drain = Assert.Single(graph.Blocks, block => block.Terminator is MirDeferPending or MirDeferDispatch);
		var empty = stacked ? Assert.IsType<MirDeferDispatch>(drain.Terminator).Empty
			: Assert.IsType<MirDeferPending>(drain.Terminator).Empty;
		Assert.Equal(value.Block, empty.Target);
		Assert.IsType<MirBlockParameter>(Instruction(graph, Assert.Single(empty.Arguments)));
		Assert.Equal(actionCount, graph.Blocks.SelectMany(block => block.Instructions).OfType<MirCleanupValue>().Count());

		var selected = Assert.Single(returned.TransferredBackings);
		Assert.Equal(owners[0].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]).Local);
		Assert.Equal(owners[1].Local, Assert.Single(returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)).Local);
		foreach (var defer in defers)
		{
			var local = Assert.Single(defer.Action.OwnedCleanup);
			Assert.Single(graph.ExitCleanup.Where(pair => pair.Key.Target is not null && pair.Value.Any(step => step.Local == local && step.ReleasesBacking)));
		}

		var omitted = returned with { TransferredBackings = [] };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(terminal.Id.Ordinal, terminal with { Terminator = omitted }) }));
	}

	/// <summary>
	/// Independent whole-resource snapshots enter the defer stack without
	/// transferring the callable's selected heap backing. Every pop takes
	/// its own owner into a distinct local and discharges it on action exit.
	/// </summary>
	[Fact]
	public void TargetedOwnerCapturePreservesHeapReturn()
	{
		var (hir, graph) = Lower("Memory/InferredOwnerDeferHeapReturnCleanup.cvl", "Build", prepareExecution: true);
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var capture = Assert.Single(defer.OwnerCaptures);
		Assert.NotEqual(capture.Source, capture.Destination);
		Assert.Contains(capture.Destination, defer.Action.OwnedCleanup);
		var register = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDeferRegister>()));
		Assert.Equal(2, register.Snapshots.Length);
		var snapshot = Assert.Single(register.Snapshots, item => item.Destination.HasValue);
		Assert.Equal(capture.Source, snapshot.Local);
		Assert.Equal(capture.Destination, snapshot.Destination);
		Assert.IsType<MirStageMove>(Instruction(graph, snapshot.Value));
		Assert.IsType<MirRead>(Instruction(graph, Assert.Single(register.Snapshots, item => !item.Destination.HasValue).Value));
		var action = Assert.Single(graph.CleanupActions);
		Assert.True(action.IsStacked);
		var entry = graph.Blocks[action.Entry.Ordinal];
		Assert.Equal(capture.Destination, Assert.IsType<MirStorageBegin>(entry.Instructions[0]).Local);
		Assert.Equal(capture.Source, Assert.IsType<MirTakeDeferOwner>(entry.Instructions[1]).Source);
		Assert.Equal(capture.Destination, Assert.IsType<MirInitialize>(entry.Instructions[2]).Local);
		Assert.Contains(graph.ExitCleanup, pair => pair.Key.Target is not null && pair.Value.Any(step => step.Local == capture.Destination));

		var owners = hir.Root.Statements.Select(hir.GetOperation).OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(2, owners.Length);
		var returned = Assert.IsType<MirReturn>(Assert.Single(graph.Blocks, block => block.Terminator is MirReturn).Terminator);
		Assert.True(returned.HasExactBackingSelection);
		var backing = Assert.Single(returned.TransferredBackings);
		Assert.Equal(owners[0].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[backing.Block.Ordinal].Instructions[backing.Ordinal]).Local);
		Assert.Equal(owners[1].Local, Assert.Single(returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)).Local);
		Assert.DoesNotContain(returned.CleanupOperations, step => step.Local == capture.Destination || step.Local == capture.Source);

		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(register));
		var forged = register with { Snapshots = register.Snapshots.SetItem(register.Snapshots.IndexOf(snapshot), snapshot with { Destination = null }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(register), forged) }) }));
	}

	/// <summary>
	/// Owner transport retains the existing array/field/variant state
	/// contract even when the callable returns a separate heap allocation.
	/// A malformed snapshot must not acquire transfer authority.
	/// </summary>
	[Theory]
	[InlineData("Array", 1, 3, 0)]
	[InlineData("Nested", 1, 0, 4)]
	[InlineData("Tagged", 6, 0, 0)]
	public void AggregateDeferCapturesPreserveIndependentHeapReturn(string function, int captureCount, int extent, int fields)
	{
		var (hir, graph) = Lower("Memory/InferredAggregateDeferHeapReturnCleanup.cvl", function, prepareExecution: true);
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		Assert.Equal(captureCount, defer.OwnerCaptures.Length);
		var register = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDeferRegister>()));
		Assert.Equal(captureCount, register.Snapshots.Length);
		var action = Assert.Single(graph.CleanupActions);
		Assert.True(action.IsStacked);
		var entry = graph.Blocks[action.Entry.Ordinal];
		foreach (var capture in defer.OwnerCaptures)
		{
			var snapshot = Assert.Single(register.Snapshots, candidate => candidate.Local == capture.Source);
			Assert.Equal(capture.Destination, snapshot.Destination);
			var move = Assert.IsType<MirStageMove>(Instruction(graph, snapshot.Value));
			Assert.Equal(extent, move.ArrayState?.Extent ?? 0);
			Assert.Equal(fields, snapshot.FieldStateCount);
			var take = Assert.Single(entry.Instructions.OfType<MirTakeDeferOwner>(), candidate => candidate.Source == capture.Source);
			Assert.Equal(move.Type, take.Type);
			Assert.Equal(fields, take.FieldStateCount);
			if (function == "Tagged")
				Assert.Contains(graph.DropRecipes[move.Type], step => step.Kind == MirDropStepKind.SelectActiveVariant);
		}

		var allocations = hir.Root.Statements.Select(hir.GetOperation).OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(2, allocations.Length);
		var returned = Assert.IsType<MirReturn>(Assert.Single(graph.Blocks, block => block.Terminator is MirReturn).Terminator);
		Assert.True(returned.HasExactBackingSelection);
		var selected = Assert.Single(returned.TransferredBackings);
		Assert.Equal(allocations[0].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]).Local);
		Assert.Equal(allocations[1].Local, Assert.Single(returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)).Local);
		var registrationBlock = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(register));
		var first = register.Snapshots[0];
		var forged = register with { Snapshots = register.Snapshots.SetItem(0, first with { FieldStateCount = fields + 1 }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with
		{
			Blocks = graph.Blocks.SetItem(registrationBlock.Id.Ordinal, registrationBlock with
			{
				Instructions = registrationBlock.Instructions.SetItem(registrationBlock.Instructions.IndexOf(register), forged)
			})
		}));
	}

	/// <summary>
	/// An incoming reference or a direct global borrow transfers no local
	/// allocation. The sibling local return still transfers exactly its
	/// selected backing, and an external return cannot claim that owner.
	/// </summary>
	[Fact]
	public void ExternalReferenceReturnsReleaseLocalBackings()
	{
		var (hir, graph) = Lower("Memory/ExternalHeapReturnCleanup.cvl", "Choose");
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(2, owners.Length);
		var returns = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(2, returns.Length);
		var external = Assert.Single(returns, block => ((MirReturn)block.Terminator).TransferredBackings.IsEmpty);
		var local = Assert.Single(returns, block => !((MirReturn)block.Terminator).TransferredBackings.IsEmpty);
		var returned = (MirReturn)external.Terminator;
		Assert.True(returned.HasExactBackingSelection);
		var read = Assert.IsType<MirRead>(Instruction(graph, returned.Value!.Value));
		var slot = Assert.IsType<MirLocalAddress>(graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]);
		Assert.True(graph.Locals[slot.Local.Ordinal].IsParameter);
		Assert.Equal(owners.Reverse().Select(owner => (HirLocalId?)owner.Local), returned.CleanupOperations
			.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
		var selected = Assert.IsType<MirReturn>(local.Terminator);
		Assert.True(selected.HasExactBackingSelection);
		var backing = Assert.Single(selected.TransferredBackings);
		Assert.Equal(owners[0].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[backing.Block.Ordinal].Instructions[backing.Ordinal]).Local);
		Assert.Equal(owners[1].Local, Assert.Single(selected.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)).Local);
		var forged = returned with { TransferredBackings = [backing] };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(external.Id.Ordinal, external with { Terminator = forged }) }));

		var (globalHir, globalGraph) = Lower("Memory/ExternalHeapReturnCleanup.cvl", "FromGlobal");
		var globalReturn = Assert.Single(globalGraph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.True(globalReturn.HasExactBackingSelection);
		Assert.Empty(globalReturn.TransferredBackings);
		var borrow = Assert.IsType<MirBorrow>(Instruction(globalGraph, globalReturn.Value!.Value));
		Assert.IsType<MirGlobalAddress>(globalGraph.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]);
		Assert.Equal(Assert.Single(globalHir.Operations.OfType<HirHeapDeclaration>()).Local,
			Assert.Single(globalReturn.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)).Local);
	}

	/// <summary>
	/// External copies and mixed descriptors transfer only reservations
	/// acquired by this callable, not the external or descriptor storage.
	/// </summary>
	[Theory]
	[InlineData("CopyIncoming", false)]
	[InlineData("CopyGlobal", false)]
	[InlineData("BuildPair", true)]
	public void IndirectExternalDescriptorsTransferOnlyLocalDependencies(string function, bool retainsLocal)
	{
		var (hir, graph) = Lower("Memory/ExternalDescriptorHeapReturnCleanup.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		var exit = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var returned = Assert.IsType<MirReturn>(exit.Terminator);
		Assert.True(returned.HasExactBackingSelection);
		Assert.Equal(retainsLocal ? 1 : 0, returned.TransferredBackings.Length);
		if (retainsLocal)
		{
			var reservation = Assert.Single(returned.TransferredBackings);
			Assert.Equal(owners[0].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local);
		}

		Assert.Equal(owners.Reverse().Where(owner => !retainsLocal || owner.Local != owners[0].Local).Select(owner => (HirLocalId?)owner.Local),
			returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

		if (retainsLocal)
		{
			var forged = returned with { TransferredBackings = [] };
			var changed = graph with { Blocks = graph.Blocks.SetItem(exit.Id.Ordinal, exit with { Terminator = forged }) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(changed, out _));
		}
	}

	/// <summary>
	/// Pure descriptor copies after a conflicting rebind execute on
	/// the original predecessor, with separate lexical identities.
	/// Neither alternative may transfer the other reservation.
	/// </summary>
	[Fact]
	public void NonAdjacentRebindTransfersActualBacking()
	{
		var (hir, graph) = Lower("Memory/ReboundHeapReturnCleanup.cvl", "NonAdjacent");
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var branch = Assert.Single(hir.Operations.OfType<HirIf>());
		Assert.NotNull(branch.Else);
		var thenCopies = branch.Then.Statements.Select(hir.GetOperation).OfType<HirDeclaration>().ToArray();
		var elseCopies = branch.Else.Statements.Select(hir.GetOperation).OfType<HirDeclaration>().ToArray();
		Assert.Equal(2, thenCopies.Length);
		Assert.Equal(2, elseCopies.Length);
		Assert.Empty(thenCopies.Select(copy => copy.Local).Intersect(elseCopies.Select(copy => copy.Local)));
		Assert.Empty(branch.Then.OwnedCleanup);
		Assert.Empty(branch.Else.OwnedCleanup);

		var exits = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(2, exits.Length);
		var selected = new HashSet<HirLocalId>();
		foreach (var block in exits)
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var reservation = Assert.Single(returned.TransferredBackings);
			var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]);
			Assert.True(selected.Add(owner.Local));
			Assert.Equal(owners.Reverse().Where(item => item.Local != owner.Local).Select(item => (HirLocalId?)item.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

			var other = Assert.Single(exits, candidate => candidate.Id != block.Id);
			var wrong = returned with { TransferredBackings = Assert.IsType<MirReturn>(other.Terminator).TransferredBackings };
			var changed = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = wrong }) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(changed, out _));
		}

		Assert.True(selected.SetEquals(owners.Take(2).Select(owner => owner.Local)));
	}

	/// <summary>
	/// A reference to a field and a copied readonly alias retain the
	/// whole original allocation across distinct return edges.
	/// </summary>
	[Theory]
	[InlineData("Choose", false)]
	[InlineData("ChooseAlias", true)]
	public void ProjectedReturnTransfersExactAllocation(string function, bool alias)
	{
		var (hir, graph) = Lower("Memory/ProjectedHeapReturnCleanup.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var returns = hir.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(owners.Take(2).Select(owner => owner.Local), returns.Select(returned => Assert.Single(returned.TransferredBackings)));

		foreach (var block in graph.Blocks.Where(candidate => candidate.Terminator is MirReturn))
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var reservation = Assert.Single(returned.TransferredBackings);
			var selected = Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]);
			var value = Instruction(graph, returned.Value!.Value);
			if (alias)
			{
				Assert.IsType<MirRead>(value);
			}
			else
			{
				var borrow = Assert.IsType<MirBorrow>(value);
				var place = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, borrow.Place));
				Assert.Equal(selected.Local, place.Local);
				Assert.Equal(MirProjectionKind.Field, Assert.Single(place.Projections).Kind);
			}

			Assert.Equal(owners.Reverse().Where(owner => owner.Local != selected.Local).Select(owner => (HirLocalId?)owner.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

			var wrong = graph.Blocks.SelectMany(candidate => candidate.Instructions.Select((instruction, ordinal) => (candidate, instruction, ordinal)))
				.Single(item => item.instruction is MirHeapReserve reserve && reserve.Local == owners[2].Local);
			var invalid = returned with { TransferredBackings = [new MirPlaceId(wrong.candidate.Id, wrong.ordinal)] };
			var omitted = returned with { TransferredBackings = [] };
			foreach (var fault in new[] { invalid, omitted })
			{
				var changed = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = fault }) };
				Assert.False(MirStructuralVerifier.IsValid(changed));
			}
		}
	}

	/// <summary>
	/// The selected reservation can belong to a nested active scope.
	/// Ended and sibling-scope allocations cannot be substituted.
	/// </summary>
	[Fact]
	public void LexicalHeapReturnTransfersOnlyActiveReservation()
	{
		var (hir, graph) = Lower("Memory/LexicalHeapReturnCleanup.cvl", "Choose");
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(5, owners.Length);
		var second = owners[0];
		var rootResource = owners[1];
		var temporary = owners[2];
		var first = owners[3];
		var branchResource = owners[4];
		Assert.DoesNotContain(first.Local, hir.Root.OwnedCleanup);
		Assert.Contains(second.Local, hir.Root.OwnedCleanup);
		var returns = hir.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(new[] { first.Local, second.Local }, returns.Select(returned => Assert.Single(returned.TransferredBackings)));
		var exits = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(2, exits.Length);
		foreach (var block in exits)
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var reservation = Assert.Single(returned.TransferredBackings);
			var selected = Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]);
			var released = returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)
				.Select(step => step.Local).ToArray();
			var expected = selected.Local == first.Local
				? new HirLocalId?[] { branchResource.Local, rootResource.Local, second.Local }
				: new HirLocalId?[] { rootResource.Local };
			Assert.Equal(expected, released);
			Assert.DoesNotContain((HirLocalId?)temporary.Local, released);

			var other = Assert.Single(exits, candidate => candidate.Id != block.Id);
			var wrong = returned with { TransferredBackings = Assert.IsType<MirReturn>(other.Terminator).TransferredBackings };
			var missing = returned with { TransferredBackings = [] };
			foreach (var fault in new[] { wrong, missing })
			{
				var changed = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = fault }) };
				Assert.False(MirStructuralVerifier.IsValid(changed));
			}
		}
	}

	/// <summary>
	/// A nonnullable tagged result with no active reference has an
	/// empty backing transfer and releases its local reservation.
	/// </summary>
	[Fact]
	public void AbsentTaggedReturnReleasesAllBackings()
	{
		var (hir, graph) = Lower("Memory/LexicalHeapReturnCleanup.cvl", "Absent");
		Assert.Empty(Assert.Single(hir.Operations.OfType<HirReturn>()).TransferredBackings);
		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Empty(returned.TransferredBackings);
		Assert.Single(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.ReleaseBacking);
	}

	/// <summary>
	/// A selected default formation of a nullable reference carries no
	/// backing. Copying the formed descriptor cannot create an obligation.
	/// </summary>
	[Theory]
	[InlineData("Build", false)]
	[InlineData("Absent", true)]
	public void DefaultNullableReturnRetainsNoBacking(string function, bool local)
	{
		var (hir, graph) = Lower("Memory/DefaultHeapReturnCleanup.cvl", function);
		Assert.Single(hir.Operations.OfType<HirFormDefault>());
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(local ? 1 : 2, owners.Length);
		var exits = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(local ? 1 : 2, exits.Length);
		var absent = Assert.Single(exits, block => Assert.IsType<MirReturn>(block.Terminator).TransferredBackings.IsEmpty);
		var returned = Assert.IsType<MirReturn>(absent.Terminator);
		var value = Instruction(graph, returned.Value!.Value);
		if (local)
			Assert.IsType<MirRead>(value);
		else
			Assert.IsType<MirFormDefault>(value);

		Assert.Equal(owners.Reverse().Select(owner => (HirLocalId?)owner.Local),
			returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

		if (!local)
		{
			var some = Assert.Single(exits, block => block.Id != absent.Id);
			var selected = Assert.Single(Assert.IsType<MirReturn>(some.Terminator).TransferredBackings);
			var wrong = returned with { TransferredBackings = [selected] };
			var changed = graph with { Blocks = graph.Blocks.SetItem(absent.Id.Ordinal, absent with { Terminator = wrong }) };
			Assert.False(MirStructuralVerifier.IsValid(changed));
		}
	}

	/// <summary>
	/// Rebound reference slots transfer the evaluated owner on each
	/// return. A join with equal origins remains precise and a copied
	/// descriptor retains the original allocation across a rebind.
	/// </summary>
	[Theory]
	[InlineData("Choose", 2, 1)]
	[InlineData("Join", 1, 1)]
	[InlineData("Snapshot", 1, 0)]
	[InlineData("Ambiguous", 2, 1)]
	[InlineData("AmbiguousWithElse", 2, 1)]
	public void ReboundHeapReturnUsesEvaluatedBacking(string function, int exitCount, int firstOwner)
	{
		var (hir, graph) = Lower("Memory/ReboundHeapReturnCleanup.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var expected = exitCount == 2 ? new[] { owners[firstOwner].Local, owners[0].Local } : new[] { owners[firstOwner].Local };
		Assert.Equal(expected, hir.Operations.OfType<HirReturn>().Select(returned => Assert.Single(returned.TransferredBackings)));
		Assert.NotEmpty(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirRebindReference>());
		var exits = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(exitCount, exits.Length);
		foreach (var block in exits)
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			Assert.IsType<MirRead>(Instruction(graph, returned.Value!.Value));
			var reservation = Assert.Single(returned.TransferredBackings);
			var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]);
			Assert.Equal(owners.Reverse().Where(candidate => candidate.Local != owner.Local).Select(candidate => (HirLocalId?)candidate.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
			var wrong = graph.Blocks.SelectMany(candidate => candidate.Instructions.Select((instruction, ordinal) => (candidate, instruction, ordinal)))
				.Single(item => item.instruction is MirHeapReserve reserve && reserve.Local == owners.Single(candidate => candidate.Local != owner.Local && candidate.Local != owners[2].Local).Local);
			var substituted = returned with { TransferredBackings = [new MirPlaceId(wrong.candidate.Id, wrong.ordinal)] };
			var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = substituted }) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(invalid, out _));
		}
	}

	/// <summary>
	/// Whole descriptor stores replace the previous backing set. Copies
	/// preserve their captured values, including across subsequent stores.
	/// An absent nullable alternative must not retain either allocation.
	/// </summary>
	[Theory]
	[InlineData("Replace", 1, 1, false)]
	[InlineData("Snapshot", 1, 0, false)]
	[InlineData("Join", 1, 1, false)]
	[InlineData("Select", 2, 1, false)]
	[InlineData("SelectNullable", 2, 1, true)]
	[InlineData("ClearNullable", 1, -1, true)]
	public void MutableDescriptorReturnsTransferEvaluatedBacking(string function, int exitCount, int firstOwner, bool nullable)
	{
		var (hir, graph) = Lower("Memory/MutableDescriptorHeapReturnCleanup.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		Assert.NotEmpty(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStore>());
		var expected = firstOwner < 0 ? new[] { Array.Empty<HirLocalId>() }
			: exitCount == 1 ? new[] { new[] { owners[firstOwner].Local } }
			: new[] { new[] { owners[firstOwner].Local }, nullable ? Array.Empty<HirLocalId>() : new[] { owners[0].Local } };
		var returns = hir.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(exitCount, returns.Length);
		for (var index = 0; index < returns.Length; index++)
		{
			Assert.Equal(expected[index], returns[index].TransferredBackings);
		}

		var exits = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(exitCount, exits.Length);
		foreach (var block in exits)
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			Assert.IsType<MirRead>(Instruction(graph, returned.Value!.Value));
			var selected = returned.TransferredBackings.Select(reservation =>
				Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local).ToArray();
			Assert.Equal(owners.Reverse().Where(owner => !selected.Contains(owner.Local)).Select(owner => (HirLocalId?)owner.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

			var wrong = graph.Blocks.SelectMany(candidate => candidate.Instructions.Select((instruction, ordinal) => (candidate, instruction, ordinal)))
				.First(item => item.instruction is MirHeapReserve reserve && reserve.Local != owners[2].Local && !selected.Contains(reserve.Local));
			var substituted = returned with { TransferredBackings = [new MirPlaceId(wrong.candidate.Id, wrong.ordinal)] };
			var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = substituted }) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(invalid, out _));

			if (!selected.Any())
				continue;

			var missing = returned with { TransferredBackings = [] };
			invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = missing }) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(invalid, out _));
		}
	}

	/// <summary>
	/// A direct nested aggregate store changes only its field dependency.
	/// Sibling aliases and previously copied values retain their origins.
	/// </summary>
	[Theory]
	[InlineData("ReplaceBoth", 1, 1)]
	[InlineData("RetainSibling", 1, 2)]
	[InlineData("Snapshot", 1, 1)]
	[InlineData("Select", 2, 2)]
	[InlineData("DifferentFields", 2, 2)]
	public void ProjectedDescriptorStoresPreserveSiblingBackings(string function, int exits, int count)
	{
		var (hir, graph) = Lower("Memory/ProjectedDescriptorHeapReturnCleanup.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var stores = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStore>().ToArray();
		Assert.NotEmpty(stores);
		Assert.All(stores, store => Assert.NotEmpty(Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, store.Place)).Projections));
		var returns = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(exits, returns.Length);
		foreach (var block in returns)
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var selected = returned.TransferredBackings.Select(reservation =>
				Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local).ToArray();
			var expected = function == "Select" && selected.Length == 1 || function == "Snapshot"
				? new[] { owners[0].Local }
				: count == 1 || function == "DifferentFields" && selected.Length == 1
					? new[] { owners[1].Local } : new[] { owners[0].Local, owners[1].Local };
			Assert.Equal(expected, selected);
			Assert.Equal(owners.Reverse().Where(owner => !selected.Contains(owner.Local)).Select(owner => (HirLocalId?)owner.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));
			var missing = returned with { TransferredBackings = returned.TransferredBackings.RemoveAt(0) };
			var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = missing }) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(invalid, out _));
		}

		if (function is "Select" or "DifferentFields")
			Assert.Equal(new[] { 1, 2 }, returns.Select(block => Assert.IsType<MirReturn>(block.Terminator).TransferredBackings.Length).Order());
	}

	/// <summary>
	/// The loop-local allocation is released on normal backedges and
	/// explicit jumps, but the invariant outer backing survives the loop.
	/// </summary>
	[Theory]
	[InlineData("Run", false)]
	[InlineData("RunDescriptor", true)]
	public void LoopInvariantReturnReleasesEachIteration(string function, bool descriptor)
	{
		var (hir, graph) = Lower("Memory/LoopInvariantHeapReturnCleanup.cvl", function);
		var loop = Assert.Single(hir.Operations.OfType<HirWhile>());
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(4, owners.Length);
		Assert.Equal(owners[0].Local, Assert.Single(Assert.Single(hir.Operations.OfType<HirReturn>()).TransferredBackings));
		var iteration = owners[3].Local;
		Assert.Contains(iteration, loop.Body.OwnedCleanup);
		var exits = graph.ExitCleanup.Where(pair => pair.Value.Any(step => step.Local == iteration)).ToArray();
		Assert.Equal(descriptor ? 1 : 3, exits.Length);
		Assert.All(exits, exit =>
		{
			Assert.NotNull(exit.Key.Target);
			Assert.True(Assert.Single(exit.Value, step => step.Local == iteration).ReleasesBacking);
			Assert.DoesNotContain(exit.Value, step => step.Local == owners[0].Local);
		});

		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Equal(new[] { owners[2].Local, owners[1].Local }, returned.CleanupOperations
			.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local!.Value));
		var selected = Assert.Single(returned.TransferredBackings);
		Assert.Equal(owners[0].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]).Local);
	}

	/// <summary>
	/// A whole overwrite after an ambiguous loop establishes one exact
	/// backing again. The MIR proof must reject a different reservation.
	/// </summary>
	[Theory]
	[InlineData("Run", 0)]
	[InlineData("RunDescriptor", 1)]
	public void LoopOverwriteRecoversExactBacking(string function, int selected)
	{
		var (hir, graph) = Lower("Memory/LoopRecoveredHeapReturnCleanup.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(4, owners.Length);
		Assert.Equal(owners[selected].Local, Assert.Single(Assert.Single(hir.Operations.OfType<HirReturn>()).TransferredBackings));
		Assert.Contains(graph.ExitCleanup, pair => pair.Key.Target is not null && pair.Value.Any(step => step.Local == owners[3].Local && step.ReleasesBacking));

		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirReturn);
		var returned = Assert.IsType<MirReturn>(block.Terminator);
		var reservation = Assert.Single(returned.TransferredBackings);
		Assert.Equal(owners[selected].Local, Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local);
		Assert.Equal(new[] { owners[2].Local, owners[1 - selected].Local }, returned.CleanupOperations
			.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local!.Value));

		var wrong = graph.Blocks.SelectMany(candidate => candidate.Instructions.Select((instruction, ordinal) => (candidate, instruction, ordinal)))
			.Single(item => item.instruction is MirHeapReserve reserve && reserve.Local == owners[1 - selected].Local);
		var invalid = returned with { TransferredBackings = [new MirPlaceId(wrong.candidate.Id, wrong.ordinal)] };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = invalid }) }));
	}

	/// <summary>
	/// Retrying the loop proof discards speculative return selections
	/// and proves the early exit from its actual in-body overwrite.
	/// </summary>
	[Fact]
	public void LoopEarlyReturnRecoversBackingBeforeExit()
	{
		var (hir, graph) = Lower("Memory/LoopRecoveredHeapReturnCleanup.cvl", "RunEarly");
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(4, owners.Length);
		Assert.Equal(owners.Take(2).Select(owner => owner.Local),
			hir.Operations.OfType<HirReturn>().Select(returned => Assert.Single(returned.TransferredBackings)));
		var exits = graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>().ToArray();
		Assert.Equal(2, exits.Length);
		foreach (var returned in exits)
		{
			var reservation = Assert.Single(returned.TransferredBackings);
			var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[reservation.Block.Ordinal].Instructions[reservation.Ordinal]).Local;
			Assert.DoesNotContain(returned.CleanupOperations, step => step.Local == owner);
			Assert.Contains(returned.CleanupOperations, step => step.Local == owners[2].Local && step.Step.Kind == MirDropStepKind.ReleaseBacking);
			if (owner == owners[0].Local)
				Assert.Contains(returned.CleanupOperations, step => step.Local == owners[3].Local && step.Step.Kind == MirDropStepKind.ReleaseBacking);
		}
	}

	/// <summary>
	/// A return inside a repeated lexical region transfers only its
	/// current published allocation, never an earlier iteration.
	/// </summary>
	[Fact]
	public void LoopLocalReturnTransfersCurrentActivation()
	{
		var (hir, graph) = Lower("Memory/LoopInvariantHeapReturnCleanup.cvl", "ReturnInside");
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var returns = hir.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(new[] { owners[1].Local, owners[0].Local }, returns.Select(ret => Assert.Single(ret.TransferredBackings)));
		var loop = Assert.Single(hir.Operations.OfType<HirWhile>());
		Assert.Contains(owners[1].Local, loop.Body.OwnedCleanup);
		Assert.Contains(graph.ExitCleanup, pair => pair.Key.Target is not null && pair.Value.Any(step => step.Local == owners[1].Local && step.ReleasesBacking));
		Assert.All(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>(), returned =>
		{
			var selected = Assert.Single(returned.TransferredBackings);
			var owner = Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]).Local;
			Assert.DoesNotContain(returned.CleanupOperations, step => step.Local == owner && step.Step.Kind == MirDropStepKind.ReleaseBacking);
		});
	}

	/// <summary>
	/// The for initializer outlives each body activation. A continue
	/// releases the iteration owner, whereas exhaustion and break also
	/// discharge the initializer, leaving the selected outer backing.
	/// </summary>
	[Fact]
	public void ForReturnSeparatesInitializerAndIterationBackings()
	{
		var (hir, graph) = Lower("Memory/ForInvariantHeapReturnCleanup.cvl", "Run");
		var loop = Assert.Single(hir.Operations.OfType<HirFor>());
		var initializer = Assert.IsType<HirHeapDeclaration>(hir.GetOperation(loop.Initializer)).Local;
		var iteration = Assert.Single(loop.Body.OwnedCleanup);
		var outer = Assert.Single(hir.Operations.OfType<HirReturn>()).TransferredBackings.Single();
		Assert.NotEqual(outer, initializer);
		Assert.NotEqual(outer, iteration);
		var header = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var condition = Assert.IsType<MirBranch>(header.Terminator);
		var exhausted = Assert.Single(graph.ExitCleanup[new MirExitSite(header.Id, condition.WhenFalse.Target)]);
		Assert.Equal(initializer, exhausted.Local);
		Assert.True(exhausted.ReleasesBacking);

		foreach (var jump in hir.Operations.OfType<HirJump>())
		{
			var source = Assert.Single(graph.Blocks, block => block.Terminator is MirGoto transfer && transfer.Origin == jump.Origin);
			var edge = Assert.IsType<MirGoto>(source.Terminator).Edge;
			var obligations = graph.ExitCleanup[new MirExitSite(source.Id, edge.Target)];
			var expected = jump.IsContinue ? new[] { iteration } : new[] { iteration, initializer };
			Assert.Equal(expected, obligations.Select(step => step.Local));
			Assert.All(obligations, step => Assert.True(step.ReleasesBacking));
		}

		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		var selected = Assert.Single(returned.TransferredBackings);
		Assert.Equal(outer, Assert.IsType<MirHeapReserve>(graph.Blocks[selected.Block.Ordinal].Instructions[selected.Ordinal]).Local);
		Assert.DoesNotContain(returned.CleanupOperations, step => step.Local == initializer || step.Local == iteration);
	}

	/// <summary>
	/// Returning an initializer's reference transfers the one live
	/// reservation. The exhaustion edge still releases that reservation.
	/// </summary>
	[Fact]
	public void ForInitializerReturnTransfersItsActiveBacking()
	{
		var (hir, graph) = Lower("Memory/ForInvariantHeapReturnCleanup.cvl", "ReturnInitializer");
		var loop = Assert.Single(hir.Operations.OfType<HirFor>());
		var initializer = Assert.IsType<HirHeapDeclaration>(hir.GetOperation(loop.Initializer)).Local;
		var returns = hir.Operations.OfType<HirReturn>().ToArray();
		Assert.Equal(2, returns.Length);
		Assert.Equal(initializer, Assert.Single(returns[0].TransferredBackings));
		Assert.NotEqual(initializer, Assert.Single(returns[1].TransferredBackings));
		var header = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var condition = Assert.IsType<MirBranch>(header.Terminator);
		Assert.Contains(graph.ExitCleanup[new MirExitSite(header.Id, condition.WhenFalse.Target)], step => step.Local == initializer && step.ReleasesBacking);

		foreach (var returned in graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>())
		{
			Assert.DoesNotContain(returned.CleanupOperations, step => step.Local == initializer);
		}
	}

	/// <summary>
	/// A named jump releases the inner initializer and body before
	/// reaching the outer target. Only an outer break ends its initializer.
	/// </summary>
	[Fact]
	public void NamedForJumpsDischargeCrossedActivations()
	{
		var (hir, graph) = Lower("Memory/ForInvariantHeapReturnCleanup.cvl", "Nested");
		var outer = Assert.Single(hir.Operations.OfType<HirFor>(), loop => loop.Body.Statements.Any(statement => hir.GetOperation(statement) is HirFor));
		var inner = Assert.Single(hir.Operations.OfType<HirFor>(), loop => loop != outer);
		var outerInitializer = Assert.IsType<HirHeapDeclaration>(hir.GetOperation(outer.Initializer)).Local;
		var innerInitializer = Assert.IsType<HirHeapDeclaration>(hir.GetOperation(inner.Initializer)).Local;
		var outerIteration = Assert.Single(outer.Body.OwnedCleanup);
		var innerIteration = Assert.Single(inner.Body.OwnedCleanup);
		foreach (var jump in hir.Operations.OfType<HirJump>())
		{
			Assert.Equal(outer.Body.Id, jump.Target);
			var source = Assert.Single(graph.Blocks, block => block.Terminator is MirGoto transfer && transfer.Origin == jump.Origin);
			var edge = Assert.IsType<MirGoto>(source.Terminator).Edge;
			var obligations = graph.ExitCleanup[new MirExitSite(source.Id, edge.Target)];
			var expected = jump.IsContinue
				? new[] { innerIteration, innerInitializer, outerIteration }
				: new[] { innerIteration, innerInitializer, outerIteration, outerInitializer };
			Assert.Equal(expected, obligations.Select(step => step.Local));
			Assert.All(obligations, step => Assert.True(step.ReleasesBacking));
		}
	}

	/// <summary>
	/// A returned aggregate transfers the exact distinct dependencies
	/// of its fields or selected variant, not every possible payload.
	/// </summary>
	[Theory]
	[InlineData("BuildPair", 2)]
	[InlineData("BuildOptional", 1)]
	[InlineData("BuildNullable", 1)]
	[InlineData("BuildAbsent", 0)]
	[InlineData("BuildLocalPair", 2)]
	[InlineData("BuildLocalNullable", 1)]
	[InlineData("BuildLocalAbsent", 0)]
	[InlineData("BuildConditional", 2)]
	[InlineData("BuildConditionalNullable", 1)]
	public void AggregateReturnsTransferDistinctActiveBackings(string function, int count)
	{
		var (hir, graph) = Lower("Memory/BoundAggregateHeapReturn.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		foreach (var block in graph.Blocks.Where(candidate => candidate.Terminator is MirReturn))
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var value = Instruction(graph, returned.Value!.Value);
			if (function is "BuildLocalPair" or "BuildLocalAbsent")
				Assert.IsType<MirRead>(value);
			if (function is "BuildConditional" or "BuildConditionalNullable")
				Assert.IsType<MirBlockParameter>(value);

			var selected = returned.TransferredBackings.Select(id =>
				Assert.IsType<MirHeapReserve>(graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal]).Local).ToArray();
			if (value is MirTaggedValue { Payload: null })
			{
				Assert.Empty(selected);
			}
			else
			{
				Assert.Equal(count, selected.Length);
				Assert.Equal(owners.Take(count).Select(owner => owner.Local), selected);
			}

			Assert.Equal(owners.Reverse().Where(owner => !selected.Contains(owner.Local)).Select(owner => (HirLocalId?)owner.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

			if (selected.Length == 0)
			{
				if (graph.StorageShapes.GetValueOrDefault(graph.Signature.ReturnType) is HirOptionShape { IsNpo: true })
				{
					Assert.False(graph.DropRecipes.ContainsKey(graph.Signature.ReturnType));
					var reservationBlock = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirHeapReserve>().Any());
					var reserve = reservationBlock.Instructions.OfType<MirHeapReserve>().First();
					var extra = returned with { TransferredBackings = [new MirPlaceId(reservationBlock.Id, reservationBlock.Instructions.IndexOf(reserve))] };
					var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = extra }) };
					Assert.False(MirStructuralVerifier.TryVerifySymbolic(invalid, out _));
				}

				continue;
			}

			var omitted = returned with { TransferredBackings = returned.TransferredBackings.RemoveAt(0) };
			var duplicate = returned with { TransferredBackings = returned.TransferredBackings.Add(returned.TransferredBackings[0]) };
			foreach (var fault in new[] { omitted, duplicate })
			{
				var changed = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = fault }) };
				Assert.False(MirStructuralVerifier.TryVerifySymbolic(changed, out _));
			}
		}
	}

	/// <summary>
	/// A complete may set is not enough to transfer backing at a join.
	/// Replacing one Some arm with None must invalidate the same plan,
	/// even though the other arm still retains the selected allocation.
	/// </summary>
	[Fact]
	public void ConditionalTransferRejectsBackingAbsentOnOneAlternative()
	{
		var (_, graph) = Lower("Memory/BoundAggregateHeapReturn.cvl", "BuildConditionalNullable");
		var option = Assert.IsType<HirOptionShape>(graph.StorageShapes[graph.Signature.ReturnType]);
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirTaggedValue>().Any());
		var formed = Assert.Single(block.Instructions.OfType<MirTaggedValue>());
		Assert.NotNull(formed.Payload);
		var absent = formed with { VariantOrdinal = option.NoneOrdinal, Payload = null };
		var changed = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(formed), absent) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, changed) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(invalid, out _));
	}

	/// <summary>
	/// Unequal alternative sets must have separate terminal ownership
	/// obligations; neither arm may borrow the other's transfer plan.
	/// </summary>
	[Theory]
	[InlineData("BuildDistinct", 1)]
	[InlineData("BuildMaybe", 0)]
	public void ConditionalDistinctBackingsUseSeparateReturnEdges(string function, int elseCount)
	{
		var (hir, graph) = Lower("Memory/BoundAggregateHeapReturn.cvl", function);
		var owners = hir.Operations.OfType<HirHeapDeclaration>().ToArray();
		Assert.Equal(3, owners.Length);
		var exits = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(2, exits.Length);
		var plans = exits.Select(block => Assert.IsType<MirReturn>(block.Terminator).TransferredBackings).ToArray();
		Assert.Single(plans[0]);
		Assert.Equal(elseCount, plans[1].Length);
		Assert.False(plans[0].SequenceEqual(plans[1]));
		for (var index = 0; index < exits.Length; index++)
		{
			var returned = Assert.IsType<MirReturn>(exits[index].Terminator);
			var selected = plans[index].Select(id =>
				Assert.IsType<MirHeapReserve>(graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal]).Local).ToArray();
			Assert.Equal(owners.Skip(index).Take(index == 0 ? 1 : elseCount).Select(owner => owner.Local), selected);
			Assert.Equal(owners.Reverse().Where(owner => !selected.Contains(owner.Local)).Select(owner => (HirLocalId?)owner.Local),
				returned.CleanupOperations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Select(step => step.Local));

			var substituted = returned with { TransferredBackings = plans[1 - index] };
			var changed = graph with { Blocks = graph.Blocks.SetItem(exits[index].Id.Ordinal, exits[index] with { Terminator = substituted }) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(changed, out _));
		}
	}

	/// <summary>
	/// The real scope-exit obligation expires a previously evaluated
	/// borrow, even though its referent was not allocated on the stack.
	/// A new activation cannot restore the expired generation.
	/// </summary>
	[Fact]
	public void ReleasedBackingExpiresEvaluatedBorrow()
	{
		var (_, graph) = Lower("Memory/BoundHeapReturn.cvl", "ReadNested");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBorrow>().Any());
		var borrow = Assert.Single(block.Instructions.OfType<MirBorrow>());
		var value = new MirValueId(block.Id, block.Instructions.IndexOf(borrow));
		var address = Assert.IsType<MirLocalAddress>(graph.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]);
		var origins = MirReferenceOrigins.Empty;
		for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
		{
			origins = origins.Apply(graph, block, ordinal);
		}

		Assert.Contains(address.Local, origins.Values[value].Roots);
		var edge = Assert.Single(MirControlFlow.Successors(block.Terminator));
		var obligations = graph.ExitCleanup[new MirExitSite(block.Id, edge.Target)];
		Assert.Contains(obligations, obligation => obligation.Local == address.Local && obligation.ReleasesBacking);

		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		var state = flow.Follow(edge, MirArrayStateFlow.Snapshot.Empty with { Origins = origins }, obligations);
		Assert.True(state.Origins.Values[value].MayBeExpired);
		Assert.False(state.Origins.CanReturn(value, ImmutableHashSet<HirLocalId>.Empty));

		var ownerBlock = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirStorageBegin>().Any(begin => begin.Local == address.Local));
		var begin = Assert.Single(ownerBlock.Instructions.OfType<MirStorageBegin>(), candidate => candidate.Local == address.Local);
		var reactivated = state.Origins.Apply(graph, ownerBlock, ownerBlock.Instructions.IndexOf(begin));
		Assert.True(reactivated.Values[value].MayBeExpired);
	}

	/// <summary>
	/// A dynamic bounds proof cannot authorize another descriptor's
	/// extent. Removing backing publication or initializing a field twice
	/// must also fail structural verification.
	/// </summary>
	[Theory]
	[InlineData("wrong-length")]
	[InlineData("missing-publication")]
	[InlineData("duplicate-field")]
	public void RejectsMalformedBackingGraph(string fault)
	{
		if (fault == "wrong-length")
		{
			var (_, graph) = Lower("Collections/BoundSlicePlaces.cvl", "SumSlice");
			var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSliceBoundsBranch>());
			var block = graph.Blocks[guard.Valid.Target.Ordinal];
			var address = Assert.Single(block.Instructions.OfType<MirSliceAddress>());
			block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(address), address with { Length = guard.Index }) };
			Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
			return;
		}

		var (_, heap) = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var entry = heap.Blocks[heap.Entry.Ordinal];
		if (fault == "missing-publication")
		{
			var publication = entry.Instructions.OfType<MirHeapPublish>().First();
			entry = entry with
			{
				Instructions = entry.Instructions.SetItem(entry.Instructions.IndexOf(publication),
				new MirIntegerConstant(publication.Origin, TypeSymbol.Int.Identity, 0))
			};
		}
		else
		{
			var fields = entry.Instructions.OfType<MirHeapInitializeField>().ToArray();
			entry = entry with { Instructions = entry.Instructions.SetItem(entry.Instructions.IndexOf(fields[1]), fields[1] with { FieldOrdinal = fields[0].FieldOrdinal }) };
		}

		Assert.False(MirStructuralVerifier.IsValid(heap with { Blocks = heap.Blocks.SetItem(entry.Id.Ordinal, entry) }));
	}

	/// <summary>
	/// For initializer backing has a distinct lifetime. Continue retains
	/// the allocation; exhaustion, break and return release it exactly once.
	/// </summary>
	[Theory]
	[InlineData("RunHeapObjectLoop", false)]
	[InlineData("RunHeapArrayLoop", true)]
	public void ForInitializerRetainsBackingOnContinue(string function, bool array)
	{
		var (hir, graph) = Lower("Memory/BoundHeapLoops.cvl", function);
		var loop = Assert.Single(hir.Operations.OfType<HirFor>());
		var allocation = Assert.IsType<HirHeapDeclaration>(hir.GetOperation(loop.Initializer));
		Assert.Equal(array ? HirHeapKind.Array : HirHeapKind.Object, allocation.Kind);
		var scope = Assert.Single(graph.Scopes, candidate => candidate.Id == loop.InitializerScope);
		Assert.Equal(allocation.Local, Assert.Single(scope.OwnedCleanup));

		var reserve = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirHeapReserve>()));
		Assert.Equal(allocation.Local, reserve.Local);
		var header = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var condition = Assert.IsType<MirBranch>(header.Terminator);
		var exhausted = Assert.Single(graph.ExitCleanup[new MirExitSite(header.Id, condition.WhenFalse.Target)]);
		Assert.Equal(allocation.Local, exhausted.Local);
		Assert.True(exhausted.ReleasesBacking);

		foreach (var jump in hir.Operations.OfType<HirJump>())
		{
			var source = Assert.Single(graph.Blocks, block => block.Terminator is MirGoto transfer && transfer.Origin == jump.Origin);
			var edge = Assert.IsType<MirGoto>(source.Terminator).Edge;
			if (jump.IsContinue)
			{
				Assert.DoesNotContain(loop.InitializerScope, edge.ExitedScopes);
				Assert.False(graph.ExitCleanup.TryGetValue(new MirExitSite(source.Id, edge.Target), out var cleanup)
					&& cleanup.Any(step => step.Local == allocation.Local));
			}
			else
			{
				Assert.Equal(exhausted, Assert.Single(graph.ExitCleanup[new MirExitSite(source.Id, edge.Target)]));
			}
		}

		var returned = Assert.Single(graph.ExitCleanup, pair => pair.Key.Target is null && pair.Value.Contains(exhausted));
		Assert.Single(returned.Value);
		var returnBlock = graph.Blocks[returned.Key.Source.Ordinal];
		var release = Assert.Single(Assert.IsType<MirReturn>(returnBlock.Terminator).CleanupOperations,
			step => step.Step.Kind == MirDropStepKind.ReleaseBacking);
		Assert.Equal(allocation.Local, release.Local);
	}

	/// <summary>
	/// Cleanup tracks acquired backing rather than storage declarations.
	/// Early exits before reservation and publication release different owners.
	/// </summary>
	[Fact]
	public void ExitCleanupDistinguishesStorageFromAcquiredBacking()
	{
		var graph = BuildAcquisitionBranches();
		var first = Assert.Single(graph.Blocks[0].Instructions.OfType<MirHeapReserve>()).Local;
		var second = Assert.Single(graph.Blocks[2].Instructions.OfType<MirHeapReserve>()).Local;
		Assert.True(MirStructuralVerifier.TryVerifySymbolic(graph, out var cleanup));
		var beforeReserve = cleanup[new MirExitSite(graph.Blocks[1].Id, null)];
		Assert.Equal(first, Assert.Single(beforeReserve).Local);
		Assert.True(Assert.Single(beforeReserve).ReleasesBacking);

		foreach (var index in new[] { 3, 4 })
		{
			var obligations = cleanup[new MirExitSite(graph.Blocks[index].Id, null)];
			Assert.Equal(new[] { second, first }, obligations.Select(step => step.Local));
			Assert.All(obligations, obligation => Assert.True(obligation.ReleasesBacking));
		}

		graph = new MirCleanupElaboration(graph with { ExitCleanup = cleanup, DropRecipes = MirDropRecipes.Create(graph) }).Elaborate();
		Assert.True(MirStructuralVerifier.IsValid(graph));
		Assert.Equal(first, Assert.Single(Assert.IsType<MirReturn>(graph.Blocks[1].Terminator).CleanupOperations,
			step => step.Step.Kind == MirDropStepKind.ReleaseBacking).Local);

		foreach (var index in new[] { 3, 4 })
		{
			var releases = Assert.IsType<MirReturn>(graph.Blocks[index].Terminator).CleanupOperations
				.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking);
			Assert.Equal(new HirLocalId?[] { second, first }, releases.Select(step => step.Local));
		}
	}

	/// <summary>
	/// A destructor belongs to the published value, not to the reserved
	/// bytes. An early exit releases acquired backing without invoking
	/// the destructor; a fully formed object is destroyed before release.
	/// </summary>
	[Fact]
	public void HeapDestructorRequiresPublicationBeforeDestruction()
	{
		var (_, graph) = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var original = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirHeapReserve>()));
		var destructor = Assert.IsType<HirStructShape>(graph.StorageShapes[original.Type]).Destructor;
		Assert.NotNull(destructor);
		var complete = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Equal(new[]
		{
			MirDropStepKind.GuardWholeLive, MirDropStepKind.BeginDestroy, MirDropStepKind.InvokeDestructor,
			MirDropStepKind.Discharge, MirDropStepKind.GuardBacking, MirDropStepKind.ReleaseBacking, MirDropStepKind.DischargeBacking
		}, complete.CleanupOperations.Select(operation => operation.Step.Kind));
		Assert.Equal(destructor, Assert.Single(complete.CleanupOperations, step => step.Step.Kind == MirDropStepKind.InvokeDestructor).Step.Callable);

		var entry = new MirBlockId(graph.Revision, 0);
		var early = new MirBlockId(graph.Revision, 1);
		var publish = new MirBlockId(graph.Revision, 2);
		var reservation = new MirPlaceId(entry, 1);
		var origin = original.Origin;
		var symbolic = graph with
		{
			Blocks =
			[
				new MirBlock(entry, graph.RootScope,
				[
					new MirStorageBegin(origin, original.Local),
					original,
					new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)
				], new MirBranch(origin, new MirValueId(entry, 2), new MirEdge(early, [], []), new MirEdge(publish, [], []))),
				new MirBlock(early, graph.RootScope,
					[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 0)],
					new MirReturn(origin, new MirValueId(early, 0), [graph.RootScope])),
				new MirBlock(publish, graph.RootScope,
				[
					new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 42),
					new MirHeapInitializeField(origin, reservation, 0, new MirValueId(publish, 0)),
					new MirHeapPublish(origin, reservation),
					new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 0)
				], new MirReturn(origin, new MirValueId(publish, 3), [graph.RootScope]))
			]
		};

		Assert.True(MirStructuralVerifier.TryVerifySymbolic(symbolic, out var obligations));
		var incomplete = Assert.Single(obligations[new MirExitSite(early, null)]);
		Assert.True(incomplete.ReleasesBacking);
		Assert.False(incomplete.DestroysValue);
		Assert.True(incomplete.MayBeUnpublished);
		Assert.False(Cvolo.Analysis.BindingContext.CanProjectAtomicBackingRelease(incomplete));
		var initialized = Assert.Single(obligations[new MirExitSite(publish, null)]);
		Assert.True(initialized.ReleasesBacking);
		Assert.True(initialized.DestroysValue);
		Assert.False(initialized.MayBeUnpublished);
		Assert.True(Cvolo.Analysis.BindingContext.CanProjectAtomicBackingRelease(initialized));

		var elaborated = new MirCleanupElaboration(symbolic with { ExitCleanup = obligations }).Elaborate();
		Assert.True(MirStructuralVerifier.IsValid(elaborated));
		var earlyReturn = Assert.IsType<MirReturn>(elaborated.Blocks[early.Ordinal].Terminator);
		Assert.Equal(new[] { MirDropStepKind.GuardBacking, MirDropStepKind.ReleaseBacking, MirDropStepKind.DischargeBacking },
			earlyReturn.CleanupOperations.Select(operation => operation.Step.Kind));

		var forged = obligations.SetItem(new MirExitSite(early, null), [incomplete with { DestroysValue = true }]);
		Assert.False(MirStructuralVerifier.IsValid(new MirCleanupElaboration(symbolic with { ExitCleanup = forged }).Elaborate()));
	}

	/// <summary>
	/// Shared exits preserve the possible storage, acquisition and
	/// publication phases of one non-addressed reservation. Lexical
	/// cleanup must also discharge the activation before loop reentry.
	/// </summary>
	[Theory]
	[InlineData(true, false, false, false, false)]
	[InlineData(false, true, false, false, false)]
	[InlineData(true, true, false, false, false)]
	[InlineData(true, false, true, false, false)]
	[InlineData(false, true, true, false, false)]
	[InlineData(true, true, true, false, false)]
	[InlineData(true, false, false, true, false)]
	[InlineData(true, true, false, true, false)]
	[InlineData(true, false, true, true, false)]
	[InlineData(true, true, true, true, false)]
	[InlineData(true, false, true, true, true)]
	[InlineData(true, true, true, true, true)]
	public void ConditionalBackingCleanupUsesConvergedPhases(bool mayBeAbsent, bool mayBeUnpublished, bool lexicalExit, bool conditionalStorage, bool reenter)
	{
		var (_, graph) = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var owner = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirHeapReserve>());
		var origin = owner.Origin;
		var root = Assert.Single(graph.Scopes, scope => scope.Id == graph.RootScope);
		var scopeId = lexicalExit ? new HirRegionId(graph.SourceRevision, graph.Scopes.Max(scope => scope.Id.Ordinal) + 1) : root.Id;
		var entry = new MirBlockId(graph.Revision, 0);
		var start = new MirBlockId(graph.Revision, 1);
		var acquire = new MirBlockId(graph.Revision, 2);
		var publish = new MirBlockId(graph.Revision, 3);
		var skip = new MirBlockId(graph.Revision, 4);
		var join = new MirBlockId(graph.Revision, 5);
		var end = new MirBlockId(graph.Revision, 6);
		var finished = new MirBlockId(graph.Revision, 7);
		var reservation = new MirPlaceId(acquire, conditionalStorage ? 1 : 0);
		var startCondition = new MirValueId(start, conditionalStorage ? 0 : 1);
		var acquireCondition = new MirValueId(acquire, conditionalStorage ? 2 : 1);
		ImmutableArray<MirInstruction> startInstructions = conditionalStorage
			? [new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)]
			: [new MirStorageBegin(origin, owner.Local), new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)];
		ImmutableArray<MirInstruction> acquireInstructions = conditionalStorage
			? [new MirStorageBegin(origin, owner.Local), owner, new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)]
			: [owner, new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)];
		var blocks = ImmutableArray.CreateBuilder<MirBlock>();
		blocks.Add(new MirBlock(entry, root.Id, [], new MirGoto(origin, new MirEdge(start, [], lexicalExit ? [scopeId] : []))));
		blocks.Add(new MirBlock(start, scopeId, startInstructions,
			mayBeAbsent ? new MirBranch(origin, startCondition, Edge(skip), Edge(acquire)) : new MirGoto(origin, Edge(acquire))));
		blocks.Add(new MirBlock(acquire, scopeId, acquireInstructions,
			mayBeUnpublished ? new MirBranch(origin, acquireCondition, Edge(skip), Edge(publish)) : new MirGoto(origin, Edge(publish))));
		blocks.Add(new MirBlock(publish, scopeId,
		[
			new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 42),
			new MirHeapInitializeField(origin, reservation, 0, new MirValueId(publish, 0)),
			new MirHeapPublish(origin, reservation)
		], new MirGoto(origin, Edge(join))));
		blocks.Add(new MirBlock(skip, scopeId, [], new MirGoto(origin, Edge(join))));
		blocks.Add(lexicalExit
			? new MirBlock(join, scopeId, [], new MirGoto(origin, new MirEdge(end, [scopeId], [])))
			: Return(join, root.Id));
		if (reenter)
		{
			blocks.Add(new MirBlock(end, root.Id, [new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)],
				new MirBranch(origin, new MirValueId(end, 0), new MirEdge(start, [], [scopeId]), Edge(finished))));
			blocks.Add(Return(finished, root.Id));
		}
		else if (lexicalExit)
		{
			blocks.Add(Return(end, root.Id));
		}

		graph = graph with
		{
			Blocks = blocks.ToImmutable(),
			Scopes = lexicalExit
				? [root with { OwnedCleanup = [] }, new MirScope(scopeId, root.Id, origin) { OwnedCleanup = [owner.Local] }]
				: [root]
		};

		var site = new MirExitSite(join, lexicalExit ? end : null);
		var receipts = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		Assert.True(MirStructuralVerifier.TryVerifySymbolic(graph, out var cleanup, backingDispositions: receipts));
		var obligation = Assert.Single(cleanup[site]);
		Assert.Equal(owner.Local, obligation.Local);
		Assert.True(obligation.ReleasesBacking);
		Assert.True(obligation.DestroysValue);
		Assert.Equal(mayBeAbsent, obligation.ConditionalBacking);
		Assert.True(obligation.ConditionalValue);
		Assert.Equal(mayBeUnpublished, obligation.MayBeUnpublished);
		Assert.Equal(!mayBeUnpublished, Cvolo.Analysis.BindingContext.CanProjectAtomicBackingRelease(obligation));
		var disposition = Assert.Single(receipts[site]);
		Assert.Equal(reservation, disposition.Reservation);
		Assert.Equal(MirBackingDispositionKind.Release, disposition.Kind);
		Assert.Equal(mayBeAbsent, disposition.ConditionalBacking);
		Assert.True(disposition.ConditionalValue);
		Assert.Equal(mayBeUnpublished, disposition.MayBeUnpublished);
		Assert.Equal(!mayBeUnpublished, Cvolo.Analysis.BindingContext.MatchesAtomicBackingReceipts([obligation], [disposition]));
		Assert.False(Cvolo.Analysis.BindingContext.CoversConditionalBackingExits(cleanup, new HashSet<MirExitSite>()));
		Assert.True(Cvolo.Analysis.BindingContext.CoversConditionalBackingExits(cleanup, new HashSet<MirExitSite> { site }));
		if (lexicalExit)
		{
			var terminal = new MirExitSite(reenter ? finished : end, null);
			Assert.False(cleanup.ContainsKey(terminal));
			Assert.Empty(receipts[terminal]);
		}

		var symbolic = graph with { ExitCleanup = cleanup, DropRecipes = MirDropRecipes.Create(graph) };
		var elaborated = new MirCleanupElaboration(symbolic).Elaborate();
		var finalReceipts = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		Assert.True(MirStructuralVerifier.IsValid(elaborated, null, finalReceipts));
		var finalDisposition = Assert.Single(finalReceipts[new MirExitSite(elaborated.Blocks[site.Source.Ordinal].Id,
			site.Target is { } target ? elaborated.Blocks[target.Ordinal].Id : null)]);
		Assert.Equal(disposition with { Reservation = finalDisposition.Reservation }, finalDisposition);
		var terminator = elaborated.Blocks[join.Ordinal].Terminator;
		var operations = terminator is MirReturn returned ? returned.CleanupOperations : Assert.IsType<MirGoto>(terminator).Edge.CleanupOperations;
		var destructor = Assert.Single(operations, step => step.Step.Kind == MirDropStepKind.InvokeDestructor);
		Assert.Equal(MirDropStepKind.GuardWholeLive, operations[destructor.Step.Parent].Step.Kind);
		var release = Assert.Single(operations, step => step.Step.Kind == MirDropStepKind.ReleaseBacking);
		Assert.Equal(MirDropStepKind.GuardBacking, operations[release.Step.Parent].Step.Kind);

		// The partial solver may use the same conditional activation only
		// when a selected owner is absent or fully published at the exit.
		var privateGraph = graph with
		{
			Blocks = graph.Blocks.Select(block => block.Terminator is MirReturn terminal
				? block with { Terminator = terminal with { HasExactBackingSelection = true } } : block).ToImmutableArray()
		};
		var privateReceipts = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		var selected = ImmutableHashSet.Create(owner.Local);
		var privateScopes = privateGraph.Scopes.ToDictionary(scope => scope.Id);
		var privateAccepted = MirCleanupActivationVerifier.TryAnalyze(privateGraph, privateScopes, out var privateCleanup,
			privateReleaseCandidates: selected, backingDispositions: privateReceipts);
		Assert.Equal(!mayBeUnpublished, privateAccepted);
		if (privateAccepted)
		{
			Assert.True(MirBackingReceipts.MatchesPrivate(privateGraph, privateCleanup, privateReceipts));
			Assert.Equal(obligation, Assert.Single(privateCleanup[site]));
			Assert.Equal(disposition, Assert.Single(privateReceipts[site]));
			var wrongPhase = privateReceipts.ToDictionary(pair => pair.Key, pair => pair.Value);
			wrongPhase[site] = [disposition with { ConditionalBacking = false }];
			Assert.False(MirBackingReceipts.MatchesPrivate(privateGraph, privateCleanup, wrongPhase));
		}
		else
		{
			Assert.Empty(privateReceipts);
			Assert.Empty(privateCleanup);
		}

		var unresolvedReceipts = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
		Assert.True(MirCleanupActivationVerifier.TryAnalyze(privateGraph, privateScopes, out var unresolvedCleanup,
			privateReleaseCandidates: ImmutableHashSet<HirLocalId>.Empty, backingDispositions: unresolvedReceipts));
		Assert.True(MirBackingReceipts.MatchesPrivate(privateGraph, unresolvedCleanup, unresolvedReceipts));
		Assert.Empty(unresolvedCleanup[site]);
		Assert.Equal(disposition with { Kind = MirBackingDispositionKind.Unresolved }, Assert.Single(unresolvedReceipts[site]));

		// The cleanup operations alone cannot certify a forged unconditional receipt.
		var forged = cleanup.SetItem(site, [obligation with { ConditionalValue = false }]);
		Assert.False(MirStructuralVerifier.IsValid(new MirCleanupElaboration(symbolic with { ExitCleanup = forged }).Elaborate()));
		var forgedPhase = cleanup.SetItem(site, [obligation with { MayBeUnpublished = !mayBeUnpublished }]);
		Assert.False(MirStructuralVerifier.IsValid(new MirCleanupElaboration(symbolic with { ExitCleanup = forgedPhase }).Elaborate()));
		Assert.False(Cvolo.Analysis.BindingContext.MatchesAtomicBackingReceipts([obligation],
			[disposition with { MayBeUnpublished = !mayBeUnpublished }]));

		// Neither possibly active storage nor a possibly acquired backing
		// permits another begin, acquisition, formation or address use.
		foreach (var invalid in new MirInstruction[]
		{
			new MirStorageBegin(origin, owner.Local),
			owner,
			new MirHeapPublish(origin, reservation),
			new MirLocalAddress(origin, owner.Type, graph.Locals[owner.Local.Ordinal].IsMutable, owner.Local)
		})
		{
			var block = graph.Blocks[join.Ordinal];
			var invalidGraph = graph with { Blocks = graph.Blocks.SetItem(join.Ordinal, block with { Instructions = block.Instructions.Add(invalid) }) };
			var rejected = new Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>();
			Assert.False(MirCleanupActivationVerifier.TryAnalyze(invalidGraph, graph.Scopes.ToDictionary(scope => scope.Id), out var rejectedCleanup,
				backingDispositions: rejected));
			Assert.Empty(rejected);
			Assert.Empty(rejectedCleanup);
		}

		if (conditionalStorage)
		{
			// Remove all acquisition and publication before the join.
			// A fresh reservation is still illegal there: storage is May,
			// but not Must. An empty reservation map is not sufficient.
			var acquireBlock = graph.Blocks[acquire.Ordinal];
			var publishBlock = graph.Blocks[publish.Ordinal];
			var joinBlock = graph.Blocks[join.Ordinal];
			var storageOnly = graph.Blocks
				.SetItem(acquire.Ordinal, acquireBlock with
				{
					Instructions = [new MirStorageBegin(origin, owner.Local)],
					Terminator = new MirGoto(origin, Edge(publish))
				})
				.SetItem(publish.Ordinal, publishBlock with { Instructions = [] });
			var unacquired = graph with { Blocks = storageOnly };
			Assert.True(MirCleanupActivationVerifier.TryAnalyze(unacquired, graph.Scopes.ToDictionary(scope => scope.Id), out var emptyCleanup));
			Assert.Empty(emptyCleanup);

			var invalidGraph = unacquired with
			{
				Blocks = storageOnly.SetItem(join.Ordinal, joinBlock with { Instructions = joinBlock.Instructions.Add(owner) })
			};
			Assert.False(MirCleanupActivationVerifier.TryAnalyze(invalidGraph, graph.Scopes.ToDictionary(scope => scope.Id), out _));
		}

		MirBlock Return(MirBlockId id, HirRegionId scope)
		{
			return new MirBlock(id, scope, [new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 0)],
				new MirReturn(origin, new MirValueId(id, 0), [root.Id]));
		}

		static MirEdge Edge(MirBlockId target)
		{
			return new MirEdge(target, [], []);
		}
	}

	/// <summary>
	/// Activation independently rejects ordinary use before publication
	/// and a second publication of the same reservation.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RejectsInvalidBackingPhase(bool duplicatePublication)
	{
		var graph = BuildAcquisitionBranches();
		var block = graph.Blocks[duplicatePublication ? 4 : 3];
		var owner = Assert.Single(graph.Blocks[2].Instructions.OfType<MirHeapReserve>());
		MirInstruction invalid = duplicatePublication
			? Assert.Single(block.Instructions.OfType<MirHeapPublish>())
			: new MirLocalAddress(owner.Origin, owner.Type, graph.Locals[owner.Local.Ordinal].IsMutable, owner.Local);
		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Instructions = block.Instructions.Add(invalid) }) };
		Assert.False(MirCleanupActivationVerifier.TryAnalyze(graph, graph.Scopes.ToDictionary(scope => scope.Id), out _));
	}

	/// <summary>
	/// Uses the existing heap fixture's selected locals and shapes to
	/// exercise internal exits between declaration, reservation and publication.
	/// </summary>
	private MirBody BuildAcquisitionBranches()
	{
		var (_, graph) = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		var first = Assert.Single(instructions.OfType<MirHeapReserve>(), reserve => reserve.Kind == HirHeapKind.Object);
		var second = Assert.Single(instructions.OfType<MirHeapReserve>(), reserve => reserve.Kind == HirHeapKind.Array);
		var entry = new MirBlockId(graph.Revision, 0);
		var early = new MirBlockId(graph.Revision, 1);
		var acquire = new MirBlockId(graph.Revision, 2);
		var forming = new MirBlockId(graph.Revision, 3);
		var published = new MirBlockId(graph.Revision, 4);
		var firstReservation = new MirPlaceId(entry, 1);
		var secondReservation = new MirPlaceId(acquire, 1);
		var condition = new MirValueId(entry, 8);
		var origin = first.Origin;

		return graph with
		{
			Blocks =
			[
				new MirBlock(entry, graph.RootScope,
				[
					new MirStorageBegin(first.Origin, first.Local),
					first,
					new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 10),
					new MirHeapInitializeField(first.Origin, firstReservation, 0, new MirValueId(entry, 2)),
					new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 20),
					new MirHeapInitializeField(first.Origin, firstReservation, 1, new MirValueId(entry, 4)),
					new MirHeapPublish(first.Origin, firstReservation),
					new MirStorageBegin(second.Origin, second.Local),
					new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)
				], new MirBranch(origin, condition, Edge(early), Edge(acquire))),
				Return(early),
				new MirBlock(acquire, graph.RootScope,
				[
					new MirIntegerConstant(second.Origin, TypeSymbol.Int.Identity, 3),
					second with { Count = new MirValueId(acquire, 0) }
				], new MirBranch(origin, condition, Edge(forming), Edge(published))),
				Return(forming),
				new MirBlock(published, graph.RootScope,
				[
					new MirHeapPublish(second.Origin, secondReservation),
					new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 0)
				], new MirReturn(origin, new MirValueId(published, 1), [graph.RootScope]))
			]
		};

		MirBlock Return(MirBlockId id)
		{
			return new MirBlock(id, graph.RootScope, [new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 0)],
				new MirReturn(origin, new MirValueId(id, 0), [graph.RootScope]));
		}

		static MirEdge Edge(MirBlockId target)
		{
			return new MirEdge(target, [], []);
		}
	}

	/// <summary>
	/// Exercise typed reference joins on the existing provisional heap
	/// graph without assuming a new source-level reference expression.
	/// Both incoming argument chains must reach only confined uses.
	/// Returning the joined loan excludes its original backing instead.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void PrivateBackingReleaseFollowsOrdinaryReferenceJoin(bool escapes)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateScalarLoanAccessCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Confined");
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new ScalarHirBuilder(context, context.FileContexts[unit].FilePath, ownershipReady: true, inferBackingTransfers: true);
		var source = builder.Build(declaration, callable);
		Assert.True(source is not null, builder.CaptureFailure);
		var effects = MirCallEffects.Analyze(context);
		var verified = MirLowerer.InferPrivateBackingReleases(MirLegacyInferenceOptIn.Explicit, source!.Body, effects);
		Assert.True(verified.HasValue);
		var graph = verified.Value.Graph;
		var allocations = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirHeapReserve>().ToArray();
		Assert.Equal(3, allocations.Length);
		var independent = allocations[1].Local;
		var unrelated = allocations[2].Local;
		var root = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.Select((instruction, ordinal) => (block.Id, instruction, ordinal))),
			item => item.instruction is MirBorrow borrow && MirDirectPlace.Resolve(graph, borrow.Place)?.Local == independent);
		var loan = Assert.IsType<MirBorrow>(root.instruction);
		var input = new MirValueId(root.Id, root.ordinal);
		var reference = Assert.IsType<HirReferenceShape>(graph.StorageShapes[loan.Type]);
		Assert.True(reference.IsMutable);
		Assert.Equal(graph.Signature.ReturnType, loan.Type);
		var terminal = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var returned = Assert.IsType<MirReturn>(terminal.Terminator);
		Assert.Equal(new[] { unrelated, independent }, verified.Value.Releases[new MirExitSite(terminal.Id, null)].Select(step => step.Local));
		var origin = returned.Origin;
		var left = new MirBlockId(graph.Revision, graph.Blocks.Length);
		var right = new MirBlockId(graph.Revision, graph.Blocks.Length + 1);
		var join = new MirBlockId(graph.Revision, graph.Blocks.Length + 2);
		var rightInput = new MirValueId(right, 0);
		var joined = new MirValueId(join, 0);
		var condition = new MirValueId(terminal.Id, terminal.Instructions.Length);
		var branch = terminal with
		{
			Instructions = terminal.Instructions.Add(new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)),
			Terminator = new MirBranch(origin, condition, new MirEdge(left, [], []), Edge(right, input))
		};
		ImmutableArray<MirBlock> continuations =
		[
			new MirBlock(left, terminal.Scope, [], new MirGoto(origin, Edge(join, input))),
			new MirBlock(right, terminal.Scope, [new MirBlockParameter(origin, loan.Type)], new MirGoto(origin, Edge(join, rightInput))),
			new MirBlock(join, terminal.Scope,
			[
				new MirBlockParameter(origin, loan.Type),
				new MirDereferenceAddress(origin, reference.Referent, true, joined),
				new MirFieldAddress(origin, TypeSymbol.Int.Identity, true, new MirPlaceId(join, 1), 0),
				new MirRead(origin, TypeSymbol.Int.Identity, new MirPlaceId(join, 2))
			], escapes ? returned with { Value = joined } : returned)
		];
		graph = graph with
		{
			Blocks = graph.Blocks.SetItem(terminal.Id.Ordinal, branch).AddRange(continuations)
		};
		Assert.True(MirStructuralVerifier.TryVerifyPrivateBackingReleases(graph, effects.ForBackingInferenceCaller(source.Body), out var releases));
		var expected = escapes ? new[] { unrelated } : new[] { unrelated, independent };
		Assert.Equal(expected, releases[new MirExitSite(join, null)].Select(step => step.Local));

		static MirEdge Edge(MirBlockId target, MirValueId value)
		{
			return new MirEdge(target, [], []) { Arguments = [value] };
		}
	}

	[Fact]
	public void CompatibilityHintNeverSuppressesExactPerOwnerReleases()
	{
		Assert.Null(typeof(Cvolo.Emitter.LLVM.Codegen.FunctionCodegenContext).GetProperty("OwnershipTransferFunction"));
		Assert.Null(typeof(Cvolo.Emitter.LLVM.Codegen.FunctionCodegenContext).GetMethod("SelectCompatibilityCleanupOwners"));
		var context = new Cvolo.Emitter.LLVM.Codegen.FunctionCodegenContext();
		var returned = new VariableDeclarationSyntax(default, true, "Point", "returned", null);
		var unrelated = new VariableDeclarationSyntax(default, true, "Point", "unrelated", null);
		context.RegisterHeapOwner(returned);
		context.RegisterHeapOwner(unrelated);

		Assert.True(context.MatchesHeapOwner(returned));
		Assert.True(context.MatchesHeapOwner(unrelated));
		Assert.Contains("returned", context.HeapAllocatedVars);
		Assert.Contains("unrelated", context.HeapAllocatedVars);
	}

	/// <summary>
	/// Partial-array backing transport preserves the logical slot state schema
	/// across call and return boundaries rather than deriving liveness from
	/// physical backing bytes.
	/// </summary>
	[Fact]
	public void PartialArrayBackingTransportKeepsLogicalMetadataCompatibility()
	{
		var (_, graph) = Lower("MirEmission/PartialArrayOwnerTransport.cvl", "Forward", prepareExecution: true);
		Assert.Contains(graph.Blocks.SelectMany(block => block.Instructions), instruction => instruction is MirIsLive or MirStageMove);
		Assert.NotEmpty(graph.Blocks);
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slots = new[] { fixtures.ArrayIndex(array, 0), fixtures.ArrayIndex(array, 1) };
		var state = OwnershipDomainFixture.Live(slots[0]).MarkMoved(slots[1]);
		var transport = IndexedAccessProofRules.BuildTransport(array, slots, state);
		var sameSchema = new LogicalArrayTransportState(fixtures.Root(), transport.LogicalSlotCount,
			transport.Slots, transport.HasRuntimeFlags, transport.SchemaVersion);

		Assert.True(transport.PreservesLogicalState(sameSchema));
		Assert.False(sameSchema.HasUniformStaticState);
		Assert.Equal(1, sameSchema.SchemaVersion);
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string function, bool prepareExecution = false)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var published = context.GetHirBodyResult(declaration);
		Assert.True(published is HirConcreteBody, published is HirUnavailableBody unavailableHir
			? $"HIR unavailable for {function}: {unavailableHir.Kind}." : $"No HIR publication for {function}.");
		var input = Assert.IsType<HirConcreteBody>(published);
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	private static MirInstruction Instruction(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
