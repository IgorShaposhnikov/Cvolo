using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsLoanAndCatchCleanupTests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// Scalar mutation through an owner loan leaves the actual cleanup
	/// responsibilities intact and changes only the selected payload.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarOwnerLoanStoresKeepCleanupObligations(string optimization)
	{
		const string name = "BoundScalarOwnerLoanStores";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("drop=2\ndrop=9\ndrop=8\ndrop=4", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// A closed receiver method can change a live child's scalar payload
	/// without acquiring or discharging the pending parent's ownership.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DestructorChildReceiverCallsPreserveCleanup(string optimization)
	{
		const string name = "ReceiverDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("101\n11\n2", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The resource binding lives until the handler exits, after its local
	/// owners, on each selected catch seam. The Ok edge never creates it.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BoundResourceCatchHandlersDestroyErrorOnce(string optimization)
	{
		const string name = "BoundResourceCatchHandlers";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n10\n20\n2\n7\n1\n10\n20\n2\n7\n1\n10\n20\n2\n7\n90\n10\n20\n2\n90\n90\n10\n20\n2\n90"
			+ "\n30\n50\n1\n10\n20\n2\n30\n50\n7\n10\n20\n2\n30\n40\n50\n0",
			output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The actual captured index and selected field suffix determine
	/// overlap independently of physical layout and optimization.
	/// </summary>
	[Theory]
	[InlineData("CapturedProjectedIndexLoans", "-O0", false)]
	[InlineData("CapturedProjectedIndexLoans", "-O3", false)]
	[InlineData("CapturedProjectedIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedProjectedIndexConflictPanic", "-O3", true)]
	public void CapturedProjectedIndexLoansExecute(string name, string optimization, bool conflict)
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
			Assert.Equal("30\n30\n20\n30\n30\n30", output.Replace("\r\n", "\n").Trim());
		}
	}


	/// <summary>
	/// Owning zero-sized array slots retain independent drop obligations
	/// across a verified non-retaining call. A conflict aborts before drops.
	/// </summary>
	[Theory]
	[InlineData("CapturedOwningZeroSizedLoans", "-O0", false)]
	[InlineData("CapturedOwningZeroSizedLoans", "-O3", false)]
	[InlineData("CapturedCallbackZeroSizedLoans", "-O0", false)]
	[InlineData("CapturedCallbackZeroSizedLoans", "-O3", false)]
	[InlineData("CapturedOwningZeroSizedConflictPanic", "-O0", true)]
	[InlineData("CapturedOwningZeroSizedConflictPanic", "-O3", true)]
	public void CapturedOwningZeroSizedLoansExecute(string name, string optimization, bool conflict)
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
			Assert.DoesNotContain("drop-token", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("size=0\ndrop-token\ndrop-token\ndynamic\ndrop-token\ndrop-token\nstatic", output.Replace("\r\n", "\n").Trim());
		}
	}

}

