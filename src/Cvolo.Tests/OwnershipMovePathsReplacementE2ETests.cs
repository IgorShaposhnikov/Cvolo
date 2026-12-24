using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsReplacementE2ETests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// Checks default optimization compilation and the resulting ownership trace.
	/// Every former compile-only fixture is covered by this stronger assertion.
	/// </summary>
	[Theory]
	[InlineData("LiveLocalReassignment", "drop=1\nafter-reassign\ndrop=2")]
	[InlineData("DeclMoveField", "x=1 other=2\ndrop=1\ndrop=2")]
	[InlineData("ConditionalInitTaken", "drop=1\nend\ndrop=2")]
	[InlineData("FixedArray_ConditionalFixedInit_DropsOnlyTakenElement", "end\ndrop=1")]
	[InlineData("DynamicIndex_InitializeUnavailable_Accept", "drop=1")]
	[InlineData("DynamicIndex_ReinitializeMovedElement", "consume=7\ndrop=7\ndrop=8")]
	[InlineData("DynamicIndex_NoDestructorAfterMove", "consume=6\ndrop=6")]
	[InlineData("DynamicIndex_LoopInitialization_Accept", "drop=11\ndrop=10")]
	[InlineData("DynamicIndex_MoveToAssignment_Guarded", "drop=1\nq=0\nconsume=7\ndrop=7")]
	[InlineData("DynamicIndex_NegativeAndOversizedIsLive", "neg=0 big=0")]
	[InlineData("DynamicIndex_ReadUniformLiveArrayWithoutGuard_Accept", "id=2\nend\ndrop=2\ndrop=1")]
	[InlineData("FixedArray_UniformLiveWholeArrayMove_Accept", "end\ndrop=2\ndrop=1")]
	[InlineData("BoundNestedOwnerReplacement", "drop=1\ndrop=2\ndrop=3\nroot\ndrop=4\ndrop=5\ndrop=6\ndrop=7\ndrop=8\nfield\ndrop=10\ndrop=11\ndrop=9")]
	[InlineData("RefvarRebind", "drop=2\nend\ndrop=3\ndrop=1")]
	// D06/P02: the moved-to local x exits before the earlier pair owner.
	// D06/P02: rebinding a reference does not reorder the owning locals b and a.
	public void Ownership_Replacement_E2E_Output(string caseName, string expectedStdout)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expectedStdout, runStdout.Replace("\r\n", "\n").Trim());
	}
}

