using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Exercises the named instruction-level acceptance scenarios at the bound
/// HIR, MIR verification and native runtime layers.
/// </summary>
public sealed class MirNamedAcceptanceTests : CompilerTestBase
{
	private const string ReplacementFile = "OwnershipMovePaths/BoundOwnedReplacement.cvl";
	private const string ReplacementOutput = "1\n2\n3\n4";

	/// <summary>
	/// Ordinary access inside a live replacement interval is rejected while
	/// the underlying source replacement executes with the expected trace.
	/// </summary>
	[Fact]
	public void ReplacementReentrantAccessRejected()
	{
		var (hir, graph) = Lower(ReplacementFile, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		Assert.Equal(2, hir.Operations.OfType<HirOwnedReplace>().Count());

		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		var ordinal = block.Instructions.IndexOf(begin);
		var injected = new MirIntegerConstant(begin.Origin, TypeSymbol.Int.Identity, 0);
		var invalidBlock = block with { Instructions = block.Instructions.Insert(ordinal + 1, injected) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalidBlock) };

		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(ReplacementFile, ReplacementOutput);
	}

	/// <summary>
	/// Cleanup authority cannot be duplicated across operations, and the
	/// source replacement keeps exactly one ordered destruction interval.
	/// </summary>
	[Fact]
	public void CleanupAuthorityDoesNotEscape()
	{
		var (hir, graph) = Lower(ReplacementFile, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		Assert.NotEmpty(hir.Operations.OfType<HirOwnedReplace>());

		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirDestroyOld>().Any());
		var destroy = block.Instructions.OfType<MirDestroyOld>().First();
		Assert.NotEmpty(destroy.Operations);
		var duplicated = destroy with { Operations = destroy.Operations.Add(destroy.Operations[0]) };
		var invalidBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(destroy), duplicated) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalidBlock) };

		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(ReplacementFile, ReplacementOutput);
	}

	/// <summary>
	/// Destruction names only the selected replacement destination; another
	/// place cannot discharge the same owner obligation.
	/// </summary>
	[Fact]
	public void DestroyDischargesOnlySelectedOwner()
	{
		var (hir, graph) = Lower(ReplacementFile, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = block.Instructions.OfType<MirBeginReplacement>().First();
		var destroy = Assert.IsType<MirDestroyOld>(block.Instructions[block.Instructions.IndexOf(begin) + 1]);
		Assert.Equal(begin.Destination, destroy.Destination);

		var invalidDestroy = destroy with { Destination = new MirPlaceId(graph.Entry, 0) };
		var invalidBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(destroy), invalidDestroy) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalidBlock) };

		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(ReplacementFile, ReplacementOutput);
	}

	/// <summary>
	/// A constructor replacement closes its transaction before any normal
	/// continuation, and omitting the publication step is rejected.
	/// </summary>
	[Fact]
	public void ReplacingNormalContinuationMustClose()
	{
		const string file = "OwnershipMovePaths/ConstructorReplacementEvaluationOrder.cvl";
		var (hir, graph) = Lower(file, "ReplaceLocal");
		Assert.True(HirVerifier.IsValid(hir));
		Assert.Contains(hir.Operations, operation => operation is HirOwnedReplace or HirOwnedMove);

		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginConstructorReplacement>().Any());
		var begin = block.Instructions.OfType<MirBeginConstructorReplacement>().First();
		var publish = Assert.IsType<MirPublishReplacement>(block.Instructions[block.Instructions.IndexOf(begin) + 3]);
		Assert.Equal(begin.Destination, publish.Destination);
		var afterPublish = block.Instructions.Skip(block.Instructions.IndexOf(publish) + 1).ToArray();
		Assert.DoesNotContain(afterPublish, instruction => instruction is MirBeginReplacement or MirBeginConstructorReplacement
			or MirDestroyOld or MirInstallReplacement);

		var missingPublish = block with
		{
			Instructions = block.Instructions.RemoveAt(block.Instructions.IndexOf(publish))
		};
		var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, missingPublish) };
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(file,
			"1001\n101\n103\n2001\n1006\n2006\n110\n102\n2010\n1014\n2014\n2011\n120\n101\n2020\n1023\n130\n102\n2030\n1034\n2034\n2023");
	}

	/// <summary>
	/// A tagged replacement must retain its tag-aware cleanup postcondition
	/// instead of accepting an unconditional or empty disposition.
	/// </summary>
	[Fact]
	public void VariantSpecificPostconditionRequiresTag()
	{
		const string file = "OwnershipMovePaths/BoundOwnedTagged.cvl";
		var (hir, graph) = Lower(file, "CalculateUnion");
		Assert.True(HirVerifier.IsValid(hir));
		Assert.Contains(hir.Operations.OfType<HirOwnedReplace>(),
			replacement => replacement.Cleanup == DestinationCleanupPlan.TagAwareUnionCleanup);

		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>()
			.Any(begin => begin.Cleanup == DestinationCleanupPlan.TagAwareUnionCleanup));
		var begin = block.Instructions.OfType<MirBeginReplacement>()
			.First(candidate => candidate.Cleanup == DestinationCleanupPlan.TagAwareUnionCleanup);
		var invalidBegin = begin with { Cleanup = DestinationCleanupPlan.None };
		var invalidBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(begin), invalidBegin) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalidBlock) };

		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(file, "10\n1\n2\n5\n3\n4");
	}

	/// <summary>
	/// A consumed argument remains transferred through a call failure; a
	/// call missing its transferred argument is rejected structurally.
	/// </summary>
	[Fact]
	public void CallArgumentTransferNotRolledBackByErr()
	{
		const string file = "OwnershipMovePaths/BoundPartialOwner.cvl";
		var (hir, graph) = Lower(file, "MoveIntoCall");
		Assert.True(HirVerifier.IsValid(hir));
		Assert.NotEmpty(hir.Operations.OfType<HirOwnedMove>());

		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirInvoke>().Any());
		var invoke = Assert.Single(block.Instructions.OfType<MirInvoke>());
		Assert.NotEmpty(invoke.Arguments);

		var invalidInvoke = invoke with { Arguments = [] };
		var invalidBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(invoke), invalidInvoke) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalidBlock) };

		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(file, ReplacementOutput);
	}

	/// <summary>
	/// Installation must target the prepared replacement place, and a
	/// forged destination is rejected before installation can run.
	/// </summary>
	[Fact]
	public void InvalidOwnerTransferEdge()
	{
		var (hir, graph) = Lower(ReplacementFile, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirInstallReplacement>().Any());
		var install = block.Instructions.OfType<MirInstallReplacement>().First();
		var begin = block.Instructions.OfType<MirBeginReplacement>().Single(candidate => candidate.Staged == install.Staged);
		Assert.Equal(begin.Destination, install.Destination);

		var invalidInstall = install with { Destination = new MirPlaceId(graph.Entry, 0) };
		var invalidBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(install), invalidInstall) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, invalidBlock) };

		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(ReplacementFile, ReplacementOutput);
	}

	/// <summary>
	/// Reusing a block ordinal in a fresh graph generation does not make an
	/// old place identity valid again.
	/// </summary>
	[Fact]
	public void OldGenerationPlaceRejectedAfterReuse()
	{
		var (hir, graph) = Lower(ReplacementFile, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var oldBegin = block.Instructions.OfType<MirBeginReplacement>().First();
		var oldPlace = oldBegin.Destination;

		var next = MirGraphRemap.RemapRevision(graph);
		Assert.True(MirStructuralVerifier.IsValid(next));
		var nextBlock = next.Blocks[block.Id.Ordinal];
		var nextBegin = nextBlock.Instructions.OfType<MirBeginReplacement>().First();
		Assert.Equal(oldPlace.Block.Ordinal, nextBegin.Destination.Block.Ordinal);
		Assert.NotEqual(oldPlace, nextBegin.Destination);
		var invalidBlock = nextBlock with
		{
			Instructions = nextBlock.Instructions.SetItem(nextBlock.Instructions.IndexOf(nextBegin), nextBegin with { Destination = oldPlace })
		};
		var invalid = next with { Blocks = next.Blocks.SetItem(nextBlock.Id.Ordinal, invalidBlock) };

		Assert.False(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(ReplacementFile, ReplacementOutput);
	}

	/// <summary>
	/// A borrowed descriptor cannot release its referent backing, while the
	/// source replacement still observes the borrowed referent lifetime.
	/// </summary>
	[Fact]
	public void BorrowedBackingNeverFreedByDescriptor()
	{
		const string file = "OwnershipMovePaths/BorrowedConstructorReplacement.cvl";
		var (hir, graph) = Lower(file, "ReplaceLocal");
		Assert.True(HirVerifier.IsValid(hir));
		Assert.NotEmpty(hir.Operations.OfType<HirBorrow>());
		Assert.NotEmpty(graph.Blocks.SelectMany(candidate => candidate.Instructions).OfType<MirBorrow>());

		var place = new MirPlaceId(new MirBlockId(new MirGraphRevision(), 0), 0);
		var storage = new MirStorageState(MirAllocationState.Allocated, MirInitializationState.Live);
		var borrowed = new MirPlaceContract(place, TypeSymbol.Int.Identity, false, storage, MirPlaceRole.BorrowedReference, TypeSymbol.Int.Identity);
		Assert.True(borrowed.AllowsBorrow);
		Assert.False(borrowed.AllowsDeallocate(exactAllocator: true, staticOrBorrowed: false));
		Assert.False(borrowed.AllowsDeallocate(exactAllocator: true, staticOrBorrowed: true));
		AssertRuntime(file, "2001\n1011\n2011\n2002\n1012\n2012\n2003");
	}

	/// <summary>
	/// Heap cleanup matches the actual allocator and role, including the
	/// ordered backing guard, release and discharge steps.
	/// </summary>
	[Fact]
	public void DeallocationMatchesActualAllocator()
	{
		const string file = "Memory/BoundHeapDestructor.cvl";
		var (hir, graph) = Lower(file, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		var returned = Assert.Single(graph.Blocks.Select(candidate => candidate.Terminator).OfType<MirReturn>());
		Assert.Contains(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.GuardBacking);
		Assert.Contains(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.ReleaseBacking);
		Assert.Contains(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.DischargeBacking);

		var place = new MirPlaceId(new MirBlockId(new MirGraphRevision(), 0), 0);
		var storage = new MirStorageState(MirAllocationState.Allocated, MirInitializationState.Live);
		var owner = new MirPlaceContract(place, TypeSymbol.Int.Identity, true, storage, MirPlaceRole.Owner);
		Assert.True(owner.AllowsDeallocate(exactAllocator: true, staticOrBorrowed: false));
		Assert.False(owner.AllowsDeallocate(exactAllocator: false, staticOrBorrowed: false));
		Assert.False(owner.AllowsDeallocate(exactAllocator: true, staticOrBorrowed: true));
		AssertRuntime(file, "42\n42");
	}

	/// <summary>
	/// A bounded loop without an early return keeps the evaluated borrow
	/// live across its real backedge; a forged backedge target is rejected.
	/// </summary>
	[Fact]
	public void LoopWithoutReturnPreservesLiveBorrow()
	{
		const string file = "DefiniteAssignment/LoopLiveBorrow.cvl";
		var (hir, graph) = Lower(file, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		var loop = Assert.Single(hir.Operations.OfType<HirWhile>());
		var borrow = Assert.Single(graph.Blocks.SelectMany(candidate => candidate.Instructions).OfType<MirBorrow>());
		var borrowBlock = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(borrow));
		var header = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var body = Assert.Single(graph.Blocks, candidate => candidate.Scope == loop.Body.Id);
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(graph));
		Assert.True(flow.Dominates(borrowBlock.Id, body.Id));
		Assert.True(flow.Dominates(header.Id, body.Id));
		Assert.Equal(header.Id, Assert.IsType<MirGoto>(body.Terminator).Edge.Target);
		Assert.Empty(graph.Blocks.Select(candidate => candidate.Terminator).OfType<MirTrap>());

		var backedge = Assert.IsType<MirGoto>(body.Terminator);
		var invalidBackedge = backedge with
		{
			Edge = backedge.Edge with { Target = new MirBlockId(graph.Revision, graph.Blocks.Length) }
		};
		var invalid = graph with { Blocks = graph.Blocks.SetItem(body.Id.Ordinal, body with { Terminator = invalidBackedge }) };
		Assert.False(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(file, string.Empty);
	}

	/// <summary>
	/// A terminated guarded branch carries no synthetic value or fallthrough,
	/// and inserting a fabricated value into its trap block is rejected.
	/// </summary>
	[Fact]
	public void TerminatedBranchHasNoSyntheticValue()
	{
		const string file = "ControlFlow/BoundNonReturningPath.cvl";
		var (hir, graph) = Lower(file, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		var traps = graph.Blocks.Select(candidate => candidate.Terminator).OfType<MirTrap>().ToArray();
		Assert.NotEmpty(traps);
		Assert.All(traps, trap => Assert.Empty(MirControlFlow.Successors(trap)));
		Assert.DoesNotContain(graph.Blocks.SelectMany(candidate => candidate.Instructions),
			instruction => instruction is MirDefaultConstant or MirFormDefault);

		var trapBlock = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirTrap);
		var trap = Assert.IsType<MirTrap>(trapBlock.Terminator);
		var injected = new MirIntegerConstant(trap.Origin, TypeSymbol.Int.Identity, 0);
		var invalidBlock = trapBlock with { Instructions = [injected] };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(trapBlock.Id.Ordinal, invalidBlock) };
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
		AssertRuntime(file, string.Empty);
	}

	/// <summary>
	/// Cleanup elaboration receipts are bound to the exact graph revision;
	/// a stale elaboration revision is rejected by semantic verification.
	/// </summary>
	[Fact]
	public void StaleCleanupProofRejected()
	{
		var (hir, graph) = Lower(ReplacementFile, "Calculate");
		Assert.True(HirVerifier.IsValid(hir));
		Assert.NotNull(graph.CleanupReceipt);
		var stale = graph with
		{
			CleanupReceipt = graph.CleanupReceipt! with { ElaboratedRevision = new MirGraphRevision() }
		};

		Assert.True(MirStructuralVerifier.IsStructurallyValid(stale));
		Assert.False(MirSemanticVerifier.IsValid(stale));
		Assert.False(MirStructuralVerifier.IsValid(stale));
		AssertRuntime(ReplacementFile, ReplacementOutput);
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

	private void AssertRuntime(string fixture, string expected)
	{
		var name = Path.GetFileNameWithoutExtension(fixture);
		var folder = Path.GetDirectoryName(fixture)!.Replace('\\', '/');
		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(fixture, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
			var (runCode, output) = ExecuteBinary(name, folder);
			Assert.Equal(0, runCode);
			Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
		}
	}
}
