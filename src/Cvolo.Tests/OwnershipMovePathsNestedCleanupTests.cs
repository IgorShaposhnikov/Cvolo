using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsNestedCleanupTests : OwnershipMovePathsTestBase
{
	/// <summary>
	/// Nested custom destructors discharge every child exactly once even
	/// when the enclosing definition precedes its dependencies.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NestedDestructorChildrenAreDestroyedOnce(string optimization)
	{
		const string name = "NestedDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("100\n200\n1\n2\n3", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The argument reads the old referent, not the reference slot.
	/// Construction must not corrupt the loan or duplicate the owner's drop.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BorrowedConstructorReplacementUsesReferentStorage(string optimization)
	{
		const string name = "BorrowedConstructorReplacement";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("2001\n1011\n2011\n2002\n1012\n2012\n2003", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Moving a partially available local array transfers only the chosen
	/// root and its live slots, leaving the other root for lexical cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalArrayMovesPreserveActualSlots(string optimization)
	{
		const string name = "BoundConditionalArrayMoves";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n5\nstate=0,1,1\n3\n2\n6\n4\n1\n5\nstate=1,0,1\n6\n4\n3\n2", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Error bindings and handler-local resources exist only on Err.
	/// Each handler evaluates its result before its lexical cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BoundCatchHandlersKeepLexicalCleanup(string optimization)
	{
		const string name = "BoundCatchHandlers";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n10\n20\n7\n1\n10\n20\n7\n1\n10\n20\n7\n40\n10\n30\n40\n40\n10\n30\n40",
			output.Replace("\r\n", "\n").Trim());
	}


	[Theory]
	[InlineData("CapturedIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedCopyIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedCopyStructIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedProjectedIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedZeroSizedIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedIndexUnknownAliasFail", "CVL4001")]
	[InlineData("CapturedReadOnlyAliasKnownConflictFail", "CVL4013")]
	[InlineData("CapturedOwningZeroSizedOpaqueCallFail", "CVL4001")]
	[InlineData("CapturedOwningZeroSizedKnownConflictFail", "CVL4013")]
	public void CapturedIndexLoansRejectUnsupportedOverlap(string name, string diagnostic)
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/{name}.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnostic, stderr);
	}

}

