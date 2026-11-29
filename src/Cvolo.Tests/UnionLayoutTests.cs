using Cvolo.Tests.Core;

namespace Cvolo.Tests;

/// <summary>
/// End-to-end checks that union storage, array stride and null-pointer-optimized references use the
/// same byte facts at -O0 and -O3.
/// </summary>
public sealed class UnionLayoutTests : CompilerTestBase
{
	private const string Expected = """
		Tagged: 9/1/18
		Raw: 8/8/16
		Npo: 8/8/16/77
		""";

	/// <summary>The union layout fixture prints identical results at -O0 and -O3.</summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void Tagged_Raw_And_Npo_Union_Layouts_Execute(string optimization)
	{
		const string file = "Layout/UnionLayout.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("UnionLayout", "Layout");
		Assert.Equal(0, runCode);
		Assert.Equal(Expected.Replace("\r\n", "\n"), runStdout.Replace("\r\n", "\n").Trim());
	}
}
