using Cvolo.Tests.Core;

namespace Cvolo.Tests;

// Regression coverage for the definite-assignment flow analyzer.
// Add cases here when DA rules change, and keep each fixture focused on one
// control-flow/projection behavior so failures point to the broken rule.
public abstract class DefiniteAssignmentTestBase : CompilerTestBase
{
	protected const string Category = "DefiniteAssignment";

}


public sealed class DefiniteAssignmentTests : DefiniteAssignmentTestBase
{
	[Theory]
	[InlineData("IfElseAllPaths")]
	[InlineData("SwitchAllPaths")]
	[InlineData("EarlyReturnJoin")]
	[InlineData("LazyAndBothBranches")]
	[InlineData("TernaryAllPaths")]
	[InlineData("StructFieldsAssigned")]
	[InlineData("LabeledBlockAssigned")]
	[InlineData("ForContinueAssigned")]
	[InlineData("ForBreakSkipsIncrement")]
	public void DefiniteAssignment_DoesNotChangeBetweenOptimizationLevels(string caseName)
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
