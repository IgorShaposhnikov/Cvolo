using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public abstract class TryCatchTestBase : CompilerTestBase
{
	protected static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs")))
				return current.FullName;

			current = current.Parent;
		}

		throw new InvalidOperationException("Could not locate repository root.");
	}

}


public sealed class TryCatchTests : TryCatchTestBase
{
	[Theory]
	[InlineData("InlineLiteralCatch", "3\n0")]
	[InlineData("ArrowCatch", "42\n100")]
	[InlineData("ReturnSeamCatch", "5\n-1")]
	[InlineData("TrySuccess", "2")]
	[InlineData("TryCatchFirstClause", "333")]
	[InlineData("TryCatchCascade", "444")]
	[InlineData("TryUnmatchedError", "5\n0")]
	[InlineData("MixedErrorReceivers", "1")]
	[InlineData("ErrorAttribute", "5\n7")]
	public void Execution_Success(string caseName, string expected)
	{
		var fileName = $"TryCatch/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}


	[Fact]
	public void ExecutableBindingHasNoDeclarationIndexResultPrediction()
	{
		var root = FindRepositoryRoot();
		var files = new[]
		{
			"src/Cvolo.Analysis/Binder.cs",
			"src/Cvolo.Analysis/BindingContext.cs",
			"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
			"src/Cvolo.Analysis/BindingContext.CallArguments.cs",
			"src/Cvolo.Analysis/BindingContext.TryBinding.cs",
			"src/Cvolo.Analysis/Passes/Validation/ResultTryBinder.cs",
			"src/Cvolo.Analysis/Passes/Validation/StatementValidator.cs",
			"src/Cvolo.Syntax/Rewriters/TryCatchRewriter.cs"
		};
		foreach (var relativePath in files)
		{
			var source = File.ReadAllText(Path.Combine(root, relativePath));
			Assert.DoesNotContain("DeclarationIndex.ResultTypes", source, StringComparison.Ordinal);
			Assert.DoesNotContain(".ResultTypes(", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResultErrorType", source, StringComparison.Ordinal);
			Assert.DoesNotContain("ResultOkType", source, StringComparison.Ordinal);
		}

		var declarationIndexType = typeof(Cvolo.Syntax.DeclarationIndex);
		Assert.Null(declarationIndexType.GetMethod("ResultTypes"));
		Assert.Null(declarationIndexType.GetMethod("ResultErrorType"));
		Assert.Null(declarationIndexType.GetMethod("ResultOkType"));
	}


	[Fact]
	public void TryCatchRewriterLegacyPathCannotSelectOverloadOrResult()
	{
		const string file = "TryCatch/TryCatchPrefersBetterConversionOverFewerDefaults.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors);
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var syntax = Assert.Single(main.Body!.Statements.OfType<Cvolo.Core.AST.Statements.TryStatementSyntax>());
		var plan = Assert.IsType<Cvolo.Analysis.HIR.HirTryPlan>(context.GetTryPlan(syntax));
		var step = Assert.Single(plan.Steps);
		Assert.Single(plan.ErrorAlternatives);
		Assert.NotNull(step.Selection);
	}

	/// <summary>
	/// Try, catch, and finally select the default-bearing overload for each call,
	/// independent of declaration order, and support a sole default-bearing Result overload.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FinallyOverloadDefaults_UseSelectedErrorTypeAndOrder(string optimization)
	{
		const string file = "TryCatch/TryFinallyOverloadDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("TryFinallyOverloadDefaults", "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Equal("A\nF1\nB\nF2\nRA\nF3\nRB\nF4\nOB\nF5", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A catch clause covering a non-selected overload's error type remains an
	/// uncovered-error diagnostic for both omitted and explicit call forms.
	/// </summary>
	[Theory]
	[InlineData("TryFinallyOverloadDefaultsUncoveredFail", "ErrorA")]
	[InlineData("TryFinallyExplicitOverloadUncoveredFail", "ErrorB")]
	public void FinallyOverloadDefaults_RejectUncoveredSelectedError(string caseName, string errorType)
	{
		var file = $"TryCatch/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL1057", stderr);
		Assert.Contains($"Error type `{errorType}`", stderr);
	}

	/// <summary>
	/// Generic Result specializations combine ordinary defaults with the concrete
	/// selected error type across try, catch, and finally control flow.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FinallyGenericResultDefaults_UseSelectedErrorTypeAndMode(string optimization)
	{
		const string file = "TryCatch/TryFinallyGenericResultDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("TryFinallyGenericResultDefaults", "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Equal("GF1\nGF2\n20\nGF3\n9", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A mismatched catch for a generic Result specialization is rejected against
	/// the concrete selected error type, not the generic parameter name.
	/// </summary>
	[Fact]
	public void FinallyGenericResultDefaults_RejectUncoveredSelectedError()
	{
		const string file = "TryCatch/TryFinallyGenericResultUncoveredFail.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL1057", stderr);
		Assert.Contains("Error type `GenericFailure`", stderr);
	}

}
