using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsViolationTests : OwnershipMovePathsTestBase
{
	[Theory]
	[InlineData("SelfMoveFail", "CVL4213")]
	[InlineData("DestructorAncestorCallMoveFail", "CVL4215")]
	[InlineData("DestructorAncestorReturnMoveFail", "CVL4215")]
	[InlineData("DestructorReceiverExplicitMoveFail", "CVL4215")]
	[InlineData("DynamicIndex_AfterWholeMove_Reject_CVL4217", "CVL4217")]
	[InlineData("DynamicIndex_MoveThenOtherSlotReplacement_ReadFail", "CVL4221")]
	[InlineData("DynamicIndex_MultipleMovesThenUnrelatedReplacements_ReadFail", "CVL4221")]
	[InlineData("DynamicIndex_FalseEdgeFail", "CVL4221")]
	[InlineData("InvalidIsLiveQueryFail", "CVL4222")]
	[InlineData("DynamicIndex_CallInvalidatesProofFail", "CVL4221")]
	[InlineData("DynamicIndex_FieldIndexMutationFail", "CVL4221")]
	[InlineData("DynamicIndex_UnsupportedReceiverFail", "CVL4222")]
	[InlineData("RawPointerCallFail", "CVL4218")]
	public void Ownership_Violations_Are_Rejected(string caseName, string expectedId)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(expectedId, stderr);
	}
}

