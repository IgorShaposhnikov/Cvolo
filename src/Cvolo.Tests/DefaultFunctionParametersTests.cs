using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DefaultFunctionParametersTests : CompilerTestBase
{
	[Theory]
	[InlineData("FreeFunctionDefaults", "sum=6\nsum=14\nsum=111\nint:7:default\ndouble:2.500000:default")]
	[InlineData("TryCatchOverloadDefaults", "100\n1")]
	[InlineData("AggregateDefaults", "ctor:10:12\nmode:1:0\nbox:0:7")]
	[InlineData("GenericAndRanking", "5:omitted\n6:explicit\n7:omitted\nchoose:2")]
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
	[InlineData("NonTrailingDefaultFail", "CVL4225")]
	[InlineData("ExternDefaultFail", "CVL4223")]
	[InlineData("OperatorDefaultFail", "CVL4223")]
	[InlineData("RestrictedKindDefaultFail", "CVL4226")]
	[InlineData("RuntimeExpressionDefaultFail", "CVL4224")]
	public void InvalidDefaultDeclarations_ProduceStableDiagnostics(string caseName, string diagnosticId)
	{
		var fileName = $"DefaultFunctionParameters/{caseName}.cvl";

		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnosticId, stderr, StringComparison.Ordinal);
	}
}
