using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class LoweringTraceTests : CompilerTestBase
{
	/// <summary>
	/// A compound projected update evaluates the destination index once,
	/// reads and stores the same place, and evaluates the delta once in
	/// approved semantics order.
	/// </summary>
	[Fact]
	public void CompoundIndexEvaluationCountIsExact()
	{
		var (hir, graph) = Lower("IncrementDecrement/BoundCompoundIndexOrder.cvl", "Calculate");
		var compound = Assert.Single(hir.Operations.OfType<HirCompoundAssignment>());
		var calls = hir.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		var next = calls[0];
		var delta = calls[1];
		var nextInvoke = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			invoke => ReferenceEquals(invoke.Selection, next.Selection));
		var deltaInvoke = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			invoke => ReferenceEquals(invoke.Selection, delta.Selection));
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			invoke => ReferenceEquals(invoke.Selection, next.Selection));
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			invoke => ReferenceEquals(invoke.Selection, delta.Selection));
		Assert.Equal(2, graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>().Count());

		var read = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirRead>(),
			instruction => instruction.Origin == compound.Origin);
		var store = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStore>(),
			instruction => instruction.Origin == compound.Origin);
		Assert.Equal(read.Place, store.Place);
		var place = (HirPlace)hir.GetOperation(compound.Place);
		var indexAddress = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirIndexAddress>(),
			instruction => instruction.Origin == place.Origin);
		var addressBlock = Assert.Single(graph.Blocks, block => block.Instructions.Contains(indexAddress));
		var addressPlace = new MirPlaceId(addressBlock.Id, addressBlock.Instructions.IndexOf(indexAddress));
		Assert.Equal(addressPlace, read.Place);
		Assert.Equal(addressPlace, store.Place);

		var trace = Trace(graph);
		var nextIndex = IndexOf(trace, nextInvoke);
		var addressIndex = IndexOf(trace, indexAddress);
		var readIndex = IndexOf(trace, read);
		var deltaIndex = IndexOf(trace, deltaInvoke);
		var storeIndex = IndexOf(trace, store);
		var binaryIndex = trace.FindIndex(instruction => instruction is MirScalarBinary);
		Assert.True(nextIndex >= 0 && nextIndex < addressIndex);
		Assert.True(addressIndex < readIndex);
		Assert.True(readIndex < deltaIndex);
		Assert.True(deltaIndex < binaryIndex);
		Assert.True(binaryIndex < storeIndex);
		Assert.Equal(1, trace.Count(instruction => ReferenceEquals(instruction, nextInvoke)));
		Assert.Equal(1, trace.Count(instruction => ReferenceEquals(instruction, deltaInvoke)));
	}

	/// <summary>
	/// A call captures its receiver place before evaluating and converting
	/// each argument, and invokes once with the evaluated operands.
	/// </summary>
	[Fact]
	public void CallReceiverEvaluationPrecedesArgumentConversion()
	{
		var (hir, graph) = Lower("CallOrder/BoundReceiverArgumentOrder.cvl", "Calculate");
		var call = Assert.Single(hir.Operations.OfType<HirCall>(), candidate => !candidate.Selection.IsDelegate);
		var invoke = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			candidate => ReferenceEquals(candidate.Selection, call.Selection));
		Assert.True(invoke.Receiver.HasValue);
		var receiver = invoke.Receiver!.Value;
		var receiverInstruction = graph.Blocks[receiver.Block.Ordinal].Instructions[receiver.Ordinal];
		var argument = Assert.Single(invoke.Arguments);
		var conversion = Assert.IsType<MirIntegerConvert>(Value(graph, argument));
		Assert.Equal(TypeSymbol.Int.Identity, conversion.SourceType);
		Assert.Equal(invoke.Selection.Signature.Parameters[0].Type, conversion.Type);
		var trace = Trace(graph);
		var receiverIndex = IndexOf(trace, receiverInstruction);
		var conversionIndex = IndexOf(trace, conversion);
		var invokeIndex = IndexOf(trace, invoke);
		Assert.True(receiverIndex >= 0 && receiverIndex < conversionIndex);
		Assert.True(conversionIndex < invokeIndex);
	}

	/// <summary>
	/// The skipped short-circuit edge carries the evaluated left value and
	/// never reaches the right operand invocation block.
	/// </summary>
	[Fact]
	public void ShortCircuitSkipsRightOperandInvocation()
	{
		var (hir, graph) = Lower("NumericConversions/BoundMirNumericDomains.cvl", "Logical");
		var logical = Assert.Single(hir.Operations.OfType<HirBinary>(),
			binary => binary.Builtin == BuiltinBinaryOperatorKind.BooleanLogicalAnd);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>(),
			candidate => candidate.Origin == logical.Origin);
		var evaluated = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var skipped = graph.Blocks[branch.WhenFalse.Target.Ordinal];
		Assert.Single(evaluated.Instructions.OfType<MirInvoke>());
		Assert.Equal([branch.Condition], branch.WhenFalse.Arguments);
		Assert.Empty(skipped.Instructions.OfType<MirInvoke>());
		Assert.IsType<MirBlockParameter>(skipped.Instructions[0]);
		Assert.Empty(MirControlFlow.Successors(branch).Select(edge => edge.Target)
			.Where(target => target != evaluated.Id && target != skipped.Id));
	}

	/// <summary>
	/// A raw Result call is invoked once and has no invented checked
	/// dispatch; a checked step of the same callable adds only its own
	/// actual failure branch.
	/// </summary>
	[Fact]
	public void TryCatchUhRawDispatchDoesNotDuplicateEffect()
	{
		var (hir, graph) = Lower("TryCatch/TryCatchRawAndCheckedSameCallable.cvl", "main");
		var resultType = Assert.Single(graph.StorageShapes, pair => pair.Value is HirResultShape).Key;
		var reads = hir.Operations.OfType<HirCall>()
			.Where(call => call.Selection.Signature.ReturnType.Equals(resultType))
			.ToArray();
		Assert.Equal(2, reads.Length);
		var invokes = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>().ToArray();
		foreach (var read in reads)
			Assert.Single(invokes, invoke => ReferenceEquals(invoke.Selection, read.Selection));
		var guards = graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().ToArray();
		var checkedStep = Assert.Single(hir.Operations.OfType<HirTryStep>());
		var guard = Assert.Single(guards);
		Assert.Same(checkedStep.Selection.Selection, Assert.IsType<MirInvoke>(Value(graph, guard.Result)).Selection);
		Assert.Equal(2, reads.Select(read => read.Selection).Distinct().Count());
		var raw = reads.Single(read => !ReferenceEquals(read.Selection, checkedStep.Selection.Selection));
		Assert.DoesNotContain(guards, candidate => ReferenceEquals(Value(graph, candidate.Result), raw.Selection));
	}

	/// <summary>
	/// Duplicating a selected cleanup operation on an exit changes its
	/// exact effect list and is rejected by structural verification.
	/// </summary>
	[Fact]
	public void DuplicateCleanupEvaluationRejected()
	{
		var (_, graph) = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var returned = graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>()
			.FirstOrDefault(item => item.CleanupOperations.Length > 0);
		Assert.NotNull(returned);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator == returned);
		var duplicated = returned with { CleanupOperations = returned.CleanupOperations.Add(returned.CleanupOperations[0]) };
		Assert.False(MirStructuralVerifier.IsValid(graph with
		{
			Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block with { Terminator = duplicated })
		}));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name, bool prepareExecution = false)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	private static MirInstruction Value(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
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
}
