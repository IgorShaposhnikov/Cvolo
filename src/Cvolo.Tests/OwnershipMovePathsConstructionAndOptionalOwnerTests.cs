using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsConstructionAndOptionalOwnerTests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// Array literals in explicit and contextual field slots are evaluated
	/// in written order and stored inline, including a tagged payload.
	/// Check the actual elements before destroying any owning containers.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void InlineArrayInitializersPreserveValuesAndEvaluationOrder(string optimization)
	{
		const string name = "InlineArrayFieldInitialization";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("101\n102\n1\n2\n103\n104\n3\n4\n105\n106\n5\n6", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Constructor replacement stages both arguments in source order,
	/// destroys the selected old owner once, then initializes its storage.
	/// Fixed and dynamic array slots retain their final cleanup obligations.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConstructorReplacementStagesArgumentsBeforeOldCleanup(string optimization)
	{
		const string name = "ConstructorReplacementEvaluationOrder";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1001\n101\n103\n2001\n1006\n2006\n110\n102\n2010\n1014\n2014\n2011\n120\n101\n2020\n1023\n130\n102\n2030\n1034\n2034\n2023", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The chosen producer transfers its actual holes through all four
	/// direct boundaries. Skipped producers neither run nor drop resources.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalArrayResultsPreserveActualSlots(string optimization)
	{
		const string name = "BoundConditionalArrayResults";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\nstate=0,1,1\n3\n2\n20\n5\nstate=1,0,1\n6\n4\n10\n1\nstate=0,1,1\n3\n2\n20\n5\n9\n8\n7\nstate=1,0,1\n6\n4\n10\n1\nstate=0,1,1\n3\n2", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Discard destroys the actual optional result before the next
	/// expression. Replacement constructs the new result before dropping
	/// the old active variant, including replacement with None.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OptionalOwnerConsumersPreserveCleanupOrder(string optimization)
	{
		const string name = "BoundOptionalOwnerConsumers";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("50\n5\n60\n60\n50\n5\n70\n70\n50\n1\n80\n5\n1\n80", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// An unbound checked error has no handler binding. Its active owner
	/// drops after the success-region defer and before the handler body.
	/// A bare handler can receive distinct nominal errors without copying
	/// a resource or evaluating the skipped checked step.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CheckedUnboundErrorDropsBeforeHandler(string optimization)
	{
		const string name = "BoundUnboundErrorOwner";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n20\n30\n50\n10\n30\n7\n40\n50\n10\n30\n7\n40\n50\n10\n11\n30\n8\n40\n50\n10\n11\n20\n30\n50", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Distinct zero-sized logical slots and fields may share an address.
	/// Only incompatible overlapping logical projections must trap.
	/// </summary>
	[Theory]
	[InlineData("CapturedZeroSizedIndexLoans", "-O0", false)]
	[InlineData("CapturedZeroSizedIndexLoans", "-O3", false)]
	[InlineData("CapturedZeroSizedIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedZeroSizedIndexConflictPanic", "-O3", true)]
	public void CapturedZeroSizedIndexLoansExecute(string name, string optimization, bool conflict)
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
			Assert.Equal("size=0\ndynamic\nstatic\nsiblings", output.Replace("\r\n", "\n").Trim());
		}
	}


	/// <summary>
	/// Returned owners are discharged before the next statement, including
	/// partially available array results.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DiscardedCallOwners(string optimization)
	{
		const string name = "DiscardedCallOwners";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("drop=2\ndrop=3\ndrop=1\nafter-array\ndrop=4\nafter-value\ndrop=5\nafter-discard", output.Replace("\r\n", "\n").Trim());
	}

}

