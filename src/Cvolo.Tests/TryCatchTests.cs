using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class TryCatchTests : CompilerTestBase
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

	[Theory]
	[InlineData("DuplicateCatchClause", "Duplicate `catch` block clause detected")]
	[InlineData("UnreachableClause", "is unreachable")]
	[InlineData("UncoveredErrorType", "has no matching `catch` clause")]
	[InlineData("LambdaMissingReturn", "must end with a `return` statement")]
	[InlineData("PatternNotErrorAttribute", "not marked `[Error]`")]
	[InlineData("ValuePatternOnStruct", "to be an `enum`")]
	[InlineData("NestedCatch", "requires a valid left-hand expression")]
	[InlineData("UntypedDeclCatch", "requires a valid left-hand expression")]
	public void Semantic_Rejections(string caseName, string expectedError)
	{
		var fileName = $"TryCatch/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedError, stderr);
	}
	/// <summary>
	/// The executable selected path retains raw Results, calls the chosen
	/// overload exactly once per step, and stops evaluating on the first error.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SelectedResultExecutionUsesActualOverloadAndStopsAtError(string optimization)
	{
		const string file = "TryCatch/BoundResultExecution.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundResultExecution", "TryCatch");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Error storage is absent before a failing call, and the successful
	/// local is initialized by its actual payload rather than a fake default.
	/// </summary>
	[Fact]
	public void SelectedResultExecutionDoesNotInventPayloadDefaults()
	{
		const string file = "TryCatch/BoundResultExecution.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, "--emit-lowered");
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		Assert.Contains("__try_res_bound_", stdout, StringComparison.Ordinal);
		Assert.Contains("Option<SelectedError>", stdout, StringComparison.Ordinal);
		Assert.DoesNotContain("default(SelectedError)", stdout, StringComparison.Ordinal);
		Assert.DoesNotContain("default(RawError)", stdout, StringComparison.Ordinal);
		Assert.DoesNotContain("default(int)", stdout, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SelectedResultExecutionSupportsNonDefaultablePayloads(string optimization)
	{
		const string file = "TryCatch/BoundResultNonDefaultable.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundResultNonDefaultable", "TryCatch");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Nested selected sites and lexical finally observe the actual successful,
	/// handled and unmatched continuations without speculative calls.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NestedSelectedResultRunsFinallyInOrder(string optimization)
	{
		const string file = "TryCatch/BoundResultNestedFinally.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundResultNestedFinally", "TryCatch");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A nonmatching error value exits try without assigning success locals.
	/// The existence of a type-matching catch does not prove assignment.
	/// </summary>
	[Fact]
	public void UnmatchedSelectedResultDoesNotProveAssignment()
	{
		const string file = "TryCatch/BoundResultUnmatchedAssignmentFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(file);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL4139", stderr);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SelectedCatchExpressionEvaluatesOperandAndFallbackOnce(string optimization)
	{
		const string file = "TryCatch/BoundCatchExpression.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundCatchExpression", "TryCatch");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Copyable Result assignment and discarded aggregate fallback retain
	/// selected branch values and single evaluation at both optimizations.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CopyableCatchPreservesValuesAndEffects(string optimization)
	{
		const string file = "TryCatch/BoundCopyableCatch.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundCopyableCatch", "TryCatch");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Nested branches and loop activations retain the selected catch seam.
	/// An enclosing defer executes after the fallback and subsequent work.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CatchInLexicalScopesPreservesControlAndCleanup(string optimization)
	{
		const string file = "TryCatch/BoundCatchLexicalScopes.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundCatchLexicalScopes", "TryCatch");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Arrow recovery does not run outer defers early or twice. A disjoint
	/// checked try completes its finally before the next explicit catch.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CatchCleanupCompositionPreservesExitOrder(string optimization)
	{
		const string file = "TryCatch/BoundCatchCleanupComposition.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundCatchCleanupComposition", "TryCatch");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void CatchExpressionRejectsAnUnattributedResultLookalike()
	{
		var (exitCode, _, stderr) = RunCompiler("TryCatch/BoundCatchLookalikeFail.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL1051", stderr);
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TryCatchPrefersBetterConversionOverFewerDefaults(string optimization)
	{
		const string file = "TryCatch/TryCatchPrefersBetterConversionOverFewerDefaults.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("TryCatchPrefersBetterConversionOverFewerDefaults", "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Equal("10", output.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TryCatchUsesResolvedGenericErrorType(string optimization)
	{
		const string file = "TryCatch/TryCatchUsesResolvedGenericErrorType.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("TryCatchUsesResolvedGenericErrorType", "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Equal("33", output.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TryCatchSequentialGenericStep(string optimization)
	{
		const string file = "TryCatch/TryCatchSequentialGenericStep.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("TryCatchSequentialGenericStep", "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Equal("42", output.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TryCatchRawAndCheckedSameCallable(string optimization)
	{
		const string file = "TryCatch/TryCatchRawAndCheckedSameCallable.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("TryCatchRawAndCheckedSameCallable", "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Equal("7\n9\n2", output.Replace("\r\n", "\n").Trim());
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
			"src/Cvolo.Analysis/Passes/Validation/SelectedExecutionProjector.cs",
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

	private static string FindRepositoryRoot()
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
