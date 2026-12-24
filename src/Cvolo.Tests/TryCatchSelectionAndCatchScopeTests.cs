using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class TryCatchSelectionAndCatchScopeTests : TryCatchTestBase
{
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
	public void TryCatchSequentialGenericStep(string optimization)
	{
		const string file = "TryCatch/TryCatchSequentialGenericStep.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("TryCatchSequentialGenericStep", "TryCatch");
		Assert.Equal(0, runCode);
		Assert.Equal("42", output.Replace("\r\n", "\n").Trim());
	}

}

