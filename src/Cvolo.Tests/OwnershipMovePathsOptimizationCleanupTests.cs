using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsOptimizationCleanupTests : OwnershipMovePathsTestBase
{
	[Theory]
	[InlineData("ConditionalMoveThenReplace")]
	[InlineData("FixedArray_AllFixedElementsInitialized_ScopeExit_DropsEachOnce")]
	[InlineData("DynamicIndex_ReplaceLive_DropsOldExactlyOnce")]
	[InlineData("DynamicIndex_ConditionalInitialization")]
	[InlineData("DynamicIndex_LoopInitialization_Accept")]
	[InlineData("DynamicIndex_MoveToAssignment_Guarded")]
	[InlineData("DynamicIndex_NegativeAndOversizedIsLive")]
	[InlineData("DynamicIndex_ReadUniformLiveArrayWithoutGuard_Accept")]
	[InlineData("FixedArray_UniformLiveWholeArrayMove_Accept")]
	[InlineData("BoundPartialStructInitialization")]
	[InlineData("RefvarRebind")]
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

