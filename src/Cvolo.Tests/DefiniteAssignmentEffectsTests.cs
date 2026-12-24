using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DefiniteAssignmentEffectsTests : DefiniteAssignmentTestBase
{
	/// <summary>
	/// Unreachable suffixes do not execute calls or affect the reachable
	/// lexical exit. Verify each optimization level independently.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void UnreachableSuffixPreservesReachableEffects(string optimization)
	{
		const string name = "BoundUnreachableSuffix";
		var fileName = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, _) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// Explicit borrowed-parameter forwarding must pass the referent,
	/// rather than the address of the caller's reference descriptor.
	/// Both direct and implicit receiver calls exercise the production ABI.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BorrowedCallEffectsPreserveActualStorage(string optimization)
	{
		const string name = "BoundBorrowedCallEffects";
		var fileName = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
		var (runCode, _) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
	}

}

