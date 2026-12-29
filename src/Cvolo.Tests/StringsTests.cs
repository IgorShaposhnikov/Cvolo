using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class StringsTests : CompilerTestBase
{
	private const string Category = "Strings";

	[Theory]
	[InlineData("RawStrings", "C:\\deps\\win\nHe said \"hi\"\nline1\nline2\n")]
	[InlineData("RawInterpolation", "Value: 42\nHe said \"hi\"!\n")]
	[InlineData("StringConcatConst", "Hello, world\nHello, World!\n")]
	[InlineData("StringConcatDynamic", "hello bob\n")]
	[InlineData("StringToCharPointerUnsafe", "H\n")]
	[InlineData("StringBuiltins", "AЯB\n1\n1\n3\n")]
	[InlineData("StringTryAsCString", "A\n208\n1\n3\n")]
	[InlineData("StringByteViews", "3\n4\n4\n65\n208\n175\n66\n208\n66\n")]
	[InlineData("StringCharViews", "3\n3\n65\n1071\n128512\nЯ\n")]
	[InlineData("StringInterpolationOwned", "Value: Я 42 1 😀\n15\ncall=1\ncall=2\n0\nab-Я\n")]
	[InlineData("StringConsoleNul", "A\0B\n")]
	[InlineData("UnicodeLiteralMatrix", "9\n25\n127\n128\n2047\n2048\n55295\n57344\n65535\n65536\n1114111\nABC\n3\n3\n1\n0\n1\n1\n")]
	[InlineData("StringViewIteration", "129648\n1127\n1127\n")]
	public void Strings_CompileAndRun(string caseName, string expected)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(NormalizeNewlines(expected).Trim(), NormalizeNewlines(runStdout).Trim());
	}

	[Theory]
	[InlineData("StringToCharPointerFail", "CVL2002")]
	[InlineData("RawStringUnterminatedFail", "CVL2000")]
	[InlineData("StringPointerOutsideUnsafe", "CVL2003")]
	public void Strings_BadInputRejected(string caseName, string expectedId)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedId, stderr);
	}

	private static string NormalizeNewlines(string value)
	{
		return value.Replace("\r\n", "\n").Replace("\r", string.Empty);
	}
}
