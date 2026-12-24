using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsDestructorTransferTests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// A whole-live receiver's array and tagged children are destroyed
	/// after the user body, in logical field order and reverse array order.
	/// The inactive tagged payload is never destroyed.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DestructorContainerChildrenAreDestroyedOnce(string optimization)
	{
		const string name = "ContainerDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n99\n2\n1\n3\n20\n5\n4", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The same compiled destructor has a normal child epilogue and a
	/// fatal path. Read the divisor at runtime so neither path is a
	/// compile-time constant. MIR tests independently check trap edges.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DestructorChildEpilogueRunsOnlyOnNormalExit(string optimization)
	{
		const string name = "DestructorTrapChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (normalCode, normalOutput) = ExecuteBinaryWithInput(name, Category, "1");
		Assert.Equal(0, normalCode);
		Assert.Equal("100\n11\n12\n99", normalOutput.Replace("\r\n", "\n").Trim());

		var (trapCode, trapOutput) = ExecuteBinaryWithInput(name, Category, "0");
		Assert.NotEqual(0, trapCode);
		Assert.DoesNotContain("11", trapOutput);
		Assert.DoesNotContain("12", trapOutput);
		Assert.DoesNotContain("99", trapOutput);
	}


	/// <summary>
	/// Success transfers one owner before replacement destroys the old
	/// value; failure keeps the destination and skips later try work.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CheckedSuccessTransfersAndReplacesOwner(string optimization)
	{
		const string name = "BoundCheckedOwnerTransfer";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n20\n30\n7\n50\n10\n30\n40\n50\n10\n1\n20\n30\n50\n8\n10\n30\n40\n50\n1", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Field state must reflect the actual branch and be initialized on
	/// each loop activation; replacement drops only the still-live value.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NestedFieldCleanupUsesActualPath(string optimization)
	{
		const string name = "BoundPathLocalFieldCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("100\n1\n2\n3\n101\n11\n12\n13\n1\n100\n2\n3\n12\n101\n11\n13\n21\n200\n23\n22\n21\n200\n23\n22\n31\n32\n33\n32\n31\n300\n43\n41\n42\n43\n300\n41\n42", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Copy arrays compare captured indices and trap on overlap without owner flags.
	/// </summary>
	[Theory]
	[InlineData("CapturedCopyIndexLoans", "-O0", false)]
	[InlineData("CapturedCopyIndexLoans", "-O3", false)]
	[InlineData("CapturedCopyIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedCopyIndexConflictPanic", "-O3", true)]
	[InlineData("CapturedCopyStructIndexLoans", "-O0", false)]
	[InlineData("CapturedCopyStructIndexLoans", "-O3", false)]
	[InlineData("CapturedCopyStructIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedCopyStructIndexConflictPanic", "-O3", true)]
	public void CapturedCopyIndexLoansExecute(string name, string optimization, bool conflict)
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
			Assert.Equal("30\n30\n20", output.Replace("\r\n", "\n").Trim());
		}
	}


	[Fact]
	public void Move_Diagnostic_Precedence_Suppresses_Uninitialized_Read()
	{
		var fileName = $"{Category}/MoveDiagnosticPrecedence.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL4138", stderr);
		Assert.DoesNotContain("CVL4139", stderr);
	}

}

