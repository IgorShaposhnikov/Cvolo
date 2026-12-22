using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirControlFlowLoweringTests : CompilerTestBase
{
	/// <summary>
	/// An aborting nonreturning path ends in a trap without a fabricated
	/// continuation, while a call keeps its explicit selected continuation.
	/// </summary>
	[Fact]
	public void NonReturningCallTerminatesWithoutFallthrough()
	{
		var (_, graph) = Lower("ControlFlow/BoundNonReturningPath.cvl", "Calculate");
		var traps = graph.Blocks.Select(block => block.Terminator).OfType<MirTrap>().ToArray();
		Assert.NotEmpty(traps);
		Assert.All(traps, trap => Assert.Empty(MirControlFlow.Successors(trap)));
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(graph));
		Assert.True(flow.IsReachable(graph.Entry));
		foreach (var block in graph.Blocks)
		{
			Assert.NotNull(block.Terminator);
			Assert.DoesNotContain(block.Instructions, instruction => instruction is null);
		}

		Assert.Contains(graph.Blocks, block => block.Instructions.OfType<MirInvoke>().Any());
		Assert.All(graph.Blocks.Where(block => block.Instructions.OfType<MirInvoke>().Any()),
			block => Assert.NotNull(block.Terminator));
	}

	/// <summary>
	/// A branch-only join receives one actual typed value per incoming edge
	/// with no fabricated default predicate or fallback storage.
	/// </summary>
	[Fact]
	public void BranchOnlyJoinPredicateHasNoDefault()
	{
		var (_, graph) = Lower("Flow/BoundConditionalValues.cvl", "ChoosePoint");
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var then = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var otherwise = graph.Blocks[branch.WhenFalse.Target.Ordinal];
		var thenEdge = Assert.IsType<MirGoto>(then.Terminator).Edge;
		var elseEdge = Assert.IsType<MirGoto>(otherwise.Terminator).Edge;
		Assert.Equal(thenEdge.Target, elseEdge.Target);
		var join = graph.Blocks[thenEdge.Target.Ordinal];
		Assert.IsType<MirBlockParameter>(join.Instructions[0]);
		Assert.Single(thenEdge.Arguments);
		Assert.Single(elseEdge.Arguments);
		Assert.DoesNotContain(graph.Blocks.SelectMany(block => block.Instructions),
			instruction => instruction is MirFormDefault or MirDefaultConstant);
		var invalid = otherwise with { Terminator = new MirGoto(otherwise.Terminator.Origin, elseEdge with { Arguments = [] }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(otherwise.Id.Ordinal, invalid) }));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}
}
