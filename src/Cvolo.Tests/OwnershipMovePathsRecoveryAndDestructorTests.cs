using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsRecoveryAndDestructorTests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// A checked empty user destructor cannot consume children. The
	/// P02 epilogue destroys them in declaration order on scope exit,
	/// replacement and by-value transfer.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void EmptyDestructorDischargesRemainingChildrenOnce(string optimization)
	{
		const string name = "EmptyDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n10\n3\n4\n11\n5\n6\n12\n7\n8\n13", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Replacement discharges the old child immediately; normal exit
	/// discharges only the currently installed children, including a
	/// branch that returns before the second replacement.
	/// </summary>
	[Theory]
	[InlineData("DestructorChildReplacement", "-O0", "10\n1\n2\n99\n11\n22\n20\n3\n11\n4")]
	[InlineData("DestructorChildReplacement", "-O3", "10\n1\n2\n99\n11\n22\n20\n3\n11\n4")]
	[InlineData("DestructorFactoryChildReplacement", "-O0", "10\n1\n11\n2\n99\n12\n22\n20\n3\n11\n4")]
	[InlineData("DestructorFactoryChildReplacement", "-O3", "10\n1\n11\n2\n99\n12\n22\n20\n3\n11\n4")]
	public void DestructorChildReplacementDropsOldAndInstalledOwnersOnce(string name, string optimization, string expected)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Neither possible source can be read unconditionally after the join.
	/// </summary>
	[Fact]
	public void ConditionalLocalMoveRejectsUnavailableSource()
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/ConditionalLocalMoveFail.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains(Cvolo.Core.Diagnostics.DiagnosticIds.UseOfMovedVariable, stderr);
	}


	/// <summary>
	/// Fresh Option and Result fallback paths transfer a selected owner
	/// without destroying its payload twice or evaluating a skipped call.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FreshTaggedFallbackDestroysSelectedOwnerOnce(string optimization)
	{
		const string name = "BoundOwnedFallback";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\n10\n20\n2\n10\n1\n10\n30\n3\n10\n1\n10\n20\n2\n40\n4\n40\n20\n2", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Recovery transfers the staged whole resource before destroying
	/// unrelated handler locals and the bound Err. The returned resource
	/// survives until its caller's lexical cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CatchRecoveryOwnerSurvivesHandlerCleanup(string optimization)
	{
		const string name = "BoundCatchOwnerRecovery";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n90\n40\n2\n30\n90\n1\n90\n40\n2\n30\n90\n1\n90\n40\n2\n50\n90\n1\n90\n40\n2\n50\n90"
			+ "\n60\n1\n90\n40\n2\n60\n30\n90\n60\n1\n90\n40\n2\n60\n50\n90\n60\n1\n90\n2\n70\n60\n80\n90"
			+ "\n60\n1\n90\n70\n71\n40\n2\n60\n80\n90"
			+ "\n72\n73\n1\n90\n71\n40\n2\n72\n73\n30\n90\n72\n73\n1\n90\n70\n71\n40\n2\n72\n73\n80\n90",
			output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Normal, continue, break, return and nonlocal loop exits preserve
	/// the initializer until its actual scope ends, after iteration owners.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ForOwnerLifetimeFollowsExitedScopes(string optimization)
	{
		const string name = "BoundForOwnerLifetime";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n200\n20\n21\n10\n200\n20\n21\n10\n200\n20\n10\n200\n20\n10\n40\n41\n30\n300\n40\n30\n300",
			output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// A copied readonly descriptor keeps the original loan alive after
	/// its written source name has no further uses.
	/// </summary>
	[Theory]
	[InlineData("CapturedReadOnlyAliasLoans", "-O0", false)]
	[InlineData("CapturedReadOnlyAliasLoans", "-O3", false)]
	[InlineData("CapturedReadOnlyAliasConflictPanic", "-O0", true)]
	[InlineData("CapturedReadOnlyAliasConflictPanic", "-O3", true)]
	public void CapturedReadOnlyAliasLoansExecute(string name, string optimization, bool conflict)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflict)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("30\n40\n30", output.Replace("\r\n", "\n").Trim());
		}
	}

}

