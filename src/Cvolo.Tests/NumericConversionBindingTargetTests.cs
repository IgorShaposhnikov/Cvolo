using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Tests;

// Regression coverage for lossless integer-to-floating implicit coercions and typed
// global initializers. Keep accepted fixtures focused on one conversion rule, and keep
// rejection fixtures checking the diagnostic family that protects the rule.
public sealed class NumericConversionBindingTargetTests : NumericConversionTestBase
{
	/// <summary>
	/// Exercises normalization of an already bound native integer operation independently
	/// of explicit integer cast normalization.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, "nint", 2147483647UL, -2147483648L)]
	[InlineData("x86_64-pc-linux-gnu", 8, "nint", 2147483647UL, 2147483648L)]
	[InlineData("i686-pc-linux-gnu", 4, "nuint", 4294967295UL, 0L)]
	[InlineData("x86_64-pc-linux-gnu", 8, "nuint", 4294967295UL, 4294967296L)]
	public void BoundNativeIntegerArithmeticFollowsBindingTarget(string triple, int pointerBytes, string typeName, ulong magnitude, long expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));

		var nativeType = typeName == "nint" ? TypeSymbol.NInt : TypeSymbol.NUInt;
		var left = new IntegerLiteralExpressionSyntax(default, magnitude, typeName);
		var right = new IntegerLiteralExpressionSyntax(default, 1, typeName);
		var binary = new BinaryExpressionSyntax(default, left, "+", right);
		var conversion = new BinaryOperandConversion(nativeType, nativeType, nativeType, false, BinaryNumericConversionKind.None);
		context.FactsWriter.BinaryExpressions.Add(binary, new ResolvedBinaryExpression(binary, BinaryBindingState.Success, nativeType, nativeType, conversion, conversion, nativeType, nativeType, BuiltinBinaryOperatorKind.IntegerArithmetic, useUnsignedIntegerSemantics: nativeType.Equals(TypeSymbol.NUInt)));

		Assert.True(NumericConversionSemantics.TryEvaluateIntegerConstant(binary, context, out var integer, out var typedSource));
		Assert.Equal(new BigInteger(expected), integer);
		Assert.Equal(nativeType, typedSource);
	}

	/// <summary>
	/// Context-free native probes return an explicit failure or no descriptor,
	/// never a fixed-width value or host width.
	/// </summary>
	[Fact]
	public void ContextFreeNativeProbeReportsUnsupportedWithoutHostWidth()
	{
		var native = new IntegerLiteralExpressionSyntax(default, 1UL, "nint");
		var binary = new BinaryExpressionSyntax(default, native, "+", native);

		Assert.IsType<ConstantDependent>(
			ConstantExpressionEvaluator.Evaluate(native, null, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken).Value);
		var binaryResult = ConstantExpressionEvaluator.Evaluate(binary, null, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken).Value;
		Assert.True(binaryResult is ConstantUnsupported or ConstantDependent, $"Unexpected result {binaryResult.GetType().Name}.");
		Assert.False(NumericConversionSemantics.TryEvaluateIntegerConstant(binary, null, out var value, out var typedSource));
		Assert.Equal(BigInteger.Zero, value);
		Assert.Null(typedSource);
		Assert.Null(BinaryExpressionBinder.BindNumericBuiltin(binary, TypeSymbol.NInt, TypeSymbol.NInt));
		Assert.Null(BinaryExpressionBinder.BindScalarBuiltin(binary, TypeSymbol.NInt));
	}

	/// <summary>
	/// Compatibility projections report the shared evaluator result for each
	/// selected target and never guess a host width for a context-free native
	/// expression.
	/// </summary>
	[Fact]
	public void CompatibilityProjectionsStillUseSharedKernelAndDoNotAcceptNativeHostWidth()
	{
		var cast = new UnaryExpressionSyntax(default, "(nint)", new IntegerLiteralExpressionSyntax(default, 4294967295UL, "ulong"));
		var results = new Dictionary<int, BigInteger>();
		foreach (var (triple, pointerBytes) in new[] { ("i686-pc-linux-gnu", 4), ("x86_64-pc-linux-gnu", 8) })
		{
			var context = new BindingContext();
			context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));
			var shared = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.Evaluate(cast, context, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken).Value);
			Assert.Equal(pointerBytes * 8, shared.Width);
			Assert.True(NumericConversionSemantics.TryEvaluateIntegerConstant(cast, context, out var value, out var typedSource));
			Assert.Equal(shared.Value, value);
			Assert.Equal(shared.Type, typedSource);
			results[pointerBytes] = value;
		}

		Assert.Equal(new BigInteger(-1), results[4]);
		Assert.Equal(new BigInteger(4294967295UL), results[8]);
		Assert.False(NumericConversionSemantics.TryEvaluateIntegerConstant(cast, null, out var contextFreeValue, out var contextFreeType));
		Assert.Equal(BigInteger.Zero, contextFreeValue);
		Assert.Null(contextFreeType);

		var comparisonContext = new BindingContext();
		comparisonContext.ConfigureTarget(TargetContext.Create("i686-pc-linux-gnu", 4));
		var comparison = new BinaryExpressionSyntax(default,
			cast,
			">",
			new IntegerLiteralExpressionSyntax(default, 0UL, "int"));
		var sharedBoolean = Assert.IsType<BooleanConstant>(ConstantExpressionEvaluator.Evaluate(comparison, comparisonContext, IntegerConstantPolicy.GlobalInitializer, TestContext.Current.CancellationToken).Value);
		Assert.True(NumericConversionSemantics.TryGetBooleanConstant(comparison, comparisonContext, out var projectedBoolean));
		Assert.Equal(sharedBoolean.Value, projectedBoolean);

		var floatingExpression = new DoubleLiteralExpressionSyntax(default, 16777217, isFloat: true);
		var sharedFloating = Assert.IsType<FloatingConstant>(ConstantExpressionEvaluator.Evaluate(floatingExpression, comparisonContext, IntegerConstantPolicy.NumericProbe, TestContext.Current.CancellationToken).Value);
		Assert.True(NumericConversionSemantics.TryGetFloatingConstant(floatingExpression, TypeSymbol.Double, comparisonContext, out var projectedFloating));
		Assert.Equal(sharedFloating.Value, projectedFloating);
	}

	/// <summary>
	/// The operation execution boundary consumes selected types and target
	/// facts directly, without a binding context or source name resolution.
	/// </summary>
	[Fact]
	public void SelectedConstantOperationsExecuteWithoutBindingContext()
	{
		var target = TargetContext.Create("i686-pc-linux-gnu", 4);
		var input = new IntegerConstant(TypeSymbol.ULong, new BigInteger(4294967295UL), 64);
		var cast = new BoundConstantUnaryOperation(ConstantUnaryOperationKind.ConvertInteger, TypeSymbol.ULong, TypeSymbol.NInt);
		var native = Assert.IsType<IntegerConstant>(ConstantOperationEvaluator.EvaluateUnary(cast, input, target).Value);
		Assert.Equal(TypeSymbol.NInt, native.Type);
		Assert.Equal(32, native.Width);
		Assert.Equal(new BigInteger(-1), native.Value);
		Assert.IsType<ConstantDependent>(ConstantOperationEvaluator.EvaluateUnary(cast, input, null).Value);
		Assert.IsType<ConstantUnsupported>(ConstantOperationEvaluator.EvaluateUnary(cast, new BooleanConstant(true), target).Value);

		var negate = new BoundConstantUnaryOperation(ConstantUnaryOperationKind.Negate, TypeSymbol.NInt, TypeSymbol.NInt);
		var positive = Assert.IsType<IntegerConstant>(ConstantOperationEvaluator.EvaluateUnary(negate, native, target).Value);
		Assert.Equal(BigInteger.One, positive.Value);

		var left = new IntegerLiteralExpressionSyntax(default, 2147483647);
		var right = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, left, "+", right);
		var binding = BinaryExpressionBinder.BindScalarBuiltin(sum, TypeSymbol.Int)!;
		var maximum = new IntegerConstant(TypeSymbol.Int, new BigInteger(int.MaxValue), 32);
		var one = new IntegerConstant(TypeSymbol.Int, BigInteger.One, 32);
		var wrapped = Assert.IsType<IntegerConstant>(ConstantOperationEvaluator.EvaluateBinary(binding, maximum, one, target).Value);
		Assert.Equal(TypeSymbol.Int, wrapped.Type);
		Assert.Equal(new BigInteger(int.MinValue), wrapped.Value);
		Assert.IsType<ConstantUnsupported>(ConstantOperationEvaluator.EvaluateBinary(binding, new BooleanConstant(true), one, target).Value);
	}

	/// <summary>
	/// A bound tree contains selected target-width values and must not be
	/// executed in another semantic revision, even when its syntax is equal.
	/// </summary>
	[Fact]
	public void BoundConstantRequestCannotCrossBindingContexts()
	{
		var first = new BindingContext();
		first.ConfigureTarget(TargetContext.Create("i686-pc-linux-gnu", 4));
		var literal = new IntegerLiteralExpressionSyntax(default, 4294967295UL, "ulong");
		var cast = new UnaryExpressionSyntax(default, "(nint)", literal);
		var request = ConstantExpressionEvaluator.BindConstant(cast, first, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);

		Assert.Equal(new BigInteger(-1), Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateBoundConstant(request, first, cancellation: TestContext.Current.CancellationToken).Value).Value);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		next.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		Assert.Throws<InvalidOperationException>(() => ConstantExpressionEvaluator.EvaluateBoundConstant(request, next, cancellation: TestContext.Current.CancellationToken));

		var rebound = ConstantExpressionEvaluator.BindConstant(cast, next, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(4294967295UL), Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateBoundConstant(rebound, next, cancellation: TestContext.Current.CancellationToken).Value).Value);
	}

	/// <summary>
	/// The destination cannot change the source precision of a literal or
	/// intermediate binary32 operation.
	/// </summary>
	[Fact]
	public void FloatingSourcePrecisionSurvivesWidening()
	{
		var literal = new DoubleLiteralExpressionSyntax(default, 16777217, isFloat: true);
		Assert.True(NumericConversionSemantics.TryGetFloatingConstant(literal, TypeSymbol.Double, null, out var widened));
		Assert.Equal(16777216d, widened);

		var left = new DoubleLiteralExpressionSyntax(default, 16777216, isFloat: true);
		var one = new DoubleLiteralExpressionSyntax(default, 1, isFloat: true);
		var sum = new BinaryExpressionSyntax(default, left, "+", one);
		var difference = new BinaryExpressionSyntax(default, sum, "-", left);

		Assert.True(NumericConversionSemantics.TryGetFloatingConstant(difference, TypeSymbol.Double, null, out var result));
		Assert.Equal(0d, result);
	}

	/// <summary>
	/// Static global encoding must use source precision and direct rounding,
	/// independently of the selected optimization level.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FloatingGlobalsUseSourcePrecision(string optimization)
	{
		const string caseName = "FloatingSourcePrecisionGlobal";
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Checks actual runtime outcomes against an independent expected exit
	/// status, not only parity between optimization levels.
	/// </summary>
	[Theory]
	[InlineData("FloatingToIntegerRuntimeValid", "-O0", false)]
	[InlineData("FloatingToIntegerRuntimeValid", "-O3", false)]
	[InlineData("FloatingToIntegerRuntimeOverflow", "-O0", true)]
	[InlineData("FloatingToIntegerRuntimeOverflow", "-O3", true)]
	[InlineData("FloatingToIntegerRuntimeNaN", "-O0", true)]
	[InlineData("FloatingToIntegerRuntimeNaN", "-O3", true)]
	[InlineData("FloatingToIntegerRuntimeUnsignedReject", "-O0", true)]
	[InlineData("FloatingToIntegerRuntimeUnsignedReject", "-O3", true)]
	[InlineData("FloatingToIntegerGlobalValid", "-O0", false)]
	[InlineData("FloatingToIntegerGlobalValid", "-O3", false)]
	public void FloatingToIntegerConversionRuntime(string caseName, string optimization, bool traps)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, Category);
		if (traps)
			Assert.NotEqual(0, runCode);
		else
			Assert.Equal(0, runCode);
	}

	/// <summary>
	/// A binary32 literal rounds at its source precision before widening to the
	/// default destination binary64 value.
	/// </summary>
	[Fact]
	public void NamedScenario_FloatingLiteralSourcePrecision()
	{
		var literal = new DoubleLiteralExpressionSyntax(default, 16777217, isFloat: true);
		var parameter = new Cvolo.Core.AST.Declarations.ParameterSyntax(default, "double", "value", defaultValue: literal);
		var bound = Cvolo.Analysis.Constants.DefaultArgumentBinder.Bind(parameter, TypeSymbol.Double, new BindingContext(), cancellation: TestContext.Current.CancellationToken);
		Assert.NotNull(bound);
		Assert.Equal(Cvolo.Analysis.Symbols.BoundDefaultArgumentKind.Floating, bound.Kind);
		Assert.Equal("double", bound.TypeName);
		Assert.Equal("16777216", bound.Value);
		Assert.Equal("4170000000000000", bound.FloatingBits);
		Assert.Equal("16777216", bound.DisplayText);
	}

}

