using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DefiniteAssignmentInitializedExecutionTests : DefiniteAssignmentTestBase
{
	[Theory]
	[InlineData("IfElseAllPaths", "11\n22")]
	[InlineData("SwitchAllPaths", "10\n20")]
	[InlineData("EarlyReturnJoin", "10\n20")]
	[InlineData("LazyAndBothBranches", "7\n3")]
	[InlineData("TernaryAllPaths", "11\n22")]
	[InlineData("StructFieldsAssigned", "33")]
	[InlineData("LabeledBlockAssigned", "7")]
	[InlineData("ForContinueAssigned", "3")]
	[InlineData("ForBreakSkipsIncrement", "7")]
	public void DefinitelyInitialized_CompilesAndRuns(string caseName, string expectedStdout)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expectedStdout, runStdout.Replace("\r\n", "\n").Trim());
	}

}

