using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsDestructorExitTests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// The verified nonempty destructor runs before its remaining child
	/// owners on both explicit return and fallthrough, including replacement.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NonEmptyDestructorDischargesChildrenOnEveryNormalExit(string optimization)
	{
		const string name = "NonEmptyDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n99\n1\n2\n20\n3\n4\n30\n99\n5\n6\n40\n99\n7\n8", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Fresh local owners are destroyed before the remaining receiver
	/// children on both early return and fallthrough.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void IndependentDestructorLocalsDropBeforeReceiverChildren(string optimization)
	{
		const string name = "IndependentDestructorLocals";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n210\n99\n110\n1\n2\n20\n220\n120\n3\n4", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Each selected arm creates one owner, and its final boundary
	/// destroys it once without evaluating the other arm.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FreshConditionalOwnersExecuteSelectedArm(string optimization)
	{
		const string name = "BoundFreshConditionalOwner";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("101\n1\n102\n2\n103\n3\n104\n4\n105\n9\n5\n106\n9\n6\n107\n7\n108\n8", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// A discarded owning catch consumes the actual success before the
	/// next statement, or the unbound error before recovery.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwningCatchDiscardPreservesCleanupOrder(string optimization)
	{
		const string name = "BoundOwningCatchDiscard";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\n90\n10\n2\n20\n3\n90\n10\n1\n90\n10\n2\n20\n3\n90\n30\n4\n90\n30\n40\n90\n30\n4\n90\n30\n40\n90",
			output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Concrete generic array transport preserves holes and destruction
	/// order for both full and partial callers without changing ABI.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericArrayOwnershipTransport(string optimization)
	{
		const string name = "GenericArrayOwnershipTransport";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.True(runCode == 0, $"Generic array transport exited with {runCode} ({optimization}). Output:{Environment.NewLine}{output}");
		Assert.Equal("2\n4\n6\n5\n3\n1", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// P04 checks the complete finite conflict set using original
	/// indices, while compatible readonly loans need no comparison.
	/// </summary>
	[Theory]
	[InlineData("CapturedIndexThreeLoans", "-O0", false)]
	[InlineData("CapturedIndexThreeLoans", "-O3", false)]
	[InlineData("CapturedIndexFirstConflictPanic", "-O0", true)]
	[InlineData("CapturedIndexFirstConflictPanic", "-O3", true)]
	[InlineData("CapturedIndexSecondConflictPanic", "-O0", true)]
	[InlineData("CapturedIndexSecondConflictPanic", "-O3", true)]
	public void CapturedIndexThreeLoansCheckAllConflicts(string name, string optimization, bool conflict)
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
			Assert.DoesNotContain("drop=", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("drop=3\ndrop=2\ndrop=1\nsum=6\ndrop=3\ndrop=2\ndrop=1\nshared=5", output.Replace("\r\n", "\n").Trim());
		}
	}


	[Fact]
	public void NonResourceArray_IsLive_Does_Not_Bind_Intrinsic()
	{
		var fileName = $"{Category}/IsLive_NonResourceArray_NoIntrinsicFail.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL4084", stderr);
		Assert.DoesNotContain("CVL4222", stderr);
	}

}

