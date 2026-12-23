using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;
using Cvolo.Tests.Ownership;

namespace Cvolo.Tests.MIR;

public sealed class MirOwnershipTests : CompilerTestBase
{
	/// <summary>
	/// Child authority is derived from a verified body, not the signature
	/// or the presence of a custom destructor on a finite receiver shape.
	/// </summary>
	[Fact]
	public void NonEmptyDestructorChildAuthorityRequiresClosedBody()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/NonEmptyDestructorChildCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		// The runtime seam must first be a concrete, independently
		// verified SDK body. Native access is confined to its lexical
		// unsafe scope and does not change its safe caller signature.
		var runtime = Assert.Single(context.GetPublishedFunctionDeclarations(), declaration =>
			declaration.Name == "WriteLine" && context.GetHirBody(declaration) is { } published
			&& published.Signature.Parameters.Length == 1
			&& published.Signature.Parameters[0].Type.Equals(TypeSymbol.Int.Identity));
		var wrapper = Assert.IsType<HirBody>(context.GetHirBody(runtime));
		Assert.False(wrapper.AllowsUnsafe);
		var runtimeGraph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(new HirConcreteBody(wrapper))).Body;
		Assert.True(MirStructuralVerifier.IsValid(runtimeGraph));
		var nativeBlock = Assert.Single(runtimeGraph.Blocks, block => block.Instructions.OfType<MirNativeInvoke>().Any());
		Assert.True(Assert.Single(runtimeGraph.Scopes, scope => scope.Id == nativeBlock.Scope).IsUnsafe);
		Assert.Single(nativeBlock.Instructions.OfType<MirNativeInvoke>());

		var effects = MirCallEffects.Analyze(context);
		foreach (var (name, expected) in new[] { ("Parent", true), ("OpaqueParent", false) })
		{
			var owner = context.StructTypes.Values.Single(type => type.Name == name);
			var symbol = context.Destructors[owner.Identity];
			var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.False(MirCallEffects.PreservesDestructorChildren(body));
			Assert.Equal(expected, MirCallEffects.PreservesDestructorChildren(body, effects));
			Assert.Equal(expected, effects.HasDestructorChildAuthority(body));
			Assert.Equal(expected, context.HasAutomaticDestructorChildren(symbol));
			var published = context.GetDestructorChildPlan(symbol);
			Assert.Equal(expected, published is not null);
			if (expected)
				Assert.Equal(new[] { 1, 2 }, published!.Select(field => field.Ordinal));

			var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(new HirConcreteBody(body), effects)).Body;
			Assert.True(MirStructuralVerifier.IsValid(graph, effects));
			if (expected)
			{
				Assert.False(MirStructuralVerifier.IsValid(graph));
				var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).ToArray();
				Assert.Equal(2, calls.Length);
				Assert.All(calls, call => Assert.False(effects.PreservesLocalFacts(graph, call)));
			}
			Assert.Equal(expected, graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>()
				.Any(returned => returned.CleanupOperations.Any(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild)));
		}

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "OpaqueScope");
		Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(opaque));
	}

	/// <summary>
	/// Child authority requires the closed scalar call graph. A helper
	/// with an opaque transitive leaf cannot authorize an automatic epilogue.
	/// </summary>
	[Theory]
	[InlineData("Parent", true)]
	[InlineData("OpaqueParent", false)]
	public void DestructorChildAuthorityChecksTransitiveScalarCalls(string name, bool expected)
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/ClosedDestructorChildCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes.Values.Single(type => type.Name == name);
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var effects = MirCallEffects.Analyze(context);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(new HirConcreteBody(body), effects)).Body;

		var helper = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()),
			call => call.Selection.Signature.Parameters.Any(parameter => parameter.PassingMode == HirPassingMode.MutableReference));
		Assert.Equal(expected, effects.ProvesBackingPreservingCall(graph, helper));
		Assert.False(MirCallEffects.PreservesDestructorChildren(body));
		Assert.Equal(expected, MirCallEffects.PreservesDestructorChildren(body, effects));
		Assert.Equal(expected, effects.HasDestructorChildAuthority(body));
		Assert.Equal(expected, context.HasAutomaticDestructorChildren(symbol));
		Assert.Equal(expected, context.GetDestructorChildPlan(symbol) is not null);
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));

		var returns = graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>().ToArray();
		Assert.NotEmpty(returns);
		Assert.All(returns, returned => Assert.Equal(expected ? 2 : 0,
			returned.CleanupOperations.Count(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild)));
		if (expected)
			Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// Only an actual closed scalar callback and its verified forwarding
	/// target can authorize child destruction on normal receiver exits.
	/// </summary>
	[Theory]
	[InlineData("Parent", true)]
	[InlineData("OpaqueParent", false)]
	public void DestructorChildAuthorityChecksSelectedCallbacks(string name, bool expected)
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/CallbackDestructorChildCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes.Values.Single(type => type.Name == name);
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var effects = MirCallEffects.Analyze(context);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(new HirConcreteBody(body), effects)).Body;
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirFunctionDelegate>()));
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDelegateInvoke>()));
		Assert.False(MirCallEffects.PreservesDestructorChildren(body));
		Assert.Equal(expected, MirCallEffects.PreservesDestructorChildren(body, effects));
		Assert.Equal(expected, effects.HasDestructorChildAuthority(body));
		Assert.Equal(expected, context.HasAutomaticDestructorChildren(symbol));
		Assert.Equal(expected, context.GetDestructorChildPlan(symbol) is not null);
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));

		var returns = graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>().ToArray();
		Assert.NotEmpty(returns);
		Assert.All(returns, returned => Assert.Equal(expected ? 2 : 0,
			returned.CleanupOperations.Count(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild)));
		if (expected)
			Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// Each selected replacement preserves its source state contract,
	/// exact destination and staged operand through all four phases.
	/// </summary>
	[Theory]
	[InlineData("BoundOwnedLocals", "Calculate", 1)]
	[InlineData("BoundOwnedReplacement", "Calculate", 2)]
	[InlineData("BoundOwnedTransfer", "Calculate", 1)]
	[InlineData("BoundOwnedTagged", "CalculateUnion", 4)]
	[InlineData("BoundOwnedTagged", "CalculateOption", 1)]
	[InlineData("BoundOwnedTagged", "CalculateResult", 1)]
	[InlineData("BoundConditionalOwnedArray", "Calculate", 3)]
	[InlineData("BoundDynamicOwnedArray", "Calculate", 2)]
	public void ReplacementPreservesSelectedCleanupAndOrderedPhases(string file, string name, int count)
	{
		var (hir, graph) = Lower(file, name);
		var transactions = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirBeginReplacement>()
			.Select(begin => (Block: block, Begin: begin))).ToArray();
		Assert.Equal(count, transactions.Length);

		foreach (var (block, begin) in transactions)
		{
			var index = block.Instructions.IndexOf(begin);
			Assert.Equal(begin.Destination, Assert.IsType<MirDestroyOld>(block.Instructions[index + 1]).Destination);
			var install = Assert.IsType<MirInstallReplacement>(block.Instructions[index + 2]);
			Assert.Equal(begin.Destination, install.Destination);
			Assert.Equal(begin.Staged, install.Staged);
			Assert.Equal(begin.Destination, Assert.IsType<MirPublishReplacement>(block.Instructions[index + 3]).Destination);
		}

		foreach (var replacement in hir.Operations.OfType<HirOwnedReplace>())
		{
			var begin = Assert.Single(transactions, item => item.Begin.Origin == replacement.Origin).Begin;
			Assert.Equal(replacement.PreviousState, begin.PreviousState);
			Assert.Equal(replacement.Cleanup, begin.Cleanup);
			Assert.Equal(replacement.Destructor, begin.Destructor);
		}

		Assert.Equal(hir.Root.OwnedCleanup.ToArray(), graph.Scopes.Single(scope => scope.Id == graph.RootScope).OwnedCleanup.ToArray());
	}

	/// <summary>
	/// A sibling transfer is staged before destroying the old destination.
	/// Its parent remains partially live and requires projection cleanup.
	/// </summary>
	[Fact]
	public void SiblingMoveIsStagedBeforeOldDestructor()
	{
		var (_, graph) = Lower("BoundOwnedReplacement", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var move = Assert.Single(block.Instructions.OfType<MirStageMove>());
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>(), item => item.Cleanup == DestinationCleanupPlan.WholeLive);
		var source = Assert.IsType<MirFieldAddress>(Place(graph, move.Source));
		var destination = Assert.IsType<MirFieldAddress>(Place(graph, begin.Destination));
		Assert.Equal(1, source.FieldOrdinal);
		Assert.Equal(0, destination.FieldOrdinal);
		Assert.True(block.Instructions.IndexOf(destination) < block.Instructions.IndexOf(move));
		Assert.True(block.Instructions.IndexOf(move) < block.Instructions.IndexOf(begin));
		Assert.Same(move, Value(graph, begin.Staged));
		var parent = Assert.Single(block.Instructions.OfType<MirBeginReplacement>(), item => item.Cleanup == DestinationCleanupPlan.ProjectionAware);
		Assert.Null(parent.Destructor);
	}

	/// <summary>
	/// A resource returned or passed by value is a transferred owner,
	/// not a read of the original storage. Parameter obligations remain
	/// with the callee's lexical scope.
	/// </summary>
	[Fact]
	public void CallAndReturnConsumeStagedOwners()
	{
		var (_, make) = Lower("BoundOwnedTransfer", "MakeOwner");
		var returned = Assert.IsType<MirReturn>(Assert.Single(make.Blocks).Terminator);
		Assert.IsType<MirStageMove>(Value(make, returned.Value!.Value));

		var (_, consume) = Lower("BoundOwnedTransfer", "ConsumeOwner");
		Assert.Equal(Assert.Single(consume.Locals).Id, Assert.Single(Assert.Single(consume.Scopes).OwnedCleanup));

		var (_, calculate) = Lower("BoundOwnedTransfer", "Calculate");
		var block = Assert.Single(calculate.Blocks);
		Assert.Equal(3, block.Instructions.OfType<MirStageMove>().Count());
		var invocation = Assert.Single(block.Instructions.OfType<MirInvoke>(), call => call.Arguments.Length == 1);
		Assert.IsType<MirStageMove>(Value(calculate, Assert.Single(invocation.Arguments)));
		Assert.DoesNotContain(block.Instructions, instruction => instruction is MirRead read
			&& MirTypeContracts.IsOwned(read.Type, calculate.StorageShapes));
	}

	/// <summary>
	/// Fresh alternative owners transfer their actual value through one
	/// typed join. The join is consumed exactly once by its boundary.
	/// </summary>
	[Theory]
	[InlineData("SelectConditionalOwner")]
	[InlineData("InitializeConditionalOwner")]
	[InlineData("ReplaceConditionalOwner")]
	[InlineData("PassConditionalOwner")]
	public void FreshConditionalOwnerTransfersThroughJoin(string name)
	{
		var (hir, graph) = Lower("BoundFreshConditionalOwner", name);
		var conditional = Assert.Single(hir.Operations.OfType<HirConditional>());
		Assert.True(MirTypeContracts.IsOwned(conditional.Type, graph.StorageShapes));
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var then = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var otherwise = graph.Blocks[branch.WhenFalse.Target.Ordinal];
		var thenEdge = Assert.IsType<MirGoto>(then.Terminator).Edge;
		var elseEdge = Assert.IsType<MirGoto>(otherwise.Terminator).Edge;
		Assert.Equal(thenEdge.Target, elseEdge.Target);
		Assert.Same(Assert.Single(then.Instructions.OfType<MirInvoke>()), Value(graph, Assert.Single(thenEdge.Arguments)));
		Assert.Same(Assert.Single(otherwise.Instructions.OfType<MirInvoke>()), Value(graph, Assert.Single(elseEdge.Arguments)));
		var join = graph.Blocks[thenEdge.Target.Ordinal];
		Assert.Equal(conditional.Type, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);
		var parameter = new MirValueId(join.Id, 0);
		switch (name)
		{
			case "SelectConditionalOwner":
				Assert.Equal(parameter, Assert.IsType<MirReturn>(join.Terminator).Value);
				break;

			case "InitializeConditionalOwner":
				Assert.Equal(parameter, Assert.Single(join.Instructions.OfType<MirInitialize>()).Value);
				break;

			case "ReplaceConditionalOwner":
				Assert.Equal(parameter, Assert.Single(join.Instructions.OfType<MirBeginReplacement>()).Staged);
				break;

			case "PassConditionalOwner":
				Assert.Equal(parameter, Assert.Single(Assert.Single(join.Instructions.OfType<MirInvoke>()).Arguments));
				break;
		}

		var invalid = then with { Terminator = new MirGoto(then.Terminator.Origin, thenEdge with { Arguments = elseEdge.Arguments }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(then.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// Alternative direct moves preserve each source identity. The join
	/// consumes only one staged owner, including the identical-source case.
	/// </summary>
	[Theory]
	[InlineData("ChooseExistingConditionalOwner", false)]
	[InlineData("ChooseSameConditionalOwner", true)]
	public void ConditionalLocalMovesRetainDistinctEdgeSources(string name, bool sameSource)
	{
		var (hir, graph) = Lower("BoundConditionalLocalMoves", name);
		var conditional = Assert.Single(hir.Operations.OfType<HirConditional>());
		Assert.IsType<HirOwnedMove>(hir.GetOperation(conditional.Then));
		Assert.IsType<HirOwnedMove>(hir.GetOperation(conditional.Else));
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var then = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var otherwise = graph.Blocks[branch.WhenFalse.Target.Ordinal];
		var first = Assert.Single(then.Instructions.OfType<MirStageMove>());
		var second = Assert.Single(otherwise.Instructions.OfType<MirStageMove>());
		var firstPlace = Assert.IsType<MirLocalAddress>(Place(graph, first.Source));
		var secondPlace = Assert.IsType<MirLocalAddress>(Place(graph, second.Source));
		Assert.Equal(sameSource, firstPlace.Local == secondPlace.Local);
		var thenEdge = Assert.IsType<MirGoto>(then.Terminator).Edge;
		var elseEdge = Assert.IsType<MirGoto>(otherwise.Terminator).Edge;
		Assert.Equal(thenEdge.Target, elseEdge.Target);
		Assert.Same(first, Value(graph, Assert.Single(thenEdge.Arguments)));
		Assert.Same(second, Value(graph, Assert.Single(elseEdge.Arguments)));
		var join = graph.Blocks[thenEdge.Target.Ordinal];
		Assert.Equal(conditional.Type, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);
		Assert.Equal(new MirValueId(join.Id, 0), Assert.IsType<MirReturn>(join.Terminator).Value);
	}

	/// <summary>
	/// Reinitializing an alternative source after a join must preserve the
	/// actual guarded old-value disposition rather than assume it is live.
	/// </summary>
	[Fact]
	public void ConditionalLocalReplacementRetainsGuardedCleanup()
	{
		var (hir, graph) = Lower("BoundConditionalLocalMoves", "RestoreConditionalOwner");
		var source = Assert.Single(hir.Operations.OfType<HirOwnedReplace>());
		Assert.Equal(DestinationOwnershipState.Conditional, source.PreviousState);
		Assert.Equal(DestinationCleanupPlan.ConditionalProjectionAware, source.Cleanup);
		var replacement = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>());
		Assert.Equal(source.PreviousState, replacement.PreviousState);
		Assert.Equal(source.Cleanup, replacement.Cleanup);
	}

	/// <summary>
	/// Neither incoming edge may conceal a move from the replacement destination.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void RejectsReplacementOverlapThroughConditionalJoin(bool thenArm)
	{
		var (_, graph) = Lower("BoundConditionalLocalMoves", "ReplaceFromConditionalOwner");
		var replacement = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>());
		Assert.IsType<MirBlockParameter>(Value(graph, replacement.Staged));
		var destination = Assert.IsType<MirLocalAddress>(Place(graph, replacement.Destination));
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var block = graph.Blocks[(thenArm ? branch.WhenTrue : branch.WhenFalse).Target.Ordinal];
		var move = Assert.Single(block.Instructions.OfType<MirStageMove>());
		var source = Assert.IsType<MirLocalAddress>(Place(graph, move.Source));
		Assert.NotEqual(destination.Local, source.Local);
		block = block with
		{
			Instructions = block.Instructions.SetItem(move.Source.Ordinal, source with { Local = destination.Local, IsWritable = destination.IsWritable })
		};
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }, out _));
	}

	/// <summary>
	/// Definite or conditional old ownership cannot be discarded by
	/// replacing the cleanup plan with an unavailable destination.
	/// </summary>
	[Theory]
	[InlineData("RestoreConditionalOwner", DestinationOwnershipState.Conditional)]
	[InlineData("ReplaceFromConditionalOwner", DestinationOwnershipState.WholeLive)]
	public void RejectsMissingWholeOwnerReplacementCleanup(string name, DestinationOwnershipState expected)
	{
		var (_, graph) = Lower("BoundConditionalLocalMoves", name);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>());
		Assert.Equal(expected, begin.PreviousState);
		var altered = begin with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(begin), altered) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }, out _));
	}

	/// <summary>
	/// A runtime-selected address uses the captured index on its guard.
	/// The subsequent consuming read requires a live-slot edge on the
	/// exact same place; the liveness query never reads a payload.
	/// </summary>
	[Fact]
	public void DynamicMoveUsesCapturedBoundsAndLiveGuards()
	{
		var (_, graph) = Lower("BoundDynamicOwnedArray", "Calculate");
		var moveBlock = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirStageMove>().Any(move => move.RuntimeSelected));
		var move = Assert.Single(moveBlock.Instructions.OfType<MirStageMove>(), item => item.RuntimeSelected);
		var place = Assert.IsType<MirIndexAddress>(Place(graph, move.Source));
		var liveBlock = Assert.Single(graph.Blocks, block => block.Terminator is MirLiveBranch candidate && candidate.Live.Target == moveBlock.Id);
		var live = Assert.IsType<MirLiveBranch>(liveBlock.Terminator);
		Assert.Equal(move.Source, live.Place);
		Assert.Equal(MirTrapKind.UnavailableOwner, Assert.IsType<MirTrap>(graph.Blocks[live.Unavailable.Target.Ordinal].Terminator).Kind);
		var bounds = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBoundsBranch>(),
			guard => guard.Valid.Target == move.Source.Block);
		Assert.Equal(place.Index, bounds.Index);
		Assert.Equal(place.Extent, bounds.Extent);
		Assert.Equal(MirTrapKind.Bounds, Assert.IsType<MirTrap>(graph.Blocks[bounds.Invalid.Target.Ordinal].Terminator).Kind);
		Assert.Equal(3, graph.Blocks.SelectMany(block => block.Instructions.OfType<MirIsLive>()).Count());
	}

	/// <summary>
	/// Index evaluation and RHS formation are each performed once,
	/// in that order, before the replacement enters its pending phase.
	/// </summary>
	[Fact]
	public void DynamicReplacementEvaluatesIndexBeforePayload()
	{
		var (hir, graph) = Lower("BoundDynamicOwnedArray", "CalculateOrder");
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).ToArray();
		Assert.Equal(2, calls.Length);
		var replacement = Assert.Single(hir.Operations.OfType<HirOwnedReplace>());
		var selected = Assert.IsType<HirIndexPlace>(hir.GetOperation(replacement.Place));
		var indexCall = Assert.IsType<HirCall>(hir.GetOperation(selected.Index));
		var bounds = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBoundsBranch>());
		Assert.Same(indexCall.Selection, Assert.IsType<MirInvoke>(Value(graph, bounds.Index)).Selection);
		var block = graph.Blocks[bounds.Valid.Target.Ordinal];
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>());
		var address = Assert.IsType<MirIndexAddress>(Place(graph, begin.Destination));
		var payloadCall = Assert.Single(block.Instructions.OfType<MirInvoke>());
		Assert.True(block.Instructions.IndexOf(address) < block.Instructions.IndexOf(payloadCall));
		Assert.True(block.Instructions.IndexOf(payloadCall) < block.Instructions.IndexOf(begin));
	}

	/// <summary>
	/// Malformed replacement phases, duplicated temporary consumption,
	/// source overlap and missing lexical obligations are rejected.
	/// </summary>
	[Theory]
	[InlineData("missing-destroy")]
	[InlineData("wrong-install")]
	[InlineData("self-move")]
	[InlineData("missing-owner-cleanup")]
	[InlineData("consume-twice")]
	public void RejectsMalformedReplacement(string fault)
	{
		var (_, graph) = Lower("BoundOwnedReplacement", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>(), item => item.Cleanup == DestinationCleanupPlan.WholeLive);
		var index = block.Instructions.IndexOf(begin);
		var move = Assert.IsType<MirStageMove>(Value(graph, begin.Staged));
		var install = Assert.IsType<MirInstallReplacement>(block.Instructions[index + 2]);
		switch (fault)
		{
			case "missing-destroy":
				block = block with { Instructions = block.Instructions.SetItem(index + 1, new MirPublishReplacement(begin.Origin, begin.Destination)) };
				break;

			case "wrong-install":
				block = block with { Instructions = block.Instructions.SetItem(index + 2, install with { Destination = move.Source }) };
				break;

			case "self-move":
				{
					var source = Assert.IsType<MirFieldAddress>(Place(graph, move.Source));
					var destination = Assert.IsType<MirFieldAddress>(Place(graph, begin.Destination));
					block = block with { Instructions = block.Instructions.SetItem(move.Source.Ordinal, source with { FieldOrdinal = destination.FieldOrdinal }) };
					break;
				}

			case "missing-owner-cleanup":
				graph = graph with { Scopes = graph.Scopes.SetItem(0, graph.Scopes[0] with { OwnedCleanup = [] }) };
				break;

			case "consume-twice":
				block = block with { Instructions = block.Instructions.Add(new MirDiscardOwner(begin.Origin, begin.Staged)) };
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(fault));
		}

		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// A consuming read cannot substitute a different extent or omit its
	/// runtime-selected liveness contract.
	/// </summary>
	[Theory]
	[InlineData("wrong-extent")]
	[InlineData("missing-live-selection")]
	public void RejectsMalformedRuntimeMove(string fault)
	{
		var (_, graph) = Lower("BoundDynamicOwnedArray", "Calculate");
		var moveBlock = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirStageMove>().Any(move => move.RuntimeSelected));
		var move = Assert.Single(moveBlock.Instructions.OfType<MirStageMove>(), item => item.RuntimeSelected);
		if (fault == "wrong-extent")
		{
			var block = graph.Blocks[move.Source.Block.Ordinal];
			var place = Assert.IsType<MirIndexAddress>(Place(graph, move.Source));
			block = block with { Instructions = block.Instructions.SetItem(move.Source.Ordinal, place with { Extent = place.Extent + 1 }) };
			graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		}
		else
		{
			moveBlock = moveBlock with { Instructions = moveBlock.Instructions.SetItem(moveBlock.Instructions.IndexOf(move), move with { RuntimeSelected = false }) };
			graph = graph with { Blocks = graph.Blocks.SetItem(moveBlock.Id.Ordinal, moveBlock) };
		}

		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// A whole-array move carries a logical state contract selected by HIR.
	/// The plan cannot be omitted or changed independently of its storage.
	/// </summary>
	[Theory]
	[InlineData("missing")]
	[InlineData("wrong-extent")]
	public void RejectsInvalidArrayStateTransport(string fault)
	{
		var (hir, graph) = Lower("BoundArrayStateTransfer", "Calculate");
		var source = Assert.Single(hir.Operations.OfType<HirOwnedMove>(), move => move.ArrayState is not null);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirStageMove>().Any(move => move.ArrayState is not null));
		var move = Assert.Single(block.Instructions.OfType<MirStageMove>(), candidate => candidate.ArrayState is not null);
		Assert.Same(source.ArrayState, move.ArrayState);
		var shape = Assert.IsType<HirArrayShape>(hir.StorageShapes[source.Type]);
		Assert.Equal(shape.Extent, source.ArrayState!.Extent);
		Assert.Equal(shape.Element, source.ArrayState.Element);
		var invalid = fault == "missing" ? null : source.ArrayState with { Extent = shape.Extent + 1 };
		Assert.False(HirVerifier.IsValid(hir with { Operations = hir.Operations.SetItem(source.Id.Ordinal, source with { ArrayState = invalid }) }));
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(move), move with { ArrayState = invalid }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// The symbolic graph transports the actual hole from a source owner
	/// to its destination. This internal injection does not enable partial
	/// array transfers in the production source or physical callable ABI.
	/// </summary>
	[Theory]
	[InlineData(1, false)]
	[InlineData(2, true)]
	public void ArrayStateFollowsTheTransferredOwner(int lastIndex, bool valid)
	{
		var (_, graph) = Lower("BoundArrayStateTransfer", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var moves = block.Instructions.OfType<MirStageMove>().ToArray();
		Assert.Equal(4, moves.Length);
		var partialSlot = Assert.IsType<MirIndexAddress>(Place(graph, moves[0].Source));
		var partial = Assert.IsType<MirLocalAddress>(Place(graph, partialSlot.Receiver));
		var whole = Assert.IsType<MirLocalAddress>(Place(graph, moves[1].Source));
		var lastSlot = Assert.IsType<MirIndexAddress>(Place(graph, moves[3].Source));
		var literal = Assert.IsType<MirIntegerConstant>(Value(graph, lastSlot.Index));
		block = block with
		{
			Instructions = block.Instructions.SetItem(moves[1].Source.Ordinal, whole with { Local = partial.Local })
				.SetItem(lastSlot.Index.Ordinal, literal with { Value = (ulong)lastIndex })
		};
		Assert.Equal(valid, MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// A whole-root transfer invalidates the old storage, not merely the
	/// temporary owner. Moving an old source slot again must be rejected.
	/// </summary>
	[Fact]
	public void RejectsMoveFromTransferredArrayRoot()
	{
		var (_, graph) = Lower("BoundArrayStateTransfer", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var whole = Assert.Single(block.Instructions.OfType<MirStageMove>(), move => move.ArrayState is not null);
		var source = Assert.IsType<MirLocalAddress>(Place(graph, whole.Source));
		var last = block.Instructions.OfType<MirStageMove>().Last();
		var slot = Assert.IsType<MirIndexAddress>(Place(graph, last.Source));
		var receiver = Assert.IsType<MirLocalAddress>(Place(graph, slot.Receiver));
		block = block with { Instructions = block.Instructions.SetItem(slot.Receiver.Ordinal, receiver with { Local = source.Local }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// Captured indices retain the original borrow occurrence and have a
	/// separate liveness and conflict edge. Static disjointness and shared
	/// read-only loans require no index comparison.
	/// </summary>
	[Theory]
	[InlineData("Calculate", 1)]
	[InlineData("KnownDistinct", 0)]
	[InlineData("ReadOnly", 0)]
	public void CapturedIndexLoansUseSelectedConflictSet(string name, int count)
	{
		var (hir, graph) = Lower("CapturedIndexLoans", name);
		var loans = hir.Operations.OfType<HirBorrow>().Where(borrow => borrow.CapturesIndex).ToArray();
		Assert.Equal(2, loans.Length);
		Assert.Empty(loans[0].ConflictingLoans);
		Assert.Equal(count, loans[1].ConflictingLoans.Length);
		var guards = graph.Blocks.Select(block => block.Terminator).OfType<MirIndexConflictBranch>().ToArray();
		Assert.Equal(count, guards.Length);
		Assert.Equal(2, graph.Blocks.Count(block => block.Terminator is MirLiveBranch));

		if (count == 0)
			return;

		var guard = Assert.Single(guards);
		Assert.Equal(loans[0].Id, Assert.Single(loans[1].ConflictingLoans));
		var prior = Assert.IsType<MirBorrow>(Value(graph, Assert.Single(guard.ConflictingLoans)));
		var current = Assert.IsType<MirBorrow>(graph.Blocks[guard.Disjoint.Target.Ordinal].Instructions[0]);
		Assert.Equal(guard.Place, current.Place);
		Assert.Equal(guard.ConflictingLoans.ToArray(), current.ConflictingLoans.ToArray());
		Assert.NotEqual(Assert.IsType<MirIndexAddress>(Place(graph, prior.Place)).Index,
			Assert.IsType<MirIndexAddress>(Place(graph, current.Place)).Index);
		Assert.Equal(MirTrapKind.IndexConflict, Assert.IsType<MirTrap>(graph.Blocks[guard.Conflict.Target.Ordinal].Terminator).Kind);
	}

	/// <summary>
	/// A writable loan following two live readonly loans must compare
	/// both captured indices. The readonly pair itself needs no conflict
	/// check. Removing either obligation or its capture is invalid.
	/// </summary>
	[Theory]
	[InlineData(0, false)]
	[InlineData(1, false)]
	[InlineData(0, true)]
	[InlineData(1, true)]
	public void CapturedIndexConflictSetRequiresEveryLiveLoan(int omitted, bool removeCapture)
	{
		var (hir, graph) = Lower("CapturedIndexThreeLoans", "Calculate");
		var loans = hir.Operations.OfType<HirBorrow>().Where(borrow => borrow.CapturesIndex).ToArray();
		Assert.Equal(3, loans.Length);
		Assert.Empty(loans[0].ConflictingLoans);
		Assert.Empty(loans[1].ConflictingLoans);
		Assert.Equal(loans.Take(2).Select(loan => loan.Id), loans[2].ConflictingLoans);
		var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirIndexConflictBranch>());
		Assert.Equal(2, guard.ConflictingLoans.Length);
		Assert.Equal(3, graph.Blocks.Count(block => block.Terminator is MirLiveBranch));
		var target = graph.Blocks[guard.Disjoint.Target.Ordinal];
		var current = Assert.IsType<MirBorrow>(target.Instructions[0]);
		Assert.Equal(guard.ConflictingLoans.ToArray(), current.ConflictingLoans.ToArray());
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		Assert.True(MirCleanupActivationVerifier.TryAnalyze(graph, scopes, out _));

		var changed = target with
		{
			Instructions = target.Instructions.SetItem(0,
			current with { ConflictingLoans = current.ConflictingLoans.RemoveAt(omitted) })
		};
		var invalid = graph with { Blocks = graph.Blocks.SetItem(target.Id.Ordinal, changed) };
		if (removeCapture)
		{
			var site = guard.ConflictingLoans[omitted];
			var block = invalid.Blocks[site.Block.Ordinal];
			var previous = Assert.IsType<MirBorrow>(block.Instructions[site.Ordinal]);
			var altered = block with { Instructions = block.Instructions.SetItem(site.Ordinal, previous with { CapturesIndex = false }) };
			invalid = invalid with { Blocks = invalid.Blocks.SetItem(block.Id.Ordinal, altered) };
		}

		Assert.False(MirCleanupActivationVerifier.TryAnalyze(invalid, scopes, out _));
	}

	/// <summary>
	/// Borrowed fieldless owners retain their independent logical slots.
	/// A local forwarding body supplies non-retention evidence only while
	/// its actual implementation and all closed dependencies are present.
	/// </summary>
	[Theory]
	[InlineData("CapturedOwningZeroSizedLoans", "Calculate", 1, "Observe")]
	[InlineData("CapturedOwningZeroSizedLoans", "KnownDistinct", 0, "Observe")]
	[InlineData("CapturedCallbackZeroSizedLoans", "Calculate", 1, "Increment")]
	[InlineData("CapturedCallbackZeroSizedLoans", "KnownDistinct", 0, "Increment")]
	public void OwningZeroSizedLoansRequireClosedCallEvidence(string fixture, string name, int conflicts, string missingTarget)
	{
		var (_, context) = AnalyzeProject($"OwnershipMovePaths/{fixture}.cvl");
		var effects = MirCallEffects.Analyze(context);
		var (hir, graph) = Lower(context, name, effects);
		var loans = hir.Operations.OfType<HirBorrow>().Where(borrow => borrow.CapturesIndex).ToArray();
		Assert.Equal(2, loans.Length);
		Assert.Equal(conflicts, loans[1].ConflictingLoans.Length);
		Assert.Equal(conflicts, graph.Blocks.Count(block => block.Terminator is MirIndexConflictBranch));
		Assert.Equal(2, graph.Blocks.Count(block => block.Terminator is MirLiveBranch));

		var withoutLeaf = MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != missingTarget));
		Assert.False(MirStructuralVerifier.IsValid(graph));
		Assert.False(MirStructuralVerifier.IsValid(graph, withoutLeaf));
		Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(new HirConcreteBody(hir)));
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).ToArray();
		Assert.Equal(2, calls.Length);
		foreach (var call in calls)
		{
			Assert.True(effects.ProvesNonRetainingLoanCall(call.Selection));
			Assert.False(withoutLeaf.ProvesNonRetainingLoanCall(call.Selection));
			Assert.False(effects.ProvesNonRetainingLoanCall(call.Selection with { IsNative = true }));
		}
	}

	/// <summary>
	/// Copy arrays capture indices without introducing D09 live-state guards.
	/// </summary>
	[Theory]
	[InlineData("CapturedCopyIndexLoans", "Calculate", 1)]
	[InlineData("CapturedReadOnlyAliasLoans", "Calculate", 1)]
	[InlineData("CapturedReadOnlyAliasLoans", "MultipleCopies", 1)]
	[InlineData("CapturedReadOnlyAliasLoans", "KnownDistinct", 0)]
	[InlineData("CapturedCopyIndexLoans", "KnownDistinct", 0)]
	[InlineData("CapturedCopyIndexLoans", "ReadOnly", 0)]
	[InlineData("CapturedCopyStructIndexLoans", "Calculate", 1)]
	[InlineData("CapturedCopyStructIndexLoans", "KnownDistinct", 0)]
	[InlineData("CapturedCopyStructIndexLoans", "ReadOnly", 0)]
	[InlineData("CapturedProjectedIndexLoans", "Calculate", 1)]
	[InlineData("CapturedProjectedIndexLoans", "KnownDistinct", 0)]
	[InlineData("CapturedProjectedIndexLoans", "ReadOnly", 0)]
	[InlineData("CapturedProjectedIndexLoans", "Siblings", 0)]
	[InlineData("CapturedProjectedIndexLoans", "Ancestor", 1)]
	[InlineData("CapturedProjectedIndexLoans", "NestedWhole", 1)]
	[InlineData("CapturedZeroSizedIndexLoans", "Calculate", 1)]
	[InlineData("CapturedZeroSizedIndexLoans", "KnownDistinct", 0)]
	[InlineData("CapturedZeroSizedIndexLoans", "Siblings", 0)]
	public void CopyArrayLoansNeedNoAvailabilityGuard(string fixture, string function, int conflicts)
	{
		var (hir, graph) = Lower(fixture, function);
		var loans = hir.Operations.OfType<HirBorrow>().Where(borrow => borrow.CapturesIndex).ToArray();
		Assert.Equal(2, loans.Length);
		Assert.Empty(loans[0].ConflictingLoans);
		Assert.Equal(conflicts, loans[1].ConflictingLoans.Length);
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirLiveBranch>());
		Assert.Equal(conflicts, graph.Blocks.Select(block => block.Terminator).OfType<MirIndexConflictBranch>().Count());
		if (conflicts == 0)
			return;

		var target = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirBorrow>()
			.Any(borrow => !borrow.ConflictingLoans.IsEmpty));
		var loan = Assert.Single(target.Instructions.OfType<MirBorrow>());
		var changed = target with { Instructions = target.Instructions.SetItem(target.Instructions.IndexOf(loan), loan with { ConflictingLoans = [] }) };
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		Assert.False(MirCleanupActivationVerifier.TryAnalyze(graph with { Blocks = graph.Blocks.SetItem(target.Id.Ordinal, changed) }, scopes, out _));
	}

	/// <summary>
	/// A graph may not remove the selected comparison or substitute an
	/// unrelated captured value for the earlier loan.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RejectsMalformedCapturedIndexConflict(bool substituteIndex)
	{
		var (_, graph) = Lower("CapturedIndexLoans", "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirIndexConflictBranch);
		var guard = Assert.IsType<MirIndexConflictBranch>(block.Terminator);
		var place = Assert.IsType<MirIndexAddress>(Place(graph, guard.Place));
		block = block with
		{
			Terminator = guard with { ConflictingLoans = substituteIndex ? [place.Index] : [] }
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// Every unused owning callable result is consumed by one explicit
	/// temporary destruction operation, not by an implicit scalar discard.
	/// </summary>
	[Fact]
	public void DiscardedCallOwnersHaveExplicitCleanup()
	{
		var (_, graph) = Lower("DiscardedCallOwners", "main");
		var discards = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirDiscardOwner>().ToArray();
		Assert.Equal(3, discards.Length);
		Assert.Equal(3, discards.Select(discard => discard.Value).Distinct().Count());
		foreach (var discard in discards)
		{
			Assert.IsType<MirInvoke>(Value(graph, discard.Value));
		}
	}

	/// <summary>
	/// Early and normal returns discharge the storage actually activated
	/// on their own path, not the entire lexical declaration list.
	/// </summary>
	[Fact]
	public void ExitCleanupContainsOnlyActivatedStorage()
	{
		var (hir, graph) = Lower("BoundExitStorageCleanup", "Calculate");
		var declarations = hir.Operations.OfType<HirDeclaration>().Select(declaration => declaration.Local).ToArray();
		Assert.Equal(3, declarations.Length);
		var returns = graph.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(2, returns.Length);
		var plans = returns.Select(block => graph.ExitCleanup[new MirExitSite(block.Id, null)]
			.Select(cleanup => cleanup.Local).ToArray()).ToArray();
		Assert.Contains(plans, plan => plan.SequenceEqual(new[] { declarations[1], declarations[0] }));
		Assert.Contains(plans, plan => plan.SequenceEqual(new[] { declarations[2], declarations[0] }));
	}

	/// <summary>
	/// An immutable exit plan cannot omit, duplicate, reorder or
	/// substitute a local that was not activated on that path.
	/// </summary>
	[Theory]
	[InlineData("missing")]
	[InlineData("duplicate")]
	[InlineData("reverse")]
	[InlineData("inactive")]
	[InlineData("backing")]
	public void RejectsMalformedExitCleanup(string fault)
	{
		var (hir, graph) = Lower("BoundExitStorageCleanup", "Calculate");
		var declarations = hir.Operations.OfType<HirDeclaration>().Select(declaration => declaration.Local).ToArray();
		Assert.Equal(3, declarations.Length);
		var early = Assert.Single(graph.ExitCleanup, pair => pair.Value.Any(cleanup => cleanup.Local == declarations[1]));
		var later = declarations[2];
		var plan = fault switch
		{
			"missing" => early.Value.RemoveAt(0),
			"duplicate" => early.Value.Add(early.Value[0]),
			"reverse" => early.Value.Reverse().ToImmutableArray(),
			"inactive" => early.Value.SetItem(0, new MirLocalCleanup(later, false)),
			"backing" => early.Value.SetItem(0, early.Value[0] with { ReleasesBacking = true }),
			_ => throw new ArgumentOutOfRangeException(nameof(fault))
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { ExitCleanup = graph.ExitCleanup.SetItem(early.Key, plan) }));
		Assert.False(MirStructuralVerifier.IsValid(graph with { ExitCleanup = graph.ExitCleanup.Remove(early.Key) }));
	}

	/// <summary>
	/// Nested owners preserve logical field order and exact selected
	/// destructors. Every invocation is inside a whole-live guard.
	/// </summary>
	[Fact]
	public void DropRecipePreservesNestedDeclarationOrder()
	{
		var (_, graph) = Lower("BoundNestedOwnedFields", "ReturnNested");
		var local = Assert.Single(graph.Locals);
		var recipe = graph.DropRecipes[local.Type];
		Assert.Equal(MirDropStepKind.GuardAvailable, recipe[0].Kind);
		Assert.Equal(new int?[] { 0, 0, 1, 1 }, recipe.Where(step => step.Kind == MirDropStepKind.SelectField).Select(step => step.Slot));
		var calls = recipe.Where(step => step.Kind == MirDropStepKind.InvokeDestructor).ToArray();
		Assert.Equal(3, calls.Length);
		foreach (var call in calls)
		{
			Assert.Equal(MirDropStepKind.GuardWholeLive, recipe[call.Parent].Kind);
			Assert.Equal(Assert.IsType<HirStructShape>(graph.StorageShapes[call.Type]).Destructor, call.Callable);
		}
		Assert.Equal(MirDropStepKind.Discharge, recipe[^1].Kind);
	}

	/// <summary>
	/// An array recipe iterates logical slots in reverse; a tagged value
	/// reads its active variant only under an availability guard.
	/// </summary>
	[Theory]
	[InlineData("BoundDynamicOwnedArray", "Calculate", true)]
	[InlineData("BoundOwnedTagged", "CalculateUnion", false)]
	[InlineData("BoundOwnedTagged", "CalculateOption", false)]
	[InlineData("BoundOwnedTagged", "CalculateResult", false)]
	public void DropRecipeGuardsAggregateProjection(string file, string function, bool array)
	{
		var projection = array ? MirDropStepKind.ReverseArraySlots : MirDropStepKind.SelectActiveVariant;
		var (_, graph) = Lower(file, function);
		var recipe = Assert.Single(graph.DropRecipes.Values, steps => steps.Any(step => step.Kind == projection));
		var selected = Assert.Single(recipe, step => step.Kind == projection);
		Assert.Equal(MirDropStepKind.GuardAvailable, recipe[selected.Parent].Kind);
		Assert.Contains(recipe, step => step.Kind == MirDropStepKind.GuardWholeLive && step.Parent == recipe.IndexOf(selected));
	}

	/// <summary>
	/// Altering a guard, selected call, or discharge invalidates the plan
	/// even when the symbolic CFG is unchanged.
	/// </summary>
	[Theory]
	[InlineData("guard")]
	[InlineData("call")]
	[InlineData("discharge")]
	public void RejectsMalformedDropRecipe(string fault)
	{
		var (_, graph) = Lower("BoundNestedOwnedFields", "ReturnNested");
		var type = Assert.Single(graph.Locals).Type;
		var recipe = graph.DropRecipes[type];
		var call = recipe.First(step => step.Kind == MirDropStepKind.InvokeDestructor);
		var invalid = fault switch
		{
			"guard" => recipe.SetItem(call.Parent, recipe[call.Parent] with { Kind = MirDropStepKind.GuardAvailable }),
			"call" => recipe.SetItem(recipe.IndexOf(call), call with { Callable = type }),
			"discharge" => recipe.RemoveAt(recipe.Length - 1),
			_ => throw new ArgumentOutOfRangeException(nameof(fault))
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { DropRecipes = graph.DropRecipes.SetItem(type, invalid) }));
	}

	/// <summary>
	/// Concrete destruction operations name the exact staged temporary or
	/// evaluated place. Old storage is never confused with the staged RHS.
	/// </summary>
	[Fact]
	public void BoundCleanupOperationsRetainExactOperands()
	{
		var (_, replacement) = Lower("BoundOwnedReplacement", "Calculate");
		foreach (var block in replacement.Blocks)
		{
			foreach (var destroy in block.Instructions.OfType<MirDestroyOld>())
			{
				Assert.All(destroy.Operations, operation =>
				{
					Assert.Equal(destroy.Destination, operation.Place);
					Assert.Null(operation.Value);
					Assert.Null(operation.Local);
				});
			}
		}

		var (_, discarded) = Lower("DiscardedCallOwners", "main");
		foreach (var discard in discarded.Blocks.SelectMany(block => block.Instructions.OfType<MirDiscardOwner>()))
		{
			Assert.NotEmpty(discard.Operations);
			Assert.All(discard.Operations, operation => Assert.Equal(discard.Value, operation.Value));
		}
	}

	/// <summary>
	/// The elaborated edge program is independently checked against the
	/// active lexical owners even when the symbolic exit table is intact.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RejectsAlteredElaboratedReturn(bool substituteOwner)
	{
		var (_, graph) = Lower("BoundExitStorageCleanup", "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Terminator is MirReturn);
		var returned = Assert.IsType<MirReturn>(block.Terminator);
		var operations = returned.CleanupOperations;
		Assert.NotEmpty(operations);
		var altered = substituteOwner
			? operations.SetItem(0, operations[0] with { Local = operations[^1].Local })
			: operations.RemoveAt(operations.Length - 1);
		block = block with { Terminator = returned with { CleanupOperations = altered } };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// Existing source replacement through a mutable reference must
	/// lower to the same checked transaction as a direct owner store.
	/// The actual evaluated target, including a rebind, owns the drop.
	/// </summary>
	[Theory]
	[InlineData("RefvarReplacement", false, false)]
	[InlineData("RefvarFieldReplacement", true, false)]
	[InlineData("RefvarRebind", false, true)]
	public void BorrowedReplacementRequiresExactLiveBacking(string fixture, bool field, bool rebound)
	{
		var (hir, graph) = Lower(fixture, "main");
		var replacement = Assert.Single(hir.Operations.OfType<HirOwnedReplace>());
		Assert.IsType<HirDereferencePlace>(hir.GetOperation(replacement.Place));
		if (rebound)
		{
			var rebind = Assert.Single(hir.Operations.OfType<HirAssignment>(), assignment => assignment.RebindsReference);
			var slot = Assert.IsType<HirLocalPlace>(hir.GetOperation(rebind.Place));
			Assert.True(hir.Locals[slot.Local.Ordinal].IsMutable);
		}
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>());
		Assert.Equal(DestinationCleanupPlan.WholeLive, begin.Cleanup);
		var dereference = Assert.IsType<MirDereferenceAddress>(Place(graph, begin.Destination));
		var ordinal = block.Instructions.IndexOf(begin);
		var destroy = Assert.IsType<MirDestroyOld>(block.Instructions[ordinal + 1]);
		Assert.Contains(destroy.Operations, operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor);
		var install = Assert.IsType<MirInstallReplacement>(block.Instructions[ordinal + 2]);
		Assert.Equal(begin.Destination, install.Destination);
		Assert.Equal(begin.Staged, install.Staged);
		Assert.Equal(begin.Destination, Assert.IsType<MirPublishReplacement>(block.Instructions[ordinal + 3]).Destination);

		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), elaborated: true);
		var state = flow.Entry();
		// These fixtures have straight-line formation and replacement.
		Assert.Equal(graph.Entry, block.Id);
		for (var index = 0; index < ordinal; index++)
		{
			Assert.True(flow.Apply(block, index, [], ref state, true));
		}

		var target = state.Origins.ExactPlace(graph, begin.Destination);
		Assert.NotNull(target);
		Assert.Equal(field ? 1 : 0, target.Projections.Length);
		var borrows = block.Instructions.OfType<MirBorrow>().ToArray();
		Assert.Equal(rebound ? 2 : 1, borrows.Length);
		Assert.Equal(MirDirectPlace.Resolve(graph, borrows[^1].Place)!.Local, target.Local);

		var noProof = state with { Origins = MirReferenceOrigins.Empty };
		Assert.False(flow.Apply(block, ordinal, [], ref noProof, true));
		var unavailable = state with { Locals = state.Locals.SetItem(target.Local, MirArrayStateFlow.Mask.Unavailable) };
		Assert.False(flow.Apply(block, ordinal, [], ref unavailable, true));
		var expired = state with
		{
			Origins = state.Origins with
			{
				Values = state.Origins.Values.SetItem(dereference.Reference,
					state.Origins.Values[dereference.Reference] with { MayBeExpired = true })
			}
		};
		Assert.False(flow.Apply(block, ordinal, [], ref expired, true));

		Assert.True(flow.Apply(block, ordinal, [], ref state, true));
		Assert.True(flow.Apply(block, ordinal + 1, [], ref state, true));
		Assert.True(flow.Apply(block, ordinal + 2, [begin.Staged], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Live, state.Locals[target.Local].At(0));
		var omitted = begin with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
		var changed = block with { Instructions = block.Instructions.SetItem(ordinal, omitted) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, changed) }, out _));
	}

	/// <summary>
	/// Constructor replacement uses the same exact live loan authority as
	/// a staged value. The constructor's opaque effects remain in force,
	/// and only successful publication restores the selected owner.
	/// </summary>
	[Theory]
	[InlineData("ReplaceLocal", false)]
	[InlineData("ReplaceField", true)]
	public void BorrowedConstructorReplacementRequiresExactLiveBacking(string name, bool field)
	{
		var (hir, graph) = Lower("BorrowedConstructorReplacement", name);
		var replacement = Assert.Single(hir.Operations.OfType<HirOwnedReplace>());
		Assert.IsType<HirDereferencePlace>(hir.GetOperation(replacement.Place));
		Assert.IsType<HirCall>(hir.GetOperation(replacement.Value));
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginConstructorReplacement>().Any());
		var begin = Assert.Single(block.Instructions.OfType<MirBeginConstructorReplacement>());
		var ordinal = block.Instructions.IndexOf(begin);
		var dereference = Assert.IsType<MirDereferenceAddress>(Place(graph, begin.Destination));
		Assert.Equal(DestinationCleanupPlan.WholeLive, begin.Cleanup);
		var destroy = Assert.IsType<MirDestroyOld>(block.Instructions[ordinal + 1]);
		Assert.Contains(destroy.Operations, operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor);
		var construct = Assert.IsType<MirConstructInto>(block.Instructions[ordinal + 2]);
		Assert.Equal(begin.Destination, construct.Destination);
		Assert.Same(begin.Selection, construct.Selection);
		Assert.Equal(begin.Arguments, construct.Arguments);
		Assert.Equal(begin.Destination, Assert.IsType<MirPublishReplacement>(block.Instructions[ordinal + 3]).Destination);

		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), elaborated: true);
		var state = flow.Entry();
		Assert.Equal(graph.Entry, block.Id);
		for (var index = 0; index < ordinal; index++)
		{
			Assert.True(flow.Apply(block, index, MirOperandUses.Consumed(block.Instructions[index]).ToArray(), ref state, true));
		}

		var target = state.Origins.ExactPlace(graph, begin.Destination);
		Assert.NotNull(target);
		Assert.Equal(field ? 1 : 0, target.Projections.Length);

		var unknown = state with { Origins = MirReferenceOrigins.Empty };
		Assert.False(flow.Apply(block, ordinal, [], ref unknown, true));
		var unavailable = state with { Locals = state.Locals.SetItem(target.Local, MirArrayStateFlow.Mask.Unavailable) };
		Assert.False(flow.Apply(block, ordinal, [], ref unavailable, true));
		var expired = state with
		{
			Origins = state.Origins with
			{
				Values = state.Origins.Values.SetItem(dereference.Reference,
					state.Origins.Values[dereference.Reference] with { MayBeExpired = true })
			}
		};
		Assert.False(flow.Apply(block, ordinal, [], ref expired, true));

		for (var index = ordinal; index <= ordinal + 3; index++)
		{
			Assert.True(flow.Apply(block, index, MirOperandUses.Consumed(block.Instructions[index]).ToArray(), ref state, true));
		}

		Assert.Equal(MirArrayStateFlow.Availability.Live, state.Locals[target.Local].At(0));
		if (field)
			Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[target.Local].At(1));

		var omitted = begin with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
		var changed = block with { Instructions = block.Instructions.SetItem(ordinal, omitted) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, changed) }, out _));
	}

	/// <summary>
	/// A safe borrow and a scalar store through its exact address do not
	/// install, move or destroy an owner. Unknown aliases remain barriers.
	/// </summary>
	[Theory]
	[InlineData("WriteArray", 2)]
	[InlineData("WriteStruct", 2)]
	public void ExactScalarLoanStorePreservesOwnerAvailability(string function, int slots)
	{
		var (_, graph) = Lower("BoundScalarOwnerLoanStores", function);
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		var borrowBlock = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirBorrow>().Any());
		var borrow = Assert.Single(borrowBlock.Instructions.OfType<MirBorrow>());
		var target = MirDirectPlace.Resolve(graph, borrow.Place)!;
		var storeBlock = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirStore>().Any());
		var store = Assert.Single(storeBlock.Instructions.OfType<MirStore>());
		var initial = MirArrayStateFlow.Snapshot.Empty;
		var mask = MirArrayStateFlow.Mask.Live.Set(1, MirArrayStateFlow.Availability.Unavailable);
		var state = initial with { Locals = initial.Locals.Add(target.Local, mask) };
		var ordinal = borrowBlock.Instructions.IndexOf(borrow);
		Assert.True(flow.Apply(borrowBlock, ordinal, [], ref state, true));
		Assert.Contains(target.Local, state.Exposed);
		Assert.True(mask.Equivalent(state.Locals[target.Local]));

		var storeOrdinal = storeBlock.Instructions.IndexOf(store);
		var place = Assert.IsType<MirFieldAddress>(Place(graph, store.Place));
		var dereference = Assert.IsType<MirDereferenceAddress>(Place(graph, place.Receiver));
		var loan = new MirValueId(borrowBlock.Id, ordinal);
		var fact = state.Origins.Values[loan];
		state = state with { Origins = state.Origins with { Values = state.Origins.Values.SetItem(dereference.Reference, fact) } };

		var unknown = state with { Origins = MirReferenceOrigins.Empty };
		Assert.True(flow.Apply(storeBlock, storeOrdinal, [], ref state, true));
		for (var slot = 0; slot < slots; slot++)
		{
			Assert.Equal(mask.At(slot), state.Locals[target.Local].At(slot));
		}

		Assert.True(flow.Apply(storeBlock, storeOrdinal, [], ref unknown, true));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, unknown.Locals[target.Local].At(0));
	}

	/// <summary>
	/// A selected destructor effect invalidates exposed local slot facts,
	/// but preserves unrelated private local state and transferred roots.
	/// Both symbolic and actual elaborated edge operations are analyzed.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void CleanupEffectsInvalidateOnlyExposedArrayFacts(bool elaborated)
	{
		var (_, graph) = Lower("BoundCleanupArrayEffects", "Calculate");
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var arrays = graph.Locals.Where(local => graph.StorageShapes.GetValueOrDefault(local.Type) is HirArrayShape).ToArray();
		Assert.Equal(2, arrays.Length);
		var edge = Assert.Single(graph.Blocks.SelectMany(block => MirControlFlow.Successors(block.Terminator)),
			candidate => candidate.CleanupOperations.Any(operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor));
		var source = Assert.Single(graph.Blocks, block => MirControlFlow.Successors(block.Terminator).Contains(edge));
		var obligations = graph.ExitCleanup[new MirExitSite(source.Id, edge.Target)];
		var flow = new MirArrayStateFlow(graph, scopes, elaborated);
		var exposed = arrays[0].Id;
		var privateOwner = arrays[1].Id;
		var initial = MirArrayStateFlow.Snapshot.Empty;
		var state = initial with
		{
			Locals = initial.Locals.Add(exposed, MirArrayStateFlow.Mask.Live).Add(privateOwner, MirArrayStateFlow.Mask.Live)
		};
		var borrowBlock = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirBorrow>().Any());
		var borrow = Assert.Single(borrowBlock.Instructions.OfType<MirBorrow>());
		Assert.True(flow.Apply(borrowBlock, borrowBlock.Instructions.IndexOf(borrow), [], ref state, true));
		Assert.Contains(exposed, state.Exposed);
		Assert.DoesNotContain(privateOwner, state.Exposed);

		// Inject a subsequently established slot fact to isolate the effect
		// transfer from the independent source-level alias checker.
		state = state with { Locals = state.Locals.SetItem(exposed, MirArrayStateFlow.Mask.Live) };
		foreach (var instructionBlock in graph.Blocks)
		{
			foreach (var instruction in instructionBlock.Instructions.Where(instruction => instruction is MirDestroyOld or MirDiscardOwner))
			{
				var effectState = state;
				Assert.True(flow.Apply(instructionBlock, instructionBlock.Instructions.IndexOf(instruction), [], ref effectState, true));
				Assert.Equal(MirArrayStateFlow.Availability.Unknown, effectState.Locals[exposed].At(0));
				Assert.Equal(MirArrayStateFlow.Availability.Live, effectState.Locals[privateOwner].At(0));
			}
		}
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDestroyOld>()));
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDiscardOwner>()));

		var after = flow.Follow(edge, state, obligations);
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, after.Locals[exposed].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Live, after.Locals[privateOwner].At(0));
		state = state with { Locals = state.Locals.SetItem(exposed, MirArrayStateFlow.Mask.Moved) };
		Assert.True(flow.Follow(edge, state, obligations).Locals[exposed].RootMoved);
	}

	/// <summary>
	/// Logical nested field slots retain distinct declaration identities.
	/// Moving a partial root into another owner transports its unavailable
	/// child, and moving a different sibling remains legal.
	/// </summary>
	[Theory]
	[InlineData(0, false)]
	[InlineData(1, true)]
	public void NestedFieldStateFollowsTransferredOwner(int lastField, bool valid)
	{
		var (_, graph) = Lower("BoundNestedOwnerStateTransfer", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var moves = block.Instructions.OfType<MirStageMove>().ToArray();
		Assert.Equal(4, moves.Length);
		var removed = Assert.IsType<MirFieldAddress>(Place(graph, moves[0].Source));
		var removedParent = Assert.IsType<MirFieldAddress>(Place(graph, removed.Receiver));
		var partial = Assert.IsType<MirLocalAddress>(Place(graph, removedParent.Receiver));
		var whole = Assert.IsType<MirLocalAddress>(Place(graph, moves[1].Source));
		var last = Assert.IsType<MirFieldAddress>(Place(graph, moves[3].Source));
		var plan = OwnershipStructStatePlan.Create(whole.Type, graph.StorageShapes);
		Assert.Equal(new[] { -1, 0, 0, -1 }, plan.Select(slot => slot.Parent).ToArray());
		Assert.Equal(new[] { 0, 0, 1, 1 }, plan.Select(slot => slot.FieldOrdinal).ToArray());
		block = block with
		{
			Instructions = block.Instructions.SetItem(moves[1].Source.Ordinal, whole with { Local = partial.Local })
				.SetItem(moves[3].Source.Ordinal, last with { FieldOrdinal = lastField })
		};
		Assert.Equal(valid, MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// A local field mask can be partial. Erasing it at a boundary
	/// without field-state transport requires a complete live value,
	/// not just a live root or a possible live child.
	/// </summary>
	[Theory]
	[InlineData("full", true)]
	[InlineData("partial", false)]
	[InlineData("unknown", false)]
	[InlineData("moved", false)]
	public void WholeStructBoundaryRequiresCompleteFieldState(string scenario, bool expected)
	{
		var (_, graph) = Lower("BoundNestedOwnerStateTransfer", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var move = Assert.Single(block.Instructions.OfType<MirStageMove>(), candidate =>
			OwnershipStructStatePlan.Create(candidate.Type, graph.StorageShapes).Length > 0);
		var value = new MirValueId(block.Id, block.Instructions.IndexOf(move));
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		var state = scenario switch
		{
			"full" => MirArrayStateFlow.Mask.Live,
			"partial" => MirArrayStateFlow.Mask.Live.Set(1, MirArrayStateFlow.Availability.Unavailable),
			"moved" => MirArrayStateFlow.Mask.Moved,
			_ => MirArrayStateFlow.Mask.Unknown
		};
		var values = MirArrayStateFlow.Snapshot.Empty.Values.Add(value, state);
		Assert.Equal(expected, flow.CanTransportWholeStruct(value, values));
		Assert.False(flow.CanTransportWholeStruct(value, MirArrayStateFlow.Snapshot.Empty.Values));
	}

	/// <summary>
	/// The mixed finite struct plan is identical before and after HIR
	/// freezing. Detached metadata does not occupy a lifetime bit;
	/// the tagged value is one opaque child, not one bit per variant.
	/// </summary>
	[Fact]
	public void MixedOwnerPlanRetainsExactBindingAndFrozenSlots()
	{
		var (_, context) = AnalyzeProject("MirEmission/MixedCompositeOwnerTransport.cvl", true);
		var (_, graph) = Lower(context, "main");
		var owner = Assert.Single(context.StructTypes.Values, type => type.Name == "Envelope");
		var plan = OwnershipStructStatePlan.Create(owner.Identity, graph.StorageShapes);
		Assert.Equal(new[] { 1, 2 }, plan.Select(slot => slot.FieldOrdinal));
		Assert.All(plan, slot => Assert.Equal(-1, slot.Parent));
		Assert.Equal(2, OwnershipStructStatePlan.GetFieldStateCount(owner, context));
		Assert.Equal(new[] { "owner.Selected", "owner.Extra" }, OwnershipStructStatePlan.GetFieldStatePaths(owner, context, "owner"));
		Assert.IsType<HirUnionShape>(graph.StorageShapes[plan[0].Type]);
	}

	/// <summary>
	/// A nested complete array occupies one logical field slot, not
	/// a flat list of element paths. Its actual physical array mask
	/// remains separate from the symbolic complete-field evidence.
	/// </summary>
	[Fact]
	public void CompleteArrayFieldHasOneMatchingLogicalSlot()
	{
		var (_, context) = AnalyzeProject("MirEmission/CompleteArrayFieldTransport.cvl", true);
		var (_, graph) = Lower(context, "main");
		var owner = Assert.Single(context.StructTypes.Values, type => type.Name == "Container");
		var slots = OwnershipStructStatePlan.Create(owner.Identity, graph.StorageShapes);
		Assert.Equal(new[] { 0, 1 }, slots.Select(slot => slot.FieldOrdinal));
		Assert.All(slots, slot => Assert.Equal(-1, slot.Parent));
		Assert.IsType<HirArrayShape>(graph.StorageShapes[slots[0].Type]);
		Assert.Equal(2, OwnershipStructStatePlan.GetFieldStateCount(owner, context));
		Assert.Equal(new[] { "owner.Items", "owner.Tail" }, OwnershipStructStatePlan.GetFieldStatePaths(owner, context, "owner"));
	}

	/// <summary>
	/// Independent array masks cannot be hidden by an otherwise complete
	/// containing struct. Drive the actual formation instruction with
	/// both available and unavailable inner slot states.
	/// </summary>
	[Theory]
	[InlineData("full", true)]
	[InlineData("hole", false)]
	[InlineData("unknown", false)]
	[InlineData("moved", false)]
	public void CompleteArrayFieldRequiresAnExhaustiveIncomingMask(string scenario, bool expected)
	{
		var (_, context) = AnalyzeProject("MirEmission/CompleteArrayFieldTransport.cvl", true);
		var (_, graph) = Lower(context, "main");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirStructValue>()
			.Any(value => value.Fields.Any(field => Value(graph, field.Value) is MirArrayValue)));
		var formation = Assert.Single(block.Instructions.OfType<MirStructValue>(), value =>
			value.Fields.Any(field => Value(graph, field.Value) is MirArrayValue));
		var array = Assert.Single(formation.Fields, field => Value(graph, field.Value) is MirArrayValue);
		var mask = scenario switch
		{
			"full" => MirArrayStateFlow.Mask.Live,
			"hole" => MirArrayStateFlow.Mask.Live.Set(0, MirArrayStateFlow.Availability.Unavailable),
			"moved" => MirArrayStateFlow.Mask.Moved,
			_ => MirArrayStateFlow.Mask.Unknown
		};
		var operands = formation.Fields.Select(field => field.Value).ToArray();
		var values = operands.ToImmutableDictionary(value => value, _ => MirArrayStateFlow.Mask.Live).SetItem(array.Value, mask);
		var state = MirArrayStateFlow.Snapshot.Empty with { Values = values };
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		var ordinal = block.Instructions.IndexOf(formation);
		Assert.Equal(expected, flow.Apply(block, ordinal, operands, ref state, true));
		if (expected)
		{
			var result = new MirValueId(block.Id, ordinal);
			Assert.True(flow.CanTransportWholeStruct(result, state.Values));
			Assert.All(operands, operand => Assert.False(state.Values.ContainsKey(operand)));
		}
	}

	/// <summary>
	/// An exhaustive array payload can erase its own direct ABI mask.
	/// Test sparse defaults against explicit concrete slot enumeration,
	/// including malformed abstract states and very large extents.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(4)]
	public void CompleteArrayPayloadRequiresEveryLogicalSlot(int extent)
	{
		foreach (var baseline in Enum.GetValues<MirArrayStateFlow.Availability>())
		{
			for (var bits = 0; bits < (1 << extent); bits++)
			{
				var mask = MirArrayStateFlow.Mask.Unknown with { Default = baseline };
				var expected = true;
				for (var slot = 0; slot < extent; slot++)
				{
					var available = (bits & (1 << slot)) != 0;
					mask = mask.Set(slot, available ? MirArrayStateFlow.Availability.Live : MirArrayStateFlow.Availability.Unavailable);
					expected &= available;
				}

				Assert.Equal(expected, MirArrayStateFlow.IsFullyLive(mask, extent));
				Assert.False(MirArrayStateFlow.IsFullyLive(mask with { RootConditionallyMoved = true }, extent));
			}
		}

		Assert.False(MirArrayStateFlow.IsFullyLive(MirArrayStateFlow.Mask.Unknown, extent));
		Assert.False(MirArrayStateFlow.IsFullyLive(MirArrayStateFlow.Mask.Live.Set(extent, MirArrayStateFlow.Availability.Unavailable), extent));
		Assert.True(MirArrayStateFlow.IsFullyLive(MirArrayStateFlow.Mask.Live, int.MaxValue));
	}

	/// <summary>
	/// The actual aggregate formation transfer must reject a partial
	/// independent child before a one-bit outer slot hides its state.
	/// Exercise the same typed instruction for complete, unavailable,
	/// unknown and conditionally transferred alternatives.
	/// </summary>
	[Theory]
	[InlineData("complete", true)]
	[InlineData("hole", false)]
	[InlineData("unknown", false)]
	[InlineData("moved", false)]
	public void ArrayElementFormationRequiresCompleteCompositeState(string scenario, bool expected)
	{
		var (_, context) = AnalyzeProject("MirEmission/CompositeArrayOwnerTransport.cvl", true);
		var (_, graph) = Lower(context, "Make");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirArrayValue>().Any());
		var formation = Assert.Single(block.Instructions.OfType<MirArrayValue>());
		var ordinal = block.Instructions.IndexOf(formation);
		var mask = scenario switch
		{
			"complete" => MirArrayStateFlow.Mask.Live,
			"hole" => MirArrayStateFlow.Mask.Live.Set(0, MirArrayStateFlow.Availability.Unavailable),
			"moved" => MirArrayStateFlow.Mask.Live with { RootConditionallyMoved = true },
			_ => MirArrayStateFlow.Mask.Unknown
		};
		var values = formation.Elements.ToImmutableDictionary(value => value, _ => MirArrayStateFlow.Mask.Live)
			.SetItem(formation.Elements[1], mask);
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		var state = MirArrayStateFlow.Snapshot.Empty with { Values = values };
		Assert.Equal(expected, flow.Apply(block, ordinal, formation.Elements, ref state, true));
		if (expected)
		{
			var formed = state.Values[new MirValueId(block.Id, ordinal)];
			Assert.True(MirArrayStateFlow.IsFullyLive(formed, formation.Elements.Length));
			Assert.All(formation.Elements, operand => Assert.False(state.Values.ContainsKey(operand)));
		}
	}

	/// <summary>
	/// An active union array payload does not have a separate partial
	/// array ABI. Even when its outer union is live, a missing inner
	/// slot must reject formation rather than invent an all-live array.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void TaggedArrayPayloadRejectsLostInnerState(bool complete)
	{
		var (_, context) = AnalyzeProject("MirEmission/WholeTaggedArrayPayload.cvl", true);
		var (_, graph) = Lower(context, "main");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirTaggedValue>()
			.Any(tagged => tagged.Payload is { } payload && Value(graph, payload) is MirArrayValue));
		var taggedValues = block.Instructions.OfType<MirTaggedValue>()
			.Where(candidate => candidate.Payload is { } payload && Value(graph, payload) is MirArrayValue).ToArray();
		Assert.Equal(2, taggedValues.Length);
		var tagged = taggedValues[0];
		var value = tagged.Payload!.Value;
		var mask = complete ? MirArrayStateFlow.Mask.Live
			: MirArrayStateFlow.Mask.Live.Set(0, MirArrayStateFlow.Availability.Unavailable);
		var state = MirArrayStateFlow.Snapshot.Empty with { Values = MirArrayStateFlow.Snapshot.Empty.Values.Add(value, mask) };
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		Assert.Equal(complete, flow.Apply(block, block.Instructions.IndexOf(tagged), [value], ref state, true));
	}

	/// <summary>
	/// A second move from the old root cannot consume a different
	/// resource identity after the whole owner has been transferred.
	/// </summary>
	[Fact]
	public void RejectsNestedFieldMoveFromTransferredRoot()
	{
		var (_, graph) = Lower("BoundNestedOwnerStateTransfer", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var moves = block.Instructions.OfType<MirStageMove>().ToArray();
		var whole = Assert.IsType<MirLocalAddress>(Place(graph, moves[1].Source));
		var last = Assert.IsType<MirFieldAddress>(Place(graph, moves[3].Source));
		var parent = Assert.IsType<MirFieldAddress>(Place(graph, last.Receiver));
		var receiver = Assert.IsType<MirLocalAddress>(Place(graph, parent.Receiver));
		block = block with { Instructions = block.Instructions.SetItem(parent.Receiver.Ordinal, receiver with { Local = whole.Local }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// Bare finite structs start with no live child. Installing a
	/// field activates only its own projection and conditional replacement
	/// must retain the old-value obligation on the initialized path.
	/// </summary>
	[Theory]
	[InlineData("Partial", 1)]
	[InlineData("Conditional", 2)]
	[InlineData("Nested", 1)]
	[InlineData("Siblings", 2)]
	public void BareStructRetainsIndependentChildObligations(string function, int replacements)
	{
		var (hir, graph) = Lower("BoundPartialStructInitialization", function);
		var declaration = Assert.Single(hir.Operations.OfType<HirDeclaration>());
		Assert.Null(declaration.Initializer);
		Assert.Contains(declaration.Local, hir.Root.OwnedCleanup);
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStorageBegin>(),
			begin => begin.Local == declaration.Local);
		Assert.DoesNotContain(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInitialize>(),
			initialize => initialize.Local == declaration.Local);
		var type = hir.Locals[declaration.Local.Ordinal].Type;
		var fields = OwnershipStructStatePlan.Create(type, graph.StorageShapes);
		Assert.False(fields.IsEmpty);
		Assert.Contains(graph.DropRecipes[type], step => step.Kind == MirDropStepKind.SelectField);
		var begins = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirBeginReplacement>()
			.Select(begin => (Block: block, Begin: begin))).ToArray();
		Assert.Equal(replacements, begins.Length);
		Assert.Equal(DestinationCleanupPlan.None, begins[0].Begin.Cleanup);
		if (function == "Siblings")
			Assert.All(begins, entry => Assert.Equal(DestinationCleanupPlan.None, entry.Begin.Cleanup));

		if (function != "Conditional")
			return;

		var (block, replacement) = begins[1];
		Assert.Equal(DestinationCleanupPlan.ConditionalProjectionAware, replacement.Cleanup);
		var omitted = replacement with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
		var changed = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(replacement), omitted) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, changed) }, out _));
	}

	/// <summary>
	/// Repeated stores retain runtime cleanup across the backedge; the
	/// disjoint sibling remains unavailable after the loop.
	/// </summary>
	[Fact]
	public void RepeatedStructActivationRetainsConditionalCleanup()
	{
		var (_, graph) = Lower("BoundPartialStructInitialization", "Repeated");
		var begins = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>().ToArray();
		Assert.Equal(3, begins.Length);
		Assert.Equal(2, begins.Count(begin => begin.Cleanup == DestinationCleanupPlan.ConditionalProjectionAware));
		Assert.Single(begins, begin => begin.Cleanup == DestinationCleanupPlan.None);
	}

	/// <summary>
	/// Moving a fully initialized owner from independently installed
	/// fields transfers its obligations and leaves the old root vacant.
	/// </summary>
	[Fact]
	public void InitializedStructTransferClearsOldFieldObligations()
	{
		var (_, graph) = Lower("BoundPartialStructInitialization", "TransferAndRestore");
		var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		Assert.Single(instructions.OfType<MirStageMove>());
		var begins = instructions.OfType<MirBeginReplacement>().ToArray();
		Assert.Equal(4, begins.Length);
		Assert.Equal(3, begins.Count(begin => begin.Cleanup == DestinationCleanupPlan.None));
		Assert.Single(begins, begin => begin.Cleanup == DestinationCleanupPlan.WholeLive);
	}

	/// <summary>
	/// A partial old destination retains at least one live child. Changing
	/// its selected plan to no cleanup cannot pass symbolic verification.
	/// </summary>
	[Theory]
	[InlineData("ReplaceRoot")]
	[InlineData("ReplaceField")]
	public void RejectsMissingPartialStructReplacementCleanup(string function)
	{
		var (_, graph) = Lower("BoundNestedOwnerReplacement", function);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>());
		Assert.Equal(DestinationCleanupPlan.ProjectionAware, begin.Cleanup);
		var altered = begin with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(begin), altered) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }, out _));
	}

	/// <summary>
	/// A fresh value instruction does not authorize consuming the same
	/// local owner again after its first transfer.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	public void RejectsRepeatedWholeResourceTransfer(int moveIndex)
	{
		var (_, graph) = Lower("BoundOwnedTransfer", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var moves = block.Instructions.OfType<MirStageMove>().ToArray();
		Assert.Equal(3, moves.Length);
		var source = Assert.IsType<MirLocalAddress>(Place(graph, moves[0].Source));
		var repeated = Assert.IsType<MirLocalAddress>(Place(graph, moves[moveIndex].Source));
		block = block with
		{
			Instructions = block.Instructions.SetItem(moves[moveIndex].Source.Ordinal, repeated with { Local = source.Local, IsWritable = source.IsWritable })
		};
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }, out _));
	}

	/// <summary>
	/// An owning result is staged before cleanup. Its logical slot mask
	/// is suspended independently of the action's ordinary value domain,
	/// then restored exactly once by the selected continuation.
	/// </summary>
	[Fact]
	public void StagedArrayReturnSurvivesCleanupInvocation()
	{
		var (_, graph) = Lower("BoundStagedArrayReturn", "Make", prepareExecution: true);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirEnterCleanup { Staged: not null });
		var enter = Assert.IsType<MirEnterCleanup>(block.Terminator);
		var staged = enter.Staged!.Value;
		var move = Assert.IsType<MirStageMove>(Value(graph, staged));
		Assert.NotNull(graph.Signature.ReturnArrayState);
		Assert.Equal(graph.Signature.ReturnArrayState, move.ArrayState);
		var continuation = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirCleanupValue>().Any());
		var resumed = Assert.Single(continuation.Instructions.OfType<MirCleanupValue>());
		Assert.Equal(block.Id, resumed.Invocation);
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), true);
		var mask = MirArrayStateFlow.Mask.Live.Set(1, MirArrayStateFlow.Availability.Unavailable);
		var initial = MirArrayStateFlow.Snapshot.Empty;
		var state = initial with { Values = initial.Values.Add(staged, mask) };
		state = flow.Suspend(block.Id, staged, state);
		Assert.DoesNotContain(staged, state.Values.Keys);
		Assert.Same(mask, state.Suspended[block.Id]);
		var ordinal = continuation.Instructions.IndexOf(resumed);
		Assert.True(flow.Apply(continuation, ordinal, [], ref state, true));
		Assert.Empty(state.Suspended);
		Assert.Same(mask, state.Values[new MirValueId(continuation.Id, ordinal)]);
		Assert.False(flow.Apply(continuation, ordinal, [], ref state, true));
	}

	/// <summary>
	/// The direct array ABI carries a logical mask on both sides of an
	/// ordinary invocation, including an incoming partially live owner.
	/// The signature is independent of the caller's current slot facts.
	/// </summary>
	[Fact]
	public void DirectArrayCallsRetainStateContracts()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/DirectArrayOwnershipTransport.cvl", prepareExecution: true);
		var (hir, graph) = Lower(context, "RoundTrip");
		var state = Assert.Single(graph.Signature.Parameters).ArrayState;
		Assert.NotNull(state);
		Assert.Equal(state, graph.Signature.ReturnArrayState);
		Assert.Equal(hir.Signature.ReturnArrayState, graph.Signature.ReturnArrayState);
		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Equal(state, Assert.IsType<MirStageMove>(Value(graph, returned.Value!.Value)).ArrayState);

		var (_, caller) = Lower(context, "main");
		var calls = caller.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>())
			.Where(call => call.Selection.Signature.Callable.Equals(graph.Signature.Callable)).ToArray();
		Assert.Equal(2, calls.Length);
		foreach (var call in calls)
		{
			Assert.Equal(state, call.Selection.Signature.ReturnArrayState);
			Assert.Equal(state, Assert.Single(call.Selection.Signature.Parameters).ArrayState);
			Assert.Equal(state, Assert.IsType<MirStageMove>(Value(caller, Assert.Single(call.Arguments))).ArrayState);
		}
	}

	/// <summary>
	/// The array result join transfers each incoming mask with its value.
	/// Common live slots survive the analysis join; different holes do not
	/// become definitely initialized.
	/// </summary>
	[Theory]
	[InlineData("SelectConditionalArray")]
	[InlineData("InitializeConditionalArray")]
	[InlineData("ReplaceConditionalArray")]
	[InlineData("PassConditionalArray")]
	public void ConditionalArrayResultsPreserveTransport(string name)
	{
		var (hir, graph) = Lower("BoundConditionalArrayResults", name);
		var conditional = Assert.Single(hir.Operations.OfType<HirConditional>());
		var first = Assert.IsType<HirCall>(hir.GetOperation(conditional.Then));
		var second = Assert.IsType<HirCall>(hir.GetOperation(conditional.Else));
		var plan = Assert.IsType<OwnershipArrayStatePlan>(first.Signature.ReturnArrayState);
		Assert.Equal(plan, second.Signature.ReturnArrayState);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var then = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var otherwise = graph.Blocks[branch.WhenFalse.Target.Ordinal];
		var thenEdge = Assert.IsType<MirGoto>(then.Terminator).Edge;
		var elseEdge = Assert.IsType<MirGoto>(otherwise.Terminator).Edge;
		Assert.Equal(thenEdge.Target, elseEdge.Target);
		var thenValue = Assert.Single(thenEdge.Arguments);
		var elseValue = Assert.Single(elseEdge.Arguments);
		Assert.Equal(plan, Assert.IsType<MirInvoke>(Value(graph, thenValue)).Selection.Signature.ReturnArrayState);
		Assert.Equal(plan, Assert.IsType<MirInvoke>(Value(graph, elseValue)).Selection.Signature.ReturnArrayState);
		var join = graph.Blocks[thenEdge.Target.Ordinal];
		Assert.Equal(plan.Type, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);
		var parameter = new MirValueId(join.Id, 0);

		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id), true);
		var left = MirArrayStateFlow.Mask.Live.Set(0, MirArrayStateFlow.Availability.Unavailable);
		var right = MirArrayStateFlow.Mask.Live.Set(1, MirArrayStateFlow.Availability.Unavailable);
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var leftState = flow.Follow(thenEdge, empty with { Values = empty.Values.Add(thenValue, left) }, []);
		var rightState = flow.Follow(elseEdge, empty with { Values = empty.Values.Add(elseValue, right) }, []);
		Assert.Same(left, leftState.Values[parameter]);
		Assert.Same(right, rightState.Values[parameter]);
		Assert.False(leftState.Values.ContainsKey(thenValue));
		Assert.False(rightState.Values.ContainsKey(elseValue));
		var merged = leftState.Join(rightState).Values[parameter];
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, merged.At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, merged.At(1));
		Assert.Equal(MirArrayStateFlow.Availability.Live, merged.At(2));

		switch (name)
		{
			case "SelectConditionalArray":
				Assert.Equal(plan, graph.Signature.ReturnArrayState);
				Assert.Equal(parameter, Assert.IsType<MirReturn>(join.Terminator).Value);
				break;

			case "InitializeConditionalArray":
				Assert.Equal(parameter, Assert.Single(join.Instructions.OfType<MirInitialize>()).Value);
				break;

			case "ReplaceConditionalArray":
				Assert.Equal(parameter, Assert.Single(join.Instructions.OfType<MirBeginReplacement>()).Staged);
				break;

			case "PassConditionalArray":
				Assert.Equal(parameter, Assert.Single(Assert.Single(join.Instructions.OfType<MirInvoke>()).Arguments));
				break;
		}
	}

	/// <summary>
	/// Direct array alternatives stage each distinct mask before the join.
	/// A forged later move of either possible source must fail verification.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ConditionalArrayMovesRetainRootAvailability(bool firstSource)
	{
		var (hir, graph) = Lower("BoundConditionalArrayMoves", "ChooseConditionalArray");
		var conditional = Assert.Single(hir.Operations.OfType<HirConditional>());
		var first = Assert.IsType<HirOwnedMove>(hir.GetOperation(conditional.Then));
		var second = Assert.IsType<HirOwnedMove>(hir.GetOperation(conditional.Else));
		Assert.NotNull(first.ArrayState);
		Assert.Equal(first.ArrayState, second.ArrayState);

		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var then = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var otherwise = graph.Blocks[branch.WhenFalse.Target.Ordinal];
		var thenMove = Assert.Single(then.Instructions.OfType<MirStageMove>());
		var elseMove = Assert.Single(otherwise.Instructions.OfType<MirStageMove>());
		Assert.Equal(first.ArrayState, thenMove.ArrayState);
		Assert.Equal(second.ArrayState, elseMove.ArrayState);
		var thenEdge = Assert.IsType<MirGoto>(then.Terminator).Edge;
		var elseEdge = Assert.IsType<MirGoto>(otherwise.Terminator).Edge;
		Assert.Equal(thenEdge.Target, elseEdge.Target);
		Assert.Same(thenMove, Value(graph, Assert.Single(thenEdge.Arguments)));
		Assert.Same(elseMove, Value(graph, Assert.Single(elseEdge.Arguments)));
		var join = graph.Blocks[thenEdge.Target.Ordinal];
		var parameter = new MirValueId(join.Id, 0);
		Assert.Equal(first.Type, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);
		Assert.Equal(parameter, Assert.Single(join.Instructions.OfType<MirInitialize>()).Value);

		var subsequent = Assert.Single(join.Instructions.OfType<MirStageMove>());
		var source = Assert.IsType<MirLocalAddress>(Place(graph, subsequent.Source));
		var moved = Assert.IsType<MirLocalAddress>(Place(graph, (firstSource ? thenMove : elseMove).Source));
		Assert.NotEqual(source.Local, moved.Local);
		join = join with
		{
			Instructions = join.Instructions.SetItem(subsequent.Source.Ordinal, source with { Local = moved.Local, IsWritable = moved.IsWritable })
		};
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(join.Id.Ordinal, join) }, out _));
	}

	/// <summary>
	/// Fresh tagged owners have exactly one consumption on either edge:
	/// transfer the active payload or whole Option, or discard the absent
	/// or failed temporary before evaluating its replacement.
	/// </summary>
	[Theory]
	[InlineData("ExtractOwner", false, false)]
	[InlineData("PreserveOwner", false, true)]
	[InlineData("WrapOwner", false, true)]
	[InlineData("RecoverOwner", true, false)]
	public void FreshTaggedFallbackConsumesSelectedOwner(string name, bool isResult, bool preservesOption)
	{
		var (hir, graph) = Lower("BoundOwnedFallback", name);
		MirValueId operand;
		MirEdge present;
		MirEdge absent;
		if (isResult)
		{
			Assert.Single(hir.Operations.OfType<HirCatchValue>());
			var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
			operand = branch.Result;
			present = branch.Ok;
			absent = branch.Err;
		}
		else
		{
			Assert.Single(hir.Operations.OfType<HirCoalesce>());
			var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
			operand = branch.Option;
			present = branch.Some;
			absent = branch.None;
		}

		Assert.IsType<MirInvoke>(Value(graph, operand));
		var success = graph.Blocks[present.Target.Ordinal];
		var failure = graph.Blocks[absent.Target.Ordinal];
		var successEdge = Assert.IsType<MirGoto>(success.Terminator).Edge;
		var failureEdge = Assert.IsType<MirGoto>(failure.Terminator).Edge;
		var selected = Assert.Single(successEdge.Arguments);
		if (preservesOption)
			Assert.Equal(operand, selected);
		else if (isResult)
			Assert.Equal(operand, Assert.IsType<MirResultPayload>(Value(graph, selected)).Result);
		else
			Assert.Equal(operand, Assert.IsType<MirOptionPayload>(Value(graph, selected)).Option);

		Assert.Empty(success.Instructions.OfType<MirInvoke>());
		var discarded = Assert.Single(failure.Instructions.OfType<MirDiscardOwner>());
		var fallback = Assert.Single(failure.Instructions.OfType<MirInvoke>());
		Assert.Equal(operand, discarded.Value);
		Assert.True(failure.Instructions.IndexOf(discarded) < failure.Instructions.IndexOf(fallback));
		Assert.Equal(successEdge.Target, failureEdge.Target);
		var join = graph.Blocks[successEdge.Target.Ordinal];
		var parameter = Assert.IsType<MirBlockParameter>(join.Instructions[0]);
		Assert.True(MirTypeContracts.IsOwned(parameter.Type, graph.StorageShapes));

		// Discarding a live owner must not be silently replaced with a
		// second consumption of the later fallback.
		var invalid = discarded with { Value = new MirValueId(failure.Id, failure.Instructions.IndexOf(fallback)) };
		failure = failure with { Instructions = failure.Instructions.SetItem(failure.Instructions.IndexOf(discarded), invalid) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(failure.Id.Ordinal, failure) }, out _));
	}

	/// <summary>
	/// P03 keeps raw owning Result values intact. Only the checked
	/// discard branches, releasing its successful owner before the
	/// next statement and dispatching the actual Err on failure.
	/// </summary>
	[Fact]
	public void CheckedDiscardAndRawResultRetainSeparateOwnership()
	{
		var (hir, graph) = Lower("BoundCheckedOwnerDiscard", "RunCheckedOwner", prepareExecution: true);
		var steps = hir.Operations.OfType<HirTryStep>().ToArray();
		Assert.Equal(3, steps.Length);
		Assert.NotNull(steps[0].Local);
		Assert.NotNull(steps[1].Local);
		Assert.Null(steps[2].Local);
		Assert.Null(steps[2].Place);

		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var invocation = Assert.IsType<MirInvoke>(Value(graph, branch.Result));
		var rawCalls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>())
			.Where(call => call.Selection.Signature.Callable.Equals(invocation.Selection.Signature.Callable) && !ReferenceEquals(call, invocation)).ToArray();
		Assert.Equal(2, rawCalls.Length);
		foreach (var call in rawCalls)
		{
			var source = Assert.Single(graph.Blocks, block => block.Instructions.Contains(call));
			var id = new MirValueId(source.Id, source.Instructions.IndexOf(call));
			Assert.Single(source.Instructions.OfType<MirInitialize>(), initialize => initialize.Value == id);
		}

		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var discarded = Assert.Single(ok.Instructions.OfType<MirDiscardOwner>());
		Assert.Equal(branch.Result, discarded.Value);
		Assert.Equal(branch.Result, Assert.Single(err.Instructions.OfType<MirResultPayload>()).Result);
		Assert.Empty(err.Instructions.OfType<MirDiscardOwner>());

		// A missing discard would leave the temporary owner live beyond
		// the full-expression boundary, including at function exit.
		ok = ok with { Instructions = ok.Instructions.RemoveAt(ok.Instructions.IndexOf(discarded)) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(ok.Id.Ordinal, ok) }, out _));
	}

	/// <summary>
	/// A checked success transfers the active owner into new storage or a
	/// captured replacement destination. Err does not install a value or
	/// begin replacement, so a previous destination owner remains live.
	/// </summary>
	[Theory]
	[InlineData("RunCheckedDeclaration", false)]
	[InlineData("RunCheckedReplacement", true)]
	public void CheckedSuccessTransfersWholeOwner(string name, bool replacement)
	{
		var (hir, graph) = Lower("BoundCheckedOwnerTransfer", name, prepareExecution: true);
		var step = Assert.Single(hir.Operations.OfType<HirTryStep>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		Assert.IsType<MirInvoke>(Value(graph, branch.Result));
		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var payload = Assert.Single(ok.Instructions.OfType<MirResultPayload>());
		var error = Assert.Single(err.Instructions.OfType<MirResultPayload>());
		Assert.Equal(branch.Result, payload.Result);
		Assert.Equal(branch.Result, error.Result);
		Assert.Equal(step.Selection.Shape.Ok.Ordinal, payload.VariantOrdinal);
		Assert.Equal(step.Selection.Shape.Err.Ordinal, error.VariantOrdinal);
		var value = new MirValueId(ok.Id, ok.Instructions.IndexOf(payload));
		Assert.True(MirTypeContracts.IsOwned(payload.Type, graph.StorageShapes));
		Assert.Empty(ok.Instructions.OfType<MirDiscardOwner>());
		Assert.Empty(err.Instructions.OfType<MirBeginReplacement>());

		if (replacement)
		{
			Assert.Null(step.Local);
			Assert.NotNull(step.Place);
			var begin = Assert.Single(ok.Instructions.OfType<MirBeginReplacement>());
			Assert.Equal(value, begin.Staged);
			Assert.IsType<MirLocalAddress>(Place(graph, begin.Destination));
			Assert.Equal(DestinationCleanupPlan.ConditionalProjectionAware, begin.Cleanup);
			var index = ok.Instructions.IndexOf(begin);
			Assert.Equal(begin.Destination, Assert.IsType<MirDestroyOld>(ok.Instructions[index + 1]).Destination);
			Assert.Equal(value, Assert.IsType<MirInstallReplacement>(ok.Instructions[index + 2]).Staged);
			Assert.Equal(begin.Destination, Assert.IsType<MirPublishReplacement>(ok.Instructions[index + 3]).Destination);

			var omitted = begin with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
			var invalid = ok with { Instructions = ok.Instructions.SetItem(index, omitted) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(ok.Id.Ordinal, invalid) }, out _));
		}
		else
		{
			Assert.NotNull(step.Local);
			var initialize = Assert.Single(ok.Instructions.OfType<MirInitialize>());
			Assert.Equal(step.Local!.Value, initialize.Local);
			Assert.Equal(value, initialize.Value);
			Assert.DoesNotContain(err.Instructions.OfType<MirInitialize>(), initialization => initialization.Local == initialize.Local);
		}

		var inactive = payload with { VariantOrdinal = error.VariantOrdinal };
		ok = ok with { Instructions = ok.Instructions.SetItem(value.Ordinal, inactive) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(ok.Id.Ordinal, ok) }, out _));
	}

	/// <summary>
	/// Err remains an owned value while the success-region defer runs.
	/// Its continuation forwards the actual error to a handler local
	/// that participates in lexical destruction before finally.
	/// </summary>
	[Fact]
	public void CheckedErrorOwnerSurvivesCleanupAndBindsHandler()
	{
		var (hir, graph) = Lower("BoundCheckedErrorOwner", "RunCheckedErrorOwner", prepareExecution: true);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var handler = Assert.Single(attempt.Catches);
		var binding = Assert.IsType<HirLocalId>(handler.Binding);
		Assert.Equal(binding, Assert.Single(handler.Body.OwnedCleanup));
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var payload = Assert.Single(err.Instructions.OfType<MirResultPayload>());
		Assert.True(MirTypeContracts.IsOwned(payload.Type, graph.StorageShapes));
		var staged = new MirValueId(err.Id, err.Instructions.IndexOf(payload));
		var enter = Assert.IsType<MirEnterCleanup>(err.Terminator);
		Assert.Equal(staged, enter.Staged);
		var resume = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirCleanupValue>()));
		Assert.Equal(payload.Type, resume.Type);
		Assert.Equal(err.Id, resume.Invocation);

		var entry = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirInitialize>().Any(init => init.Local == binding));
		var parameter = Assert.IsType<MirBlockParameter>(entry.Instructions[0]);
		Assert.Equal(payload.Type, parameter.Type);
		Assert.Equal(new MirValueId(entry.Id, 0), Assert.Single(entry.Instructions.OfType<MirInitialize>()).Value);
		var scope = Assert.Single(graph.Scopes, scope => scope.Id == entry.Scope);
		Assert.Contains(binding, scope.OwnedCleanup);

		var invalid = scope with { OwnedCleanup = scope.OwnedCleanup.Remove(binding) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Scopes = graph.Scopes.SetItem(graph.Scopes.IndexOf(scope), invalid) }, out _));
	}

	/// <summary>
	/// An unbound error retains its owner through defer, then consumes
	/// the actual dispatch parameter before entering the shared handler.
	/// </summary>
	[Theory]
	[InlineData("RunTypedDiscard", 1)]
	[InlineData("RunBareDiscard", 2)]
	public void CheckedUnboundErrorIsConsumedAtDispatch(string name, int errorCount)
	{
		var (hir, graph) = Lower("BoundUnboundErrorOwner", name, prepareExecution: true);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var handler = Assert.Single(attempt.Catches);
		Assert.Null(handler.Binding);
		Assert.Equal(errorCount, attempt.ErrorAlternatives.Length);
		var discards = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDiscardOwner>()
			.Select(discard => (Block: block, Discard: discard))).ToArray();
		Assert.Equal(errorCount, discards.Length);
		MirBlockId? handlerTarget = null;
		foreach (var (block, discard) in discards)
		{
			var parameter = Assert.IsType<MirBlockParameter>(Value(graph, discard.Value));
			Assert.Contains(parameter.Type, attempt.ErrorAlternatives);
			Assert.True(MirTypeContracts.IsOwned(parameter.Type, graph.StorageShapes));
			Assert.Equal(block.Id, discard.Value.Block);
			var edge = Assert.IsType<MirGoto>(block.Terminator).Edge;
			Assert.Empty(edge.Arguments);
			if (handlerTarget is { } target)
				Assert.Equal(target, edge.Target);

			handlerTarget = edge.Target;
			Assert.Equal(handler.Body.Id, graph.Blocks[edge.Target.Ordinal].Scope);

			var omitted = block with { Instructions = block.Instructions.RemoveAt(block.Instructions.IndexOf(discard)) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, omitted) }, out _));
		}
	}

	/// <summary>
	/// The increment is a full expression reached by continue and normal
	/// completion, but never by break. Reuse the selected owner transaction
	/// or discard obligation rather than a special loop-only operation.
	/// </summary>
	[Theory]
	[InlineData("ReplaceInStep", "replace")]
	[InlineData("ChangeVariantInStep", "union")]
	[InlineData("CallInStep", "call")]
	[InlineData("DiscardInStep", "discard")]
	public void ForIncrementRetainsOwnerOperations(string name, string kind)
	{
		var (hir, graph) = Lower("BoundForOwnerSteps", name);
		var loop = Assert.Single(hir.Operations.OfType<HirFor>());
		var test = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var condition = Assert.IsType<MirBranch>(test.Terminator);
		var continued = Assert.Single(hir.Operations.OfType<HirJump>(), jump => jump.IsContinue);
		var stopped = Assert.Single(hir.Operations.OfType<HirJump>(), jump => !jump.IsContinue);
		var next = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == continued.Origin).Edge;
		var exit = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == stopped.Origin).Edge;
		var increment = graph.Blocks[next.Target.Ordinal];
		Assert.Equal(loop.InitializerScope, increment.Scope);
		Assert.Equal(condition.WhenFalse.Target, exit.Target);
		Assert.NotEqual(next.Target, exit.Target);
		Assert.Equal(test.Id, Assert.IsType<MirGoto>(increment.Terminator).Edge.Target);

		if (kind is "replace" or "union")
		{
			if (kind == "replace")
				Assert.IsType<HirOwnedReplace>(hir.GetOperation(loop.Increment));
			else
				Assert.True(Assert.IsType<HirUnionStore>(hir.GetOperation(loop.Increment)).TagAwareCleanup);

			var begin = Assert.Single(increment.Instructions.OfType<MirBeginReplacement>());
			var index = increment.Instructions.IndexOf(begin);
			Assert.Equal(begin.Destination, Assert.IsType<MirDestroyOld>(increment.Instructions[index + 1]).Destination);
			Assert.Equal(begin.Staged, Assert.IsType<MirInstallReplacement>(increment.Instructions[index + 2]).Staged);
			Assert.Equal(begin.Destination, Assert.IsType<MirPublishReplacement>(increment.Instructions[index + 3]).Destination);
			var invalid = increment with { Instructions = increment.Instructions.RemoveAt(index + 1) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(increment.Id.Ordinal, invalid) }, out _));
		}
		else
		{
			if (kind == "call")
				Assert.IsType<HirExpressionStatement>(hir.GetOperation(loop.Increment));
			else
				Assert.IsType<HirDiscard>(hir.GetOperation(loop.Increment));

			var discard = Assert.Single(increment.Instructions.OfType<MirDiscardOwner>());
			Assert.IsType<MirInvoke>(Value(graph, discard.Value));
			var invalid = increment with { Instructions = increment.Instructions.RemoveAt(increment.Instructions.IndexOf(discard)) };
			Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(increment.Id.Ordinal, invalid) }, out _));
		}
	}

	/// <summary>
	/// An owning for initializer is activated once. Each iteration owns
	/// its own local, and continue retains the initializer while break,
	/// condition exhaustion and return all discharge it.
	/// </summary>
	[Fact]
	public void ForInitializerHasItsOwnCleanupScope()
	{
		var (hir, graph) = Lower("BoundForOwnerLifetime", "RunOwnerLoop");
		var loop = Assert.Single(hir.Operations.OfType<HirFor>());
		var initializer = Assert.IsType<HirDeclaration>(hir.GetOperation(loop.Initializer)).Local;
		var iteration = Assert.Single(loop.Body.OwnedCleanup);
		var scope = Assert.Single(graph.Scopes, candidate => candidate.Id == loop.InitializerScope);
		Assert.Equal(initializer, Assert.Single(scope.OwnedCleanup));
		var header = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var condition = Assert.IsType<MirBranch>(header.Terminator);
		Assert.Equal(initializer, Assert.Single(graph.ExitCleanup[new MirExitSite(header.Id, condition.WhenFalse.Target)]).Local);

		foreach (var jump in hir.Operations.OfType<HirJump>())
		{
			var source = Assert.Single(graph.Blocks, block => block.Terminator is MirGoto transfer && transfer.Origin == jump.Origin);
			var edge = Assert.IsType<MirGoto>(source.Terminator).Edge;
			var obligations = graph.ExitCleanup[new MirExitSite(source.Id, edge.Target)].Select(step => step.Local);
			Assert.Equal(jump.IsContinue ? new[] { iteration } : new[] { iteration, initializer }, obligations);
		}

		var returned = Assert.Single(graph.ExitCleanup, pair => pair.Key.Target is null && pair.Value.Any(step => step.Local == initializer));
		Assert.Equal(new[] { iteration, initializer }, returned.Value.Select(step => step.Local));
		var invalid = scope with { OwnedCleanup = [] };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Scopes = graph.Scopes.SetItem(graph.Scopes.IndexOf(scope), invalid) }, out _));
	}

	/// <summary>
	/// A nonlocal continue leaves the inner initializer but not the
	/// outer initializer. A nonlocal break leaves both in reverse order.
	/// </summary>
	[Fact]
	public void NestedForTransfersDischargeOnlyExitedInitializers()
	{
		var (hir, graph) = Lower("BoundForOwnerLifetime", "RunNestedOwnerLoops");
		var loops = hir.Operations.OfType<HirFor>().ToArray();
		Assert.Equal(2, loops.Length);
		var inner = Assert.IsType<HirDeclaration>(hir.GetOperation(loops[0].Initializer)).Local;
		var outer = Assert.IsType<HirDeclaration>(hir.GetOperation(loops[1].Initializer)).Local;
		foreach (var jump in hir.Operations.OfType<HirJump>())
		{
			Assert.Equal(loops[1].Body.Id, jump.Target);
			var source = Assert.Single(graph.Blocks, block => block.Terminator is MirGoto transfer && transfer.Origin == jump.Origin);
			var edge = Assert.IsType<MirGoto>(source.Terminator).Edge;
			Assert.Equal(jump.IsContinue ? new[] { inner } : new[] { inner, outer },
				graph.ExitCleanup[new MirExitSite(source.Id, edge.Target)].Select(step => step.Local));
		}
	}

	/// <summary>
	/// The unbound error is consumed before recovery begins, whether
	/// the successful payload itself is scalar or a whole resource.
	/// </summary>
	[Theory]
	[InlineData("RecoverErrorScalar", false)]
	[InlineData("RecoverErrorOwner", true)]
	public void OwningErrorFallbackConsumesBeforeRecovery(string name, bool ownedSuccess)
	{
		var (hir, graph) = Lower("BoundOwningLazyResults", name);
		var source = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var failure = graph.Blocks[branch.Err.Target.Ordinal];
		var success = graph.Blocks[branch.Ok.Target.Ordinal];
		var discarded = Assert.Single(failure.Instructions.OfType<MirDiscardOwner>());
		var fallback = Assert.Single(failure.Instructions.OfType<MirInvoke>());
		Assert.Equal(branch.Result, discarded.Value);
		Assert.True(failure.Instructions.IndexOf(discarded) < failure.Instructions.IndexOf(fallback));
		var payload = Assert.Single(success.Instructions.OfType<MirResultPayload>());
		Assert.Equal(branch.Result, payload.Result);
		Assert.Equal(source.Type, payload.Type);
		Assert.Equal(ownedSuccess, graph.StorageShapes.GetValueOrDefault(payload.Type) is HirStructShape { Destructor: not null });
		var successEdge = Assert.IsType<MirGoto>(success.Terminator).Edge;
		var failureEdge = Assert.IsType<MirGoto>(failure.Terminator).Edge;
		Assert.Equal(successEdge.Target, failureEdge.Target);
		Assert.Equal(source.Type, Assert.IsType<MirBlockParameter>(graph.Blocks[successEdge.Target.Ordinal].Instructions[0]).Type);

		var invalid = failure with
		{
			Instructions = failure.Instructions.SetItem(failure.Instructions.IndexOf(discarded),
			new MirIntegerConstant(discarded.Origin, TypeSymbol.Int.Identity, 0))
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(failure.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// A readonly optional method can produce a fresh owner. Only Some
	/// executes the method, and the lifted Option takes that owner once.
	/// </summary>
	[Fact]
	public void OptionalMethodTransfersFreshOwnerIntoLiftedResult()
	{
		var (hir, graph) = Lower("BoundOwningLazyResults", "ChainOwner");
		var source = Assert.Single(hir.Operations.OfType<HirOptionalChain>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		var invoke = Assert.Single(some.Instructions.OfType<MirOptionalInvoke>());
		Assert.Same(Assert.IsType<HirOptionalMethod>(source.Member).Signature, invoke.Signature);
		var wrapped = Assert.Single(some.Instructions.OfType<MirTaggedValue>());
		var absent = Assert.Single(none.Instructions.OfType<MirTaggedValue>());
		var shape = Assert.IsType<HirOptionShape>(graph.StorageShapes[source.Type]);
		Assert.Equal(shape.SomeOrdinal, wrapped.VariantOrdinal);
		Assert.Equal(new MirValueId(some.Id, some.Instructions.IndexOf(invoke)), wrapped.Payload);
		Assert.Equal(shape.NoneOrdinal, absent.VariantOrdinal);
		Assert.Null(absent.Payload);
		Assert.Empty(none.Instructions.OfType<MirOptionalInvoke>());
		Assert.Equal(Assert.IsType<MirGoto>(some.Terminator).Edge.Target, Assert.IsType<MirGoto>(none.Terminator).Edge.Target);
	}

	/// <summary>
	/// The selected optional method forms an owner only on Some. Both
	/// explicit and implicit discards consume the joined Option once.
	/// </summary>
	[Theory]
	[InlineData("DiscardOptional", true)]
	[InlineData("IgnoreOptional", false)]
	public void OptionalOwnerDiscardsAtFullExpression(string name, bool explicitDiscard)
	{
		var (hir, graph) = Lower("BoundOptionalOwnerConsumers", name);
		var chain = Assert.Single(hir.Operations.OfType<HirOptionalChain>());
		if (explicitDiscard)
			Assert.Equal(chain.Id, Assert.Single(hir.Operations.OfType<HirDiscard>()).Value);
		else
			Assert.Equal(chain.Id, Assert.Single(hir.Operations.OfType<HirExpressionStatement>(), statement => statement.Value == chain.Id).Value);

		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		var join = graph.Blocks[Assert.IsType<MirGoto>(some.Terminator).Edge.Target.Ordinal];
		Assert.Equal(join.Id, Assert.IsType<MirGoto>(none.Terminator).Edge.Target);
		var parameter = Assert.IsType<MirBlockParameter>(join.Instructions[0]);
		var discard = Assert.Single(join.Instructions.OfType<MirDiscardOwner>());
		Assert.Equal(chain.Type, parameter.Type);
		Assert.Equal(new MirValueId(join.Id, 0), discard.Value);
		Assert.Empty(none.Instructions.OfType<MirOptionalInvoke>());

		var invalid = join with { Instructions = join.Instructions.RemoveAt(join.Instructions.IndexOf(discard)) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(join.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// A fresh optional result is selected before the previous owner is
	/// destroyed. The replacement consumes the actual joined value.
	/// </summary>
	[Fact]
	public void OptionalOwnerReplacementUsesSelectedJoin()
	{
		var (hir, graph) = Lower("BoundOptionalOwnerConsumers", "ReplaceOptional");
		var chain = Assert.Single(hir.Operations.OfType<HirOptionalChain>());
		Assert.Equal(chain.Id, Assert.Single(hir.Operations.OfType<HirOwnedReplace>()).Value);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var join = graph.Blocks[Assert.IsType<MirGoto>(some.Terminator).Edge.Target.Ordinal];
		var begin = Assert.Single(join.Instructions.OfType<MirBeginReplacement>());
		var index = join.Instructions.IndexOf(begin);
		Assert.Equal(new MirValueId(join.Id, 0), begin.Staged);
		Assert.Equal(begin.Destination, Assert.IsType<MirDestroyOld>(join.Instructions[index + 1]).Destination);
		Assert.Equal(begin.Staged, Assert.IsType<MirInstallReplacement>(join.Instructions[index + 2]).Staged);
		Assert.Equal(begin.Destination, Assert.IsType<MirPublishReplacement>(join.Instructions[index + 3]).Destination);
	}

	/// <summary>
	/// The arrow handler receives the actual Err value in its own scope.
	/// Its local owner is cleaned after staging the handler's result.
	/// </summary>
	[Theory]
	[InlineData("ReturnBoundError")]
	[InlineData("DeclareBoundError")]
	[InlineData("AssignBoundError")]
	public void BoundCatchHandlerStagesResultBeforeLocalCleanup(string name)
	{
		var (hir, graph) = Lower("BoundCatchHandlers", name);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var handler = Assert.IsType<HirRegion>(catcher.Handler);
		var binding = catcher.ErrorBinding!.Value;
		var owner = Assert.Single(handler.OwnedCleanup);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		Assert.Equal(handler.Id, err.Scope);
		Assert.NotEqual(handler.Id, ok.Scope);
		var payload = Assert.Single(err.Instructions.OfType<MirResultPayload>());
		Assert.Equal(branch.Result, payload.Result);
		Assert.Equal(hir.Locals[binding.Ordinal].Type, payload.Type);
		var initialized = Assert.Single(err.Instructions.OfType<MirInitialize>(), instruction => instruction.Local == binding);
		Assert.Equal(new MirValueId(err.Id, err.Instructions.IndexOf(payload)), initialized.Value);
		var success = Assert.IsType<MirGoto>(ok.Terminator).Edge;
		var failure = Assert.Single(graph.Blocks, block => block.Scope == handler.Id
			&& block.Terminator is MirGoto transfer && transfer.Edge.Target == success.Target);
		var edge = Assert.IsType<MirGoto>(failure.Terminator).Edge;
		Assert.Contains(handler.Id, edge.ExitedScopes);
		Assert.Equal(owner, Assert.Single(graph.ExitCleanup[new MirExitSite(failure.Id, edge.Target)]).Local);
		Assert.Equal(catcher.Type, Assert.IsType<MirBlockParameter>(graph.Blocks[edge.Target.Ordinal].Instructions[0]).Type);
		Assert.Single(edge.Arguments);

		var malformed = catcher with { ErrorBinding = null };
		Assert.False(HirVerifier.IsValid(hir with { Operations = hir.Operations.SetItem(catcher.Id.Ordinal, malformed) }));
	}

	/// <summary>
	/// Discarding an arrow catch runs the bound Err region without a
	/// success payload extraction or a synthetic continuation value.
	/// </summary>
	[Theory]
	[InlineData("DiscardBoundError")]
	[InlineData("IgnoreBoundError")]
	public void BoundCatchDiscardHasNoValueJoin(string name)
	{
		var (hir, graph) = Lower("BoundCatchHandlers", name);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchDiscard>());
		var owner = Assert.Single(catcher.Handler.OwnedCleanup);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var join = graph.Blocks[branch.Ok.Target.Ordinal];
		Assert.Equal(catcher.Handler.Id, err.Scope);
		Assert.NotEqual(catcher.Handler.Id, join.Scope);
		var payload = Assert.Single(err.Instructions.OfType<MirResultPayload>());
		Assert.Equal(branch.Result, payload.Result);
		var initialized = Assert.Single(err.Instructions.OfType<MirInitialize>(), instruction => instruction.Local == catcher.ErrorBinding);
		Assert.Equal(new MirValueId(err.Id, err.Instructions.IndexOf(payload)), initialized.Value);
		Assert.Empty(branch.Ok.Arguments);
		Assert.Empty(join.Instructions.OfType<MirBlockParameter>());
		Assert.DoesNotContain(join.Instructions, instruction => instruction is MirResultPayload);
		var failure = Assert.Single(graph.Blocks, block => block.Scope == catcher.Handler.Id
			&& block.Terminator is MirGoto transfer && transfer.Edge.Target == join.Id);
		var edge = Assert.IsType<MirGoto>(failure.Terminator).Edge;
		Assert.Empty(edge.Arguments);
		Assert.Equal(owner, Assert.Single(graph.ExitCleanup[new MirExitSite(failure.Id, join.Id)]).Local);

		var malformed = catcher with { ErrorBinding = owner };
		Assert.False(HirVerifier.IsValid(hir with { Operations = hir.Operations.SetItem(catcher.Id.Ordinal, malformed) }));
	}

	/// <summary>
	/// The unused success owner is consumed on Ok. Err either consumes the
	/// unbound container before recovery or initializes the actual scalar
	/// binding. No branch transports a discarded fallback to a value join.
	/// </summary>
	[Theory]
	[InlineData("DiscardUnbound", false)]
	[InlineData("IgnoreUnbound", false)]
	[InlineData("DiscardBound", true)]
	[InlineData("IgnoreBound", true)]
	public void OwningCatchDiscardConsumesActualBranch(string name, bool bound)
	{
		var (hir, graph) = Lower("BoundOwningCatchDiscard", name);
		var source = Assert.Single(hir.Operations.OfType<HirCatchDiscard>());
		Assert.Equal(bound, source.ErrorBinding.HasValue);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		Assert.Equal(branch.Result, Assert.Single(ok.Instructions.OfType<MirDiscardOwner>()).Value);
		Assert.Empty(ok.Instructions.OfType<MirResultPayload>());
		var success = Assert.IsType<MirGoto>(ok.Terminator).Edge;
		Assert.Empty(success.Arguments);

		if (bound)
		{
			var payload = Assert.Single(err.Instructions.OfType<MirResultPayload>());
			Assert.Equal(branch.Result, payload.Result);
			Assert.Contains(err.Instructions.OfType<MirInitialize>(), initialize => initialize.Local == source.ErrorBinding);
		}
		else
		{
			var discard = Assert.Single(err.Instructions.OfType<MirDiscardOwner>(), item => item.Value == branch.Result);
			var recovery = Assert.Single(err.Instructions.OfType<MirInvoke>());
			var recovered = new MirValueId(err.Id, err.Instructions.IndexOf(recovery));
			var discardRecovery = Assert.Single(err.Instructions.OfType<MirDiscardOwner>(), item => item.Value == recovered);
			Assert.Equal(2, err.Instructions.OfType<MirDiscardOwner>().Count());
			Assert.True(err.Instructions.IndexOf(discard) < recovered.Ordinal);
			Assert.True(recovered.Ordinal < err.Instructions.IndexOf(discardRecovery));
			Assert.Empty(err.Instructions.OfType<MirResultPayload>());
		}

		var failure = Assert.IsType<MirGoto>(err.Terminator).Edge;
		Assert.Equal(success.Target, failure.Target);
		Assert.Empty(failure.Arguments);
		Assert.Empty(graph.Blocks[success.Target.Ordinal].Instructions.OfType<MirBlockParameter>());

		var malformed = ok with { Instructions = ok.Instructions.RemoveAt(ok.Instructions.IndexOf(Assert.Single(ok.Instructions.OfType<MirDiscardOwner>()))) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(ok.Id.Ordinal, malformed) }));
	}

	/// <summary>
	/// A resource error is initialized only on the selected Err edge.
	/// The handler owns the binding and drops it after its own local owners,
	/// preserving the actual fallback value when the seam has a destination.
	/// </summary>
	[Theory]
	[InlineData("ReturnError", false)]
	[InlineData("DeclareError", false)]
	[InlineData("AssignError", false)]
	[InlineData("DiscardError", true)]
	[InlineData("IgnoreError", true)]
	public void BoundResourceErrorIsConsumedByHandler(string name, bool discarded)
	{
		var (hir, graph) = Lower("BoundResourceCatchHandlers", name);
		HirRegion handler;
		HirLocalId binding;
		if (discarded)
		{
			var source = Assert.Single(hir.Operations.OfType<HirCatchDiscard>());
			handler = source.Handler;
			binding = source.ErrorBinding!.Value;
		}
		else
		{
			var source = Assert.Single(hir.Operations.OfType<HirCatchValue>());
			handler = Assert.IsType<HirRegion>(source.Handler);
			binding = source.ErrorBinding!.Value;
		}

		Assert.Equal(2, handler.OwnedCleanup.Length);
		Assert.Equal(binding, handler.OwnedCleanup[^1]);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		Assert.Equal(handler.Id, err.Scope);
		Assert.NotEqual(handler.Id, ok.Scope);
		var payload = Assert.Single(err.Instructions.OfType<MirResultPayload>());
		Assert.Equal(branch.Result, payload.Result);
		var initialize = Assert.Single(err.Instructions.OfType<MirInitialize>(), item => item.Local == binding);
		Assert.Equal(new MirValueId(err.Id, err.Instructions.IndexOf(payload)), initialize.Value);
		Assert.DoesNotContain(err.Instructions, item => item is MirDiscardOwner discard && discard.Value == branch.Result);
		var exit = Assert.Single(graph.Blocks, block => block.Scope == handler.Id
			&& block.Terminator is MirGoto jump && jump.Edge.ExitedScopes.Contains(handler.Id));
		var edge = Assert.IsType<MirGoto>(exit.Terminator).Edge;
		Assert.Equal(handler.OwnedCleanup.ToArray(), graph.ExitCleanup[new MirExitSite(exit.Id, edge.Target)].Select(action => action.Local).ToArray());
		Assert.Equal(discarded ? 0 : 1, edge.Arguments.Length);

		var missing = handler with { OwnedCleanup = handler.OwnedCleanup.Remove(binding) };
		HirOperation changed = discarded
			? Assert.Single(hir.Operations.OfType<HirCatchDiscard>()) with { Handler = missing }
			: Assert.Single(hir.Operations.OfType<HirCatchValue>()) with { Handler = missing };
		Assert.False(HirVerifier.IsValid(hir with { Operations = hir.Operations.SetItem(changed.Id.Ordinal, changed) }));
	}

	/// <summary>
	/// A handler may return a fresh resource or move its own local owner.
	/// The actual staged value survives handler cleanup and becomes the
	/// single incoming resource on the selected continuation.
	/// </summary>
	[Theory]
	[InlineData("ReturnLocal", true)]
	[InlineData("DeclareLocal", true)]
	[InlineData("ReturnFresh", false)]
	[InlineData("DeclareFresh", false)]
	public void CatchRecoveryTransfersOwnerAcrossHandlerCleanup(string name, bool movesLocal)
	{
		var (hir, graph) = Lower("BoundCatchOwnerRecovery", name);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var handler = Assert.IsType<HirRegion>(catcher.Handler);
		var binding = catcher.ErrorBinding!.Value;
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		var failure = Assert.IsType<MirGoto>(err.Terminator).Edge;
		var success = Assert.IsType<MirGoto>(ok.Terminator).Edge;
		Assert.Equal(success.Target, failure.Target);
		Assert.Contains(handler.Id, failure.ExitedScopes);
		Assert.Equal(binding, handler.OwnedCleanup[^1]);
		Assert.Equal(handler.OwnedCleanup.ToArray(), graph.ExitCleanup[new MirExitSite(err.Id, failure.Target)].Select(action => action.Local).ToArray());

		var staged = Assert.Single(failure.Arguments);
		if (movesLocal)
		{
			var source = Assert.IsType<HirOwnedMove>(hir.GetOperation(catcher.Fallback));
			var move = Assert.IsType<MirStageMove>(Value(graph, staged));
			var local = Assert.IsType<HirLocalPlace>(hir.GetOperation(source.Place)).Local;
			Assert.Equal(local, Assert.IsType<MirLocalAddress>(Place(graph, move.Source)).Local);
			Assert.Contains(local, handler.OwnedCleanup);
			Assert.NotEqual(binding, local);
			Assert.Equal(3, handler.OwnedCleanup.Length);
		}
		else
		{
			Assert.IsType<HirStructValue>(hir.GetOperation(catcher.Fallback));
			Assert.IsType<MirStructValue>(Value(graph, staged));
			Assert.Equal(2, handler.OwnedCleanup.Length);
		}

		Assert.Equal(catcher.Type, Assert.IsType<MirBlockParameter>(graph.Blocks[failure.Target.Ordinal].Instructions[0]).Type);
		Assert.Equal(branch.Result, Assert.IsType<MirResultPayload>(Value(graph, Assert.Single(success.Arguments))).Result);
		Assert.Empty(err.Instructions.OfType<MirDiscardOwner>());

		var broken = failure with { Arguments = [] };
		var invalid = err with { Terminator = new MirGoto(err.Terminator.Origin, broken) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(err.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// Catch replacement consumes the joined value only after the actual
	/// handler exit. The old destination is not destroyed on either arm.
	/// </summary>
	[Theory]
	[InlineData("AssignLocal", true)]
	[InlineData("AssignFresh", true)]
	[InlineData("AssignFallback", false)]
	public void CatchReplacementUsesSelectedOwnerAfterCleanup(string name, bool handler)
	{
		var (hir, graph) = Lower("BoundCatchOwnerRecovery", name);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var replacement = Assert.Single(hir.Operations.OfType<HirOwnedReplace>());
		Assert.Equal(catcher.Id, replacement.Value);
		Assert.Equal(DestinationOwnershipState.WholeLive, replacement.PreviousState);
		Assert.Equal(DestinationCleanupPlan.WholeLive, replacement.Cleanup);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var success = Assert.IsType<MirGoto>(ok.Terminator).Edge;
		var failure = Assert.IsType<MirGoto>(err.Terminator).Edge;
		Assert.Equal(success.Target, failure.Target);
		Assert.Empty(ok.Instructions.OfType<MirDestroyOld>());
		Assert.Empty(err.Instructions.OfType<MirDestroyOld>());

		if (handler)
		{
			var scope = Assert.IsType<HirRegion>(catcher.Handler);
			Assert.Contains(scope.Id, failure.ExitedScopes);
			Assert.Equal(catcher.ErrorBinding!.Value, graph.ExitCleanup[new MirExitSite(err.Id, failure.Target)][^1].Local);
		}

		var join = graph.Blocks[success.Target.Ordinal];
		var parameter = Assert.IsType<MirBlockParameter>(join.Instructions[0]);
		var begin = Assert.Single(join.Instructions.OfType<MirBeginReplacement>());
		var index = join.Instructions.IndexOf(begin);
		Assert.Equal(catcher.Type, parameter.Type);
		Assert.Equal(new MirValueId(join.Id, 0), begin.Staged);
		Assert.Equal(begin.Destination, Assert.IsType<MirDestroyOld>(join.Instructions[index + 1]).Destination);
		Assert.Equal(begin.Staged, Assert.IsType<MirInstallReplacement>(join.Instructions[index + 2]).Staged);
		Assert.Equal(begin.Destination, Assert.IsType<MirPublishReplacement>(join.Instructions[index + 3]).Destination);
	}

	/// <summary>
	/// An owned Err consumed by an explicit arrow is cleaned on its local
	/// edge. It cannot become an owner of the enclosing checked error slot.
	/// </summary>
	[Fact]
	public void NestedArrowConsumesResourceErrorBeforeNextCheckedStep()
	{
		var (hir, graph) = Lower("BoundResourceCatchHandlers", "NestedError", prepareExecution: true);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var handler = Assert.IsType<HirRegion>(catcher.Handler);
		var binding = catcher.ErrorBinding!.Value;
		var step = Assert.Single(hir.Operations.OfType<HirTryStep>());
		Assert.NotEqual(hir.Locals[binding.Ordinal].Type, Assert.Single(attempt.ErrorAlternatives));
		Assert.Equal(step.Selection.Shape.Err.Payload, Assert.Single(attempt.ErrorAlternatives));
		var call = Assert.IsType<HirCall>(hir.GetOperation(catcher.Operand));
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>(),
			guard => ReferenceEquals(Assert.IsType<MirInvoke>(Value(graph, guard.Result)).Selection, call.Selection));
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		Assert.Equal(handler.Id, err.Scope);
		var payload = Assert.Single(err.Instructions.OfType<MirResultPayload>());
		Assert.Equal(branch.Result, payload.Result);
		Assert.Equal(new MirValueId(err.Id, err.Instructions.IndexOf(payload)),
			Assert.Single(err.Instructions.OfType<MirInitialize>(), initialization => initialization.Local == binding).Value);
		var edge = Assert.IsType<MirGoto>(err.Terminator).Edge;
		Assert.Equal(handler.Id, Assert.Single(edge.ExitedScopes));
		Assert.Equal(attempt.Body.Id, graph.Blocks[edge.Target.Ordinal].Scope);
		Assert.Equal(2, handler.OwnedCleanup.Length);
		Assert.Equal(binding, handler.OwnedCleanup[^1]);
		Assert.Equal(handler.OwnedCleanup.ToArray(),
			graph.ExitCleanup[new MirExitSite(err.Id, edge.Target)].Select(action => action.Local).ToArray());
		Assert.DoesNotContain(binding, attempt.Body.OwnedCleanup);
		Assert.DoesNotContain(err.Instructions, instruction => instruction is MirDiscardOwner discard && discard.Value == branch.Result);
	}

	/// <summary>
	/// A staged owning recovery survives its defer and automatic cleanup.
	/// Replacement begins only in the outer join, never in the Err region.
	/// </summary>
	[Fact]
	public void CatchOwnerReplacementFollowsHandlerDefer()
	{
		var (hir, graph) = Lower("BoundCatchOwnerRecovery", "AssignDeferred", prepareExecution: true);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var handler = Assert.IsType<HirRegion>(catcher.Handler);
		var replacement = Assert.Single(hir.Operations.OfType<HirOwnedReplace>());
		Assert.Equal(catcher.Id, replacement.Value);
		var local = Assert.Single(handler.Statements.Select(hir.GetOperation).OfType<HirDefer>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var enter = Assert.IsType<MirEnterCleanup>(err.Terminator);
		Assert.Equal(local.Action.Id, enter.Action);
		Assert.IsType<MirStageMove>(Value(graph, enter.Staged!.Value));
		var resume = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(),
			item => item.Action == enter.Action);
		var continuation = graph.Blocks[Assert.Single(resume.Routes).Continuation.Target.Ordinal];
		var edge = Assert.IsType<MirGoto>(continuation.Terminator).Edge;
		Assert.Equal(handler.Id, Assert.Single(edge.ExitedScopes));
		Assert.IsType<MirCleanupValue>(Value(graph, Assert.Single(edge.Arguments)));
		Assert.Equal(handler.OwnedCleanup.ToArray(),
			graph.ExitCleanup[new MirExitSite(continuation.Id, edge.Target)].Select(action => action.Local).ToArray());
		var join = graph.Blocks[edge.Target.Ordinal];
		var begin = Assert.Single(join.Instructions.OfType<MirBeginReplacement>());
		Assert.Equal(new MirValueId(join.Id, 0), begin.Staged);
		Assert.Empty(err.Instructions.OfType<MirBeginReplacement>());
		Assert.Empty(continuation.Instructions.OfType<MirBeginReplacement>());
	}

	/// <summary>
	/// A recovered owner crosses the handler's defer and automatic cleanup,
	/// then transfers through the callable's independently activated defer.
	/// Neither cleanup consumes the staged return owner.
	/// </summary>
	[Theory]
	[InlineData("ReturnDeferredLocal", true)]
	[InlineData("ReturnDeferredFresh", false)]
	public void CatchOwnerReturnSurvivesBothCleanupBoundaries(string name, bool localRecovery)
	{
		var (hir, graph) = Lower("BoundCatchOwnerRecovery", name, prepareExecution: true);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var handler = Assert.IsType<HirRegion>(catcher.Handler);
		var declaration = Assert.Single(hir.Operations.OfType<HirDeclaration>(), item => item.Initializer == catcher.Id);
		var handlerDefer = Assert.Single(handler.Statements.Select(hir.GetOperation).OfType<HirDefer>());
		var outerDefer = Assert.Single(hir.Root.Statements.Select(hir.GetOperation).OfType<HirDefer>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var enter = Assert.IsType<MirEnterCleanup>(err.Terminator);
		Assert.Equal(handlerDefer.Action.Id, enter.Action);
		Assert.Equal(catcher.Type, Assert.IsType<MirStageMove>(Value(graph, enter.Staged!.Value)).Type);
		if (localRecovery)
		{
			Assert.Equal(2, err.Instructions.OfType<MirStageMove>().Count());
		}
		else
		{
			Assert.Single(err.Instructions.OfType<MirInvoke>());
		}

		var resumed = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(),
			item => item.Action == enter.Action);
		var continuation = graph.Blocks[Assert.Single(resumed.Routes).Continuation.Target.Ordinal];
		var edge = Assert.IsType<MirGoto>(continuation.Terminator).Edge;
		Assert.Equal(handler.Id, Assert.Single(edge.ExitedScopes));
		Assert.Equal(handler.OwnedCleanup.ToArray(),
			graph.ExitCleanup[new MirExitSite(continuation.Id, edge.Target)].Select(action => action.Local).ToArray());
		var join = graph.Blocks[edge.Target.Ordinal];
		Assert.Equal(declaration.Local, Assert.Single(join.Instructions.OfType<MirInitialize>()).Local);
		var outer = Assert.IsType<MirEnterCleanup>(join.Terminator);
		Assert.Equal(outerDefer.Action.Id, outer.Action);
		var transferred = Assert.IsType<MirStageMove>(Value(graph, outer.Staged!.Value));
		Assert.Equal(catcher.Type, transferred.Type);

		var returned = Assert.Single(graph.Blocks, block => block.Terminator is MirReturn);
		var result = Assert.IsType<MirReturn>(returned.Terminator);
		var value = Assert.IsType<MirCleanupValue>(Value(graph, result.Value!.Value));
		Assert.Equal(join.Id, value.Invocation);
		Assert.Equal(catcher.Type, value.Type);
		Assert.Contains(hir.Root.Id, result.ExitedScopes);
		Assert.Contains(graph.ExitCleanup[new MirExitSite(returned.Id, null)], action => action.Local == declaration.Local);
	}

	/// <summary>
	/// Direct paths preserve the selected field and parent identities,
	/// independently of the physical layout and address-producing operation.
	/// </summary>
	[Fact]
	public void DirectPlaceRelationsUseLogicalFieldPaths()
	{
		var (_, graph) = Lower("BoundOwnedReplacement", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var move = Assert.Single(block.Instructions.OfType<MirStageMove>());
		var replacement = Assert.Single(block.Instructions.OfType<MirBeginReplacement>(), item => item.Cleanup == DestinationCleanupPlan.WholeLive);
		var source = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, move.Source));
		var destination = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, replacement.Destination));
		var address = Assert.IsType<MirFieldAddress>(Place(graph, move.Source));
		var parent = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, address.Receiver));

		Assert.Equal(source.Local, destination.Local);
		Assert.Equal(MirProjectionKind.Field, Assert.Single(source.Projections).Kind);
		Assert.Equal(address.FieldOrdinal, Assert.Single(source.Projections).Ordinal);
		Assert.Equal(MirLogicalRelation.Disjoint, source.Relate(destination));
		Assert.Equal(MirLogicalRelation.Identical, source.Relate(source));
		Assert.Equal(MirLogicalRelation.Contains, parent.Relate(source));
		Assert.Equal(MirLogicalRelation.ContainedBy, source.Relate(parent));
		Assert.Equal(MirLogicalRelation.Unknown, source.Relate(source with { Revision = new MirGraphRevision() }));
		Assert.Null(MirDirectPlace.Resolve(graph, new MirPlaceId(new MirBlockId(new MirGraphRevision(), move.Source.Block.Ordinal), move.Source.Ordinal)));
	}

	/// <summary>
	/// Fixed indices compare by logical slot while an uncertain index
	/// retains its actual evaluated operand, even after the source is written.
	/// </summary>
	[Theory]
	[InlineData("Calculate", "Unknown")]
	[InlineData("KnownDistinct", "Disjoint")]
	[InlineData("ReadOnly", "Identical")]
	public void DirectPlaceRelationsRetainCapturedIndices(string name, string relation)
	{
		var expected = Enum.Parse<MirLogicalRelation>(relation);
		var (_, graph) = Lower("CapturedIndexLoans", name);
		var borrows = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBorrow>()
			.Where(borrow => borrow.CapturesIndex).ToArray();
		Assert.Equal(2, borrows.Length);
		var first = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, borrows[0].Place));
		var second = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, borrows[1].Place));
		Assert.Equal(expected, first.Relate(second));

		if (expected == MirLogicalRelation.Unknown)
		{
			var firstProjection = Assert.Single(first.Projections);
			var secondProjection = Assert.Single(second.Projections);
			Assert.Equal(MirProjectionKind.DynamicIndex, firstProjection.Kind);
			Assert.Equal(MirProjectionKind.DynamicIndex, secondProjection.Kind);
			Assert.Equal(Assert.IsType<MirIndexAddress>(Place(graph, borrows[0].Place)).Index, firstProjection.Index);
			Assert.Equal(Assert.IsType<MirIndexAddress>(Place(graph, borrows[1].Place)).Index, secondProjection.Index);
			Assert.NotEqual(firstProjection.Index, secondProjection.Index);
		}
	}

	/// <summary>
	/// Empty resource elements have distinct logical move paths even
	/// when their payload layout has zero stride. Moving one must not
	/// consume another element's ownership obligation.
	/// </summary>
	[Fact]
	public void ZeroSizedOwnersUseDistinctLogicalSlots()
	{
		var (_, graph) = Lower("ZeroSizedArrayState", "KnownSlots");
		var moves = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStageMove>().ToArray();
		Assert.Equal(2, moves.Length);
		var first = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, moves[0].Source));
		var second = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, moves[1].Source));
		var array = Assert.IsType<HirArrayShape>(graph.StorageShapes[first.RootType]);
		var element = Assert.IsType<HirStructShape>(graph.StorageShapes[array.Element]);
		Assert.Equal(2, array.Extent);
		Assert.Empty(element.Fields);
		Assert.NotNull(element.Destructor);
		Assert.Equal(first.Local, second.Local);
		Assert.Equal(MirLogicalRelation.Disjoint, first.Relate(second));
		Assert.Equal(MirLogicalRelation.Identical, first.Relate(first));

		var firstIndex = Assert.IsType<MirIndexAddress>(Place(graph, moves[0].Source));
		var secondIndex = Assert.IsType<MirIndexAddress>(Place(graph, moves[1].Source));
		var literal = Assert.IsType<MirIntegerConstant>(Value(graph, secondIndex.Index));
		var original = Assert.IsType<MirIntegerConstant>(Value(graph, firstIndex.Index));
		var block = graph.Blocks[secondIndex.Index.Block.Ordinal];
		var changed = block with { Instructions = block.Instructions.SetItem(secondIndex.Index.Ordinal, literal with { Value = original.Value }) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, changed) }, out _));
	}

	/// <summary>
	/// Sparse weak updates agree with independent enumeration of all
	/// possible selected indices, without losing unaffected must facts.
	/// </summary>
	[Fact]
	public void WeakArrayUpdatesMatchFiniteConcreteAlternatives()
	{
		var states = Enum.GetValues<MirArrayStateFlow.Availability>();
		foreach (var first in states)
		{
			foreach (var second in states)
			{
				foreach (var installed in states)
				{
					var mask = MirArrayStateFlow.Mask.Unknown.Set(0, first).Set(1, second);
					var weak = mask.WeakSet(installed);
					var alternatives = new[] { mask.Set(0, installed), mask.Set(1, installed) };
					for (var slot = 0; slot < 2; slot++)
					{
						var possible = alternatives.Select(alternative => alternative.At(slot)).Distinct().ToArray();
						Assert.Equal(possible.Length == 1 ? possible[0] : MirArrayStateFlow.Availability.Unknown, weak.At(slot));
					}
				}
			}
		}

		Assert.True(MirArrayStateFlow.Mask.Live.WeakSet(MirArrayStateFlow.Availability.Live).Equivalent(MirArrayStateFlow.Mask.Live));
		Assert.True(MirArrayStateFlow.Mask.Moved.WeakSet(MirArrayStateFlow.Availability.Live).RootMoved);
	}

	/// <summary>
	/// A consumed tagged owner cannot be inspected using its old temporary
	/// identity, even when the tag operation is independently well typed.
	/// </summary>
	[Fact]
	public void RejectsTagUseAfterOwnerInstallation()
	{
		var (_, graph) = Lower("BoundOwnedTagged", "CalculateUnion");
		var block = Assert.Single(graph.Blocks);
		var initial = Assert.Single(block.Instructions.OfType<MirInitialize>());
		var value = Assert.IsType<MirTaggedValue>(Value(graph, initial.Value));
		var test = new MirVariantTest(value.Origin, initial.Value, value.VariantOrdinal);
		var altered = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Instructions = block.Instructions.Add(test) }) };
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);

		Assert.True(MirCleanupActivationVerifier.TryAnalyze(graph, scopes, out _));
		Assert.False(MirCleanupActivationVerifier.TryAnalyze(altered, scopes, out _));
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(altered, out _));
	}

	/// <summary>
	/// A whole struct or destructor-bearing owner moved on one incoming
	/// path cannot be consumed again as a definitely available root.
	/// </summary>
	[Theory]
	[InlineData("BoundOwnedTransfer", 0)]
	[InlineData("BoundNestedOwnerStateTransfer", 0)]
	[InlineData("BoundNestedOwnerStateTransfer", 1)]
	public void RejectsConditionallyMovedRoot(string file, int moveIndex)
	{
		var (_, graph) = Lower(file, "Calculate");
		var block = Assert.Single(graph.Blocks);
		var move = block.Instructions.OfType<MirStageMove>().ElementAt(moveIndex);
		var place = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, move.Source));
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		var initial = MirArrayStateFlow.Snapshot.Empty;
		var conditional = MirArrayStateFlow.Mask.Moved.Join(MirArrayStateFlow.Mask.Live);
		Assert.True(conditional.RootMayBeMoved);
		Assert.False(conditional.RootMoved);
		var state = initial with { Locals = initial.Locals.Add(place.Local, conditional) };
		Assert.False(flow.Apply(block, block.Instructions.IndexOf(move), [], ref state, true));
	}

	/// <summary>
	/// A known live tagged payload cannot be discarded by forging a
	/// no-cleanup replacement. The existing valid tag-aware transaction
	/// remains unchanged, including transitions to empty variants.
	/// </summary>
	[Theory]
	[InlineData("CalculateUnion")]
	[InlineData("CalculateOption")]
	[InlineData("CalculateResult")]
	public void RejectsMissingActivePayloadCleanup(string name)
	{
		var (_, graph) = Lower("BoundOwnedTagged", name);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		var altered = begin with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(begin), altered) };
		Assert.False(MirStructuralVerifier.TryVerifySymbolic(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }, out _));
	}

	/// <summary>
	/// A fixed-slot installation without cleanup is valid only when the
	/// old slot is not proved live. A dynamic slot cannot omit cleanup
	/// when all possible destinations are live.
	/// </summary>
	[Theory]
	[InlineData("BoundConditionalOwnedArray", true)]
	[InlineData("BoundConditionalOwnedArray", false)]
	[InlineData("BoundDynamicOwnedArray", true)]
	[InlineData("BoundDynamicOwnedArray", false)]
	public void ArrayReplacementChecksKnownOldSlot(string file, bool live)
	{
		var (_, graph) = Lower(file, "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		var place = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(graph, begin.Destination));
		var altered = begin with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
		var ordinal = block.Instructions.IndexOf(begin);
		block = block with { Instructions = block.Instructions.SetItem(ordinal, altered) };
		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		var initial = MirArrayStateFlow.Snapshot.Empty;
		var state = initial with { Locals = initial.Locals.Add(place.Local, live ? MirArrayStateFlow.Mask.Live : MirArrayStateFlow.Mask.Unavailable) };
		Assert.Equal(!live, flow.Apply(block, ordinal, [], ref state, true));
	}

	/// <summary>
	/// A user destructor with multiple owned fields retains distinct
	/// unresolved child responsibilities, rather than pretending its
	/// invocation discharged every child or adding duplicate drops.
	/// </summary>
	[Fact]
	public void CustomDestructorRetainsExactChildAuthorityObligations()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/BoundDestructorChildAuthority.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		// A shape or callable identity alone is not implementation evidence.
		// Without the verified definition, the recipe remains unresolved.
		var (_, graph) = Lower(context, "Seed");
		var parent = context.StructTypes.Values.Single(type => type.Name == "Parent");
		var outer = parent.Identity;
		var destructor = context.GetSelectedCallableIdentity(context.Destructors[outer]);
		var shape = new HirStructShape(outer, parent.Fields.Select(field => new HirStorageField(field.Name, field.Type.Identity)).ToImmutableArray())
		{
			Destructor = destructor
		};
		// Exercise the internal recipe contract with the actual selected
		// shape and callable. This is not a source-admission proof.
		graph = graph with { StorageShapes = graph.StorageShapes.Add(outer, shape) };
		var recipes = MirDropRecipes.Create(graph);
		graph = graph with { DropRecipes = recipes };
		var recipe = recipes[outer];
		var call = Assert.Single(recipe, step => step.Kind == MirDropStepKind.InvokeDestructor);
		Assert.Equal(outer, call.Type);
		Assert.Equal(destructor, call.Callable);
		var children = recipe.Where(step => step.Kind == MirDropStepKind.RequiresChildAuthority).ToArray();
		Assert.Equal(new int?[] { 0, 1 }, children.Select(step => step.Slot));
		Assert.Equal(shape.Fields.Select(field => field.Type), children.Select(step => step.Type));
		Assert.All(children, child =>
		{
			Assert.Equal(recipe.IndexOf(call), child.Parent);
			Assert.Equal(destructor, child.Callable);
		});
		Assert.DoesNotContain(recipe, step => step.Kind == MirDropStepKind.SelectField);

		Assert.True(MirDropRecipes.Matches(graph));
		var missing = recipe.RemoveAt(recipe.IndexOf(children[0]));
		Assert.False(MirDropRecipes.Matches(graph with { DropRecipes = recipes.SetItem(outer, missing) }));
		var substituted = recipe.SetItem(recipe.IndexOf(children[0]), children[0] with { Slot = children[1].Slot });
		Assert.False(MirDropRecipes.Matches(graph with { DropRecipes = recipes.SetItem(outer, substituted) }));
	}

	/// <summary>
	/// The definition owns its child epilogue on every normal return.
	/// The caller resolves the exact obligations only with that evidence;
	/// no field destruction is scheduled a second time at the call site.
	/// </summary>
	[Theory]
	[InlineData("BoundDestructorChildAuthority", "Calculate", 1)]
	[InlineData("NonEmptyDestructorChildCleanup", "Scope", 2)]
	[InlineData("ClosedDestructorChildCleanup", "Scope", 2)]
	[InlineData("CallbackDestructorChildCleanup", "Scope", 2)]
	[InlineData("DestructorTrapChildCleanup", "Scope", 1)]
	public void VerifiedDestructorEpilogueDischargesExactChildren(string fixture, string caller, int returnCount)
	{
		var (_, context) = AnalyzeProject($"OwnershipMovePaths/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes.Values.Single(type => type.Name == "Parent");
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var definition = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(definition, effects));
		var returns = definition.Blocks.Where(block => block.Terminator is MirReturn).ToArray();
		Assert.Equal(returnCount, returns.Length);
		var shape = Assert.IsType<HirStructShape>(definition.StorageShapes[owner.Identity]);
		var published = context.GetDestructorChildPlan(symbol);
		Assert.NotNull(published);
		var slots = shape.Fields.Select((field, index) => (field, index))
			.Where(entry => MirTypeContracts.IsOwned(entry.field.Type, definition.StorageShapes)).Select(entry => (int?)entry.index).ToArray();
		Assert.Equal(2, slots.Length);
		foreach (var block in returns)
		{
			var returned = Assert.IsType<MirReturn>(block.Terminator);
			var children = returned.CleanupOperations.Where(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild).ToArray();
			Assert.Equal(slots, children.Select(operation => operation.Step.Slot));
			Assert.Equal(published!.ToArray(), children.Select(operation => (operation.Step.Slot!.Value, operation.Step.Type)).ToArray());
			Assert.All(returned.CleanupOperations, operation =>
			{
				Assert.Equal(definition.Receiver, operation.Receiver);
				Assert.Null(operation.Local);
			});
			Assert.Equal(2, returned.CleanupOperations.Count(operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor));
			Assert.DoesNotContain(returned.CleanupOperations, operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor
				&& Equals(operation.Step.Callable, definition.Signature.Callable));

			var missing = returned with { CleanupOperations = returned.CleanupOperations.RemoveAt(0) };
			var invalid = definition with { Blocks = definition.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = missing }) };
			Assert.False(MirStructuralVerifier.IsValid(invalid, effects));
			var wrong = returned.CleanupOperations.SetItem(0, children[0] with { Receiver = null });
			invalid = definition with { Blocks = definition.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = returned with { CleanupOperations = wrong } }) };
			Assert.False(MirStructuralVerifier.IsValid(invalid, effects));
		}

		var callerDeclaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == caller);
		var callerInput = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(callerDeclaration));
		var opaque = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(callerInput)).Body;
		Assert.Equal(2, opaque.DropRecipes[owner.Identity].Count(step => step.Kind == MirDropStepKind.RequiresChildAuthority));
		var proved = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(callerInput, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(proved, effects));
		Assert.False(MirStructuralVerifier.IsValid(proved));
		var recipe = proved.DropRecipes[owner.Identity];
		Assert.Equal(slots, recipe.Where(step => step.Kind == MirDropStepKind.ChildDischargedByDestructor).Select(step => step.Slot));
		Assert.Single(recipe, step => step.Kind == MirDropStepKind.InvokeDestructor);
		Assert.DoesNotContain(recipe, step => step.Kind is MirDropStepKind.RequiresChildAuthority or MirDropStepKind.SelectField);
		var exit = Assert.Single(proved.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Equal(2, exit.CleanupOperations.Count(operation => operation.Step.Kind == MirDropStepKind.ChildDischargedByDestructor));
	}

	/// <summary>
	/// Independent fresh owners have lexical cleanup before the common
	/// receiver epilogue. An opaque local drop cannot establish child
	/// authority even though the local has the same scalar-field shape.
	/// </summary>
	[Theory]
	[InlineData("Parent", true)]
	[InlineData("OpaqueParent", false)]
	public void DestructorChildAuthorityChecksIndependentLocalDrops(string name, bool expected)
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/IndependentDestructorLocals.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes.Values.Single(type => type.Name == name);
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate =>
			ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		var effects = MirCallEffects.Analyze(context);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(new HirConcreteBody(body), effects)).Body;
		Assert.Equal(expected, effects.HasDestructorChildAuthority(body));
		Assert.Equal(expected, context.GetDestructorChildPlan(symbol) is not null);
		Assert.False(MirCallEffects.PreservesDestructorChildren(body));
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		var localOwners = graph.Locals.Where(local => !local.IsParameter && MirTypeContracts.IsOwned(local.Type, graph.StorageShapes))
			.Select(local => local.Id).ToHashSet();
		Assert.Equal(expected ? 2 : 1, localOwners.Count);
		var returns = graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>().ToArray();
		Assert.Equal(expected ? 2 : 1, returns.Length);
		foreach (var returned in returns)
		{
			var operations = returned.CleanupOperations;
			var locals = operations.Where(operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor
				&& operation.Local is { } local && localOwners.Contains(local)).ToArray();
			Assert.NotEmpty(locals);
			var children = operations.Where(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild).ToArray();
			Assert.Equal(expected ? 2 : 0, children.Length);
			if (expected)
			{
				Assert.All(locals, operation => Assert.True(operations.IndexOf(operation) < operations.IndexOf(children[0])));
				Assert.All(children, operation => Assert.Equal(graph.Receiver, operation.Receiver));
			}
		}

		if (expected)
		{
			Assert.False(MirStructuralVerifier.IsValid(graph));
			Assert.Contains(graph.ExitCleanup.Values, owners => owners.Count(owner => localOwners.Contains(owner.Local)) == 2);
			Assert.Contains(graph.ExitCleanup.Values, owners => owners.Count(owner => localOwners.Contains(owner.Local)) == 1);
			var missingLeaf = MirCallEffects.Analyze(context, context.GetPublishedFunctionDeclarations());
			Assert.False(MirStructuralVerifier.IsValid(graph, missingLeaf));
		}
	}

	/// <summary>
	/// A discarded fresh value has its own bound cleanup program, not
	/// a receiver or local projection. Missing leaf evidence must not
	/// authorize the automatic receiver epilogue.
	/// </summary>
	[Theory]
	[InlineData("Parent", true, 2)]
	[InlineData("OpaqueParent", false, 1)]
	public void DestructorChildAuthorityChecksIndependentTemporaryDrops(string name, bool expected, int count)
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/IndependentDestructorTemporaries.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes.Values.Single(type => type.Name == name);
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate =>
			ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		Assert.Equal(expected, effects.HasDestructorChildAuthority(input.Body));
		Assert.Equal(expected, context.GetDestructorChildPlan(symbol) is not null);
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));

		var discards = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDiscardOwner>()).ToArray();
		Assert.Equal(count, discards.Length);
		foreach (var discard in discards)
		{
			var fresh = Assert.IsType<MirStructValue>(graph.Blocks[discard.Value.Block.Ordinal].Instructions[discard.Value.Ordinal]);
			var call = Assert.Single(discard.Operations, operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor);
			Assert.Equal(fresh.Type, call.Step.Type);
			Assert.Equal(discard.Value, call.Value);
			Assert.Null(call.Local);
			Assert.Null(call.Receiver);
		}

		Assert.All(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>(), returned =>
			Assert.Equal(expected ? 2 : 0, returned.CleanupOperations.Count(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild)));
		var changed = graph with
		{
			Blocks = graph.Blocks.Select(block => block with
			{
				Instructions = block.Instructions.Select(instruction => ReferenceEquals(instruction, discards[0])
					? discards[0] with { Operations = [] } : instruction).ToImmutableArray()
			}).ToImmutableArray()
		};
		Assert.False(MirStructuralVerifier.IsValid(changed, effects));
		if (expected)
		{
			var missing = MirCallEffects.Analyze(context, context.GetPublishedFunctionDeclarations());
			Assert.False(MirStructuralVerifier.IsValid(graph, missing));
		}
	}

	/// <summary>
	/// An independently formed factory result may be discarded or bound
	/// to a local without delegating receiver authority to its producer.
	/// An opaque producer with the same result shape remains unproved.
	/// </summary>
	[Theory]
	[InlineData("IndependentDestructorFactories", "Parent", true, 2)]
	[InlineData("IndependentDestructorFactories", "OpaqueParent", false, 1)]
	[InlineData("IndependentDestructorFactoryHelpers", "Parent", true, 2)]
	[InlineData("IndependentDestructorFactoryHelpers", "OpaqueParent", false, 1)]
	[InlineData("IndependentDestructorFactoryChains", "Parent", true, 2)]
	[InlineData("IndependentDestructorFactoryChains", "OpaqueParent", false, 1)]
	[InlineData("IndependentDestructorFactoryChains", "RecursiveParent", false, 1)]
	public void DestructorChildAuthorityChecksFreshFactoryResults(string fixture, string name, bool expected, int count)
	{
		var (_, context) = AnalyzeProject($"OwnershipMovePaths/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes.Values.Single(type => type.Name == name);
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate =>
			ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		Assert.Equal(expected, effects.HasDestructorChildAuthority(input.Body));
		Assert.Equal(expected, context.GetDestructorChildPlan(symbol) is not null);
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));

		var discards = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDiscardOwner>()).ToArray();
		Assert.Equal(count, discards.Length);
		foreach (var discard in discards)
		{
			var producer = Assert.IsType<MirInvoke>(graph.Blocks[discard.Value.Block.Ordinal].Instructions[discard.Value.Ordinal]);
			var drop = Assert.Single(discard.Operations, operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor);
			Assert.Equal(producer.Type, drop.Step.Type);
			Assert.Equal(discard.Value, drop.Value);
			Assert.Null(drop.Receiver);
		}

		Assert.All(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>(), returned =>
			Assert.Equal(expected ? 2 : 0, returned.CleanupOperations.Count(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild)));
		if (expected)
		{
			Assert.Contains(graph.ExitCleanup.Values, owners => owners.Any(owner => owner.DestroysValue && !owner.ReleasesBacking));
			Assert.False(MirStructuralVerifier.IsValid(graph, MirCallEffects.Analyze(context, context.GetPublishedFunctionDeclarations())));
		}
	}

	/// <summary>
	/// Whole-live child containers are discharged in the destructor,
	/// not again in the caller. Nested shapes must match the actual
	/// definition, including array extent and tagged variant order.
	/// </summary>
	[Fact]
	public void DestructorContainerChildrenUseExactNestedRecipes()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/ContainerDestructorChildCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes.Values.Single(type => type.Name == "Parent");
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var definition = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(definition, effects));
		Assert.True(effects.HasDestructorChildAuthority(input.Body));
		var published = context.GetDestructorChildPlan(symbol);
		Assert.NotNull(published);
		Assert.Equal(new[] { 1, 2 }, published!.Select(field => field.Ordinal));
		var returns = definition.Blocks.Select(block => block.Terminator).OfType<MirReturn>().ToArray();
		Assert.Equal(2, returns.Length);
		foreach (var returned in returns)
		{
			var steps = returned.CleanupOperations.Select(operation => operation.Step).ToArray();
			Assert.Equal(new int?[] { 1, 2 }, steps.Where(step => step.Kind == MirDropStepKind.SelectDestructorChild).Select(step => step.Slot));
			Assert.Equal(2, Assert.Single(steps, step => step.Kind == MirDropStepKind.ReverseArraySlots).Slot);
			Assert.Equal(0, Assert.Single(steps, step => step.Kind == MirDropStepKind.SelectActiveVariant).Slot);
			Assert.Equal(2, steps.Count(step => step.Kind == MirDropStepKind.InvokeDestructor));
		}

		var caller = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Consume");
		var callerInput = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(caller));
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(callerInput, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		var recipe = graph.DropRecipes[owner.Identity];
		Assert.Equal(2, recipe.Count(step => step.Kind == MirDropStepKind.ChildDischargedByDestructor));
		Assert.Single(recipe, step => step.Kind == MirDropStepKind.InvokeDestructor);
		Assert.DoesNotContain(recipe, step => step.Kind == MirDropStepKind.RequiresChildAuthority);
		Assert.True(effects.DestructorDischargesChildren(graph, owner.Identity, input.Body.Signature.Callable));

		var array = Assert.Single(graph.StorageShapes.Values.OfType<HirArrayShape>());
		var wrongArray = graph with { StorageShapes = graph.StorageShapes.SetItem(array.Type, array with { Extent = 3 }) };
		Assert.False(effects.DestructorDischargesChildren(wrongArray, owner.Identity, input.Body.Signature.Callable));
		var union = Assert.Single(graph.StorageShapes.Values.OfType<HirUnionShape>());
		var wrongUnion = graph with { StorageShapes = graph.StorageShapes.SetItem(union.Type, union with { Variants = union.Variants.Reverse().ToImmutableArray() }) };
		Assert.False(effects.DestructorDischargesChildren(wrongUnion, owner.Identity, input.Body.Signature.Callable));
	}

	/// <summary>
	/// A nested nonempty destructor is proved before its enclosing
	/// definition, regardless of their source order. Opaque nested
	/// definitions do not acquire an automatic epilogue by association.
	/// </summary>
	[Fact]
	public void NestedDestructorAuthorityConvergesFromChildren()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/NestedDestructorChildCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var effects = MirCallEffects.Analyze(context);

		foreach (var name in new[] { "Root", "Branch" })
		{
			var owner = context.StructTypes.Values.Single(type => type.Name == name);
			var symbol = context.Destructors[owner.Identity];
			var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
			var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
			Assert.True(effects.HasDestructorChildAuthority(input.Body));
			Assert.NotNull(context.GetDestructorChildPlan(symbol));
			var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
			Assert.True(MirStructuralVerifier.IsValid(graph, effects));
			var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
			var steps = returned.CleanupOperations.Select(operation => operation.Step).ToArray();
			Assert.Equal(2, steps.Count(step => step.Kind == MirDropStepKind.SelectDestructorChild));
			Assert.DoesNotContain(steps, step => step.Kind == MirDropStepKind.RequiresChildAuthority);
			Assert.Equal(name == "Root" ? 2 : 0, steps.Count(step => step.Kind == MirDropStepKind.ChildDischargedByDestructor));
			Assert.Equal(2, steps.Count(step => step.Kind == MirDropStepKind.InvokeDestructor));
		}

		foreach (var name in new[] { "OpaqueRoot", "OpaqueBranch" })
		{
			var symbol = context.Destructors[context.StructTypes[name].Identity];
			Assert.False(context.HasAutomaticDestructorChildren(symbol));
			Assert.Null(context.GetDestructorChildPlan(symbol));
		}
	}

	/// <summary>
	/// Only a selected non-retaining method on a live child preserves
	/// the pending parent's epilogue. An opaque child method is not
	/// evidence of sole cleanup responsibility.
	/// </summary>
	[Theory]
	[InlineData("Parent", true)]
	[InlineData("OpaqueParent", false)]
	public void DestructorChildAuthorityChecksInstanceCalls(string name, bool expected)
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/ReceiverDestructorChildCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes[name];
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()), candidate => candidate.Receiver.HasValue);
		var receiver = call.Receiver!.Value;
		Assert.IsType<MirFieldAddress>(graph.Blocks[receiver.Block.Ordinal].Instructions[receiver.Ordinal]);
		Assert.Equal(expected, effects.ProvesBackingPreservingCall(graph, call));
		Assert.Equal(expected, effects.HasDestructorChildAuthority(input.Body));
		Assert.Equal(expected, context.GetDestructorChildPlan(symbol) is not null);
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		Assert.All(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>(), returned =>
			Assert.Equal(expected ? 2 : 0, returned.CleanupOperations.Count(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild)));
	}

	/// <summary>
	/// Both spellings of a direct receiver replacement consume a fresh
	/// staged leaf, destroy the old leaf once and restore a whole-live
	/// child before the normal epilogue. Missing effect evidence and a
	/// forged unavailable disposition must fail strict verification.
	/// </summary>
	[Theory]
	[InlineData("DestructorChildReplacement", 2, false)]
	[InlineData("DestructorFactoryChildReplacement", 3, true)]
	public void DestructorChildReplacementRequiresVerifiedOldDrop(string fixture, int count, bool factory)
	{
		var (_, context) = AnalyzeProject($"OwnershipMovePaths/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes["Parent"];
		var child = context.StructTypes["Child"];
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		Assert.Equal(count, input.Body.Operations.OfType<HirOwnedReplace>().Count());

		var effects = MirCallEffects.Analyze(context);
		Assert.True(effects.HasDestructorChildAuthority(input.Body));
		Assert.NotNull(context.GetDestructorChildPlan(symbol));
		Assert.IsType<MirUnavailableBody>(MirLowerer.Lower(input));
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(MirStructuralVerifier.IsValid(graph));
		var sites = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirBeginReplacement>()
			.Select(begin => (Block: block, Begin: begin))).ToArray();
		Assert.Equal(count, sites.Length);
		foreach (var (block, begin) in sites)
		{
			var index = block.Instructions.IndexOf(begin);
			var staged = graph.Blocks[begin.Staged.Block.Ordinal].Instructions[begin.Staged.Ordinal];
			if (factory)
			{
				var producer = Assert.IsType<MirInvoke>(staged);
				Assert.Null(producer.Receiver);
				Assert.Equal(child.Identity, producer.Type);
			}
			else
			{
				Assert.IsType<MirStructValue>(staged);
			}

			Assert.Equal(DestinationOwnershipState.WholeLive, begin.PreviousState);
			Assert.Equal(DestinationCleanupPlan.WholeLive, begin.Cleanup);
			var drop = Assert.IsType<MirDestroyOld>(block.Instructions[index + 1]);
			Assert.Single(drop.Operations, operation => operation.Step.Kind == MirDropStepKind.InvokeDestructor && operation.Step.Type.Equals(child.Identity));
			Assert.IsType<MirInstallReplacement>(block.Instructions[index + 2]);
			Assert.IsType<MirPublishReplacement>(block.Instructions[index + 3]);

			var forged = begin with { PreviousState = DestinationOwnershipState.Unavailable, Cleanup = DestinationCleanupPlan.None };
			var altered = block with { Instructions = block.Instructions.SetItem(index, forged) };
			Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, altered) }, effects));
		}

		var plans = context.ResolvedAssignments.Values.Where(plan => plan.DestinationMovePath?.Root == "this").ToArray();
		Assert.Equal(count, plans.Length);
		Assert.All(plans, plan => Assert.Equal(DestinationCleanupPlan.WholeLive, plan.DestinationCleanupPlan));
		Assert.All(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>(), returned =>
			Assert.Equal(2, returned.CleanupOperations.Count(operation => operation.Step.Kind == MirDropStepKind.SelectDestructorChild)));

		var opaque = context.Destructors[context.StructTypes["OpaqueParent"].Identity];
		Assert.False(context.HasAutomaticDestructorChildren(opaque));
		Assert.Null(context.GetDestructorChildPlan(opaque));
	}

	/// <summary>
	/// Fatal arithmetic edges in an admitted user destructor do not
	/// enter its normal child epilogue. Verify the actual guarded graph,
	/// not just the absence of buffered output from a trapped process.
	/// </summary>
	[Fact]
	public void DestructorTrapDoesNotScheduleChildCleanup()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/DestructorTrapChildCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var owner = context.StructTypes.Values.Single(type => type.Name == "Parent");
		var symbol = context.Destructors[owner.Identity];
		var declaration = Assert.Single(context.GetPublishedDestructorDeclarations(), candidate => ReferenceEquals(context.FindDeclaredDestructor(candidate), symbol));
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var effects = MirCallEffects.Analyze(context);
		var definition = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input, effects)).Body;
		Assert.True(MirStructuralVerifier.IsValid(definition, effects));
		Assert.True(effects.HasDestructorChildAuthority(input.Body));

		var guards = definition.Blocks.Where(block => block.Terminator is MirIntegerBranch).ToArray();
		Assert.NotEmpty(guards);
		var traps = definition.Blocks.Where(block => block.Terminator is MirTrap).ToArray();
		Assert.NotEmpty(traps);
		foreach (var trap in traps)
		{
			Assert.Empty(MirControlFlow.Successors(trap.Terminator));
			Assert.DoesNotContain(definition.ExitCleanup, pair => pair.Key.Source == trap.Id);
			Assert.Contains(guards, guard => MirControlFlow.Successors(guard.Terminator).Any(edge => edge.Target == trap.Id));
			Assert.Empty(trap.Instructions);
		}
	}

	/// <summary>
	/// The activation analysis itself refuses an incomplete or reordered
	/// transaction without relying on the earlier structural verifier.
	/// </summary>
	[Theory]
	[InlineData("publish-before-install")]
	[InlineData("missing-publish")]
	[InlineData("duplicate-destroy")]
	[InlineData("ordinary-access")]
	[InlineData("wrong-target")]
	public void ActivationRejectsInvalidReplacementPhase(string fault)
	{
		var (_, graph) = Lower("BoundOwnedTransfer", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>());
		var index = block.Instructions.IndexOf(begin);
		var destroy = Assert.IsType<MirDestroyOld>(block.Instructions[index + 1]);
		var install = Assert.IsType<MirInstallReplacement>(block.Instructions[index + 2]);
		var publish = Assert.IsType<MirPublishReplacement>(block.Instructions[index + 3]);
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		Assert.True(MirCleanupActivationVerifier.TryAnalyze(graph, scopes, out _));

		var instructions = fault switch
		{
			"publish-before-install" => block.Instructions.SetItem(index + 2, publish).SetItem(index + 3, install),
			"missing-publish" => block.Instructions.SetItem(index + 3, new MirIntegerConstant(publish.Origin, TypeSymbol.Int.Identity, 0)),
			"duplicate-destroy" => block.Instructions.SetItem(index + 2, destroy),
			"ordinary-access" => block.Instructions.SetItem(index + 2, new MirRead(begin.Origin, TypeSymbol.Int.Identity, begin.Destination)),
			"wrong-target" => block.Instructions.SetItem(index + 3, publish with { Destination = new MirPlaceId(block.Id, index) }),
			_ => throw new ArgumentOutOfRangeException(nameof(fault))
		};
		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Instructions = instructions }) };
		Assert.False(MirCleanupActivationVerifier.TryAnalyze(graph, scopes, out _));
	}

	/// <summary>
	/// Removing the comparison from the selected borrow cannot hide a
	/// previous still-needed loan held by a reference slot. Activation
	/// verifies the obligation independently of the structural guard check.
	/// </summary>
	[Fact]
	public void ActivationRequiresLiveCapturedLoanComparison()
	{
		var (_, graph) = Lower("CapturedIndexLoans", "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBorrow>()
			.Any(borrow => !borrow.ConflictingLoans.IsEmpty));
		var borrow = Assert.Single(block.Instructions.OfType<MirBorrow>());
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		Assert.True(MirCleanupActivationVerifier.TryAnalyze(graph, scopes, out _));

		var ordinal = block.Instructions.IndexOf(borrow);
		var altered = block with { Instructions = block.Instructions.SetItem(ordinal, borrow with { ConflictingLoans = [] }) };
		Assert.False(MirCleanupActivationVerifier.TryAnalyze(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, altered) }, scopes, out _));
	}

	/// <summary>
	/// A lost slot fact at a join must not erase the possible transfer
	/// of the array root. An empty owner and a moved owner differ even
	/// when neither has a live element.
	/// </summary>
	[Fact]
	public void UnknownArraySlotFactsDoNotRestoreMovedRoot()
	{
		var (_, graph) = Lower("BoundArrayStateTransfer", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var move = Assert.Single(block.Instructions.OfType<MirStageMove>(), instruction => instruction.ArrayState is not null);
		var root = Assert.IsType<MirLocalAddress>(Place(graph, move.Source)).Local;
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var moved = empty with { Locals = empty.Locals.Add(root, MirArrayStateFlow.Mask.Moved) };
		var joined = moved.Join(empty);
		Assert.True(joined.Locals[root].RootMayBeMoved);
		Assert.True(joined.Equivalent(empty.Join(moved)));

		var flow = new MirArrayStateFlow(graph, graph.Scopes.ToDictionary(scope => scope.Id));
		var ordinal = block.Instructions.IndexOf(move);
		Assert.False(flow.Apply(block, ordinal, [], ref joined, true));

		var available = empty with { Locals = empty.Locals.Add(root, MirArrayStateFlow.Mask.Unavailable) };
		Assert.True(flow.Apply(block, ordinal, [], ref available, true));
		var staged = available.Values[new MirValueId(block.Id, ordinal)];
		Assert.False(staged.RootMayBeMoved);
		Assert.Equal(MirArrayStateFlow.Availability.Unavailable, staged.At(0));
	}

	/// <summary>
	/// Incoming and returned array masks are supplied by the selected
	/// callable transport, not inferred as fully initialized from its type.
	/// </summary>
	[Fact]
	public void CallableArrayStateStartsUnknownRatherThanAllLive()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/DirectArrayOwnershipTransport.cvl", prepareExecution: true);
		var (_, callee) = Lower(context, "RoundTrip");
		var parameter = Assert.Single(callee.Locals, local => local.IsParameter);
		var flow = new MirArrayStateFlow(callee, callee.Scopes.ToDictionary(scope => scope.Id));
		var incoming = flow.Entry().Locals[parameter.Id];
		Assert.False(incoming.RootMayBeMoved);
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, incoming.At(0));

		var (_, caller) = Lower(context, "main");
		flow = new MirArrayStateFlow(caller, caller.Scopes.ToDictionary(scope => scope.Id));
		foreach (var block in caller.Blocks)
		{
			foreach (var call in block.Instructions.OfType<MirInvoke>().Where(instruction => instruction.Selection.Signature.ReturnArrayState is not null))
			{
				var ordinal = block.Instructions.IndexOf(call);
				var state = MirArrayStateFlow.Snapshot.Empty;
				Assert.True(flow.Apply(block, ordinal, call.Arguments, ref state, true));
				var returned = state.Values[new MirValueId(block.Id, ordinal)];
				Assert.False(returned.RootMayBeMoved);
				Assert.Equal(MirArrayStateFlow.Availability.Unknown, returned.At(0));
			}
		}
	}

	/// <summary>
	/// Each concrete generic signature retains the actual substituted
	/// element identity and private slot-state transport. Different caller
	/// masks do not create another ABI or specialize the callable again.
	/// </summary>
	[Fact]
	public void GenericArrayCallsRetainConcreteStateContracts()
	{
		var (_, context) = AnalyzeProject("OwnershipMovePaths/GenericArrayOwnershipTransport.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var (_, caller) = Lower(context, "main");
		var plans = new List<OwnershipArrayStatePlan>();
		var abiPlans = new List<AbiSignaturePlan>();
		foreach (var name in new[] { "Relay<int>", "Relay<long>" })
		{
			var symbol = context.MonomorphizedFunctions[name];
			Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(symbol));
			var declaration = Assert.Single(context.MonomorphizedFunctionDecls,
				candidate => ReferenceEquals(context.GetGeneratedFunctionSymbol(candidate), symbol));
			var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
			var result = MirLowerer.Lower(input);
			Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
			var graph = Assert.IsType<MirLoweredBody>(result).Body;
			Assert.True(MirStructuralVerifier.IsValid(graph));

			var plan = Assert.IsType<OwnershipArrayStatePlan>(graph.Signature.ReturnArrayState);
			Assert.Equal(2, plan.Extent);
			Assert.False(plan.Type.IsDependent);
			Assert.False(plan.Element.IsDependent);
			Assert.Equal(plan, Assert.Single(graph.Signature.Parameters).ArrayState);
			Assert.Equal(plan, input.Body.Signature.ReturnArrayState);
			Assert.Equal(symbol.ReturnType.Identity, plan.Type);

			var parameterTypes = symbol.Parameters.Select(parameter => parameter.Type).ToArray();
			Assert.True(context.AbiPlans.TryGetSignature(symbol.ReturnType, parameterTypes, AbiSignatureKind.Internal, null, false, out var abi));
			Assert.Equal(plan, abi.Return.OwnershipState);
			Assert.Equal(plan, Assert.Single(abi.Parameters).OwnershipState);
			Assert.True(context.AbiPlans.TryGetSignature(symbol.ReturnType, parameterTypes, AbiSignatureKind.Internal, null, false, out var repeated));
			Assert.True(abi.IsCompatibleWith(repeated));
			Assert.False(context.AbiPlans.TryGetSignature(symbol.ReturnType, parameterTypes, AbiSignatureKind.SafeDelegateThunk, null, false, out _));
			abiPlans.Add(abi);
			plans.Add(plan);

			var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
			Assert.Equal(plan, Assert.IsType<MirStageMove>(Value(graph, returned.Value!.Value)).ArrayState);

			var calls = caller.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>())
				.Where(call => call.Selection.Signature.Callable.Equals(graph.Signature.Callable)).ToArray();
			Assert.Equal(name == "Relay<int>" ? 2 : 1, calls.Length);
			foreach (var call in calls)
			{
				Assert.Equal(plan, call.Selection.Signature.ReturnArrayState);
				Assert.Equal(plan, Assert.Single(call.Selection.Signature.Parameters).ArrayState);
				Assert.Equal(plan, Assert.IsType<MirStageMove>(Value(caller, Assert.Single(call.Arguments))).ArrayState);
			}
		}

		Assert.NotEqual(plans[0].Element, plans[1].Element);
		Assert.NotEqual(plans[0].Type, plans[1].Type);
		Assert.False(abiPlans[0].IsCompatibleWith(abiPlans[1]));
		Assert.NotEqual(abiPlans[0].Return.ObjectSize, abiPlans[1].Return.ObjectSize);
	}

	[Fact]
	public void DuplicateDestroyPhaseRejected()
	{
		var (_, graph) = Lower("BoundOwnedReplacement", "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var destroy = block.Instructions.OfType<MirDestroyOld>().First();
		var ordinal = block.Instructions.IndexOf(destroy);
		var invalid = block with { Instructions = block.Instructions.Insert(ordinal + 1, destroy) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	[Fact]
	public void RejectsStaleReplacementCleanupReceipt()
	{
		var (_, graph) = Lower("BoundOwnedReplacement", "Calculate");
		var staleSource = graph.BodyInstanceId!.Source with { Ordinal = graph.BodyInstanceId.Source.Ordinal + 1 };
		var staleInstance = new MirBodyInstanceId(staleSource, new MirGraphRevision());
		var invalid = graph with
		{
			CleanupReceipt = graph.CleanupReceipt! with { ElaboratedInstance = staleInstance }
		};

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	[Fact]
	public void RejectsInvalidOwnerDropAfterReplacementTransfer()
	{
		var (_, graph) = Lower("BoundOwnedReplacement", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>(), item => item.Cleanup == DestinationCleanupPlan.WholeLive);
		var invalidBlock = block with { Instructions = block.Instructions.Add(new MirDiscardOwner(begin.Origin, begin.Staged)) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(invalidBlock.Id.Ordinal, invalidBlock) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	[Fact]
	public void ExactReturnPlanPreservesPerOwnerReleaseIdentity()
	{
		var (_, context) = AnalyzeProject("Memory/DirectHeapReturnCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var inspection = new Cvolo.Analysis.PreparedMirInspection(context);
		var inspected = inspection.Lower(input.Body);
		var graph = Assert.IsType<MirLoweredBody>(inspected.Result).Body;
		var proof = Assert.IsType<Cvolo.Analysis.PreparedMirProof>(inspection.FindCheckedProof(graph));

		Assert.True(proof.MatchesGraph());
		var transferSites = proof.Dispositions.Where(pair => pair.Value.Any(owner => owner.Kind == MirBackingDispositionKind.Transfer)).ToArray();
		Assert.NotEmpty(transferSites);
		var selections = new Dictionary<HirLocalId, HashSet<HirLocalId>>();
		foreach (var (_, owners) in transferSites)
		{
			Assert.DoesNotContain(owners, owner => owner.Kind == MirBackingDispositionKind.Unresolved);
			var transfer = Assert.Single(owners, owner => owner.Kind == MirBackingDispositionKind.Transfer);
			var releases = owners.Where(owner => owner.Kind == MirBackingDispositionKind.Release).ToArray();
			Assert.Equal(2, releases.Length);
			Assert.All(owners, owner => Assert.Equal(owner.Local, graph.Blocks[owner.Reservation.Block.Ordinal].Instructions[owner.Reservation.Ordinal] is MirHeapReserve reserve ? reserve.Local : default));
			Assert.Equal(owners.Length, owners.Select(owner => owner.Local).Distinct().Count());
			Assert.Equal(owners.Length, owners.Select(owner => owner.Reservation).Distinct().Count());
			var released = releases.Select(owner => owner.Local).ToHashSet();
			if (selections.TryGetValue(transfer.Local, out var existing))
				Assert.True(existing.SetEquals(released));
			else
				selections.Add(transfer.Local, released);
		}
		Assert.Equal(2, selections.Count);
		foreach (var (transfer, released) in selections)
		{
			Assert.DoesNotContain(transfer, released);
			var other = Assert.Single(selections.Keys, candidate => candidate != transfer);
			Assert.Contains(other, released);
		}

		var common = selections.Values.Aggregate((left, right) => left.Intersect(right).ToHashSet());
		Assert.Single(common);
	}

	/// <summary>
	/// Injected proof metadata with a user-defined intrinsic identity is
	/// rejected even when the array, index and extent otherwise match.
	/// </summary>
	[Fact]
	public void NegativeInjectionRejectsWrongIntrinsicIdentity()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slot = IndexedSlotIdentity.Fixed(array, 0, 2);
		var query = new IsLiveQuery("values",
			new Cvolo.Core.AST.Expressions.IdentifierExpressionSyntax(default, "i"), default)
		{
			IntrinsicIdentity = "extension.Resource.IsLive",
			IndexKey = slot.IndexKey,
			DependencyVersion = slot.DependencyVersion,
			ReceiverPlace = array,
			SlotIdentity = slot
		};

		Assert.False(IndexedAccessProofRules.TryAcceptTrueEdge(query, slot, out var proof));
		Assert.Null(proof);
	}

	/// <summary>
	/// Negative and width-overflowing runtime indices never truncate into a
	/// valid slot or permit a payload read.
	/// </summary>
	[Fact]
	public void NegativeInjectionRejectsNegativeAndOversizedIndex()
	{
		Assert.Equal(IndexedBoundsResult.Negative, IndexedAccessProofRules.ClassifyIndex(-1, 2));
		Assert.Equal(IndexedBoundsResult.OutOfRange,
			IndexedAccessProofRules.ClassifyIndex(new System.Numerics.BigInteger(4294967296UL), 2));
		Assert.False(IndexedAccessProofRules.EvaluateRuntimeQueryValue(-1, 2, true));
		Assert.False(IndexedAccessProofRules.EvaluateRuntimeQueryValue(new System.Numerics.BigInteger(4294967296UL), 2, true));
		Assert.False(IndexedAccessProofRules.CanAccessPayload(IndexedBoundsResult.OutOfRange));
	}

	/// <summary>
	/// A proof captured before an index mutation or dependency revision bump
	/// is stale and cannot authorize a later read.
	/// </summary>
	[Fact]
	public void NegativeInjectionRejectsStaleProofAfterMutation()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var original = new IndexedSlotIdentity(array, fixtures.ArrayIndex(array, 0), "i", 0, 2);
		var mutated = original with { IndexKey = "i+1", DependencyVersion = 1 };
		var proof = new IsLiveProofFact(IsLiveIntrinsicContract.Identity, array, original, true);

		Assert.True(IndexedAccessProofRules.IsProofStale(proof, mutated));
		Assert.False(proof.IsValidFor(mutated));
	}

	/// <summary>
	/// A second move of the same slot leaves it unavailable rather than
	/// duplicating the destroyed owner obligation.
	/// </summary>
	[Fact]
	public void NegativeInjectionRejectsDoubleMove()
	{
		var fixtures = new OwnershipDomainFixture();
		var slot = fixtures.Root();
		var moved = OwnershipDomainFixture.Live(slot).MarkMoved(slot);
		var twice = moved.MarkMoved(slot);

		Assert.True(twice.IsDefinitelyUnavailable(slot));
		Assert.False(twice.MayRequireCleanup(slot));
		Assert.Equal(OwnershipReadVerdict.MovedPrimary, twice.EvaluateRead(slot));
	}

	/// <summary>
	/// An unavailable foreach element remains a runtime-checked obligation
	/// when the finite candidate set is conditional; unsupported runtimes
	/// reject instead of silently skipping it.
	/// </summary>
	[Fact]
	public void NegativeInjectionRejectsUnavailableForeachHandling()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slots = new[]
		{
			IndexedSlotIdentity.Fixed(array, 0, 2),
			IndexedSlotIdentity.Fixed(array, 1, 2)
		};
		var liveBoth = OwnershipDomainState.Empty.Initialize(slots[0].Slot).Initialize(slots[1].Slot);
		var onlyFirst = OwnershipDomainState.Empty.Initialize(slots[0].Slot);
		var conditional = liveBoth.Join(onlyFirst);

		Assert.Equal(IndexedAccessDisposition.RuntimeCheck,
			IndexedAccessProofRules.EvaluateCandidates(conditional, [.. slots], supportsRuntimeCheck: true).Disposition);
		Assert.Equal(IndexedAccessDisposition.Unsupported,
			IndexedAccessProofRules.EvaluateCandidates(conditional, [.. slots], supportsRuntimeCheck: false).Disposition);
	}

	/// <summary>
	/// A transported array state whose logical schema or slot liveness differs
	/// is rejected rather than reinterpreted from the destination layout.
	/// </summary>
	[Fact]
	public void NegativeInjectionRejectsMismatchedStateTransport()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var first = fixtures.ArrayIndex(array, 0);
		var second = fixtures.ArrayIndex(array, 1);
		var state = OwnershipDomainFixture.Live(first).MarkMoved(second);
		var transport = IndexedAccessProofRules.BuildTransport(array, [first, second], state);
		var mismatched = transport with { Slots = transport.Slots.SetItem(0, Availability.Moved) };

		Assert.True(transport.PreservesLogicalState(transport with { Array = fixtures.Root() }));
		Assert.False(transport.PreservesLogicalState(mismatched));
		Assert.False(transport.PreservesLogicalState(transport with { SchemaVersion = 2 }));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name, bool prepareExecution = false)
	{
		var (_, context) = AnalyzeProject($"OwnershipMovePaths/{file}.cvl", prepareExecution);
		return Lower(context, name);
	}

	private static (HirBody Hir, MirBody Mir) Lower(BindingContext context, string name, MirCallEffects? effects = null)
	{
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var bound = context.GetHirBodyResult(declaration);
		Assert.True(bound is HirConcreteBody, bound is HirUnavailableBody unavailableHir
			? $"HIR for '{name}' is unavailable: {unavailableHir.Kind}."
			: $"Missing HIR for '{name}'.");
		var input = Assert.IsType<HirConcreteBody>(bound);
		var result = MirLowerer.Lower(input, effects);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph, effects));
		return (input.Body, graph);
	}

	private static MirInstruction Place(MirBody graph, MirPlaceId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}

	private static MirInstruction Value(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
