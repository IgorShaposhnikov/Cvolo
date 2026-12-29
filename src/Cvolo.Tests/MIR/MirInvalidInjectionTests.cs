using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Exercises invalid graph, cleanup, ownership, delegate and release-plan
/// injections against the structural and semantic verification layers.
/// </summary>
public sealed class MirInvalidInjectionTests : Core.CompilerTestBase
{
	/// <summary>
	/// Removing an applicable cleanup obligation at a scope exit must be
	/// rejected by semantic verification even when the graph remains well typed.
	/// </summary>
	[Fact]
	public void MissingCleanupAtScopeExitRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundExitStorageCleanup.cvl", "Calculate");
		var site = graph.ExitCleanup.Keys.First();
		var invalid = graph with { ExitCleanup = graph.ExitCleanup.Remove(site) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// Reading an optional payload on the absent branch has no active variant
	/// proof and therefore cannot pass semantic verification.
	/// </summary>
	[Fact]
	public void InactiveOptionalPayloadRejected()
	{
		var graph = Lower("OptionalChaining/BoundAggregateChain/BoundAggregateChain.cvl", "ReadOptionalBox");
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		var payload = Assert.Single(some.Instructions.OfType<MirOptionPayload>());
		var injected = new MirOptionPayload(payload.Origin, payload.Type, payload.Option);
		var invalidNone = none with { Instructions = none.Instructions.Add(injected) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(invalidNone.Id.Ordinal, invalidNone) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// A staged owner that has already been transferred into its replacement
	/// cannot be dropped again.
	/// </summary>
	[Fact]
	public void TransferredOwnerDroppedRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var block = Assert.Single(graph.Blocks);
		var begin = Assert.Single(block.Instructions.OfType<MirBeginReplacement>(), item => item.Cleanup == DestinationCleanupPlan.WholeLive);
		var invalidBlock = block with { Instructions = block.Instructions.Add(new MirDiscardOwner(begin.Origin, begin.Staged)) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(invalidBlock.Id.Ordinal, invalidBlock) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// Changing the dynamic index extent after its guarded proof makes the
	/// captured runtime move proof stale.
	/// </summary>
	[Fact]
	public void DynamicIndexStaleProofRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundDynamicOwnedArray.cvl", "Calculate");
		var moveBlock = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirStageMove>().Any(move => move.RuntimeSelected));
		var move = Assert.Single(moveBlock.Instructions.OfType<MirStageMove>(), item => item.RuntimeSelected);
		var sourceBlock = graph.Blocks[move.Source.Block.Ordinal];
		var address = Assert.IsType<MirIndexAddress>(Place(graph, move.Source));
		var changedSource = sourceBlock with { Instructions = sourceBlock.Instructions.SetItem(move.Source.Ordinal, address with { Extent = address.Extent + 1 }) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(changedSource.Id.Ordinal, changedSource) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// Reading an owned source after its move has transferred the value is
	/// rejected by semantic ownership analysis.
	/// </summary>
	[Fact]
	public void MovedSourceReadRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedTransfer.cvl", "Calculate");
		var move = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStageMove>().First();
		var block = graph.Blocks[move.Source.Block.Ordinal];
		var read = new MirRead(move.Origin, move.Type, move.Source);
		var invalidBlock = block with { Instructions = block.Instructions.Add(read) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(invalidBlock.Id.Ordinal, invalidBlock) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// A joined block parameter cannot be used without its incoming edge
	/// transfer; the structural layer rejects the missing edge argument.
	/// </summary>
	[Fact]
	public void JoinValueWithoutIncomingTransferRejected()
	{
		var graph = Lower("Flow/BoundConditionalValues.cvl", "ChoosePoint");
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var then = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var joinEdge = Assert.IsType<MirGoto>(then.Terminator).Edge;
		Assert.Single(joinEdge.Arguments);
		var invalidThen = then with { Terminator = new MirGoto(then.Terminator.Origin, joinEdge with { Arguments = [] }) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(invalidThen.Id.Ordinal, invalidThen) };

		Assert.False(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
	}

	/// <summary>
	/// Cleanup insertion must refresh the cleanup proof receipt; retaining
	/// a stale elaborated revision invalidates the semantic proof.
	/// </summary>
	[Fact]
	public void CleanupInsertionInvalidatesOldProof()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var staleReceipt = graph.CleanupReceipt! with { ElaboratedRevision = new MirGraphRevision() };
		var invalid = graph with { CleanupReceipt = staleReceipt };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// A bound method thunk with the wrong hidden context receiver must be
	/// rejected during semantic verification.
	/// </summary>
	[Fact]
	public void WrongHiddenContextRejected()
	{
		var graph = Lower("Delegates/BoundMethodHir.cvl", "FromReference");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBoundMethodDelegate>().Any());
		var method = Assert.Single(block.Instructions.OfType<MirBoundMethodDelegate>());
		var thunk = method.Thunk;
		var wrongContext = new HirLocalId(thunk.SourceRevision, thunk.Signature.Parameters.Length + 1);
		var invalidThunk = thunk with { ForwardingThunk = thunk.ForwardingThunk! with { ContextReceiver = wrongContext } };
		var invalidMethod = method with { Thunk = invalidThunk };
		var invalidBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(method), invalidMethod) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(invalidBlock.Id.Ordinal, invalidBlock) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// An owner cleanup without its environment identity must be rejected
	/// before any cleanup call can be admitted.
	/// </summary>
	[Fact]
	public void EnvironmentDroppedBeforeOwnerCleanupRejected()
	{
		var graph = Lower("OwnershipMovePaths/BoundExitStorageCleanup.cvl", "Calculate");
		var invalid = graph with { EnvironmentId = null };

		Assert.False(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
	}

	/// <summary>
	/// A borrowed capture referent cannot be scheduled for owned destructor
	/// cleanup in the generated lambda body.
	/// </summary>
	[Fact]
	public void BorrowedCaptureReferentDestructorRejected()
	{
		var graph = Lower("Delegates/BoundLambdaBodies.cvl", "Borrowed");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirLambda>().Any());
		var lambda = Assert.Single(block.Instructions.OfType<MirLambda>());
		var child = lambda.Implementation;
		var capture = Assert.Single(child.CaptureSlots, slot => slot.Mode == LambdaCaptureMode.Ref);
		var rootScope = child.Scopes[0];
		var invalidChild = child with
		{
			Scopes = child.Scopes.SetItem(0, rootScope with { OwnedCleanup = rootScope.OwnedCleanup.Add(capture.Local) })
		};
		var invalidLambda = lambda with { Implementation = invalidChild };
		var invalidBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(lambda), invalidLambda) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(invalidBlock.Id.Ordinal, invalidBlock) };

		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// A generated thunk that has lost its verified graph state cannot be
	/// admitted as executable generated MIR.
	/// </summary>
	[Fact]
	public void UnverifiedGeneratedThunkRejected()
	{
		var graph = Lower("Delegates/BoundMethodHir.cvl", "FromReference");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirBoundMethodDelegate>().Any());
		var method = Assert.Single(block.Instructions.OfType<MirBoundMethodDelegate>());
		var invalidMethod = method with { Thunk = method.Thunk with { GraphState = MirGraphState.Built } };
		var invalidBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(method), invalidMethod) };
		var invalid = graph with { Blocks = graph.Blocks.SetItem(invalidBlock.Id.Ordinal, invalidBlock) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(invalid));
		Assert.False(MirSemanticVerifier.IsValid(invalid));
		Assert.False(MirStructuralVerifier.IsValid(invalid));
	}

	/// <summary>
	/// Release admission must reject a module whose external storage demand
	/// has no complete verified body contract instead of falling back.
	/// </summary>
	[Fact]
	public void UnresolvedOperationRejectedAtRelease()
	{
		using var generator = new CodeGenerator("invalid-release", new TargetLayout());
		var executable = PrepareExecutable("MirEmission/ForeignNestedBooleanStorage.cvl", generator);

		Assert.Throws<InvalidOperationException>(() => executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken));
	}

	private MirBody Lower(string fixture, string name)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}

	private static MirInstruction Place(MirBody graph, MirPlaceId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}

	private static PreparedExecutableCompilation PrepareExecutable(string fixture, CodeGenerator generator)
	{
		var parser = new AntlrSyntaxParser();
		var binder = new Binder();
		var module = generator.Module;
		binder.Context.ConfigureTarget(TargetContext.Create(module.Target, TargetLayout.ResolvePointerBits(module.DataLayout) / 8, module.DataLayout));
		var file = new CompilationContext(TestCases.ReadText(fixture), TestCases.PathOf(fixture));
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(file));
		binder.Context.FileContexts.Add(unit, file);
		var prepared = binder.PrepareExecutableSources(new List<CompilationUnitSyntax> { unit }, parser, false);
		binder.BindAndValidateImports(prepared);
		Assert.False(binder.Diagnostics.HasErrors, string.Join(Environment.NewLine, binder.Diagnostics.Diagnostics));
		return binder.PrepareEmission(binder.LowerExecutableSources(prepared));
	}
}
