using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirAcceptanceOwnershipReturnTests : MirAcceptanceMatrixTestBase
{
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

}

