using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirLoopTests : CompilerTestBase
{
	/// <summary>
	/// Existing structured bodies now produce real CFGs with loop back
	/// edges and bound lexical transfers instead of unavailable results.
	/// </summary>
	[Theory]
	[InlineData("StructuredBoundBody")]
	[InlineData("ForBoundBody")]
	public void StructuredLoopsUseExplicitBoundDestinations(string name)
	{
		var (hir, graph) = Lower(name);
		var loop = Assert.Single(hir.Operations.Where(operation => operation is HirWhile or HirFor));
		var body = loop is HirFor counted ? counted.Body : ((HirWhile)loop).Body;
		var test = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var condition = Assert.IsType<MirBranch>(test.Terminator);
		Assert.Equal(body.Id, graph.Blocks[condition.WhenTrue.Target.Ordinal].Scope);
		Assert.Contains(body.Id, condition.WhenTrue.EnteredScopes);
		var next = Assert.Single(hir.Operations.OfType<HirJump>(), jump => jump.Target == body.Id && jump.IsContinue);
		var stop = Assert.Single(hir.Operations.OfType<HirJump>(), jump => jump.Target == body.Id && !jump.IsContinue);
		var continueEdge = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == next.Origin).Edge;
		var breakEdge = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == stop.Origin).Edge;
		Assert.Equal(condition.WhenFalse.Target, breakEdge.Target);
		Assert.Contains(body.Id, continueEdge.ExitedScopes);
		Assert.Contains(body.Id, breakEdge.ExitedScopes);

		if (loop is HirFor forLoop)
		{
			Assert.Equal(forLoop.InitializerScope, test.Scope);
			Assert.Equal(forLoop.InitializerScope, graph.Scopes.Single(scope => scope.Id == body.Id).Parent);
			Assert.Equal(forLoop.InitializerScope, graph.Blocks[continueEdge.Target.Ordinal].Scope);
			Assert.DoesNotContain(forLoop.InitializerScope, continueEdge.ExitedScopes);
			Assert.Contains(forLoop.InitializerScope, breakEdge.ExitedScopes);
			Assert.Contains(forLoop.InitializerScope, condition.WhenFalse.ExitedScopes);
			var increment = graph.Blocks[continueEdge.Target.Ordinal];
			Assert.Single(increment.Instructions.OfType<MirStore>());
			Assert.Equal(test.Id, Assert.IsType<MirGoto>(increment.Terminator).Edge.Target);
			var initializer = Assert.IsType<HirDeclaration>(hir.GetOperation(forLoop.Initializer));
			var storage = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirStorageBegin>().Any(begin => begin.Local == initializer.Local));
			Assert.Equal(forLoop.InitializerScope, storage.Scope);
			var labeled = Assert.Single(hir.Operations.OfType<HirBlock>(), block => block.IsBreakTarget);
			var labeledJump = Assert.Single(hir.Operations.OfType<HirJump>(), jump => jump.Target == labeled.Body.Id);
			var labeledEdge = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == labeledJump.Origin).Edge;
			Assert.Contains(labeled.Body.Id, labeledEdge.ExitedScopes);
			Assert.Equal(graph.RootScope, graph.Blocks[labeledEdge.Target.Ordinal].Scope);

			var invalid = forLoop with { InitializerScope = forLoop.Body.Id };
			Assert.False(HirVerifier.IsValid(hir with { Operations = hir.Operations.SetItem(forLoop.Id.Ordinal, invalid) }));
		}
		else
		{
			Assert.Equal(test.Id, continueEdge.Target);
		}
	}

	/// <summary>
	/// Single-statement loop bodies retain their real condition and
	/// increment destinations without a source AST rewrite.
	/// </summary>
	[Fact]
	public void SingleStatementLoopsUseBoundRegions()
	{
		var (hir, graph) = Lower("SingleStatementLoops");
		var loops = hir.Operations.Where(operation => operation is HirWhile or HirFor).ToArray();
		Assert.Equal(2, loops.Length);
		foreach (var loop in loops)
		{
			var region = loop is HirWhile conditional ? conditional.Body : ((HirFor)loop).Body;
			Assert.Single(region.Statements);
			var header = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
			var branch = Assert.IsType<MirBranch>(header.Terminator);
			Assert.Equal(region.Id, graph.Blocks[branch.WhenTrue.Target.Ordinal].Scope);
			Assert.Contains(region.Id, branch.WhenTrue.EnteredScopes);
		}
	}

	/// <summary>
	/// The loop backedge names its actual test destination and preserves
	/// lexical state on the repeated path rather than implied fallthrough.
	/// </summary>
	[Fact]
	public void LoopBackedgeCarriesExactLiveState()
	{
		var (hir, graph) = Lower("StructuredBoundBody");
		var loop = Assert.Single(hir.Operations.OfType<HirWhile>());
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(graph));
		var header = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var body = Assert.Single(graph.Blocks, block => block.Scope == loop.Body.Id
			&& block.Terminator is MirGoto jump && jump.Origin == loop.Origin && jump.Edge.Target == header.Id);
		Assert.True(flow.IsReachable(header.Id));
		Assert.True(flow.Dominates(header.Id, body.Id));
		var backedge = Assert.IsType<MirGoto>(body.Terminator).Edge;
		Assert.Equal(header.Id, backedge.Target);
		Assert.Contains(loop.Body.Id, backedge.ExitedScopes);
		Assert.Equal(header.Scope, graph.Blocks[backedge.Target.Ordinal].Scope);
		Assert.Empty(backedge.EnteredScopes);
	}

	/// <summary>
	/// Labeled break and continue edges exit the exact lexical scopes
	/// crossed by their bound destinations, including the labeled block.
	/// </summary>
	[Fact]
	public void LabeledBreakAndContinueTargetActualScope()
	{
		var (hir, graph) = Lower("ForBoundBody");
		var loop = Assert.Single(hir.Operations.OfType<HirFor>());
		var next = Assert.Single(hir.Operations.OfType<HirJump>(), jump => jump.Target == loop.Body.Id && jump.IsContinue);
		var stop = Assert.Single(hir.Operations.OfType<HirJump>(), jump => jump.Target == loop.Body.Id && !jump.IsContinue);
		var continueEdge = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == next.Origin).Edge;
		var breakEdge = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == stop.Origin).Edge;
		Assert.Equal(loop.InitializerScope, graph.Blocks[continueEdge.Target.Ordinal].Scope);
		Assert.DoesNotContain(loop.InitializerScope, continueEdge.ExitedScopes);
		Assert.Contains(loop.InitializerScope, breakEdge.ExitedScopes);
		var labeled = Assert.Single(hir.Operations.OfType<HirBlock>(), block => block.IsBreakTarget);
		var labeledJump = Assert.Single(hir.Operations.OfType<HirJump>(), jump => jump.Target == labeled.Body.Id);
		var labeledEdge = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirGoto>(), jump => jump.Origin == labeledJump.Origin).Edge;
		Assert.Contains(labeled.Body.Id, labeledEdge.ExitedScopes);
		Assert.Equal(graph.RootScope, graph.Blocks[labeledEdge.Target.Ordinal].Scope);
	}

	/// <summary>
	/// A borrowed pair survives a bounded loop with no early return; the
	/// evaluated borrow dominates the loop body and its explicit backedge.
	/// </summary>
	[Fact]
	public void LoopWithoutReturnPreservesLiveBorrow()
	{
		var (hir, graph) = Lower("LoopLiveBorrow");
		var borrow = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBorrow>());
		var borrowBlock = Assert.Single(graph.Blocks, block => block.Instructions.Contains(borrow));
		var loop = Assert.Single(hir.Operations.OfType<HirWhile>());
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(graph));
		var header = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		var body = Assert.Single(graph.Blocks, block => block.Scope == loop.Body.Id);
		Assert.True(flow.Dominates(borrowBlock.Id, body.Id));
		Assert.True(flow.Dominates(header.Id, body.Id));
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirTrap>());
		Assert.Equal(header.Id, Assert.IsType<MirGoto>(body.Terminator).Edge.Target);
	}

	private (HirBody Hir, MirBody Mir) Lower(string name)
	{
		var (_, context) = AnalyzeProject($"DefiniteAssignment/{name}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Calculate");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}
}
