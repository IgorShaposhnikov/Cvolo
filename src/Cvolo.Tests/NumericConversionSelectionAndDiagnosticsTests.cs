using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Tests;

// Regression coverage for lossless integer-to-floating implicit coercions and typed
// global initializers. Keep accepted fixtures focused on one conversion rule, and keep
// rejection fixtures checking the diagnostic family that protects the rule.
public sealed class NumericConversionSelectionAndDiagnosticsTests : NumericConversionTestBase
{
	/// <summary>
	/// Required constant probes use selected operation width and signedness before
	/// any destination conversion, including invalid signed division and remainder.
	/// </summary>
	[Theory]
	[InlineData(2147483647UL, "int", "+", 1UL, "int", "-2147483648")]
	[InlineData(18446744073709551615UL, "ulong", "/", 2UL, "ulong", "9223372036854775807")]
	[InlineData(18446744073709551615UL, "ulong", "%", 2UL, "ulong", "1")]
	[InlineData(1UL, "int", "/", 0UL, "int", null)]
	[InlineData(2147483648UL, "int", "/", 4294967295UL, "int", null)]
	[InlineData(2147483648UL, "int", "%", 4294967295UL, "int", null)]
	public void BoundIntegerArithmeticUsesSelectedWidth(ulong leftMagnitude, string leftSuffix, string op, ulong rightMagnitude, string rightSuffix, string? expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));

		var type = leftSuffix == "ulong" ? TypeSymbol.ULong : TypeSymbol.Int;
		var left = new IntegerLiteralExpressionSyntax(default, leftMagnitude, leftSuffix);
		var right = new IntegerLiteralExpressionSyntax(default, rightMagnitude, rightSuffix);
		var binary = new BinaryExpressionSyntax(default, left, op, right);
		var conversion = new BinaryOperandConversion(type, type, type, false, BinaryNumericConversionKind.None);
		context.FactsWriter.BinaryExpressions.Add(binary, new ResolvedBinaryExpression(binary, BinaryBindingState.Success, type, type, conversion, conversion, type, type, BuiltinBinaryOperatorKind.IntegerArithmetic, useUnsignedIntegerSemantics: type.Equals(TypeSymbol.ULong)));

		var success = NumericConversionSemantics.TryEvaluateIntegerConstant(binary, context, out var value, out var source);
		if (expected is null)
		{
			Assert.False(success);
			return;
		}

		Assert.True(success);
		Assert.Equal(BigInteger.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), value);
		Assert.Equal(type, source);
	}

	/// <summary>
	/// Selected operation requests reuse exact scalar facts in one snapshot.
	/// A different operand or a new revision cannot inherit a stale result.
	/// </summary>
	[Fact]
	public void SelectedConstantOperationQueriesTrackInputsAndPublication()
	{
		var context = new BindingContext();
		var cast = new BoundConstantUnaryOperation(ConstantUnaryOperationKind.ConvertInteger, TypeSymbol.ULong, TypeSymbol.NInt);
		context.ConfigureTarget(TargetContext.Create("i686-pc-linux-gnu", 4));
		var maximum = new IntegerConstant(TypeSymbol.ULong, new BigInteger(4294967295UL), 64);
		var one = new IntegerConstant(TypeSymbol.ULong, BigInteger.One, 64);

		Assert.Equal(new BigInteger(-1), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(new BigInteger(-1), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Hits);
		Assert.Equal(BigInteger.One, Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, one, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(2L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);

		var next = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		next.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		Assert.Equal(new BigInteger(4294967295UL), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, next, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(0L, next.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Reuses);

		var literal = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, literal, "+", literal);
		var binding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		var operand = new IntegerConstant(TypeSymbol.Int, BigInteger.One, 32);
		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(binding, operand, operand, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(0L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);

		context.FactsWriter.BinaryExpressions.Add(sum, binding);
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		Assert.Throws<OperationCanceledException>(() => ConstantOperationQueries.EvaluateBinary(binding, operand, operand, context, cancellation.Token));
		Assert.Equal(0L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);

		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(binding, operand, operand, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(binding, operand, operand, context, TestContext.Current.CancellationToken).Value).Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Hits);
		GC.KeepAlive(context);
	}

	/// <summary>
	/// An invalid left operation remains the result when a later operand
	/// is nonconstant; binding the tree does not replace evaluation order.
	/// </summary>
	[Fact]
	public void BoundConstantRetainsEarlierOperandFailure()
	{
		var context = new BindingContext();
		var one = new IntegerLiteralExpressionSyntax(default, 1);
		var zero = new IntegerLiteralExpressionSyntax(default, 0);
		var division = new BinaryExpressionSyntax(default, one, "/", zero);
		var runtime = new IdentifierExpressionSyntax(default, "runtime");
		var expression = new BinaryExpressionSyntax(default, division, "+", runtime);

		var bound = ConstantExpressionEvaluator.BindConstant(expression, context, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		var result = Assert.IsType<ConstantInvalid>(ConstantExpressionEvaluator.EvaluateBoundConstant(bound, context, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(DiagnosticIds.DivisionByZeroConstant, result.DiagnosticId);
	}

	/// <summary>
	/// A float conversion preserves the sign bit of zero through widening.
	/// </summary>
	[Fact]
	public void FloatingNegativeZeroRetainsItsBits()
	{
		var zero = new DoubleLiteralExpressionSyntax(default, 0, isFloat: true);
		var negative = new UnaryExpressionSyntax(default, "-", zero);

		Assert.True(NumericConversionSemantics.TryGetFloatingConstant(negative, TypeSymbol.Double, null, out var value));
		Assert.Equal(long.MinValue, BitConverter.DoubleToInt64Bits(value));

		var one = new DoubleLiteralExpressionSyntax(default, 1, isFloat: true);
		var quotient = new BinaryExpressionSyntax(default, one, "/", negative);
		Assert.True(NumericConversionSemantics.TryGetFloatingConstant(quotient, TypeSymbol.Double, null, out var infinity));
		Assert.Equal(double.NegativeInfinity, infinity);
	}

	/// <summary>
	/// Invalid arithmetic propagates through enclosing operations without
	/// becoming an unsupported expression or a fabricated zero.
	/// </summary>
	[Theory]
	[InlineData("/", DiagnosticIds.DivisionByZeroConstant)]
	[InlineData("%", DiagnosticIds.DivisionByZeroConstant)]
	public void InvalidConstantRetainsDiagnostic(string op, string diagnostic)
	{
		var one = new IntegerLiteralExpressionSyntax(default, 1);
		var zero = new IntegerLiteralExpressionSyntax(default, 0);
		var inner = new BinaryExpressionSyntax(default, one, op, zero);
		var outer = new BinaryExpressionSyntax(default, inner, "+", one);

		var result = ConstantExpressionEvaluator.Evaluate(outer, null, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		var invalid = Assert.IsType<ConstantInvalid>(result.Value);
		Assert.Equal(diagnostic, invalid.DiagnosticId);
	}

	/// <summary>
	/// Dynamic floating conversion emits an ordered range check and the
	/// canonical trap before its potentially invalid LLVM instruction.
	/// </summary>
	[Fact]
	public void FloatingToIntegerRuntimeGuardIsEmitted()
	{
		var fileName = $"{Category}/FloatingToIntegerRuntimeOverflow.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		Assert.Contains("fcmp ogt", stdout);
		Assert.Contains("fcmp olt", stdout);
		Assert.Contains("llvm.trap", stdout);
		Assert.Contains("fptosi", stdout);
	}

	/// <summary>
	/// Ordered comparisons consume rounded source operands; mixed integer
	/// comparisons interpret the converted bit pattern with the bound predicate.
	/// </summary>
	[Fact]
	public void TypedComparisonsUseBoundValues()
	{
		var context = new BindingContext();
		var single = new DoubleLiteralExpressionSyntax(default, 16777217, isFloat: true);
		var rounded = new DoubleLiteralExpressionSyntax(default, 16777216);
		var equal = new BinaryExpressionSyntax(default, single, "==", rounded);
		Assert.True(NumericConversionSemantics.TryGetBooleanConstant(equal, context, out var floatEqual));
		Assert.True(floatEqual);

		var nan = new DoubleLiteralExpressionSyntax(default, double.NaN);
		var unequal = new BinaryExpressionSyntax(default, nan, "!=", rounded);
		Assert.True(NumericConversionSemantics.TryGetBooleanConstant(unequal, context, out var nanUnequal));
		Assert.False(nanUnequal);

		var maximum = new IntegerLiteralExpressionSyntax(default, ulong.MaxValue, "ulong");
		var one = new IntegerLiteralExpressionSyntax(default, 1, "ulong");
		var greater = new BinaryExpressionSyntax(default, maximum, ">", one);
		Assert.True(NumericConversionSemantics.TryGetBooleanConstant(greater, context, out var unsignedGreater));
		Assert.True(unsignedGreater);
	}

	/// <summary>
	/// Independent expected global comparison results at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TypedGlobalComparisons(string optimization)
	{
		const string caseName = "TypedGlobalComparisons";
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Right shifts use the signedness of the shifted operand, not the
	/// signedness of the count. Explicit logical shift remains logical.
	/// </summary>
	[Theory]
	[InlineData("uint", 2147483648UL, ">>", 1073741824L)]
	[InlineData("int", 2147483648UL, ">>", -1073741824L)]
	[InlineData("int", 2147483648UL, ">>>", 1073741824L)]
	public void ConstantRightShiftUsesOperandSignedness(string typeName, ulong magnitude, string operation, long expected)
	{
		var context = new BindingContext();
		var literal = new IntegerLiteralExpressionSyntax(default, magnitude, "uint");
		var left = new UnaryExpressionSyntax(default, $"({typeName})", literal);
		var count = new IntegerLiteralExpressionSyntax(default, 1UL);
		var expression = new BinaryExpressionSyntax(default, left, operation, count);

		var result = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.EdgeOperand, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(expected), Assert.IsType<IntegerConstant>(result.Value).Value);
	}

	/// <summary>
	/// Native-width constant comparisons and type selection follow the selected
	/// target rather than a host width, matching the binder's canonical common type.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, "nint", "nuint", "int")]
	[InlineData("x86_64-pc-linux-gnu", 8, "nint", "nuint", "nuint")]
	public void MixedNativeConstantComparisonMatchesRuntime(string triple, int pointerBytes, string nativeMixed, string unsignedNativeMixed, string intUnsignedNative)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));
		var signedFive = new UnaryExpressionSyntax(default, "-",
			new IntegerLiteralExpressionSyntax(default, 5UL, "nint"));
		var oneUnsigned = new IntegerLiteralExpressionSyntax(default, 1, "uint");
		var less = new BinaryExpressionSyntax(default, signedFive, "<", oneUnsigned);
		Assert.True(Assert.IsType<BooleanConstant>(
			ConstantExpressionEvaluator.Evaluate(less, context, IntegerConstantPolicy.GlobalInitializer, cancellation: TestContext.Current.CancellationToken).Value).Value);

		var largeUnsigned = new IntegerLiteralExpressionSyntax(default, 4000000000UL, "uint");
		var nativeNegativeOne = new UnaryExpressionSyntax(default, "-",
			new IntegerLiteralExpressionSyntax(default, 1UL, "nint"));
		var greater = new BinaryExpressionSyntax(default, largeUnsigned, ">", nativeNegativeOne);
		var expected = pointerBytes == 8;
		Assert.Equal(expected, Assert.IsType<BooleanConstant>(
			ConstantExpressionEvaluator.Evaluate(greater, context, IntegerConstantPolicy.GlobalInitializer, cancellation: TestContext.Current.CancellationToken).Value).Value);

		var intUnsigned = new BinaryExpressionSyntax(default, new IntegerLiteralExpressionSyntax(default, 1), "+", new IntegerLiteralExpressionSyntax(default, 1UL, "uint"));
		var unsignedInt = new BinaryExpressionSyntax(default, new IntegerLiteralExpressionSyntax(default, 1UL, "uint"), "+", new IntegerLiteralExpressionSyntax(default, 1));
		var nativeUnsigned = new BinaryExpressionSyntax(default, new UnaryExpressionSyntax(default, "(nint)", new IntegerLiteralExpressionSyntax(default, 1)), "+", new IntegerLiteralExpressionSyntax(default, 1UL, "uint"));
		var unsignedNative = new BinaryExpressionSyntax(default, new UnaryExpressionSyntax(default, "(nuint)", new IntegerLiteralExpressionSyntax(default, 1)), "+", new IntegerLiteralExpressionSyntax(default, 1UL, "uint"));
		Assert.Equal("int", BinaryExpressionBinder.Bind(context, intUnsigned, TypeSymbol.Int, TypeSymbol.UInt).OperationType!.Name);
		Assert.Equal("uint", BinaryExpressionBinder.Bind(context, unsignedInt, TypeSymbol.UInt, TypeSymbol.Int).OperationType!.Name);
		Assert.Equal(nativeMixed, BinaryExpressionBinder.Bind(context, nativeUnsigned, TypeSymbol.NInt, TypeSymbol.UInt).OperationType!.Name);
		Assert.Equal(unsignedNativeMixed, BinaryExpressionBinder.Bind(context, unsignedNative, TypeSymbol.NUInt, TypeSymbol.UInt).OperationType!.Name);
		var mixedNativeInt = new BinaryExpressionSyntax(default, new IntegerLiteralExpressionSyntax(default, 1), "+",
			new UnaryExpressionSyntax(default, "(nuint)", new IntegerLiteralExpressionSyntax(default, 1)));
		Assert.Equal(intUnsignedNative, BinaryExpressionBinder.Bind(context, mixedNativeInt, TypeSymbol.Int, TypeSymbol.NUInt).OperationType!.Name);
	}

	/// <summary>
	/// Evaluation budget exhaustion is an explicit resource outcome and a later
	/// independent evaluation succeeds without retaining partial state.
	/// </summary>
	[Fact]
	public void NamedScenario_ResourceExhaustionRemainsExplicitAndRetryWorks()
	{
		var deep = DeepUnary(512);
		var exhausted = ConstantExpressionEvaluator.Evaluate(deep, null, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken);
		Assert.IsType<ConstantResourceLimit>(exhausted.Value);

		var retry = ConstantExpressionEvaluator.Evaluate(new IntegerLiteralExpressionSyntax(default, 7), null, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(7), Assert.IsType<IntegerConstant>(retry.Value).Value);
	}

}

