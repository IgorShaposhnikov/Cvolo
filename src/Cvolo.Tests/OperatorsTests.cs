using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OperatorsTests : CompilerTestBase
{
	[Theory]
	[InlineData("Add", "30")]
	[InlineData("Sub", "20")]
	[InlineData("Mul", "30")]
	[InlineData("Div", "5")]
	[InlineData("Mod", "1")]
	public void Arithmetic(string caseName, string expected)
	{
		var fileName = $"ArithmeticOperators/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "ArithmeticOperators");
		Assert.Equal(0, runCode);
		Assert.Contains(expected, runStdout);
	}


	[Theory]
	[InlineData("PrefixInc", "11,11")]
	[InlineData("PostfixInc", "11,10")]
	[InlineData("PrefixDec", "9,9")]
	[InlineData("PostfixDec", "9,10")]
	public void IncrementDecrement(string caseName, string expected)
	{
		var fileName = $"IncrementDecrement/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "IncrementDecrement");
		Assert.Equal(0, runCode);
		Assert.Contains(expected, runStdout);
	}

}
