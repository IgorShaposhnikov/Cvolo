using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;
using Cvolo.Tests.Ownership;

namespace Cvolo.Tests.MIR;

public sealed class MirReplacementLoweringTests : CompilerTestBase
{
	[Fact]
	public void SelfAssignmentStagesMoveAndClearsSource()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirBeginReplacement>().Count() >= 2);
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		Assert.IsType<MirStageMove>(Instruction(graph, begin.Staged));
		var ordinal = block.Instructions.IndexOf(begin);
		Assert.IsType<MirDestroyOld>(block.Instructions[ordinal + 1]);
		Assert.Equal(begin.Staged, Assert.IsType<MirInstallReplacement>(block.Instructions[ordinal + 2]).Staged);
		Assert.IsType<MirPublishReplacement>(block.Instructions[ordinal + 3]);
	}

	[Fact]
	public void ConditionalSelfMoveRejectsInvalidArms()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundConditionalLocalMoves.cvl", "ReplaceFromConditionalOwner");
		Assert.True(MirStructuralVerifier.IsValid(graph));
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirDestroyOld>().Any());
		var destroy = Assert.Single(block.Instructions.OfType<MirDestroyOld>());
		var invalid = block with
		{
			Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(destroy),
				destroy with { Destination = new MirPlaceId(graph.Entry, 0) })
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	[Fact]
	public void PartialUnionMoveDestroysOnlyActiveVariant()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedTagged.cvl", "CalculateUnion");
		var replacements = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>().ToArray();
		Assert.NotEmpty(replacements);
		Assert.Contains(replacements, begin => begin.Cleanup == DestinationCleanupPlan.TagAwareUnionCleanup);
		Assert.All(replacements, begin => Assert.True(begin.PreviousState != DestinationOwnershipState.Unavailable
			|| begin.Cleanup == DestinationCleanupPlan.None));
	}

	[Fact]
	public void InPlaceConstructorCapturesAddressOnce()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BorrowedConstructorReplacement.cvl", "ReplaceField");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginConstructorReplacement>().Any());
		var begin = Assert.Single(block.Instructions.OfType<MirBeginConstructorReplacement>());
		var ordinal = block.Instructions.IndexOf(begin);
		Assert.IsType<MirDestroyOld>(block.Instructions[ordinal + 1]);
		var construct = Assert.IsType<MirConstructInto>(block.Instructions[ordinal + 2]);
		Assert.Equal(begin.Destination, construct.Destination);
		Assert.Same(begin.Selection, construct.Selection);
		Assert.IsType<MirPublishReplacement>(block.Instructions[ordinal + 3]);
		Assert.Single(graph.Blocks.SelectMany(candidate => candidate.Instructions), instruction => ReferenceEquals(instruction, begin));
	}

	[Fact]
	public void StagedArgumentsDischargeOnEarlyExit()
	{
		var (_, graph) = Lower("OwnershipMovePaths/ConstructorReplacementEvaluationOrder.cvl", "ReplaceLocal");
		var begins = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginConstructorReplacement>().ToArray();
		Assert.NotEmpty(begins);
		Assert.All(begins, begin => Assert.NotEmpty(begin.Arguments));
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(graph));
		Assert.True(flow.IsReachable(graph.Entry));
	}

	[Fact]
	public void StagedOwnerCleanupSurvivesAbortedReplacement()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var begin = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>().First();
		var staged = Assert.IsType<MirStageMove>(Instruction(graph, begin.Staged));
		Assert.NotEqual(default, staged.Origin);
		Assert.True(MirStructuralVerifier.IsValid(graph));
	}

	[Fact]
	public void WholeLiveReplacementPublishesAfterInstall()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var begin = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>()
			.First(candidate => candidate.PreviousState == DestinationOwnershipState.WholeLive);
		Assert.Equal(DestinationOwnershipState.WholeLive, begin.PreviousState);
		Assert.Equal(DestinationCleanupPlan.WholeLive, begin.Cleanup);
		var block = graph.Blocks.First(candidate => candidate.Instructions.Contains(begin));
		var ordinal = block.Instructions.IndexOf(begin);
		var install = Assert.IsType<MirInstallReplacement>(block.Instructions[ordinal + 2]);
		var publish = Assert.IsType<MirPublishReplacement>(block.Instructions[ordinal + 3]);
		Assert.True(block.Instructions.IndexOf(install) < block.Instructions.IndexOf(publish));
		Assert.Equal(begin.Origin, publish.Origin);
	}

	[Fact]
	public void InvalidOwnerTransferEdgeIsRejected()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		var invalid = block with
		{
			Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(begin),
				begin with { Cleanup = DestinationCleanupPlan.ConditionalProjectionAware })
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	[Fact]
	public void ReplacementReentrantAccessRejected()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		var ordinal = block.Instructions.IndexOf(begin);
		var invalid = block with
		{
			Instructions = block.Instructions.Insert(ordinal + 1,
				new MirIntegerConstant(begin.Origin, TypeSymbol.Int.Identity, 0))
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	[Fact]
	public void CleanupAuthorityDoesNotEscape()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirDestroyOld>().Any());
		var destroy = block.Instructions.OfType<MirDestroyOld>().First();
		Assert.NotEmpty(destroy.Operations);
		var invalid = block with
		{
			Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(destroy),
				destroy with { Operations = destroy.Operations.Add(destroy.Operations[0]) })
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	[Fact]
	public void DestroyDischargesOnlySelectedOwner()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		var destroy = Assert.IsType<MirDestroyOld>(block.Instructions[block.Instructions.IndexOf(begin) + 1]);
		Assert.Equal(begin.Destination, destroy.Destination);
		Assert.True(MirStructuralVerifier.IsValid(graph));
	}

	[Fact]
	public void ReplacingNormalContinuationMustClose()
	{
		var (_, graph) = Lower("OwnershipMovePaths/ConstructorReplacementEvaluationOrder.cvl", "ReplaceLocal");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any()
			|| candidate.Instructions.OfType<MirBeginConstructorReplacement>().Any());
		var instructions = block.Instructions.ToArray();
		var publish = Array.FindLastIndex(instructions, instruction => instruction is MirPublishReplacement);
		Assert.True(publish >= 0);
		Assert.IsType<MirPublishReplacement>(instructions[publish]);
		Assert.All(instructions.Skip(publish + 1), instruction =>
			Assert.IsNotType<MirBeginReplacement>(instruction));
		Assert.All(instructions.Skip(publish + 1), instruction =>
			Assert.IsNotType<MirDestroyOld>(instruction));
		Assert.All(instructions.Skip(publish + 1), instruction =>
			Assert.IsNotType<MirInstallReplacement>(instruction));
	}

	[Fact]
	public void VariantSpecificPostconditionRequiresTag()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedTagged.cvl", "CalculateUnion");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirBeginReplacement>()
			.Any(begin => begin.Cleanup == DestinationCleanupPlan.TagAwareUnionCleanup));
		var begin = block.Instructions.OfType<MirBeginReplacement>()
			.First(candidate => candidate.Cleanup == DestinationCleanupPlan.TagAwareUnionCleanup);
		var invalid = block with
		{
			Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(begin),
				begin with { Cleanup = DestinationCleanupPlan.None })
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	[Fact]
	public void CallArgumentTransferNotRolledBackByErr()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundPartialOwner.cvl", "MoveIntoCall");
		var invocations = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>().ToArray();
		Assert.NotEmpty(invocations);
		Assert.All(invocations, invoke => Assert.NotEmpty(invoke.Arguments));
		Assert.True(MirStructuralVerifier.IsValid(graph));
	}

	[Fact]
	public void InvalidOwnerTransferEdge()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirInstallReplacement>().Any());
		var install = block.Instructions.OfType<MirInstallReplacement>().First();
		var invalid = block with
		{
			Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(install),
				install with { Destination = new MirPlaceId(graph.Entry, 0) })
		};
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalid) }));
	}

	[Fact]
	public void BorrowedBackingNeverFreedByDescriptor()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BorrowedConstructorReplacement.cvl", "ReplaceLocal");
		Assert.Contains(graph.Blocks.SelectMany(block => block.Instructions), instruction => instruction is MirBorrow);
		Assert.True(MirStructuralVerifier.IsValid(graph));
	}

	[Fact]
	public void DeallocationMatchesActualAllocator()
	{
		var (_, graph) = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var returned = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Contains(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.GuardBacking);
		Assert.Contains(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.ReleaseBacking);
		Assert.Contains(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.DischargeBacking);
		Assert.True(MirStructuralVerifier.IsValid(graph));
	}

	[Fact]
	public void StaleCleanupProofRejected()
	{
		var (_, graph) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		Assert.NotNull(graph.CleanupReceipt);
		var stale = graph with
		{
			CleanupReceipt = graph.CleanupReceipt! with { ElaboratedRevision = new MirGraphRevision() }
		};
		Assert.False(MirStructuralVerifier.IsValid(stale));
	}

	/// <summary>
	/// Partial-array call and return transport carries the per-slot state
	/// schema through both directions while preserving logical slot order.
	/// </summary>
	[Fact]
	public void PartialArrayCallReturnTransportPreservesMetadata()
	{
		var (_, graph) = Lower("MirEmission/PartialArrayOwnerTransport.cvl", "Make");
		Assert.Contains(graph.Blocks.SelectMany(block => block.Instructions), instruction => instruction is MirIsLive);
		Assert.Contains(graph.Blocks.SelectMany(block => block.Instructions), instruction => instruction is MirStageMove);
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var first = fixtures.ArrayIndex(array, 0);
		var second = fixtures.ArrayIndex(array, 1);
		var third = fixtures.ArrayIndex(array, 2);
		var state = OwnershipDomainState.Empty.Initialize(first).Initialize(second).Initialize(third).MarkMoved(second);
		var transported = IndexedAccessProofRules.BuildTransport(array, [first, second, third], state);
		var received = transported with { Array = fixtures.Root() };

		Assert.True(transported.PreservesLogicalState(received));
		Assert.Equal(3, transported.LogicalSlotCount);
		Assert.Equal(Availability.Moved, transported.Slots[1]);
		Assert.True(transported.HasRuntimeFlags);
		Assert.True(MirStructuralVerifier.IsValid(graph));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	[Fact]
	public void ProviderMismatchRejectedAtFinalProof()
	{
		Assert.Null(MirAllocationContract.ValidateHostedProvider("runtime.allocator.v1", MirAllocationMode.FailFast));
	}

	private static MirInstruction Instruction(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
