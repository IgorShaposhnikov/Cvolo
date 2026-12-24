using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class AttributesPolicyAndTbaaEmissionTests : AttributesTestBase
{
	[Fact]
	public void Nowarn_Wrong_Id_Keeps_Warning()
	{
		var fileName = "Attributes/UnsafeBodyNoEffectWarn.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName, "--nowarn", "CVL9999");

		Assert.Equal(0, exitCode);
		Assert.Contains("'[UnsafeBody]' attribute has no effect because function contains no unsafe operations.", stderr);
	}


	[Theory]
	[InlineData("InlineOnFunction", "Answer: 42")]
	[InlineData("NeverInlineOnFunction", "Answer: 12")]
	[InlineData("InlineOnMethod", "Answer: 42")]
	public void InlineAttributes_Compile_And_Run(string caseName, string expected)
	{
		var fileName = $"Attributes/Inlines/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Attributes/Inlines");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}


	[Fact]
	public void NeverInline_Emits_NoInline_Attribute_In_IR()
	{
		var fileName = "Attributes/Inlines/NeverInlineOnFunction.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.Contains("""{ "noinline" }""", stdout.Replace("\r\n", "\n"));
	}


	/// <summary>
	/// Before 0.0.21, alias metadata could recover field offsets from LLVM independently.
	/// The semantic layout plan now determines physical slots and offsets, and declaration
	/// emission verifies that LLVM agrees before TBAA consumes those facts.
	/// A reordered struct must describe its scalar fields in physical, not declaration, order.
	/// </summary>
	[Fact]
	public void Tbaa_Reordered_Struct_Uses_Semantic_Field_Offsets()
	{
		const string fileName = "Attributes/Tbaa/TbaaReorderedFields.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);

		Assert.Matches("""!\{!"ReorderedPoint", !\d+, i64 0, !\d+, i64 4, !\d+, i64 5\}""", ir);
		Assert.Matches("""%ReorderedPoint = type \{ i32, i8, i8 \}""", ir);
		var (runExitCode, stdout, runStderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(runExitCode, stdout, runStderr, fileName);

		var (runCode, runStdout) = ExecuteBinary("TbaaReorderedFields", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Layout: 8/4/0/4/5", runStdout);
		Assert.Contains("Answer: 42", runStdout);
	}


	[Fact]
	public void Tbaa_NoTbaa_Flag_Suppresses_Tags_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaScalarField.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0", "--no-tbaa");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.DoesNotContain("!tbaa", stdout.Replace("\r\n", "\n"));
	}


	/// <summary>
	/// An explicit [NoAlias] parameter or function contract cannot be assumed by a
	/// safe call. Even a single pointer could alias storage reachable elsewhere.
	/// </summary>
	[Theory]
	[InlineData("NoAliasSafeSingleCallFail")]
	[InlineData("NoAliasSafeOverlappingArgsFail")]
	[InlineData("NoAliasSafeUnsafeBodyCallFail")]
	public void NoAlias_Safe_Call_Requires_Explicit_Unsafe(string caseName)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1014", stderr);
		Assert.Contains("requires an unsafe context", stderr);
	}


	/// <summary>
	/// A single proven write path grants a definition attribute without imposing an unsafe
	/// obligation on ordinary safe callers. A body with competing accesses grants no such proof.
	/// </summary>
	[Fact]
	public void NoAlias_InferredAttributeIsScopedToProvenDefinition()
	{
		const string fileName = "Attributes/NoAliasInferredSingleWrite.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValue", StringComparison.Ordinal));
		Assert.Contains(" noalias ", definition);
		var competing = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@CompetingWrites", StringComparison.Ordinal));
		Assert.DoesNotContain("noalias", competing);
	}


	/// <summary>
	/// Explicit noalias attributes must land on each logical parameter at both
	/// optimization levels, not merely somewhere on the declaration line.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NoAlias_ExplicitParameterAttributePlacement_IsExact(string optimization)
	{
		const string fileName = "Attributes/NoAliasUnsafeDisjointArgs.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", optimization);
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetBoth", StringComparison.Ordinal));
		var parameters = SplitAbiFunctionParameters(definition);
		Assert.Equal(2, parameters.Count);
		Assert.StartsWith("ptr noalias ", parameters[0]);
		Assert.StartsWith("ptr noalias ", parameters[1]);
	}


	/// <summary>
	/// Warning configuration can silence the proven-violation diagnostic without
	/// rejecting the legal unsafe call or removing the explicit attribute.
	/// </summary>
	[Fact]
	public void NoAlias_WarningSuppression_PreservesExplicitContract()
	{
		const string flagFixture = "Attributes/NoAliasProvenViolation.cvl";
		var (flagExit, flagIr, flagStderr) = RunCompiler(flagFixture, "--llvm", "--emit-ir", "-O0", "--nowarn", "CVL1016");
		AssertCompilationSucceeded(flagExit, flagIr, flagStderr, flagFixture);
		Assert.DoesNotContain("CVL1016", flagStderr.Replace("\r\n", "\n"));
		var flagDefinition = Assert.Single(flagIr.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValues", StringComparison.Ordinal));
		Assert.Contains("noalias", flagDefinition);

		const string suppressedFixture = "Attributes/NoAliasSuppressedWarning.cvl";
		var (suppressedExit, suppressedIr, suppressedStderr) = RunCompiler(suppressedFixture, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(suppressedExit, suppressedIr, suppressedStderr, suppressedFixture);
		Assert.DoesNotContain("CVL1016", suppressedStderr.Replace("\r\n", "\n"));
		var suppressedDefinition = Assert.Single(suppressedIr.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains("@SetValues", StringComparison.Ordinal));
		Assert.Contains("noalias", suppressedDefinition);
	}

}

