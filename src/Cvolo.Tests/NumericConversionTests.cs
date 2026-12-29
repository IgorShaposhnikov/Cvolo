using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests;

// Regression coverage for lossless integer-to-floating implicit coercions and typed
// global initializers. Keep accepted fixtures focused on one conversion rule, and keep
// rejection fixtures checking the diagnostic family that protects the rule.
public sealed class NumericConversionTests : NumericConversionTestBase
{
	[Theory]
	[InlineData("GlobalFloatIntegerExact", "1\n1")]
	[InlineData("LocalReturnRuntimeMatrix", "1\n1\n1")]
	[InlineData("OverloadDoubleForInexactFloat", "2")]
	[InlineData("IntegerOverloadBeatsCoercion", "1")]
	[InlineData("CastGlobalRounds", "1\n1")]
	[InlineData("CastFromNativeIntegerGlobal", "1\n1")]
	[InlineData("UnaryPlusGlobal", "1\n1")]
	[InlineData("SignedMinimaNegative", "1\n1\n1")]
	[InlineData("OverflowWrapGlobal", "1\n1")]
	[InlineData("VectorDominanceCalc", "1")]
	public void LosslessIntegerFloatConversions_CompileAndRun(string caseName, string expectedStdout)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expectedStdout, runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A native constant with no selected target is dependent, while an
	/// oversized expression consumes only its own request's budget.
	/// </summary>
	[Fact]
	public void ConstantResultsDistinguishDependentAndResourceLimit()
	{
		var native = new IntegerLiteralExpressionSyntax(default, 1, "nint");
		var dependent = ConstantExpressionEvaluator.Evaluate(native, null, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.IsType<ConstantDependent>(dependent.Value);

		ExpressionSyntax deep = new IntegerLiteralExpressionSyntax(default, 1);
		for (var i = 0; i < 512; i++)
		{
			deep = new UnaryExpressionSyntax(default, "+", deep);
		}

		var exhausted = ConstantExpressionEvaluator.Evaluate(deep, null, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.IsType<ConstantResourceLimit>(exhausted.Value);

		var retry = ConstantExpressionEvaluator.Evaluate(new IntegerLiteralExpressionSyntax(default, 1), null, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(BigInteger.One, Assert.IsType<IntegerConstant>(retry.Value).Value);
	}

	/// <summary>
	/// The dynamic guard boundaries must reflect the representable source
	/// values, including fractional inputs immediately below the signed minimum.
	/// </summary>
	[Theory]
	[InlineData(true, 8, true, -129d, false, 128d)]
	[InlineData(true, 32, true, -2147483648d, true, 2147483648d)]
	[InlineData(false, 32, true, -2147483649d, false, 2147483648d)]
	[InlineData(false, 64, true, -9223372036854775808d, true, 9223372036854775808d)]
	[InlineData(true, 32, false, -1d, false, 4294967296d)]
	[InlineData(false, 64, false, -1d, false, 18446744073709551616d)]
	public void FloatingIntegerGuardUsesSourcePrecision(bool single, int width, bool signed, double lower, bool inclusive, double upper)
	{
		var range = NumericConversionSemantics.GetFloatingIntegerRange(single ? TypeSymbol.Float : TypeSymbol.Double, width, signed);
		Assert.Equal((lower, inclusive, upper), range);
	}

	/// <summary>
	/// Snapshot-local constant operations never inherit cached results across a target
	/// or declaration revision, even when scalar values and operation shapes repeat.
	/// </summary>
	[Fact]
	public void ConstantOperationQueries_DoesNotReuseAcrossTargetOrDeclarationRevision()
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create("i686-pc-linux-gnu", 4));
		var cast = new BoundConstantUnaryOperation(ConstantUnaryOperationKind.ConvertInteger, TypeSymbol.ULong, TypeSymbol.NInt);
		var maximum = new IntegerConstant(TypeSymbol.ULong, new BigInteger(4294967295UL), 64);
		Assert.Equal(new BigInteger(-1), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, context, TestContext.Current.CancellationToken).Value).Value);

		var targetRevision = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		targetRevision.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		Assert.Equal(new BigInteger(4294967295UL), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, targetRevision, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(0L, targetRevision.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Reuses);
		Assert.Equal(1L, targetRevision.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);

		var literal = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, literal, "+", literal);
		var parentBinding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		context.FactsWriter.BinaryExpressions.Add(sum, parentBinding);
		var operand = new IntegerConstant(TypeSymbol.Int, BigInteger.One, 32);
		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(parentBinding, operand, operand, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);

