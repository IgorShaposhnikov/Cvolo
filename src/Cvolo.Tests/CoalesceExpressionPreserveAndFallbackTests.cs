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

public sealed class CoalesceExpressionPreserveAndFallbackTests : CoalesceExpressionTestBase
{
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void PreserveMode_YieldsOptionSoItUnwrapsAgain(string optimization)
	{
		// An Option fallback keeps the Option layer: `someValue ?? noValue` and `noValue ?? someValue`
		// both need a second `??` to read, while a bare payload fallback takes priority and extracts.
		AssertRunsAndPrints("PreserveOptional", "a=42", optimization);
		AssertRunsAndPrints("PreserveOptional", "b=42", optimization);
		AssertRunsAndPrints("PreserveOptional", "c=7", optimization);
		AssertRunsAndPrints("PreserveOptional", "d=42", optimization);
	}


	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StructPayload_LoadsInlineAggregate(string optimization)
	{
		AssertRunsAndPrints("StructPayload", "a=1,2", optimization);
		AssertRunsAndPrints("StructPayload", "b=40,50", optimization);
		AssertRunsAndPrints("StructPayload", "c=1,2", optimization);
	}


	[Fact]
	public void IncompatibleRightOperand_IsRejectedAndNamesThePayloadType()
	{
		var fileName = $"{Category}/RightNotCompatibleFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.NotEqual(0, exitCode);
		Assert.Contains(DiagnosticIds.CoalesceRightOperandNotCompatibleWithPayloadTypeOf, stderr);
		Assert.Contains(RightMessage, stderr);
		Assert.Contains("int'", stderr);
	}


	/// <summary>
	/// The payload conversion is tried before the Option conversion, so the two halves of the matrix
	/// bind differently: a bare <c>T</c> fallback unwraps to <c>T</c>, an <c>Option&lt;T&gt;</c> fallback
	/// keeps the layer and yields an <c>Option&lt;T&gt;</c>. Both left shapes (Some and None) are accepted,
	/// so only the right operand selects the mode.
	/// </summary>
	[Fact]
	public void Descriptor_PayloadFallbackExtracts_OptionFallbackPreserves()
	{
		var descriptors = AnalyzeDescriptors("DescriptorMatrix");

		Assert.Equal(4, descriptors.Count);
		Assert.All(descriptors, d => Assert.True(d.IsSuccess));

		var extract = descriptors.Take(2).ToList();
		Assert.All(extract, d =>
		{
			Assert.Equal(CoalesceResultMode.ExtractPayloadOrFallback, d.Mode);
			Assert.Equal(CoalesceRightConversion.Payload, d.RightConversion);
			Assert.False(d.ProducesOptional);
			Assert.False(d.ProducesOptionalOnNonePath);
		});

		var preserve = descriptors.Skip(2).ToList();
		Assert.All(preserve, d =>
		{
			Assert.Equal(CoalesceResultMode.PreserveOptionalOrFallback, d.Mode);
			Assert.Equal(CoalesceRightConversion.Optional, d.RightConversion);
			Assert.True(d.ProducesOptional);
		});

		// Extract mode erases the Option, preserve mode hands back the left operand's Option type.
		Assert.All(extract, d => Assert.False(IsOption(d.ResultType)));
		Assert.All(preserve, d => Assert.True(IsOption(d.ResultType)));
	}


	/// <summary>
	/// The parser produces a right-nested tree. A left-nested tree would put a coalesce on the left
	/// child of the outermost node, which the grammar cannot produce on its own because the expression
	/// rule is left-recursive.
	/// </summary>
	[Fact]
	public void Parser_BuildsRightNestedTree()
	{
		var coalesce = ParseFirstCoalesce(ReadTestCaseSource($"{Category}/Syntax/RightNested.cvl"));

		Assert.NotNull(coalesce);
		Assert.IsNotType<CoalesceExpressionSyntax>(coalesce!.Left);
		Assert.IsType<CoalesceExpressionSyntax>(coalesce.Right);
		Assert.Equal(SyntaxKind.CoalesceExpression, coalesce.Kind);

		var inner = Assert.IsType<CoalesceExpressionSyntax>(coalesce.Right);
		Assert.IsNotType<CoalesceExpressionSyntax>(inner.Left);
		Assert.IsNotType<CoalesceExpressionSyntax>(inner.Right);
	}


	[Fact]
	public void SourcePrinter_RoundTripsTheOperator()
	{
		var (_, unit) = Parse(ReadTestCaseSource($"{Category}/Syntax/RightAssociative.cvl"));
		var printed = CvoloSourcePrinter.Print(unit);

		Assert.Contains("a ?? b", printed);
		Assert.Contains("value ?? -1", printed);
	}

}

