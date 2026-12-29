using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class UnionsPayloadAndOptionTests : CompilerTestBase
{
	/// <summary>
	/// Checks exact stdout and exit code for tagged-union initializer payloads at -O0 and -O3.
	/// </summary>
	[Theory]
	[InlineData("UnionEqualsIntZero", "0")]
	[InlineData("UnionColonIntZero", "0")]
	[InlineData("UnionEqualsSingleString", "100")]
	[InlineData("UnionColonSingleString", "100")]
	[InlineData("ContextualUnionLocalDeclSuccess", "6")]
	public void UnionInitializerPayload_ExactOutput(string caseName, string expected)
	{
		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var fileName = $"Unions/{caseName}.cvl";
			var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

			var (runCode, runStdout) = ExecuteBinary(caseName, "Unions");
			Assert.Equal(0, runCode);
			Assert.Equal(expected, runStdout.Replace("\r\n", "\n").Trim());
		}
	}


	/// <summary>
	/// Checks that the Result constructor tag is correct when optimization is disabled.
	/// </summary>
	[Fact]
	public void ResultConstructor_SetsTheActiveVariantTag_WithoutOptimization()
	{
		const string caseName = "ResultConstructorTag";
		var fileName = $"Unions/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Unions");
		Assert.Equal(0, runCode);
		Assert.Equal("0", runStdout.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Runs standard-library Option fixtures that must compile and produce the expected output.
	/// </summary>
	[Theory]
	[InlineData("OptionConstructor", "Some: 42")]
	public void StdLib_Option_Success(string caseName, string expected)
	{
		var fileName = $"StandardLibrary/Option/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "StandardLibrary/Option");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Verifies that invalid standard-library Option usage is rejected with the expected diagnostic.
	/// </summary>
	[Theory]
	[InlineData("OptionMoveIsMove", "Use of moved variable 'opt1'")]
	public void StdLib_Option_Rejections(string caseName, string expectedError)
	{
		var fileName = $"StandardLibrary/Option/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}
}

