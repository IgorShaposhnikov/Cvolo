using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DeferTargetedAndNestedStateTests : CompilerTestBase
{
	/// <summary>
	/// Registration count is activation-local and zero on entry. Earlier
	/// iterations remain pending on an exit before the next registration.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CountedTargetedDeferUsesActualRegistrations(string optimization)
	{
		const string name = "BoundCountedTargetedDefer";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("7\n1\n7\n8\n2\n2\n2\n8\n3\n3\n9", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Each ordinary loop activation captures its own values, including
	/// both a continue exit and a return after a later mutation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarDeferPreservesRegistrationValues(string optimization)
	{
		const string name = "BoundScalarDeferSnapshots";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("10\n10\n21\n30\n10\n21\n32\n40", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Separate registrations carry separate element masks. A missing
	/// element is never loaded or destroyed by the popped invocation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TargetedDeferTransfersEachArrayState(string optimization)
	{
		const string name = "BoundTargetedDeferArrays";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("8\n2\n101\n3\n1\n8\n2\n100\n13\n12\n11\n101\n3\n1\n9", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Every invocation retains its own nested field state, including
	/// a hole established before the capture and a move in the action.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TargetedDeferTransfersNestedFieldState(string optimization)
	{
		const string name = "BoundTargetedDeferNestedFields";
		var file = $"Defer/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("8\n1\n103\n2\n3\n8\n1\n113\n12\n11\n13\n103\n2\n3\n9", output.Replace("\r\n", "\n").Trim());
	}

}

