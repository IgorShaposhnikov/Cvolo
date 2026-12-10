using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirForeachTests : CompilerTestBase
{
	/// <summary>
	/// Fixed array iteration retains one captured place and an explicit
	/// induction value. Nested continue uses the selected outer advance,
	/// while the inner break exits only the inner loop.
	/// </summary>
	[Fact]
	public void FixedArrayForeachUsesCapturedIndexAndBoundTargets()
	{
		var (hir, graph) = Lower("ForEach/BoundForeachBody.cvl", "SumBoundForeach");
		var loops = hir.Operations.OfType<HirForeach>().ToArray();
		Assert.Equal(2, loops.Length);
		foreach (var loop in loops)
		{
			var header = Assert.Single(graph.Blocks, block => block.Scope == loop.LoopScope && block.Terminator is MirArrayIterationBranch);
			var branch = Assert.IsType<MirArrayIterationBranch>(header.Terminator);
			Assert.Equal(loop.Selection.Extent, branch.Extent);
			Assert.Equal(header.Id, branch.Index.Block);
			Assert.IsType<MirBlockParameter>(header.Instructions[branch.Index.Ordinal]);
			var itemBlock = graph.Blocks[branch.InRange.Target.Ordinal];
			Assert.Equal(loop.Body.Id, itemBlock.Scope);
			var projection = Assert.Single(itemBlock.Instructions.OfType<MirIndexAddress>());
			Assert.Equal(branch.Array, projection.Receiver);
			Assert.Equal(branch.Index, projection.Index);
			var initialize = Assert.Single(itemBlock.Instructions.OfType<MirInitialize>());
			Assert.Equal(loop.Item, initialize.Local);
			var read = Assert.IsType<MirRead>(Instruction(graph, initialize.Value));
			Assert.Same(projection, graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]);
			Assert.Contains(loop.LoopScope, branch.Exhausted.ExitedScopes);
			var incoming = graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>()
				.Where(jump => jump.Edge.Target == header.Id).ToArray();
			Assert.Equal(2, incoming.Length);
			Assert.Single(incoming, jump => Instruction(graph, Assert.Single(jump.Edge.Arguments)) is MirIntegerConstant { Value: 0 });
			var advance = Assert.Single(incoming, jump => Instruction(graph, Assert.Single(jump.Edge.Arguments)) is MirScalarBinary);
			var increment = Assert.IsType<MirScalarBinary>(Instruction(graph, Assert.Single(advance.Edge.Arguments)));
			Assert.Equal(branch.Index, increment.Left);
			Assert.Equal("+", increment.Operator);
		}

		var next = Assert.Single(hir.Operations.OfType<HirJump>(), jump => jump.IsContinue);
		var outer = Assert.Single(loops, loop => loop.Body.Id == next.Target);
		var inner = Assert.Single(loops, loop => loop.Body.Id != next.Target);
		var transfer = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == next.Origin);
		Assert.Contains(outer.Body.Id, transfer.Edge.ExitedScopes);
		Assert.Contains(inner.LoopScope, transfer.Edge.ExitedScopes);
		Assert.Equal(outer.LoopScope, graph.Blocks[transfer.Edge.Target.Ordinal].Scope);
		Assert.DoesNotContain(outer.LoopScope, transfer.Edge.ExitedScopes);
	}

	/// <summary>
	/// Structural iteration initializes one hidden iterator, tests it before
	/// evaluating Current, and uses the selected receiver even when the
	/// original collection is a projected field.
	/// </summary>
	[Theory]
	[InlineData("BoundStructuralForeach", "SumBoundStructuralForeach", false)]
	[InlineData("BoundProjectedForeach", "SumProjectedForeach", true)]
	public void StructuralForeachUsesSelectedMembers(string file, string function, bool projected)
	{
		var (hir, graph) = Lower($"ForEach/{file}.cvl", function);
		var loop = Assert.Single(hir.Operations.OfType<HirForeach>());
		var selection = loop.Selection.Enumerator!;
		var iterator = loop.Iterator!.Value;
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirIteratorInvoke>()).ToArray();
		Assert.Equal(3, calls.Length);
		Assert.All(calls, call =>
		{
			Assert.Equal(iterator, call.Iterator);
			Assert.Equal(selection, call.Selection);
		});
		var get = Assert.Single(calls, call => call.Phase == MirIteratorPhase.GetEnumerator);
		var collection = graph.Blocks[get.Receiver.Block.Ordinal].Instructions[get.Receiver.Ordinal];
		if (projected)
			Assert.IsType<MirFieldAddress>(collection);
		else
			Assert.IsType<MirLocalAddress>(collection);

		var moveNext = Assert.Single(calls, call => call.Phase == MirIteratorPhase.MoveNext);
		var current = Assert.Single(calls, call => call.Phase == MirIteratorPhase.Current);
		Assert.Equal(moveNext.Receiver, current.Receiver);
		var slot = Assert.IsType<MirLocalAddress>(graph.Blocks[current.Receiver.Block.Ordinal].Instructions[current.Receiver.Ordinal]);
		Assert.Equal(iterator, slot.Local);
		var header = Assert.Single(graph.Blocks, block => block.Instructions.Contains(moveNext));
		var branch = Assert.IsType<MirBranch>(header.Terminator);
		Assert.Same(moveNext, Instruction(graph, branch.Condition));
		Assert.Contains(current, graph.Blocks[branch.WhenTrue.Target.Ordinal].Instructions);
		Assert.Contains(loop.LoopScope, branch.WhenFalse.ExitedScopes);
		var storage = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirStorageBegin>().Any(begin => begin.Local == iterator));
		Assert.Equal(loop.LoopScope, storage.Scope);
		Assert.Equal(loop.LoopScope, graph.Scopes.Single(scope => scope.Id == loop.Body.Id).Parent);
	}

	/// <summary>
	/// A generated induction projection cannot use an unrelated index
	/// or an unchecked extent, and a structural Current cannot use a
	/// different selected iterator contract.
	/// </summary>
	[Theory]
	[InlineData("extent")]
	[InlineData("index")]
	[InlineData("current-selection")]
	public void RejectsInvalidIterationGraph(string fault)
	{
		if (fault == "current-selection")
		{
			var (_, graph) = Lower("ForEach/BoundStructuralForeach.cvl", "SumBoundStructuralForeach");
			var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirIteratorInvoke>()
				.Any(call => call.Phase == MirIteratorPhase.Current));
			var current = Assert.Single(block.Instructions.OfType<MirIteratorInvoke>());
			var invalid = current with { Selection = current.Selection with { Current = current.Selection.MoveNext } };
			block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(current), invalid) };
			Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
			return;
		}

		var (_, arrayGraph) = Lower("ForEach/BoundForeachBody.cvl", "SumBoundForeach");
		var header = arrayGraph.Blocks.First(block => block.Terminator is MirArrayIterationBranch);
		var branch = Assert.IsType<MirArrayIterationBranch>(header.Terminator);
		var itemBlock = arrayGraph.Blocks[branch.InRange.Target.Ordinal];
		var projection = Assert.Single(itemBlock.Instructions.OfType<MirIndexAddress>());
		var invalidProjection = fault == "extent" ? projection with { Extent = projection.Extent + 1 }
			: projection with { Index = new MirValueId(branch.Index.Block, branch.Index.Ordinal + 1) };
		itemBlock = itemBlock with { Instructions = itemBlock.Instructions.SetItem(itemBlock.Instructions.IndexOf(projection), invalidProjection) };
		Assert.False(MirStructuralVerifier.IsValid(arrayGraph with { Blocks = arrayGraph.Blocks.SetItem(itemBlock.Id.Ordinal, itemBlock) }));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string function)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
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
