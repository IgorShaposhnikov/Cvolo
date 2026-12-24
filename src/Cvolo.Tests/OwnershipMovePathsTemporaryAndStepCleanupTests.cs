using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsTemporaryAndStepCleanupTests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// Closed helper calls can mutate scalar snapshots in a destructor
	/// without taking the remaining child owners. Both normal exits and
	/// replacement must still discharge every child exactly once.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ClosedDestructorCallsDischargeRemainingChildrenOnce(string optimization)
	{
		const string name = "ClosedDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("11\n99\n1\n2\n21\n3\n4\n31\n99\n5\n6\n41\n99\n7\n8", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Explicit literal discard destroys each fresh temporary before
	/// the next expression, then the receiver children at normal exit.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void IndependentDestructorTemporariesDropAtExpressionBoundary(string optimization)
	{
		const string name = "IndependentDestructorTemporaries";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("5\n6\n10\n110\n210\n99\n1\n2\n20\n120\n3\n4", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// A selected move transfers one owner; the other remains available
	/// for lexical cleanup, and replacement guards the actual old owner.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalLocalMovesDestroyOnlyActualOwners(string optimization)
	{
		const string name = "BoundConditionalLocalMoves";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("2\n1\n1\n2\n3\n4\n5\n6\n4\n5\n6\n9\n7\n8\n9\n8\n7", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The checked success temporary drops before subsequent work.
	/// Raw results survive until lexical cleanup; Err skips the rest
	/// of the try and preserves the registered defer/finally order.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CheckedDiscardAndRawResultExecuteActualCleanup(string optimization)
	{
		const string name = "BoundCheckedOwnerDiscard";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n10\n10\n7\n20\n30\n7\n50\n10\n10\n10\n30\n7\n40\n50", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Each executed increment replaces or discards its actual owner.
	/// Continue reaches the increment; break skips it. The temporary
	/// from an unused call is destroyed before the next condition.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ForOwnerStepsPreserveFullExpressionCleanup(string optimization)
	{
		const string name = "BoundForOwnerSteps";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("101\n10\n102\n11\n200\n12\n10\n11\n200\n12\n200\n10\n101\n20\n102\n200\n20\n200\n200\n20\n101\n31\n102\n32\n200\n31\n32\n200\n200\n101\n41\n102\n42\n200\n41\n42\n200\n200",
			output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The returned array retains its actual live slots through lexical
	/// cleanup. The removed element is destroyed before the deferred action;
	/// the remaining element belongs to the caller.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StagedArrayReturnExecutesCleanupOnce(string optimization)
	{
		const string name = "BoundStagedArrayReturn";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("2\n9\n1", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Zero-byte payloads still require logical liveness transport and
	/// one destructor per actual owner, independently of physical stride.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ZeroSizedArrayOwnersRetainIndependentAvailability(string optimization)
	{
		const string name = "ZeroSizedArrayState";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("size=0\ndrop\ndrop\nknown\ndrop\nq0=0 q1=1\ndrop\ntransfer\ndrop\nend", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The independent native trace distinguishes early return from a
	/// path that actually activates the later resource.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ExitStorageCleanupPreservesNativeTrace(string optimization)
	{
		const string name = "BoundExitStorageCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("2\n1\n10\n3\n1\n20", output.Replace("\r\n", "\n").Trim());
	}

}

