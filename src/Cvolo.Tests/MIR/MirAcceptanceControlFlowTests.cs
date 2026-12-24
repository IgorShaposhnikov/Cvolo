using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirAcceptanceControlFlowTests : MirAcceptanceMatrixTestBase
{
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

}

