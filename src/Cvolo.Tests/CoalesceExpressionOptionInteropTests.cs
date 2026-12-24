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

public sealed class CoalesceExpressionOptionInteropTests : CoalesceExpressionTestBase
{
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NpoRepresentation_TestsPointerAgainstNullAndMovesFallbackOption(string optimization)
	{
		// Option<ref int> is a bare `i8*` where null means None, so the discriminator is a null
		// comparison rather than a loaded tag. The None-path fallback moves the whole Option.
		AssertRunsAndPrints("NpoReferencePayload", "viaSome=7", optimization);
		AssertRunsAndPrints("NpoReferencePayload", "viaNone=7", optimization);
		AssertRunsAndPrints("NpoReferencePayload", "guarded=7", optimization);

		var (_, stdout) = ExecuteBinary("NpoReferencePayload", $"{Category}/NpoReferencePayload");
		Assert.Single(SplitLines(stdout).Where(l => l == "SIDE-EFFECT"));
	}


	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StrictOption_KeepsFallbackOperatorWhileDisablingTypeSugar(string optimization)
	{
		// --strict-option disables the `T?` sugar only. This fixture spells every Option type out
		// explicitly, so it must still compile and run with the flag on.
		var folder = $"{Category}/StrictOptionExplicitTypes";
		var (exitCode, stdout, stderr) = RunCompiler(folder, optimization, "--strict-option");
		AssertCompilationSucceeded(exitCode, stdout, stderr, folder);

		var (runCode, runStdout) = ExecuteBinary("StrictOptionExplicitTypes", folder);
		Assert.Equal(0, runCode);
		Assert.Equal(new[] { "a=42", "b=7", "c=42" }, SplitLines(runStdout));
	}


	/// <summary>
	/// A fallback chain handles exactly one Option layer. The inner <c>b ?? c</c> extracts to a bare
	/// <c>int</c>, but the outer node's left operand is the original <c>Option&lt;int&gt;</c>, so nothing
	/// is recursively flattened and the chain reports no coalescing diagnostic.
	/// </summary>
	[Fact]
	public void Descriptor_ChainHandlesExactlyOneOptionLayer()
	{
		var (diagnostics, descriptors) = AnalyzeCase("AssociativityChain");

		Assert.DoesNotContain(diagnostics, d => d.Id is DiagnosticIds.CoalesceLeftOperandMustBeOptionFound
			or DiagnosticIds.CoalesceRightOperandNotCompatibleWithPayloadTypeOf);
		Assert.NotEmpty(descriptors);
	}


	/// <summary>
	/// An Option fallback of a different payload type is not convertible: no widening, no implicit
	/// lift. CVL4186 names the left payload type.
	/// </summary>
	[Fact]
	public void MismatchedOptionPayload_IsRejectedByTheBinder()
	{
		var (diagnostics, _) = AnalyzeCase("RightNotCompatibleFail.cvl");

		Assert.Contains(diagnostics, d => d.Id == DiagnosticIds.CoalesceRightOperandNotCompatibleWithPayloadTypeOf);
	}


	/// <summary>
	/// The fallback operator keeps its own token, so a chained optional type in type position no
	/// longer lexes as two `?` tokens but must still produce the existing CVL1101 diagnostic.
	/// </summary>
	[Fact]
	public void ChainedQuestionMarksInTypePosition_StillReportOptionalTypeChain()
	{
		var diagnostics = ParseDiagnostics(ReadTestCaseSource($"{Category}/Syntax/OptionalTypeChainFail.cvl"));

		Assert.Contains(diagnostics, d => d.Id == DiagnosticIds.OptionalTypeChainForbidden);
	}

}

