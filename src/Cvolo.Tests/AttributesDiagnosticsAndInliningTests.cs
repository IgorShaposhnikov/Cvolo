using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class AttributesDiagnosticsAndInliningTests : AttributesTestBase
{
	[Theory]
	[InlineData("UnsafeBodyOnFunction", "Answer: 42")]
	[InlineData("UnsafeBodyOnConstructor", "Level: 9")]
	[InlineData("UnsafeBodyOnDestructor", "Closing session 7")]
	[InlineData("UnsafeBodyOnHeapAlloc", "First: 42")]
	public void Execution(string caseName, string expected)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}


	[Fact]
	public void UnsafeBody_NoEffect_Should_Warn_But_Still_Compile_And_Run()
	{
		var fileName = "Attributes/UnsafeBodyNoEffectWarn.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(0, exitCode);
		Assert.Contains("Analysis Warning CVL1001", stderr);
		Assert.Contains("'[UnsafeBody]' attribute has no effect because function contains no unsafe operations.", stderr);

		var (runCode, runStdout) = ExecuteBinary("UnsafeBodyNoEffectWarn", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 42", runStdout);
	}


	[Fact]
	public void Unknown_Attribute_Suppressed_Per_Declaration_Regardless_Of_Order()
	{
		var fileName = "Attributes/UnknownAttrSuppressed.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.Equal(0, exitCode);
		Assert.DoesNotContain("Unknown attribute", stderr);

		var (runCode, runStdout) = ExecuteBinary("UnknownAttrSuppressed", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 5", runStdout);
	}


	[Fact]
	public void Inline_And_NeverInline_Conflict_Fails()
	{
		var fileName = "Attributes/Inlines/InlineConflictFail.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains("Attribute '[Inline]' cannot be combined with the other inlining attribute on the same declaration.", stderr);
	}


	[Fact]
	public void Tbaa_UnsafeBody_Is_Suppressed_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaUnsafeSuppressed.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		AssertNoTbaaInFunction(stdout, "Poke");

		(exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("TbaaUnsafeSuppressed", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 1", runStdout);
	}


	/// <summary>
	/// The inferred definition promise preserves the exact defined result at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_InferredSingleWriteExecutes(string optimization)
	{
		const string fileName = "Attributes/NoAliasInferredSingleWrite.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("NoAliasInferredSingleWrite", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("42", runStdout);
	}


	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_MirAccessPathsExecute(string optimization)
	{
		const string name = "NoAliasMirAccessPaths";
		var fileName = $"Attributes/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, _) = ExecuteBinary(name, "Attributes");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// The inferred definition attribute is attached to the proven parameter and
	/// remains absent from a body with competing writes at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_InferredParameterAttributePlacement_IsExact(string optimization)
	{
		const string fileName = "Attributes/NoAliasInferredSingleWrite.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", optimization);
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValue", StringComparison.Ordinal));
		Assert.Matches(@"@SetValue[^\s(]*\(ptr noalias [^)]+\)", definition);
		var competing = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@CompetingWrites", StringComparison.Ordinal));
		Assert.DoesNotContain("noalias", competing);
	}

}

