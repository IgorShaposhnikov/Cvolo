using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirAcceptanceCleanupInsertionTests : MirAcceptanceMatrixTestBase
{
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

}

