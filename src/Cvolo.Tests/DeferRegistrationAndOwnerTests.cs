using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DeferRegistrationAndOwnerTests : CompilerTestBase
{
	/// <summary>
	/// Actual registration order, rather than source-site order, determines
	/// cleanup on return, fallthrough and labeled break at O0 and O3.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StackedTargetedDeferUsesActualRegistrationOrder(string optimization)
	{
		const string name = "BoundStackedTargetedDefer";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("8\n2\n1\n8\n1\n2\n1\n8\n2\n1\n1\n2\n1\n8\n2\n1\n1\n2\n1\n9\n5\n4\n6\n5\n1\n1\n4\n6\n7\n9\n8\n9", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// A loop initializer inside a defer is action-local. Only the
	/// external offset is captured at registration, before it changes.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DeferForInitializerIsNotCaptured(string optimization)
	{
		const string name = "BoundLocalForDefer";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("7\n8\n9", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The actual captured values survive their child scopes and are
	/// consumed in reverse registration order, not reverse site order.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TargetedDeferPreservesEachSnapshot(string optimization)
	{
		const string name = "BoundTargetedDeferSnapshots";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("10\n21\n100\n10\n30\n102\n32\n21\n100\n10\n40\n7\n2\n1\n0\n7", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Each resource is destroyed once, after its actual LIFO invocation
	/// or by the callee that consumes it. Skipped registrations do not drop.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TargetedDeferTransfersEachOwner(string optimization)
	{
		const string name = "BoundTargetedDeferOwners";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("8\n103\n3\n11\n1\n8\n104\n4\n12\n2\n103\n3\n11\n1\n9", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// A moved tagged owner retains its active variant in every activation.
	/// Non-owning alternatives do not produce a second resource drop.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TargetedDeferTransfersEachTaggedOwner(string optimization)
	{
		const string name = "BoundTargetedDeferTagged";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("8\n300\n3\n200\n2\n100\n1\n8\n11\n12\n13\n300\n200\n100\n300\n3\n200\n2\n100\n1\n9", output.Replace("\r\n", "\n").Trim());
	}

}

