using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsViolationMoveTests : OwnershipMovePathsTestBase
{
	[Theory]
	[InlineData("DestructorAncestorMoveFail", "CVL4215")]
	[InlineData("DestructorAncestorBorrowedDeclarationMoveFail", "CVL4215")]
	[InlineData("DestructorReceiverImplicitMoveFail", "CVL4215")]
	[InlineData("DynamicIndexMoveFail", "CVL4217")]
	[InlineData("DynamicIndex_MoveThenConstantWriteFail", "CVL4221")]
	[InlineData("DynamicIndex_MoveThenConditionalReinitialization_ReadFail", "CVL4221")]
	[InlineData("DynamicIndex_StaleIndexFail", "CVL4221")]
	[InlineData("DynamicIndex_OverlapFail", "CVL4217")]
	[InlineData("DynamicIndex_SideEffectingIndexFail", "CVL4221")]
	[InlineData("DynamicIndex_CompoundIndexMutationFail", "CVL4221")]
	[InlineData("DynamicIndex_UserPureNameCannotForgeFail", "CVL4221")]
	[InlineData("RawPointerExtractionFail", "CVL4218")]
	public void Ownership_Violations_Are_Rejected(string caseName, string expectedId)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(expectedId, stderr);
	}
}

