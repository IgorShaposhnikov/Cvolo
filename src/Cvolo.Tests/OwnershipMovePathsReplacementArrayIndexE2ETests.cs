using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsReplacementArrayIndexE2ETests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// Checks default optimization compilation and the resulting ownership trace.
	/// Every former compile-only fixture is covered by this stronger assertion.
	/// </summary>
	[Theory]
	[InlineData("LiveFieldReassignment", "drop=1\nafter-field-reassign\ndrop=3\ndrop=2")]
	[InlineData("ConditionalMoveThenReplace", "drop=1\nend\ndrop=2")]
	[InlineData("UnionVariantChange", "drop=1\nend")]
	[InlineData("FixedArray_FixedMove_ScopeExit_SkipsMovedElement", "drop=2\nend\ndrop=1")]
	[InlineData("DynamicIndex_NonUniform_Accept", "drop=2\ndrop=1")]
	[InlineData("DynamicIndex_ScopeCleanup_DropsOnlyLive", "consume=1\ndrop=1\ndrop=2")]
	[InlineData("DynamicIndex_RuntimeTrace", "drop=10\nconsume=20\ndrop=20\nq0=0 q1=1 q3=1\noob=0\ndrop=40\ndrop=30")]
	[InlineData("DynamicIndex_OptionNoneVsUnavailable", "q0=1 q1=0")]
	[InlineData("DynamicIndex_NestedProof_Accept", "inner\nconsume=7\ndrop=7")]
	[InlineData("DynamicIndex_ConstructorAssignment_KeepsFlag", "drop=7\nq=1\ndrop=9")]
	[InlineData("DynamicIndex_ReinitializeAfterMove_FreshGuard_Accept", "drop=1\nid=3\nend\ndrop=2\ndrop=3")]
	[InlineData("FixedArray_UniformLiveWholeArrayAssignment_Accept", "drop=4\ndrop=3\nend\ndrop=2\ndrop=1")]
	[InlineData("BoundPartialStructInitialization", "drop=1\ndrop=3\ndrop=2\ndrop=3\ndrop=4\ndrop=6\ndrop=5\ndrop=7\ndrop=8\ndrop=10\ndrop=9\ndrop=11\ndrop=15\ndrop=12\ndrop=13\ndrop=14")]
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

