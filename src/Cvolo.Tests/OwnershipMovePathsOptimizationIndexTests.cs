using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsOptimizationIndexTests : OwnershipMovePathsTestBase
{
	[Theory]
	[InlineData("LiveFieldReassignment")]
	[InlineData("UnionVariantChange")]
	[InlineData("DynamicIndex_InitializeUnavailable_Accept")]
	[InlineData("DynamicIndex_ReinitializeMovedElement")]
	[InlineData("DynamicIndex_RuntimeTrace")]
	[InlineData("DynamicIndex_MoveToLocal_Guarded")]
	[InlineData("DynamicIndex_TrustedSdkMath_Accept")]
	[InlineData("DynamicIndex_NestedOwningAggregate")]
	[InlineData("DynamicIndex_BorrowUniformLiveArray_Accept")]
	[InlineData("DynamicIndex_PartialWholeArrayTransfer")]
	[InlineData("RefvarReplacement")]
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

