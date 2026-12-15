using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class DeferTests : CompilerTestBase
{
	[Theory]
	[InlineData("Lifo", "321")]
	[InlineData("EarlyReturn", "TDFD")]
	[InlineData("Nested", "XBA")]
	[InlineData("BlockBody", "CAB")]
	[InlineData("LabeledBlockStatement", "XY")]
	[InlineData("BreakLabeledBlock", "Y")]
	[InlineData("BreakLabeledNested", "Y")]
	[InlineData("TargetedDefer", "BAC")]
	[InlineData("TargetedDeferNested", "BCA")]
	[InlineData("TargetedDeferBreak", "AB")]
	[InlineData("NestedLifo", "YZXW")]
	[InlineData("LoopDefer", "012")]
	[InlineData("SessionBreak", "AE")]
	[InlineData("CaptureByValue", "m105")]
	[InlineData("ReturnCompute", "RD")]
	public void DeferBehavior(string caseName, string expected)
	{
		var fileName = $"Defer/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Defer");
		Assert.Equal(0, runCode);
		Assert.Contains(expected, runStdout);
	}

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

	[Theory]
	[InlineData("DeferLabelNotFound", "CVL1061", "`defer Nope { ... }` refers to a label `Nope` not in scope")]
	[InlineData("BreakLabelNotFound", "CVL1061", "`break Nope;` refers to a label `Nope` not in scope")]
	[InlineData("DuplicateLabelError", "CVL1062", "Label 'L' redeclared in the same enclosing scope")]
	[InlineData("DeferReturnLeak", "CVL1063", "Control flow cannot leave a `defer` body")]
	[InlineData("DeferBreakLeak", "CVL1063", "Control flow cannot leave a `defer` body")]
	[InlineData("DeferContinueLeak", "CVL1063", "Control flow cannot leave a `defer` body")]
	[InlineData("DeferNested", "CVL1064", "`defer` cannot be nested inside another `defer`")]
	[InlineData("DeferEmpty", "CVL1065", "`defer` requires a statement or block body")]
	[InlineData("BareBreak", "CVL1066", "`break` requires a label in this version")]
	public void DeferRejections(string caseName, string expectedId, string expectedMessage)
	{
		var (exitCode, _, stderr) = RunCompiler($"Defer/{caseName}.cvl");
		Assert.Equal(1, exitCode);
		Assert.Contains(expectedId, stderr);
		Assert.Contains(expectedMessage, stderr);
	}
}
