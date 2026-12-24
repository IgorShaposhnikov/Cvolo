using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsViolationBorrowReadTests : OwnershipMovePathsTestBase
{
	[Theory]
	[InlineData("OverlapMoveFail", "CVL4214")]
	[InlineData("DestructorAncestorBorrowedCallMoveFail", "CVL4215")]
	[InlineData("DestructorAncestorAssignmentMoveFail", "CVL4215")]
	[InlineData("DestructorReceiverCallMoveFail", "CVL4215")]
	[InlineData("DynamicIndex_MoveThenConstantReadFail", "CVL4221")]
	[InlineData("DynamicIndex_MoveThenChangedIndexReplacement_ReadFail", "CVL4221")]
	[InlineData("DynamicIndex_UnguardedReadFail", "CVL4221")]
	[InlineData("DynamicIndex_JoinUnknownLiveFail", "CVL4221")]
	[InlineData("DynamicIndex_DoubleMoveUnderOneGuardFail", "CVL4221")]
	[InlineData("DynamicIndex_AliasedIndicesDoubleMoveFail", "CVL4221")]
	[InlineData("DynamicIndex_AliasIndexMutationFail", "CVL4221")]
	[InlineData("RawPointerAssignmentFail", "CVL4218")]
	public void Ownership_Violations_Are_Rejected(string caseName, string expectedId)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(expectedId, stderr);
	}
}

