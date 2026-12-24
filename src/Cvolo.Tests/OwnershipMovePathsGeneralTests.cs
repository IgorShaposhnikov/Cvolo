using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsGeneralTests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// A closed function delegate receives only scalar snapshots. Its
	/// selected callback and direct scalar-return helper leave the pending
	/// child owners to the normal epilogue on exit and replacement.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ClosedDestructorCallbacksDischargeRemainingChildrenOnce(string optimization)
	{
		const string name = "CallbackDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("12\n99\n1\n2\n22\n3\n4\n32\n99\n5\n6\n42\n99\n7\n8", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Factory temporaries drop at the expression boundary; a bound
	/// result drops at scope exit before the remaining receiver children.
	/// </summary>
	[Theory]
	[InlineData("IndependentDestructorFactories", "-O0")]
	[InlineData("IndependentDestructorFactories", "-O3")]
	[InlineData("IndependentDestructorFactoryHelpers", "-O0")]
	[InlineData("IndependentDestructorFactoryHelpers", "-O3")]
	[InlineData("IndependentDestructorFactoryChains", "-O0")]
	[InlineData("IndependentDestructorFactoryChains", "-O3")]
	public void IndependentDestructorFactoryResultsPreserveCleanupOrder(string name, string optimization)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n110\n210\n99\n310\n1\n2\n20\n120\n320\n3\n4", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Unbound Err owners drop before recovery, and optional methods
	/// transfer their returned resource into the lifted Option exactly once.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwningLazyResultsPreserveCleanupOrder(string optimization)
	{
		const string name = "BoundOwningLazyResults";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\n10\n7\n20\n2\n30\n3\n30\n8\n40\n4\n50\n5\n60", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// An error is transferred through registered defer actions into the
	/// named catch owner. The active error payload drops once, before finally.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CheckedErrorOwnerExecutesHandlerCleanup(string optimization)
	{
		const string name = "BoundCheckedErrorOwner";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n20\n30\n50\n10\n30\n40\n7\n50", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Direct calls and returns transport actual array state with one stable
	/// internal ABI for fully-live and partial callers.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DirectArrayOwnershipTransport(string optimization)
	{
		const string name = "DirectArrayOwnershipTransport";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("drop=2\nstate=1,0,1\nstate=1,1,1\ndrop=6\ndrop=5\ndrop=4\ndrop=3\ndrop=1", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Both optimization levels compare the original captured index, not
	/// the variable after its mutation. A conflict is abort-only.
	/// </summary>
	[Theory]
	[InlineData("CapturedIndexLoans", "-O0", false)]
	[InlineData("CapturedIndexLoans", "-O3", false)]
	[InlineData("CapturedIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedIndexConflictPanic", "-O3", true)]
	public void CapturedIndexLoansExecuteWithOriginalIndices(string name, string optimization, bool conflicts)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflicts)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
			Assert.DoesNotContain("drop=", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("drop=2\ndrop=1\nsum=3\ndrop=2\ndrop=1\nknown=3\ndrop=2\ndrop=1\nreadonly=2", output.Replace("\r\n", "\n").Trim());
		}
	}

}

