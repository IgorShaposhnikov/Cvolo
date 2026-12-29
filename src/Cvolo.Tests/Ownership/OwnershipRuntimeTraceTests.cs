using Cvolo.Tests.Core;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Native runtime trace acceptance for ownership, borrow, cleanup, and
/// destructor scenarios across unoptimized and optimized builds.
/// </summary>
public sealed class OwnershipRuntimeTraceTests : CompilerTestBase
{
	private const string Category = "OwnershipMovePaths";

	/// <summary>
	/// Checked owner replacement preserves the old destination when the
	/// right-hand side returns Err and replaces it exactly once on Ok.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OldDestinationPreservedWhenRhsErr(string optimization)
	{
		AssertTrace("BoundCheckedOwnerTransfer",
			"10\n20\n30\n7\n50\n10\n30\n40\n50\n10\n1\n20\n30\n50\n8\n10\n30\n40\n50\n1", optimization);
	}

	/// <summary>
	/// Partial whole-array transport and partial fixed initialization drop
	/// exactly the live initialized elements and never holes.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void PartialArrayFullAndHoles(string optimization)
	{
		AssertTrace("DynamicIndex_PartialWholeArrayTransfer", "drop=1\ndrop=2\ndrop=3", optimization);
		AssertTrace("FixedArray_PartialInit_ScopeExit_DropsOnlyLive", "end\ndrop=1", optimization);
	}

	/// <summary>
	/// Zero-sized logical owners retain independent availability and cleanup
	/// state without fabricating backing storage.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ZeroByteLogicalOwner(string optimization)
	{
		AssertTrace("ZeroSizedArrayState", "size=0\ndrop\ndrop\nknown\ndrop\nq0=0 q1=1\ndrop\ntransfer\ndrop\nend", optimization);
	}

	/// <summary>
	/// Reentrant destructor callbacks drop installed child owners exactly once
	/// in deterministic order without double cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DestructorCallbackReentrancy(string optimization)
	{
		AssertTrace("VerifiedCallbackDestructorChildCleanup",
			"12\n99\n1\n2\n22\n3\n4\n32\n99\n5\n6\n42\n99\n7\n8", optimization);
	}

	/// <summary>
	/// A non-returning termination bypasses normal child epilogues and reaches
	/// the fatal path; the normal path still destroys its child once.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NonreturningTermination(string optimization)
	{
		const string name = "DestructorTrapChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var irPath = GetCompilationArtifactPath(file, "obj", "Debug", name + ".ll");
		Assert.Contains("mir_prologue", File.ReadAllText(irPath), StringComparison.Ordinal);

		var (trapCode, trapOutput) = ExecuteBinaryWithInput(name, Category, "0");
		Assert.NotEqual(0, trapCode);
		Assert.DoesNotContain("11", trapOutput);
		Assert.DoesNotContain("12", trapOutput);
		Assert.DoesNotContain("99", trapOutput);

		var (normalCode, normalOutput) = ExecuteBinaryWithInput(name, Category, "1");
		Assert.Equal(0, normalCode);
		Assert.Equal("100\n11\n12\n99", normalOutput.Replace("\r\n", "\n").Trim());
	}

	private void AssertTrace(string name, string expected, string optimization)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var irPath = GetCompilationArtifactPath(file, "obj", "Debug", name + ".ll");
		Assert.Contains("mir_prologue", File.ReadAllText(irPath), StringComparison.Ordinal);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}
}
