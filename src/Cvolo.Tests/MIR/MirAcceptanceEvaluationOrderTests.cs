using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirAcceptanceEvaluationOrderTests : MirAcceptanceMatrixTestBase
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

}

