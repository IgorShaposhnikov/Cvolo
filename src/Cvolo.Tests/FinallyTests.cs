using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class FinallyTests : CompilerTestBase
{
	[Theory]
	[InlineData("FinallyOnSuccess", "BFA2")]
	[InlineData("FinallyOnError", "CFA333")]
	[InlineData("FinallyWithReturn", "BFA7")]
	[InlineData("FinallyObservesLiveState", "22")]
	[InlineData("FinallyWithDefer", "TDFA")]
	[InlineData("FinallyNested", "GH222")]
	public void FinallyBehavior(string caseName, string expected)
	{
		var fileName = $"Finally/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Finally");
		Assert.Equal(0, runCode);
		Assert.Contains(expected, runStdout);
	}

	[Theory]
	[InlineData("FinallyReturnLeak", "CVL1063", "Control flow cannot leave a `finally` block")]
	[InlineData("FinallyDeferNested", "CVL1064", "`defer` cannot be nested inside a `finally` block")]
	public void FinallyRejections(string caseName, string expectedId, string expectedMessage)
	{
		var (exitCode, _, stderr) = RunCompiler($"Finally/{caseName}.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains(expectedId, stderr);
		Assert.Contains(expectedMessage, stderr);
	}
	/// <summary>
	/// Source exits use the same cleanup registry as ordinary defer while
	/// Result calls retain their selected signatures and checked step order.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SelectedResultCleanupOnSourceExits(string optimization)
	{
		const string file = "Finally/BoundResultCleanupOnExit.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundResultCleanupOnExit", "Finally");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void SelectedCleanupDoesNotFallBackToPredictedOverload()
	{
		const string file = "Finally/BoundResultCleanupOnExit.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, "--emit-lowered");
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		Assert.Contains("__try_res_bound_", stdout, StringComparison.Ordinal);
		Assert.Contains("Option<Failure>", stdout, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checked failure runs exactly the actions registered before that step,
	/// in reverse order and before catch/finally. Raw storage is not an exit.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SelectedResultErrorRunsRegisteredDefers(string optimization)
	{
		const string file = "Finally/BoundResultErrorDefers.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundResultErrorDefers", "Finally");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// This regression must exercise the selected path rather than the
	/// prebinding declaration-index prediction.
	/// </summary>
	[Fact]
	public void ResultErrorDefersUseSelectedExecution()
	{
		const string file = "Finally/BoundResultErrorDefers.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, "--emit-lowered");
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		Assert.Contains("__try_res_bound_", stdout, StringComparison.Ordinal);
		Assert.Contains("Option<Failure>", stdout, StringComparison.Ordinal);
	}

	/// <summary>
	/// The enclosing activation survives both checked outcomes. Its pending
	/// actions retain dynamic LIFO order and registration-time snapshots.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void SelectedResultPreservesTargetedDefers(string optimization)
	{
		const string file = "Finally/BoundResultTargetedDefers.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundResultTargetedDefers", "Finally");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// This composition must retain the selected checked Result path.
	/// </summary>
	[Fact]
	public void TargetedResultDefersUseSelectedExecution()
	{
		const string file = "Finally/BoundResultTargetedDefers.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, "--emit-lowered");
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		Assert.Contains("__try_res_bound_", stdout, StringComparison.Ordinal);
		Assert.Contains("Option<Failure>", stdout, StringComparison.Ordinal);
	}
}
