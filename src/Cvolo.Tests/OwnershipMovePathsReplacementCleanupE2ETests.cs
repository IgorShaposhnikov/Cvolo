using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsReplacementCleanupE2ETests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// Checks default optimization compilation and the resulting ownership trace.
	/// Every former compile-only fixture is covered by this stronger assertion.
	/// </summary>
	[Theory]
	[InlineData("SiblingFieldMove", "drop=1\nafter\ndrop=2")]
	[InlineData("ConditionalInitThenReplace", "end\ndrop=1")]
	[InlineData("FixedArray_AllFixedElementsInitialized_ScopeExit_DropsEachOnce", "end\ndrop=2\ndrop=1")]
	[InlineData("DynamicIndex_AllLive_Replacement_FinalCleanupExactlyOnce", "drop=2\nend\ndrop=9\ndrop=1")]
	[InlineData("DynamicIndex_MoveOut_MarksElementUnavailable", "consume=7\ndrop=7")]
	[InlineData("DynamicIndex_NoDestructorOnNeverInitialized", "drop=5")]
	[InlineData("DynamicIndex_LoopGuard_Accept", "consume=7\ndrop=7")]
	[InlineData("DynamicIndex_MoveInReturn_Guarded", "got=7\ndrop=7")]
	[InlineData("DynamicIndex_AllIntegerIndexWidths", "b=1 s=1 u=1 l=1\ndrop=7")]
	[InlineData("FixedArray_StaticIndexInitialization_DropsEachOnce", "end\ndrop=2\ndrop=1")]
	[InlineData("IsLive_UserDefinedMethod_Accept", "global=1 param=1")]
	[InlineData("FixedArray_PartialWholeArrayReplacement", "drop=5\ndrop=4\ndrop=3\ndrop=1\ndrop=2")]
	[InlineData("RefvarFieldReplacement", "drop=1\nend\ndrop=3\ndrop=2")]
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

