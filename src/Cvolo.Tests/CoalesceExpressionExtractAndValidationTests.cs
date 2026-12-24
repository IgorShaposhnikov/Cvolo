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

public sealed class CoalesceExpressionExtractAndValidationTests : CoalesceExpressionTestBase
{
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ExtractMode_YieldsBarePayloadAndSkipsRightOperandWhenLeftIsSome(string optimization)
	{
		// Extract mode: a bare payload fallback unwraps the Option, and the marker proves the
		// right operand is only emitted on the None path.
		AssertRunsAndPrints("ExtractBasic", "a=42", optimization);
		AssertRunsAndPrints("ExtractBasic", "b=7", optimization);
		AssertRunsAndPrints("ExtractBasic", "c=42", optimization);
		AssertRunsAndPrints("ExtractBasic", "d=-1", optimization);

		var (_, stdout) = ExecuteBinary("ExtractBasic", $"{Category}/ExtractBasic");
		var lines = SplitLines(stdout);

		// Exactly one SIDE-EFFECT line, and it sits between c=42 and d=-1: the Some path above it
		// never evaluates the fallback and the None path below it always does.
		var marker = lines.IndexOf("SIDE-EFFECT");
		Assert.True(marker > 0, $"SIDE-EFFECT missing from output:\n{stdout}");
		Assert.Equal("c=42", lines[marker - 1]);
		Assert.Equal("d=-1", lines[marker + 1]);
		Assert.Equal(1, lines.Count(l => l == "SIDE-EFFECT"));
	}


	[Fact]
	public void PlainLeftOperand_IsRejectedWithOptionRequired()
	{
		var fileName = $"{Category}/LeftNotOptionFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.NotEqual(0, exitCode);
		Assert.Contains(DiagnosticIds.CoalesceLeftOperandMustBeOptionFound, stderr);
		Assert.Contains(LeftMessage, stderr);

		// No implicit lifting, so the reported type is the plain int operand.
		Assert.Contains("found 'int'", stderr);
	}


	/// <summary>
	/// Focused binder assertion for the left-operand rule, independent of the CLI. A plain value is
	/// not implicitly lifted, so CVL4185 is the coalescing diagnostic reported.
	/// </summary>
	[Fact]
	public void LeftOperandRule_ReportsCoalesceDiagnosticIdOnly()
	{
		var (diagnostics, _) = AnalyzeCase("LeftNotOptionFail.cvl");

		Assert.Contains(diagnostics, d => d.Id == DiagnosticIds.CoalesceLeftOperandMustBeOptionFound);
		Assert.DoesNotContain(diagnostics, d => d.Id == DiagnosticIds.CoalesceRightOperandNotCompatibleWithPayloadTypeOf);
	}


	/// <summary>
	/// The fallback operator is scoped to <c>Option&lt;T&gt;</c>. A raw pointer and a native delegate are
	/// both null-comparable, but neither is an Option and neither is lifted to one, so each is
	/// rejected rather than given null-coalescing semantics it does not otherwise have.
	/// </summary>
	[Theory]
	[InlineData("RawPointerLeftFail.cvl", "int*")]
	[InlineData("NativeDelegateLeftFail.cvl", "Callback")]
	public void NullComparableNonOptionLeftOperand_IsNotLifted(string fixture, string reportedType)
	{
		var fileName = $"{Category}/{fixture}";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.NotEqual(0, exitCode);
		Assert.Contains(DiagnosticIds.CoalesceLeftOperandMustBeOptionFound, stderr);
		Assert.Contains($"found '{reportedType}'", stderr);
	}


	/// <summary>
	/// A parenthesized chain keeps the grouping the author wrote, so the operator is not flattened
	/// across explicit parentheses.
	/// </summary>
	[Fact]
	public void Parser_ParenthesesOverrideAssociativity()
	{
		var coalesce = ParseFirstCoalesce(ReadTestCaseSource($"{Category}/Syntax/Parenthesized.cvl"));

		Assert.NotNull(coalesce);
		Assert.IsType<CoalesceExpressionSyntax>(coalesce!.Left);
		Assert.IsNotType<CoalesceExpressionSyntax>(coalesce.Right);
	}

}

