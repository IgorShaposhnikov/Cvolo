using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsOptimizationPartialTests : OwnershipMovePathsTestBase
{
	[Theory]
	[InlineData("PartialMoveField")]
	[InlineData("FixedArray_PartialInit_ScopeExit_DropsOnlyLive")]
	[InlineData("DynamicIndex_NonUniform_Accept")]
	[InlineData("DynamicIndex_ScopeCleanup_DropsOnlyLive")]
	[InlineData("DynamicIndex_RuntimeTraceSameIndex")]
	[InlineData("DynamicIndex_MoveInReturn_Guarded")]
	[InlineData("DynamicIndex_AllIntegerIndexWidths")]
	[InlineData("FixedArray_StaticIndexInitialization_DropsEachOnce")]
	[InlineData("IsLive_UserDefinedMethod_Accept")]
	[InlineData("BoundNestedOwnerReplacement")]
	[InlineData("RefvarFieldReplacement")]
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

