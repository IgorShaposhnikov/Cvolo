using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class TryCatchCleanupAndGenericErrorTests : TryCatchTestBase
{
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
	public void TryCatchRawAndCheckedSameCallable(string optimization)
	{
		const string file = "TryCatch/TryCatchRawAndCheckedSameCallable.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("TryCatchRawAndCheckedSameCallable", "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Equal("7\n9\n2", output.Replace("\r\n", "\n").Trim());
	}

}

