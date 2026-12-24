using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsOptimizationTests : OwnershipMovePathsTestBase
{
	[Theory]
	[InlineData("LiveLocalReassignment")]
	[InlineData("ConditionalInitThenReplace")]
	[InlineData("DynamicIndex_AllLive_Replacement_FinalCleanupExactlyOnce")]
	[InlineData("DynamicIndex_MoveOut_MarksElementUnavailable")]
	[InlineData("DynamicIndex_NoDestructorOnNeverInitialized")]
	[InlineData("DynamicIndex_OptionNoneVsUnavailable")]
	[InlineData("DynamicIndex_NestedProof_Accept")]
	[InlineData("DynamicIndex_ConstructorAssignment_KeepsFlag")]
	[InlineData("DynamicIndex_ReinitializeAfterMove_FreshGuard_Accept")]
	[InlineData("FixedArray_UniformLiveWholeArrayAssignment_Accept")]
	[InlineData("FixedArray_PartialWholeArrayReplacement")]
	public void Ownership_Replacement_Does_Not_Change_Between_Optimization_Levels(string caseName)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var results = new Dictionary<string, (int Code, string Stdout)>();

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");

			var (runCode, runStdout) = ExecuteBinary(caseName, Category);
			results[optimization] = (runCode, runStdout.Replace("\r\n", "\n").Trim());
		}

		Assert.Equal(results["-O0"].Code, results["-O3"].Code);
		Assert.Equal(results["-O0"].Stdout, results["-O3"].Stdout);
	}
}

