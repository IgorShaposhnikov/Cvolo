using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Records the executable acceptance matrix for typed lowering, control flow,
/// checked Result flow, ownership, invalid injection, cleanup elaboration and
/// generated or intrinsic operation coverage.
/// </summary>
public sealed class MirAcceptanceMatrixTests : CompilerTestBase
{
	/// <summary>
	/// Evaluation order covers projected compound updates, direct calls and
	/// replacement staging with exact once-only effects at both optimization
	/// levels.
	/// </summary>
	[Fact]
	public void Mir1EvaluationOrderAndReplacementTrace()
	{
		const string compoundFile = "IncrementDecrement/BoundCompoundIndexOrder.cvl";
		var (hir, graph) = Lower(compoundFile, "Calculate");
		var compound = Assert.Single(hir.Operations.OfType<HirCompoundAssignment>());
		var calls = hir.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		var nextInvoke = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			invoke => ReferenceEquals(invoke.Selection, calls[0].Selection));
		var deltaInvoke = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			invoke => ReferenceEquals(invoke.Selection, calls[1].Selection));
		var read = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirRead>(),
			instruction => instruction.Origin == compound.Origin);
		var store = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStore>(),
			instruction => instruction.Origin == compound.Origin);
		Assert.Equal(read.Place, store.Place);
		var trace = Trace(graph);
		var nextIndex = IndexOf(trace, nextInvoke);
		var readIndex = IndexOf(trace, read);
		var deltaIndex = IndexOf(trace, deltaInvoke);
		var storeIndex = IndexOf(trace, store);
		Assert.True(nextIndex >= 0 && nextIndex < readIndex);
		Assert.True(readIndex < deltaIndex);
		Assert.True(deltaIndex < storeIndex);
		Assert.Equal(1, trace.Count(instruction => ReferenceEquals(instruction, nextInvoke)));
		Assert.Equal(1, trace.Count(instruction => ReferenceEquals(instruction, deltaInvoke)));

		var replacement = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate").Mir;
		var replacementBlock = Assert.Single(replacement.Blocks,
			candidate => candidate.Instructions.OfType<MirBeginReplacement>().Any());
		var begin = replacementBlock.Instructions.OfType<MirBeginReplacement>().First();
		var ordinal = replacementBlock.Instructions.IndexOf(begin);
		Assert.IsType<MirDestroyOld>(replacementBlock.Instructions[ordinal + 1]);
		Assert.Equal(begin.Staged, Assert.IsType<MirInstallReplacement>(replacementBlock.Instructions[ordinal + 2]).Staged);
		Assert.IsType<MirPublishReplacement>(replacementBlock.Instructions[ordinal + 3]);

		AssertRuntime(compoundFile, "index\ndelta");
		AssertRuntime("OwnershipMovePaths/BoundOwnedReplacement.cvl", "1\n2\n3\n4");
	}

	/// <summary>
	/// Branches, lazy arms, loop backedges and joins preserve only executed
	/// values without default fabrication.
	/// </summary>
	[Fact]
	public void Mir2ControlFlowAndNoDefaultJoin()
	{
		const string conditionalFile = "Flow/BoundConditionalValues.cvl";
		var (_, conditional) = Lower(conditionalFile, "ChoosePoint");
		var branch = Assert.Single(conditional.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var thenBlock = conditional.Blocks[branch.WhenTrue.Target.Ordinal];
		var elseBlock = conditional.Blocks[branch.WhenFalse.Target.Ordinal];
		var thenEdge = Assert.IsType<MirGoto>(thenBlock.Terminator).Edge;
		var elseEdge = Assert.IsType<MirGoto>(elseBlock.Terminator).Edge;
		Assert.Equal(thenEdge.Target, elseEdge.Target);
		Assert.Single(thenEdge.Arguments);
		Assert.Single(elseEdge.Arguments);
		var join = conditional.Blocks[thenEdge.Target.Ordinal];
		Assert.IsType<MirBlockParameter>(join.Instructions[0]);
		Assert.DoesNotContain(conditional.Blocks.SelectMany(block => block.Instructions),
			instruction => instruction is MirFormDefault or MirDefaultConstant);
		var missingArgument = elseBlock with
		{
			Terminator = new MirGoto(elseBlock.Terminator.Origin, elseEdge with { Arguments = [] })
		};
		Assert.False(MirStructuralVerifier.IsValid(conditional with
		{
			Blocks = conditional.Blocks.SetItem(elseBlock.Id.Ordinal, missingArgument)
		}));

		const string loopFile = "DefiniteAssignment/LoopLiveBorrow.cvl";
		var (hir, loop) = Lower(loopFile, "Calculate");
		var sourceLoop = Assert.Single(hir.Operations.OfType<HirWhile>());
		var borrow = Assert.Single(loop.Blocks.SelectMany(block => block.Instructions).OfType<MirBorrow>());
		var borrowBlock = Assert.Single(loop.Blocks, block => block.Instructions.Contains(borrow));
		var header = Assert.Single(loop.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == sourceLoop.Origin);
		var body = Assert.Single(loop.Blocks, block => block.Scope == sourceLoop.Body.Id);
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(loop));
		Assert.True(flow.Dominates(borrowBlock.Id, body.Id));
		Assert.Equal(header.Id, Assert.IsType<MirGoto>(body.Terminator).Edge.Target);

		const string shortCircuitFile = "NumericConversions/BoundMirNumericDomains.cvl";
		var (logicalHir, logicalGraph) = Lower(shortCircuitFile, "Logical");
		var logical = Assert.Single(logicalHir.Operations.OfType<HirBinary>(),
			binary => binary.Builtin == BuiltinBinaryOperatorKind.BooleanLogicalAnd);
		var logicalBranch = Assert.Single(logicalGraph.Blocks.Select(block => block.Terminator).OfType<MirBranch>(),
			candidate => candidate.Origin == logical.Origin);
		Assert.Equal(logicalBranch.Condition, Assert.Single(logicalBranch.WhenFalse.Arguments));
		Assert.Empty(logicalGraph.Blocks[logicalBranch.WhenFalse.Target.Ordinal].Instructions.OfType<MirInvoke>());

		AssertRuntime(conditionalFile, "1\n1\n2\n2\n4\n1\n5\n5");
		AssertRuntime(loopFile, string.Empty);
	}

	/// <summary>
	/// Checked Result steps dispatch active variants once, preserve nested
	/// catch and finally regions and never fabricate payload defaults.
	/// </summary>
	[Fact]
	public void Mir3ResultTryCatchFinallyDispatch()
	{
		const string executionFile = "TryCatch/BoundResultExecution.cvl";
		var (_, execution) = Lower(executionFile, "main");
		var branches = execution.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().ToArray();
		Assert.NotEmpty(branches);
		var invokes = execution.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>().ToArray();
		Assert.NotEmpty(invokes);

		const string nonDefaultableFile = "TryCatch/BoundResultNonDefaultable.cvl";
		var (_, nonDefaultable) = Lower(nonDefaultableFile, "main");
		Assert.DoesNotContain(nonDefaultable.Blocks.SelectMany(block => block.Instructions),
			instruction => instruction is MirDefaultConstant or MirFormDefault);
		Assert.NotEmpty(nonDefaultable.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());

		const string nestedFile = "TryCatch/BoundResultNestedFinally.cvl";
		var (_, nested) = Lower(nestedFile, "main");
		Assert.True(nested.Blocks.Count(block => block.Terminator is MirResultBranch) >= 2);
		Assert.NotEmpty(nested.CleanupActions);

		AssertRuntime(executionFile, string.Empty);
		AssertRuntime(nonDefaultableFile, string.Empty);
		AssertRuntime(nestedFile, string.Empty);
	}

	/// <summary>
	/// Ownership transfer, in-place construction, partial projection cleanup
	/// and destructor release ordering execute the exact native trace.
	/// </summary>
	[Fact]
	public void Mir4OwnershipReturnAndPartialStates()
	{
		const string borrowedFile = "OwnershipMovePaths/BorrowedConstructorReplacement.cvl";
		var (_, borrowed) = Lower(borrowedFile, "ReplaceLocal");
		var borrowedBlock = Assert.Single(borrowed.Blocks,
			block => block.Instructions.OfType<MirBeginConstructorReplacement>().Any());
		var begin = Assert.Single(borrowedBlock.Instructions.OfType<MirBeginConstructorReplacement>());
		var ordinal = borrowedBlock.Instructions.IndexOf(begin);
		Assert.IsType<MirDestroyOld>(borrowedBlock.Instructions[ordinal + 1]);
		Assert.IsType<MirConstructInto>(borrowedBlock.Instructions[ordinal + 2]);
		Assert.IsType<MirPublishReplacement>(borrowedBlock.Instructions[ordinal + 3]);
		Assert.NotEmpty(borrowedBlock.Instructions.OfType<MirBorrow>());

		var (_, partial) = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		Assert.Contains(partial.Blocks.SelectMany(block => block.Instructions).OfType<MirBeginReplacement>(),
			beginReplacement => beginReplacement.Cleanup == DestinationCleanupPlan.ProjectionAware);

		const string heapFile = "Memory/BoundHeapDestructor.cvl";
		var (_, heap) = Lower(heapFile, "Calculate");
		var returned = Assert.Single(heap.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.NotEmpty(returned.CleanupOperations);
		Assert.Contains(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.InvokeDestructor);
		Assert.Contains(returned.CleanupOperations, step => step.Step.Kind == MirDropStepKind.ReleaseBacking);

		AssertRuntime(borrowedFile, "2001\n1011\n2011\n2002\n1012\n2012\n2003");
		AssertRuntime("OwnershipMovePaths/BoundPartialOwner.cvl", "1\n2\n3\n4");
		AssertRuntime(heapFile, "42\n42");
	}

	/// <summary>
	/// Invalid injected targets, result types, edge arity, inactive payload
	/// reads and stale cleanup receipts are rejected by the verifier layers.
	/// </summary>
	[Fact]
	public void Mir5InvalidInjectionRejected()
	{
		var callGraph = Lower("OwnershipMovePaths/BoundOwnedTransfer.cvl", "Calculate").Mir;
		var callBlock = callGraph.Blocks.First(block => block.Instructions.OfType<MirInvoke>().Any());
		var call = callBlock.Instructions.OfType<MirInvoke>().First();
		var wrongType = call.Type.Equals(callGraph.Signature.ReturnType)
			? TypeSymbol.Int.Identity
			: callGraph.Signature.ReturnType;
		var wrongResult = call with { Type = wrongType };
		var invalidCall = callGraph with
		{
			Blocks = callGraph.Blocks.SetItem(callBlock.Id.Ordinal,
				callBlock with { Instructions = callBlock.Instructions.SetItem(callBlock.Instructions.IndexOf(call), wrongResult) })
		};
		Assert.False(MirStructuralVerifier.IsStructurallyValid(invalidCall));
		Assert.False(MirStructuralVerifier.IsValid(invalidCall));

		var cleanupGraph = Lower("OwnershipMovePaths/BoundExitStorageCleanup.cvl", "Calculate").Mir;
		var site = cleanupGraph.ExitCleanup.Keys.First();
		var missingCleanup = cleanupGraph with { ExitCleanup = cleanupGraph.ExitCleanup.Remove(site) };
		Assert.True(MirStructuralVerifier.IsStructurallyValid(missingCleanup));
		Assert.False(MirSemanticVerifier.IsValid(missingCleanup));
		Assert.False(MirStructuralVerifier.IsValid(missingCleanup));

		var joinGraph = Lower("Flow/BoundConditionalValues.cvl", "ChoosePoint").Mir;
		var branch = Assert.Single(joinGraph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var thenBlock = joinGraph.Blocks[branch.WhenTrue.Target.Ordinal];
		var thenEdge = Assert.IsType<MirGoto>(thenBlock.Terminator).Edge;
		var missingJoinArg = thenBlock with
		{
			Terminator = new MirGoto(thenBlock.Terminator.Origin, thenEdge with { Arguments = [] })
		};
		Assert.False(MirStructuralVerifier.IsValid(joinGraph with
		{
			Blocks = joinGraph.Blocks.SetItem(thenBlock.Id.Ordinal, missingJoinArg)
		}));

		var optionalGraph = Lower("OptionalChaining/BoundAggregateChain/BoundAggregateChain.cvl", "ReadOptionalBox").Mir;
		var optionBranch = Assert.Single(optionalGraph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = optionalGraph.Blocks[optionBranch.Some.Target.Ordinal];
		var none = optionalGraph.Blocks[optionBranch.None.Target.Ordinal];
		var payload = Assert.Single(some.Instructions.OfType<MirOptionPayload>());
		var injectedPayload = new MirOptionPayload(payload.Origin, payload.Type, payload.Option);
		var invalidNone = none with { Instructions = none.Instructions.Add(injectedPayload) };
		var inactivePayload = optionalGraph with
		{
			Blocks = optionalGraph.Blocks.SetItem(none.Id.Ordinal, invalidNone)
		};
		Assert.True(MirStructuralVerifier.IsStructurallyValid(inactivePayload));
		Assert.False(MirSemanticVerifier.IsValid(inactivePayload));
		Assert.False(MirStructuralVerifier.IsValid(inactivePayload));

		var scopeGraph = Lower("DefiniteAssignment/ScalarMirBranch.cvl", "Choose").Mir;
		var scopeBranch = Assert.Single(scopeGraph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var alternative = scopeGraph.Blocks[scopeBranch.WhenFalse.Target.Ordinal];
		var returned = Assert.IsType<MirReturn>(alternative.Terminator);
		var missingReturnExit = scopeGraph with
		{
			Blocks = scopeGraph.Blocks.SetItem(alternative.Id.Ordinal,
				alternative with { Terminator = returned with { ExitedScopes = [] } })
		};
		Assert.False(MirStructuralVerifier.IsStructurallyValid(missingReturnExit));

		var staleGraph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate").Mir;
		var stale = staleGraph with
		{
			CleanupReceipt = staleGraph.CleanupReceipt! with { ElaboratedRevision = new MirGraphRevision() }
		};
		Assert.True(MirStructuralVerifier.IsStructurallyValid(stale));
		Assert.False(MirSemanticVerifier.IsValid(stale));
		Assert.False(MirStructuralVerifier.IsValid(stale));
	}

	/// <summary>
	/// The final elaborated graph records inserted cleanup effects and rejects
	/// any stale pre-elaboration receipt before executable admission.
	/// </summary>
	[Fact]
	public void Mir6CleanupInsertionReverified()
	{
		const string heapFile = "Memory/BoundHeapDestructor.cvl";
		var (_, heap) = Lower(heapFile, "Calculate");
		Assert.NotNull(heap.CleanupReceipt);
		Assert.Same(heap.Revision, heap.CleanupReceipt!.ElaboratedRevision);
		Assert.Same(heap.BodyInstanceId, heap.CleanupReceipt.ElaboratedInstance);
		var returned = Assert.Single(heap.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.NotEmpty(returned.CleanupOperations);
		var stale = heap with
		{
			CleanupReceipt = heap.CleanupReceipt with { ElaboratedRevision = new MirGraphRevision() }
		};
		Assert.True(MirStructuralVerifier.IsStructurallyValid(stale));
		Assert.False(MirSemanticVerifier.IsValid(stale));
		Assert.False(MirStructuralVerifier.IsValid(stale));

		const string finallyFile = "Finally/BoundMirCleanupReturn.cvl";
		var (_, finallyGraph) = Lower(finallyFile, "Compute");
		Assert.NotEmpty(finallyGraph.CleanupActions);
		Assert.NotNull(finallyGraph.CleanupReceipt);
		Assert.Same(finallyGraph.Revision, finallyGraph.CleanupReceipt!.ElaboratedRevision);

		AssertRuntime(heapFile, "42\n42");
		AssertRuntime(finallyFile, string.Empty);
	}

	/// <summary>
	/// Generated thunks, closures, globals and intrinsics stay within bounded
	/// verified graphs with deterministic dumps and native execution parity.
	/// </summary>
	[Fact]
	public void Mir7GeneratedAndIntrinsicCoverage()
	{
		const string delegateFile = "Delegates/BoundMethodHir.cvl";
		var (_, fromLocal) = Lower(delegateFile, "FromLocal");
		var method = Assert.Single(fromLocal.Blocks.SelectMany(block => block.Instructions).OfType<MirBoundMethodDelegate>());
		Assert.True(MirStructuralVerifier.IsValid(method.Thunk));
		Assert.NotNull(method.Thunk.ForwardingThunk!.ContextReceiver);

		var (_, lambdaGraph) = Lower("Delegates/BoundLambdaBodies.cvl", "Snapshot");
		var lambda = Assert.Single(lambdaGraph.Blocks.SelectMany(block => block.Instructions).OfType<MirLambda>());
		Assert.True(MirStructuralVerifier.IsValid(lambda.Implementation));
		Assert.NotSame(lambdaGraph.Revision, lambda.Implementation.Revision);

		var (_, intrinsicGraph) = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		Assert.Equal(3, intrinsicGraph.Blocks.SelectMany(block => block.Instructions).OfType<MirIntrinsic>().Count());
		Assert.Single(intrinsicGraph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>());

		var (_, globalGraph) = Lower("TryCatch/BoundResultNestedFinally.cvl", "main");
		Assert.NotEmpty(globalGraph.Blocks.SelectMany(block => block.Instructions).OfType<MirGlobalAddress>());

		var (_, firstDumpGraph) = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		var (_, secondDumpGraph) = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		Assert.Equal(MirDump.Write(firstDumpGraph), MirDump.Write(secondDumpGraph));
		Assert.Contains("state=Verified", MirDump.Write(firstDumpGraph), StringComparison.Ordinal);

		foreach (var graph in new[] { fromLocal, lambdaGraph, intrinsicGraph, globalGraph })
		{
			Assert.True(MirStructuralVerifier.IsValid(graph));
			Assert.InRange(graph.Blocks.Length, 1, 128);
			Assert.InRange(graph.Blocks.Sum(block => block.Instructions.Length), 0, 512);
		}

		AssertRuntime(delegateFile, string.Empty);
		AssertRuntime("CompileTimeOps/BoundIntrinsicCalls.cvl", string.Empty);
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		Assert.True(HirVerifier.IsValid(input.Body));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	private static List<MirInstruction> Trace(MirBody graph)
	{
		var trace = new List<MirInstruction>();
		var visited = new HashSet<int>();
		var current = graph.Blocks[graph.Entry.Ordinal];
		while (visited.Add(current.Id.Ordinal))
		{
			trace.AddRange(current.Instructions);
			var next = MirControlFlow.Successors(current.Terminator)
				.Select(edge => graph.Blocks[edge.Target.Ordinal])
				.FirstOrDefault(block => block.Terminator is not MirTrap);
			if (next is null)
				break;

			current = next;
		}

		return trace;
	}

	private static int IndexOf(List<MirInstruction> trace, MirInstruction instruction)
	{
		for (var index = 0; index < trace.Count; index++)
		{
			if (ReferenceEquals(trace[index], instruction))
				return index;
		}

		return -1;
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
