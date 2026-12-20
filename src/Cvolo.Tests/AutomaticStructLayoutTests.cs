using Cvolo.Tests.Core;

namespace Cvolo.Tests;

/// <summary>
/// End-to-end checks for deterministic struct layout: the authoritative plan drives sizeof/offsetof, field
/// access, nested aggregates, arrays, generic specializations and [SequentialLayout],
/// identically at -O0 and -O3.
/// </summary>
public sealed class AutomaticStructLayoutTests : CompilerTestBase
{
	private const string Expected = """
		Data: 8/4/4/0/5
		Sequenced: 12/4/0/4/8
		Values: 7/1234/9/5/4321/11
		Nested: 0/1234/13
		Generic: 8/17/99/8/88
		Array: 16/2
		GenericTriple: 16/8/0/123
		""";

	/// <summary>The end-to-end layout fixture prints identical results at -O0 and -O3.</summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void Optimized_And_Sequential_Layouts_Execute(string optimization)
	{
		const string file = "Layout/AutomaticLayout.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("AutomaticLayout", "Layout");
		Assert.Equal(0, runCode);
		Assert.Equal(Expected.Replace("\r\n", "\n"), runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>Reordering storage must not reorder logical cleanup or resurrect a moved field.</summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void Reordered_Owning_Struct_And_Union_Payload_Cleanup_Execute(string optimization)
	{
		const string file = "Layout/ReorderedOwningLayout.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary("ReorderedOwningLayout", "Layout");
		Assert.Equal(0, runCode);
		const string expected = "Layout: 12/0/4\ndrop=1\nother=2\nwide=123456789\ndrop=3\nend\ndrop=2";
		Assert.Equal(expected, runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Resource ownership stays independent of the D01 size threshold when optimized layout
	/// moves owning fields, so small and large owners both transfer by move without copy warnings.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void Reordered_ResourceMove_Preserves_Ownership_For_Small_And_Large_Aggregates(string optimization)
	{
		const string file = "Layout/ReorderedResourceMoveLayout.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		Assert.DoesNotContain("CVL1003", stderr);

		var (runCode, runStdout) = ExecuteBinary("ReorderedResourceMoveLayout", "Layout");
		Assert.Equal(0, runCode);
		const string expected = "small-layout: 8/0/5\nlarge-layout: 24/0/8\nsmall-param=11\nsmall-drop=11\nlarge-param=222/333\nlarge-drop=222\nend";
		Assert.Equal(expected, runStdout.Replace("\r\n", "\n").Trim());
	}

}
