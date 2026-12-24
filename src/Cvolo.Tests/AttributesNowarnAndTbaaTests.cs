using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class AttributesNowarnAndTbaaTests : AttributesTestBase
{
	[Fact]
	public void Nowarn_Flag_Suppresses_Warning()
	{
		var fileName = "Attributes/UnsafeBodyNoEffectWarn.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--nowarn", "CVL1001");

		Assert.Equal(0, exitCode);
		Assert.DoesNotContain("has no effect", stderr);

		var (runCode, runStdout) = ExecuteBinary("UnsafeBodyNoEffectWarn", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 42", runStdout);
	}


	[Fact]
	public void Nowarn_List_With_Unknown_Ids_Still_Suppresses_Match()
	{
		var fileName = "Attributes/UnsafeBodyNoEffectWarn.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName, "--nowarn", "CVL9999,cvl1001");

		Assert.Equal(0, exitCode);
		Assert.DoesNotContain("has no effect", stderr);
	}


	[Fact]
	public void Inline_Emits_AlwaysInline_Attribute_In_IR()
	{
		var fileName = "Attributes/Inlines/InlineOnFunction.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.Contains("""{ "alwaysinline" }""", stdout.Replace("\r\n", "\n"));
	}


	[Fact]
	public void Tbaa_Scalar_Field_Access_Emits_Tags_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaScalarField.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		Assert.Contains("!tbaa", stdout.Replace("\r\n", "\n"));

		(exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("TbaaScalarField", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 9", runStdout);
	}


	[Fact]
	public void Tbaa_Struct_With_Ref_Field_Is_Suppressed_In_IR()
	{
		var fileName = "Attributes/Tbaa/TbaaRefFieldSuppressed.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		AssertNoTbaaInFunction(stdout, "ReadId");

		(exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("TbaaRefFieldSuppressed", "Attributes/Tbaa");
		Assert.Equal(0, runCode);
		Assert.Contains("Answer: 3", runStdout);
	}


	/// <summary>
	/// INC A / A7: declarations with explicit noalias in unbound/unsafe tiers
	/// must retain the attribute in emitted LLVM IR.
	/// This does NOT test the noalias precondition at the call site.
	/// </summary>
	[Theory]
	[InlineData("NoAliasParameterUnbound")]
	[InlineData("NoAliasParameterUnsafe")]
	[InlineData("NoAliasParameterUnsafeBody")]
	[InlineData("NoAliasFunctionUnsafeBody")]
	public void NoAlias_Parameter_Tier_Is_Accepted_And_Emits_LLVM_Attribute(string caseName)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);

		// Inspect the declared function, rather than checking compilation alone.
		var functionName = caseName switch
		{
			"NoAliasParameterUnbound" => "Set",
			"NoAliasParameterUnsafe" => "SetUnsafe",
			_ => "SetUnsafeBody"
		};

		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains($"@{functionName}", StringComparison.Ordinal));
		Assert.Contains(" noalias ", definition);
		Assert.DoesNotContain("\"noalias\"", definition);
	}


	/// <summary>
	/// INC A / A7: the unbound [NoAlias] declaration must also compile and
	/// execute as an ordinary function call with the correct refvar qualifier.
	/// </summary>
	[Fact]
	public void NoAlias_Unbound_Parameter_Accepts_And_Runs()
	{
		const string fileName = "Attributes/NoAliasParameterUnbound.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary("NoAliasParameterUnbound", "Attributes");
		Assert.Equal(0, runCode);
		Assert.Contains("42", runStdout);
	}


	/// <summary>
	/// A safe delegate cannot store a function with an implicit noalias promise;
	/// otherwise future delegate invocations could bypass the call-site gate.
	/// </summary>
	[Theory]
	[InlineData("NoAliasSafeDelegateConversionFail")]
	[InlineData("NoAliasUnsafeDelegateConversionFail")]
	public void NoAlias_Safe_Delegate_Conversion_Is_Rejected(string caseName)
	{
		var fileName = $"Attributes/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains("CVL1015", stderr);
	}


	/// <summary>
	/// Unknown or insufficient bodies, opaque relays, and global-rooted calls
	/// must not produce a proven-violation warning; the explicit contract remains.
	/// </summary>
	[Theory]
	[InlineData("Attributes/NoAliasUnknownEvidence.cvl", "@UnknownBody")]
	[InlineData("Attributes/NoAliasMirAccessPaths.cvl", "@SetConditional")]
	public void NoAlias_UnprovenBoundaries_DoNotWarn(string fileName, string functionName)
	{
		var (exitCode, ir, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, ir, stderr, fileName);
		Assert.DoesNotContain("CVL1016", stderr.Replace("\r\n", "\n"));
		var definition = Assert.Single(ir.Split('\n'), line => line.TrimStart().StartsWith("define ", StringComparison.Ordinal) && line.Contains(functionName, StringComparison.Ordinal));
		Assert.Contains("noalias", definition);
	}

}

