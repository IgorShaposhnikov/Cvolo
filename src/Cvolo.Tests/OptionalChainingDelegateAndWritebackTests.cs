using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OptionalChainingDelegateAndWritebackTests : OptionalChainingTestBase
{
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DelegateInvoke_NormalizesToTheDelegateCall(string optimization)
	{
		// `?.Invoke` is the synthesized delegate member: it lowers to the same delegate call, and the
		// delegate's return value is lifted exactly one layer on the Some path.
		var (_, stdout) = RunAndCapture("DelegateInvoke", optimization);
		Assert.Equal(new[] { "invoke=42", "absent=None" }, SplitLines(stdout));
	}


	/// <summary>
	/// The flat NPO receiver retains its reference for field and method
	/// access. Absence does not dereference or evaluate the argument.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NpoChainProjectsThroughExistingReference(string optimization)
	{
		var (exitCode, output) = RunAndCapture("BoundNpoChain", optimization);
		Assert.Equal(0, exitCode);
		Assert.Equal(new[] { "7", "0", "ARG", "10", "0" }, SplitLines(output));
	}


	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OptionMember_IsNotFlattened(string optimization)
	{
		// `Maybe` returns Option<int>, so `present?.Maybe(...)` is Option<Option<int>>. The helpers read
		// each layer: Some-of-Some yields 9 and Some-of-None yields the inner sentinel -1, whereas a
		// collapsed layer would surface the outer absence sentinel -2.
		var (_, stdout) = RunAndCapture("OneLayerLift", optimization);
		Assert.Equal(new[] { "some=9", "none=-1" }, SplitLines(stdout));
	}


	[Fact]
	public void ConditionalWriteback_IsRejectedAsNonAssignable()
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/WritebackFail");

		Assert.NotEqual(0, exitCode);
		Assert.Contains(DiagnosticIds.OptionalChainIsNotAssignable, stderr);
		Assert.Contains(WritebackMessage, stderr);
	}

}

