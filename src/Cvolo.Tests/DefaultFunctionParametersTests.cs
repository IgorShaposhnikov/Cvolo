using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DefaultFunctionParametersTests : CompilerTestBase
{
	[Theory]
	[InlineData("FreeFunctionDefaults", "sum=6\nsum=14\nsum=111\nint:7:default\ndouble:2.500000:default")]
	[InlineData("TryCatchOverloadDefaults", "100\n1")]
	[InlineData("AggregateDefaults", "ctor:10:12\nmode:1:0\nbox:0:7")]
	[InlineData("GenericAndRanking", "5:omitted\n6:explicit\n7:omitted\nchoose:2")]
	[InlineData("IndependentGenericOverloadDefaults", "2:5:17:15")]
	public void DeclaredDefaults_AreInsertedAtCallSites_AndPreserveOverloadRanking(string caseName, string expectedOutput)
	{
		var fileName = $"DefaultFunctionParameters/{caseName}.cvl";

		// Compile with the default optimization level and execute the produced binary.
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "DefaultFunctionParameters");
		Assert.Equal(0, runCode);

		var normalizedExpected = expectedOutput.Replace("\r\n", "\n").Trim();
		var normalizedActual = runStdout.Replace("\r\n", "\n").Trim();
		Assert.Contains(normalizedExpected, normalizedActual);
	}

	[Theory]
	[InlineData("ExplicitGenericSpecializationDefaults", "CVL4230")]
	[InlineData("NonTrailingDefaultFail", "CVL4225")]
	[InlineData("UnusedGenericNonTrailingDefaultFail", "CVL4225")]
	[InlineData("DelegatingConstructorAmbiguousDefaultsFail", "CVL1303")]
	[InlineData("DelegatingConstructorIncomparableConversionsFail", "CVL1303")]
	[InlineData("ExternDefaultFail", "CVL4223")]
	[InlineData("OperatorDefaultFail", "CVL4223")]
	[InlineData("RestrictedKindDefaultFail", "CVL4226")]
	[InlineData("RuntimeExpressionDefaultFail", "CVL4224")]
	[InlineData("DefaultConstantDivisionByZeroFail", "CVL4224")]
	public void InvalidDefaultDeclarations_ProduceStableDiagnostics(string caseName, string diagnosticId)
	{
		var fileName = $"DefaultFunctionParameters/{caseName}.cvl";

		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnosticId, stderr, StringComparison.Ordinal);
	}
	/// <summary>Direct and delegating constructor calls share conversion-first ranking.</summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DelegatingConstructorDefaults_PreserveConversionRanking(string optimization)
	{
		const string fileName = "DefaultFunctionParameters/DelegatingConstructorDefaultRanking.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, runStdout) = ExecuteBinary("DelegatingConstructorDefaultRanking", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
		Assert.Equal("12:12", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>Canonical defaults must behave like the same explicitly supplied integer expressions.</summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NumericDefaults_MatchExplicitWrappingExpressions(string optimization)
	{
		const string file = "DefaultFunctionParameters/DefaultConstantArithmeticSemantics.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("DefaultConstantArithmeticSemantics", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Dependent layout defaults are evaluated after substitution in the
	/// declaring signature, not once using an open type or caller scope.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericLayoutDefaultsUseConcreteSubstitution(string optimization)
	{
		const string file = "DefaultFunctionParameters/GenericLayoutDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("GenericLayoutDefaults", "DefaultFunctionParameters");
		Assert.Equal(0, runCode);
	}

}