		var declarationRevision = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		var freshLiteral = new IntegerLiteralExpressionSyntax(default, 1);
		var freshSum = new BinaryExpressionSyntax(default, freshLiteral, "+", freshLiteral);
		var freshBinding = BinaryExpressionBinder.Bind(declarationRevision, freshSum, TypeSymbol.Int, TypeSymbol.Int);
		declarationRevision.FactsWriter.BinaryExpressions.Add(freshSum, freshBinding);
		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(freshBinding, operand, operand, declarationRevision, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(0L, declarationRevision.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Reuses);
		Assert.Equal(1L, declarationRevision.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);
	}

	/// <summary>
	/// Enum constant facts recompute when variant values, flags interpretation, or
	/// nonnegative policy changes, while unchanged shapes reuse their stored result.
	/// </summary>
	[Fact]
	public void ConstantInvalidation_OnEnumValuesFlagsShapePolicyRevision()
	{
		var variants = new List<EnumVariantSymbol>
		{
			new("A", 1),
			new("B", 3),
		};
		var enumeration = new EnumTypeSymbol("RevisableEnum", variants, TypeSymbol.Int);
		var context = new BindingContext();
		context.EnumTypes[enumeration.Name] = enumeration;
		var max = new MemberAccessExpressionSyntax(default, new IdentifierExpressionSyntax(default, enumeration.Name), "Max");
		var count = new MemberAccessExpressionSyntax(default, new IdentifierExpressionSyntax(default, enumeration.Name), "Count");
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(max, context, out var initialMax, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(3L, initialMax);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(count, context, out var initialCount, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(2L, initialCount);

		enumeration.IsFlags = true;
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(max, context, out var flaggedMax, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(3L, flaggedMax);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(count, context, out var flaggedCount, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(1L, flaggedCount);

		variants[1] = new EnumVariantSymbol("B", 8);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(max, context, out var revisedMax, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(8L, revisedMax);
		Assert.True(context.SemanticQueries.GetFamilyStatistics("constant.enum.metadata").Computations >= 3);

		var next = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		var fresh = new EnumTypeSymbol("RevisableEnum", [new EnumVariantSymbol("A", 1), new EnumVariantSymbol("B", 8)], TypeSymbol.Int)
		{
			IsFlags = true,
		};
		next.EnumTypes[fresh.Name] = fresh;
		var freshMax = new MemberAccessExpressionSyntax(default, new IdentifierExpressionSyntax(default, fresh.Name), "Max");
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(freshMax, next, out var reusedMax, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(8L, reusedMax);
		Assert.True(next.SemanticQueries.GetFamilyStatistics("constant.enum.metadata").Reuses > 0);
	}

	/// <summary>
	/// Invalid constant division and remainder fail before arithmetic with
	/// deterministic diagnostics for zero divisors and signed minimum overflow.
	/// </summary>
	[Theory]
	[InlineData("/", "zero", "CVL4210")]
	[InlineData("%", "zero", "CVL4210")]
	[InlineData("/", "int", "CVL4211")]
	[InlineData("%", "int", "CVL4211")]
	[InlineData("/", "long", "CVL4211")]
	[InlineData("%", "long", "CVL4211")]
	public void NamedScenario_InvalidConstantDivision_RejectsEachInvalidEdge(string op, string shape, string expectedDiagnostic)
	{
		ExpressionSyntax left;
		ExpressionSyntax right;
		if (shape == "zero")
		{
			left = new IntegerLiteralExpressionSyntax(default, 1);
			right = new IntegerLiteralExpressionSyntax(default, 0);
		}
		else if (shape == "int")
		{
			left = new BinaryExpressionSyntax(
				default,
				new UnaryExpressionSyntax(default, "-", new IntegerLiteralExpressionSyntax(default, 2147483647)),
				"-",
				new IntegerLiteralExpressionSyntax(default, 1));
			right = new UnaryExpressionSyntax(default, "-", new IntegerLiteralExpressionSyntax(default, 1));
		}
		else
		{
			left = new BinaryExpressionSyntax(
				default,
				new UnaryExpressionSyntax(default, "-", new IntegerLiteralExpressionSyntax(default, 9223372036854775807UL, "long")),
				"-",
				new IntegerLiteralExpressionSyntax(default, 1UL, "long"));
			right = new UnaryExpressionSyntax(default, "-", new IntegerLiteralExpressionSyntax(default, 1UL, "long"));
		}

		var expression = new BinaryExpressionSyntax(default, left, op, right);
		var result = ConstantExpressionEvaluator.Evaluate(expression, null, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		var invalid = Assert.IsType<ConstantInvalid>(result.Value);
		Assert.Equal(expectedDiagnostic, invalid.DiagnosticId);
	}

}

