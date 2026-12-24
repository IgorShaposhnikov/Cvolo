using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsReplacementPartialE2ETests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// Checks default optimization compilation and the resulting ownership trace.
	/// Every former compile-only fixture is covered by this stronger assertion.
	/// </summary>
	[Theory]
	[InlineData("PartialMoveField", "drop=1\nother=2\ndrop=2")]
	[InlineData("ConditionalMoveTaken", "drop=1\nend\ndrop=2")]
	[InlineData("FixedArray_PartialInit_ScopeExit_DropsOnlyLive", "end\ndrop=1")]
	[InlineData("DynamicIndex_AllLive_Replacement_DropsOldSelectedOnce", "drop=2\ndrop=9\ndrop=1")]
	[InlineData("DynamicIndex_ReplaceLive_DropsOldExactlyOnce", "drop=1\ndrop=9")]
	[InlineData("DynamicIndex_ConditionalInitialization", "drop=2")]
	[InlineData("DynamicIndex_RuntimeTraceSameIndex", "drop=10\nconsume=30\ndrop=30\nq=1\ndrop=40")]
	[InlineData("DynamicIndex_MoveToLocal_Guarded", "q=0\nconsume=7\ndrop=7")]
	[InlineData("DynamicIndex_TrustedSdkMath_Accept", "consume=7\ndrop=7")]
	[InlineData("DynamicIndex_NestedOwningAggregate", "id=7\ndrop=7")]
	[InlineData("DynamicIndex_BorrowUniformLiveArray_Accept", "id=2\nend\ndrop=2\ndrop=1")]
	[InlineData("DynamicIndex_PartialWholeArrayTransfer", "drop=1\ndrop=2\ndrop=3")]
	[InlineData("RefvarReplacement", "drop=1\nend\ndrop=2")]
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

