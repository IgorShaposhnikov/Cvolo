using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Packaging;

namespace Cvolo.Tests;

// Regression coverage for lossless integer-to-floating implicit coercions and typed
// global initializers. Keep accepted fixtures focused on one conversion rule, and keep
// rejection fixtures checking the diagnostic family that protects the rule.
public sealed class NumericConversionConstantValidationTests : NumericConversionTestBase
{
	[Theory]
	[InlineData("InexactFloatConstantReject", "CVL4020")]
	[InlineData("IntToFloatRuntimeReject", "CVL4065")]
	[InlineData("DoubleLiteralToFloatStillReject", "CVL1900")]
	[InlineData("AmbiguousFloatDoubleExact", "CVL1303")]
	[InlineData("AmbiguousShortFloatDouble", "CVL1303")]
	[InlineData("SignedMinimaPositiveBare", "CVL1902")]
	[InlineData("SignedMinimaNegatedPlus", "CVL1902")]
	[InlineData("CastNativeIntegerGlobalReject", "CVL4020")]
	[InlineData("NativeArithmeticGlobalReject", "CVL4020")]
	[InlineData("OverflowWrapInexactFloatReject", "CVL4020")]
	public void InvalidIntegerFloatConversions_AreRejected(string caseName, string expectedDiagnostic)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		Assert.NotEqual(0, exitCode);
		Assert.Contains(expectedDiagnostic, stderr);
	}

	/// <summary>
	/// Cancellation is external to the semantic union and must not be
	/// translated into an invalid constant.
	/// </summary>
	[Fact]
	public void ConstantCancellationRemainsExternal()
	{
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		var expression = new IntegerLiteralExpressionSyntax(default, 1);

		Assert.Throws<OperationCanceledException>(() =>
			ConstantExpressionEvaluator.Evaluate(expression, null, IntegerConstantPolicy.NumericProbe, cancellation.Token));
	}

	/// <summary>
	/// Required constant failures are diagnosed before emission; the global
	/// zero-divisor diagnostic keeps its existing identity.
	/// </summary>
	[Theory]
	[InlineData("FloatingToIntegerConstantReject", "CVL4229")]
	[InlineData("FloatingToIntegerGlobalReject", "CVL4229")]
	[InlineData("IntegerWrappedGlobalDivisorReject", "CVL2404")]
	[InlineData("IntegerGlobalMinRemainderReject", "CVL4211")]
	public void InvalidRequiredNumericConstantsAreRejected(string caseName, string diagnostic)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnostic, stderr);
	}

	/// <summary>
	/// Mixed native and fixed-width operations choose their common type using
	/// the compilation target. The existing left-operand tie rule is retained.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, "long")]
	[InlineData("x86_64-pc-linux-gnu", 8, "nint")]
	public void MixedNativePromotionUsesTargetWidth(string triple, int pointerBytes, string expectedType)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));

		var magnitude = new IntegerLiteralExpressionSyntax(default, 2147483647UL);
		var native = new UnaryExpressionSyntax(default, "(nint)", magnitude);
		var one = new IntegerLiteralExpressionSyntax(default, 1UL, "long");
		var expression = new BinaryExpressionSyntax(default, native, "+", one);

		var binding = BinaryExpressionBinder.Bind(context, expression, TypeSymbol.NInt, TypeSymbol.Long);
		Assert.True(binding.IsSuccess);
		Assert.Equal(expectedType, binding.OperationType!.Name);
		Assert.True(NumericConversionSemantics.TryEvaluateIntegerConstant(expression, context, out var value, out var type));
		Assert.Equal(expectedType, type!.Name);
		Assert.Equal(new BigInteger(2147483648L), value);
	}

	/// <summary>
	/// Local snapshot reuse is keyed by canonical scalar values and type identity, so
	/// abrupt equal operands hit while a value or type mismatch computes separately.
	/// </summary>
	[Fact]
	public void ConstantOperationQueries_CanonicalReuseOnlyWhenValueAndTypeIdentityMatch()
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		var cast = new BoundConstantUnaryOperation(ConstantUnaryOperationKind.ConvertInteger, TypeSymbol.ULong, TypeSymbol.NInt);
		var first = new IntegerConstant(TypeSymbol.ULong, BigInteger.One, 64);
		var sameValue = new IntegerConstant(TypeSymbol.ULong, BigInteger.One, 64);
		var otherValue = new IntegerConstant(TypeSymbol.ULong, new BigInteger(2), 64);
		var otherType = new IntegerConstant(TypeSymbol.Long, BigInteger.One, 64);

		Assert.Equal(BigInteger.One, Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, first, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(BigInteger.One, Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, sameValue, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Hits);

		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, otherValue, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.IsType<ConstantUnsupported>(ConstantOperationQueries.EvaluateUnary(cast, otherType, context, TestContext.Current.CancellationToken).Value);
		Assert.Equal(3L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);
	}

	/// <summary>
	/// Consumer entry points propagate external cancellation instead of converting it,
	/// and resource exhaustion remains an explicit failure rather than a zero value.
	/// </summary>
	[Fact]
	public void ConstantConsumerEntryPointsPreserveCancellationAndResourceLimits()
	{
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		var context = new BindingContext();
		var literal = new IntegerLiteralExpressionSyntax(default, 1);
		var parameter = new ParameterSyntax(default, "int", "value", defaultValue: literal);
		Assert.Throws<OperationCanceledException>(() => DefaultArgumentBinder.Bind(parameter, TypeSymbol.Int, context, cancellation.Token));
		Assert.Throws<OperationCanceledException>(() => ConstantExpressionEvaluator.EvaluateDefaultArgument(literal, TypeSymbol.Int, context, cancellation.Token));
		Assert.Throws<OperationCanceledException>(() => ConstantExpressionEvaluator.EvaluateEnumInitializer(literal, TypeSymbol.Int, _ => null, cancellation.Token));
		Assert.Throws<OperationCanceledException>(() => ConstantExpressionEvaluator.EvaluateLayout(new SizeofExpressionSyntax(default, "int"), context, TypeSymbol.Int, cancellation.Token));
		Assert.Throws<OperationCanceledException>(() => context.TryEvaluateArrayExtent("int[]", "not-a-number", null, cancellation.Token));
		Assert.Throws<OperationCanceledException>(() => new StaticInitializerPlanner(context, cancellation.Token).Build(TypeSymbol.Int, literal));
		Assert.Throws<OperationCanceledException>(() => new PackageApiMetadata().CreateCompilationUnits("P", "1.0.0", cancellation: cancellation.Token));

		Assert.Null(context.TryEvaluateArrayExtent("int[]", "not-a-number", null, cancellation: TestContext.Current.CancellationToken));
		Assert.Equal(4L, context.TryEvaluateArrayExtent("int[4]", "4", null, cancellation: TestContext.Current.CancellationToken));

		var deep = DeepUnary(512);
		Assert.Null(DefaultArgumentBinder.Bind(
			new ParameterSyntax(default, "int", "value", defaultValue: deep), TypeSymbol.Int, context, cancellation: TestContext.Current.CancellationToken));
		Assert.Null(new StaticInitializerPlanner(context).Build(TypeSymbol.Int, deep));

		var budgetSnapshot = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(1, 100));
		var budgetContext = new BindingContext(budgetSnapshot);
		var exhaustedLayout = ConstantExpressionEvaluator.EvaluateLayout(
			new SizeofExpressionSyntax(default, "int"), budgetContext, TypeSymbol.Int, cancellation: TestContext.Current.CancellationToken);
		Assert.IsType<ConstantResourceLimit>(exhaustedLayout.Value);
	}

	/// <summary>
	/// Edge-operand constant shifts reject counts outside the selected width, and
	/// floating-to-integer constants reject nonfinite and out-of-range operands.
	/// </summary>
	[Fact]
	public void NamedScenario_InvalidShiftCountsAndFloatConversions_AreInvalid()
	{
		foreach (var op in new[] { "<<", ">>" })
		{
			foreach (var count in new[] { 32, -1 })
			{
				ExpressionSyntax countExpression = count < 0
					? new UnaryExpressionSyntax(default, "-", new IntegerLiteralExpressionSyntax(default, 1))
					: new IntegerLiteralExpressionSyntax(default, (ulong)count);
				var shift = new BinaryExpressionSyntax(default, new IntegerLiteralExpressionSyntax(default, 1), op, countExpression);
				var shiftResult = ConstantExpressionEvaluator.Evaluate(shift, null, IntegerConstantPolicy.EdgeOperand, TestContext.Current.CancellationToken);
				var shiftInvalid = Assert.IsType<ConstantInvalid>(shiftResult.Value);
				Assert.Equal(DiagnosticIds.InvalidShiftCountConstant, shiftInvalid.DiagnosticId);
			}
		}

		foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 2147483648.0, -2147483649.0 })
		{
			var cast = new UnaryExpressionSyntax(
				default,
				"(int)",
				new DoubleLiteralExpressionSyntax(default, value));
			var conversionResult = ConstantExpressionEvaluator.Evaluate(cast, new BindingContext(), IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken);
			var conversionInvalid = Assert.IsType<ConstantInvalid>(conversionResult.Value);
			Assert.Equal(DiagnosticIds.FloatingToIntegerConstantOutOfRange, conversionInvalid.DiagnosticId);
		}
	}

	/// <summary>
	/// Native constant values and layout widths follow each binding target and
	/// recompute after a target change without reusing the prior target's value.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, 0UL, -1L, 4)]
	[InlineData("x86_64-pc-linux-gnu", 8, 4294967296UL, 4294967295L, 8)]
	public void NamedScenario_NativeSizedConstant_FollowsTargetWidth(
		string triple,
		int pointerBytes,
		ulong expectedUnsigned,
		long expectedSigned,
		long expectedLayout)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));

		var unsignedCast = new UnaryExpressionSyntax(
			default,
			"(nuint)",
			new IntegerLiteralExpressionSyntax(default, 4294967296UL, "ulong"));
		var unsignedResult = Assert.IsType<IntegerConstant>(
			ConstantExpressionEvaluator.Evaluate(unsignedCast, context, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken).Value);
		Assert.Equal(new BigInteger(expectedUnsigned), unsignedResult.Value);
		Assert.Equal(pointerBytes * 8, unsignedResult.Width);

		var signedCast = new UnaryExpressionSyntax(
			default,
			"(nint)",
			new IntegerLiteralExpressionSyntax(default, 4294967295UL, "ulong"));
		var signedResult = Assert.IsType<IntegerConstant>(
			ConstantExpressionEvaluator.Evaluate(signedCast, context, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken).Value);
		Assert.Equal(new BigInteger(expectedSigned), signedResult.Value);
		Assert.Equal(pointerBytes * 8, signedResult.Width);

		var layoutResult = Assert.IsType<IntegerConstant>(
			ConstantExpressionEvaluator.EvaluateLayout(new SizeofExpressionSyntax(default, "nuint"), context, TypeSymbol.NUInt, TestContext.Current.CancellationToken).Value);
		Assert.Equal(new BigInteger(expectedLayout), layoutResult.Value);
		Assert.Equal(TypeSymbol.NUInt.Identity, layoutResult.Type.Identity);

		var otherTriple = pointerBytes == 4 ? "x86_64-pc-linux-gnu" : "i686-pc-linux-gnu";
		var otherBytes = pointerBytes == 4 ? 8 : 4;
		var otherContext = new BindingContext();
		otherContext.ConfigureTarget(TargetContext.Create(otherTriple, otherBytes));
		var otherResult = Assert.IsType<IntegerConstant>(
			ConstantExpressionEvaluator.Evaluate(unsignedCast, otherContext, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken).Value);
		Assert.Equal(new BigInteger(pointerBytes == 4 ? 4294967296UL : 0UL), otherResult.Value);
		Assert.Equal(otherBytes * 8, otherResult.Width);
	}

}

