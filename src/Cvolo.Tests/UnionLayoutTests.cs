using Cvolo.Tests.Core;

namespace Cvolo.Tests;

/// <summary>
/// End-to-end checks that union storage, array stride and null-pointer-optimized references use the
/// same byte facts at -O0 and -O3.
/// </summary>
public sealed class UnionLayoutTests : CompilerTestBase
{
	private const string Expected = """
		Tagged: 16/8/32
		Mixed: 16/8/32/123456789
		Wide: 123456789
		Replaced: 987654321
		Borrowed: 456789123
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

	/// <summary>The payload field itself must impose alignment, not just individual stores.</summary>
	[Fact]
	public void Tagged_Union_Emits_Naturally_Aligned_Payload_Storage()
	{
		const string file = "Layout/UnionLayout.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, "-O0", "--emit-ir");
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		Assert.Contains("type { [8 x i8], i8, [0 x i64] }", stdout);
		Assert.Contains("type { [9 x i8], i8, [0 x i64] }", stdout);
	}

}
