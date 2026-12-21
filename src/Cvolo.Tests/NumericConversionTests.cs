using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Packaging;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

// Regression coverage for lossless integer-to-floating implicit coercions and typed
// global initializers. Keep accepted fixtures focused on one conversion rule, and keep
// rejection fixtures checking the diagnostic family that protects the rule.
public sealed class NumericConversionTests : CompilerTestBase
{
	private const string Category = "NumericConversions";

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
	/// Native integer casts must wrap at the binding target width before explicit
	/// floating conversion, without changing implicit conversion eligibility.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, "nint", 4294967295UL, -1L)]
	[InlineData("x86_64-pc-linux-gnu", 8, "nint", 4294967295UL, 4294967295L)]
	[InlineData("i686-pc-linux-gnu", 4, "nuint", 4294967296UL, 0L)]
	[InlineData("x86_64-pc-linux-gnu", 8, "nuint", 4294967296UL, 4294967296L)]
	public void NativeIntegerConstantCastsFollowBindingTarget(string triple, int pointerBytes, string typeName, ulong magnitude, long expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));

		var literal = new IntegerLiteralExpressionSyntax(default, magnitude, "ulong");
		var cast = new UnaryExpressionSyntax(default, $"({typeName})", literal);
		var nativeType = typeName == "nint" ? TypeSymbol.NInt : TypeSymbol.NUInt;

		Assert.True(NumericConversionSemantics.TryEvaluateIntegerConstant(cast, context, out var integer, out var typedSource));
		Assert.Equal(new BigInteger(expected), integer);
		Assert.Equal(nativeType, typedSource);
		Assert.False(NumericConversionSemantics.IsImplicitConversionAllowed(TypeSymbol.Double, nativeType, cast, context));

		var floatingCast = new UnaryExpressionSyntax(default, "(double)", cast);
		Assert.True(NumericConversionSemantics.TryGetFloatingConstant(floatingCast, TypeSymbol.Double, context, out var floating));
		Assert.Equal((double)expected, floating);
	}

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
		context.ResolvedBinaryExpressions.Add(binary, new ResolvedBinaryExpression(binary, BinaryBindingState.Success, nativeType, nativeType, conversion, conversion, nativeType, nativeType, BuiltinBinaryOperatorKind.IntegerArithmetic, useUnsignedIntegerSemantics: nativeType.Equals(TypeSymbol.NUInt)));

		Assert.True(NumericConversionSemantics.TryEvaluateIntegerConstant(binary, context, out var integer, out var typedSource));
		Assert.Equal(new BigInteger(expected), integer);
		Assert.Equal(nativeType, typedSource);
	}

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
		context.ResolvedBinaryExpressions.Add(binary, new ResolvedBinaryExpression(binary, BinaryBindingState.Success, type, type, conversion, conversion, type, type, BuiltinBinaryOperatorKind.IntegerArithmetic, useUnsignedIntegerSemantics: type.Equals(TypeSymbol.ULong)));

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
	/// A context-free fixed-width probe uses the same operation selection and
	/// arithmetic as a declaration-bound probe.
	/// </summary>
	[Theory]
	[InlineData("+", 2147483647UL, 1UL, -2147483648L)]
	[InlineData("-", 0UL, 1UL, -1L)]
	[InlineData("*", 1073741824UL, 4UL, 0L)]
	public void ContextFreeIntegerProbeUsesFixedWidth(string op, ulong leftMagnitude, ulong rightMagnitude, long expected)
	{
		var left = new IntegerLiteralExpressionSyntax(default, leftMagnitude, null);
		var right = new IntegerLiteralExpressionSyntax(default, rightMagnitude, null);
		var binary = new BinaryExpressionSyntax(default, left, op, right);

		Assert.True(NumericConversionSemantics.TryEvaluateIntegerConstant(binary, null, out var value, out var type));
		Assert.Equal(new BigInteger(expected), value);
		Assert.Equal(TypeSymbol.Int, type);
	}

	/// <summary>
	/// Native comparisons use the selected target width and signedness; the
	/// same cast compares differently on 32-bit and 64-bit targets.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, "nint", 4294967295UL, false)]
	[InlineData("x86_64-pc-linux-gnu", 8, "nint", 4294967295UL, true)]
	[InlineData("i686-pc-linux-gnu", 4, "nuint", 4294967295UL, true)]
	[InlineData("x86_64-pc-linux-gnu", 8, "nuint", 4294967295UL, true)]
	public void NativeIntegerComparisonsFollowBindingTarget(string triple, int pointerBytes, string typeName, ulong magnitude, bool expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));
		var cast = new UnaryExpressionSyntax(default,
			$"({typeName})",
			new IntegerLiteralExpressionSyntax(default, magnitude, "ulong"));
		var comparison = new BinaryExpressionSyntax(default,
			cast,
			">",
			new IntegerLiteralExpressionSyntax(default, 0UL, "int"));

		Assert.True(NumericConversionSemantics.TryGetBooleanConstant(comparison, context, out var actual));
		Assert.Equal(expected, actual);
	}

	/// <summary>
	/// Native shift edge classification reads the target width rather than a
	/// context-free 64-bit assumption.
	/// </summary>
	[Theory]
	[InlineData("i686-pc-linux-gnu", 4, IntegerEdgeConstantFailure.InvalidShiftCount)]
	[InlineData("x86_64-pc-linux-gnu", 8, IntegerEdgeConstantFailure.None)]
	public void NativeIntegerShiftEdgeClassificationFollowsBindingTarget(string triple, int pointerBytes, IntegerEdgeConstantFailure expected)
	{
		var context = new BindingContext();
		context.ConfigureTarget(TargetContext.Create(triple, pointerBytes));
		var nativeValue = new UnaryExpressionSyntax(default,
			"(nint)",
			new IntegerLiteralExpressionSyntax(default, 1UL, "int"));
		var shift = new BinaryExpressionSyntax(default, nativeValue, "<<", new IntegerLiteralExpressionSyntax(default, 32UL));
		var binding = BinaryExpressionBinder.Bind(context, shift, TypeSymbol.NInt, TypeSymbol.Int);

		Assert.True(binding.IsSuccess);
		Assert.Equal(pointerBytes * 8, binding.GetIntegerEdgeValueBitWidth(context.Target));
		Assert.Equal(expected, IntegerEdgeSemantics.ClassifyConstantEdge(binding, context));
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
	/// Declaration probes do not publish provisional operations. Final
	/// storage evaluation consumes the operation supplied by validation.
	/// </summary>
	[Fact]
	public void FinalStaticEvaluationRequiresPublishedBinaryBinding()
	{
		var context = new BindingContext();
		var left = new IntegerLiteralExpressionSyntax(default, 2147483647);
		var right = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, left, "+", right);
		var expression = new UnaryExpressionSyntax(default, "+", sum);

		var preliminary = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer, TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(int.MinValue), Assert.IsType<IntegerConstant>(preliminary.Value).Value);
		Assert.Empty(context.ResolvedBinaryExpressions);

		var missing = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer, requirePublishedBinaryBindings: true);
		Assert.IsType<ConstantUnsupported>(missing.Value);
		Assert.Empty(context.ResolvedBinaryExpressions);

		var binding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		Assert.True(binding.IsSuccess);
		context.ResolvedBinaryExpressions.Add(sum, binding);

		var final = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer, requirePublishedBinaryBindings: true);
		Assert.Equal(new BigInteger(int.MinValue), Assert.IsType<IntegerConstant>(final.Value).Value);
		Assert.Same(binding, Assert.Single(context.ResolvedBinaryExpressions).Value);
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

		Assert.Equal(new BigInteger(-1), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, context, default).Value).Value);
		Assert.Equal(new BigInteger(-1), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, context, default).Value).Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Hits);
		Assert.Equal(BigInteger.One, Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, one, context, default).Value).Value);
		Assert.Equal(2L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);

		var next = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		next.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		Assert.Equal(new BigInteger(4294967295UL), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, next, default).Value).Value);
		Assert.Equal(0L, next.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Reuses);

		var literal = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, literal, "+", literal);
		var binding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		var operand = new IntegerConstant(TypeSymbol.Int, BigInteger.One, 32);
		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(binding, operand, operand, context, default).Value).Value);
		Assert.Equal(0L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);

		context.ResolvedBinaryExpressions.Add(sum, binding);
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		Assert.Throws<OperationCanceledException>(() => ConstantOperationQueries.EvaluateBinary(binding, operand, operand, context, cancellation.Token));
		Assert.Equal(0L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);

		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(binding, operand, operand, context, default).Value).Value);
		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(binding, operand, operand, context, default).Value).Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Hits);
		GC.KeepAlive(context);
	}

	/// <summary>
	/// Binding selects every compound operation before execution. The
	/// evaluator can then reuse the bound tree without rebinding source.
	/// </summary>
	[Fact]
	public void ConstantBindingAndExecutionAreSeparate()
	{
		var context = new BindingContext();
		var left = new IntegerLiteralExpressionSyntax(default, 2147483647);
		var right = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, left, "+", right);
		var cast = new UnaryExpressionSyntax(default, "(long)", sum);

		var binding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		context.ResolvedBinaryExpressions.Add(sum, binding);

		var bound = ConstantExpressionEvaluator.BindConstant(cast, context, IntegerConstantPolicy.GlobalInitializer, requirePublishedBinaryBindings: true);
		Assert.Equal(TypeSymbol.Long, bound.ResultType);
		Assert.Equal(0L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);
		Assert.Equal(0L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);

		var result = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateBoundConstant(bound, context).Value);
		Assert.Equal(TypeSymbol.Long, result.Type);
		Assert.Equal(new BigInteger(int.MinValue), result.Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);

		// The tree owns the selected operations; removing the publication
		// cannot force execution to resolve the original source expression.
		context.ResolvedBinaryExpressions.Clear();
		var repeated = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateBoundConstant(bound, context).Value);
		Assert.Equal(result, repeated);
		Assert.Empty(context.ResolvedBinaryExpressions);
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
		var request = ConstantExpressionEvaluator.BindConstant(cast, first, IntegerConstantPolicy.NumericProbe);

		Assert.Equal(new BigInteger(-1), Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateBoundConstant(request, first).Value).Value);

		var next = new BindingContext(first.SemanticQueries.ApplyChanges(new QueryInputs()));
		next.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		Assert.Throws<InvalidOperationException>(() => ConstantExpressionEvaluator.EvaluateBoundConstant(request, next));

		var rebound = ConstantExpressionEvaluator.BindConstant(cast, next, IntegerConstantPolicy.NumericProbe);
		Assert.Equal(new BigInteger(4294967295UL), Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.EvaluateBoundConstant(rebound, next).Value).Value);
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

		var bound = ConstantExpressionEvaluator.BindConstant(expression, context, IntegerConstantPolicy.NumericProbe);
		var result = Assert.IsType<ConstantInvalid>(ConstantExpressionEvaluator.EvaluateBoundConstant(bound, context).Value);
		Assert.Equal(DiagnosticIds.DivisionByZeroConstant, result.DiagnosticId);
	}

	/// <summary>
	/// Ordinary consumers agree on the independently expected wrapped value.
	/// Checked extents deliberately retain their wider signed arithmetic.
	/// </summary>
	[Fact]
	public void OrdinaryAndCheckedConstantPoliciesPreserveTheirDomains()
	{
		var context = new BindingContext();
		var left = new IntegerLiteralExpressionSyntax(default, 2147483647);
		var right = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, left, "+", right);

		foreach (var policy in new[] { IntegerConstantPolicy.DefaultArgument, IntegerConstantPolicy.NumericProbe, IntegerConstantPolicy.EdgeOperand, IntegerConstantPolicy.GlobalInitializer })
		{
			var result = ConstantExpressionEvaluator.Evaluate(sum, context, policy);
			var integer = Assert.IsType<IntegerConstant>(result.Value);
			Assert.Equal(TypeSymbol.Int, integer.Type);
			Assert.Equal(new BigInteger(int.MinValue), integer.Value);
			Assert.Equal(32, integer.Width);
		}

		var extent = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.Evaluate(sum, context, IntegerConstantPolicy.CheckedExtent).Value);
		Assert.Equal(TypeSymbol.Long, extent.Type);
		Assert.Equal(new BigInteger(2147483648L), extent.Value);
		Assert.Equal(64, extent.Width);
	}

	/// <summary>
	/// Fixed binary32 bit oracles straddle the midpoint at large integer
	/// magnitudes, including the signed path and ties to even.
	/// </summary>
	[Theory]
	[InlineData(9223372586610589695UL, false, 0x5f000000UL)]
	[InlineData(9223372586610589696UL, false, 0x5f000000UL)]
	[InlineData(9223372586610589697UL, false, 0x5f000001UL)]
	[InlineData(4611686293305294847UL, true, 0xde800000UL)]
	[InlineData(4611686293305294848UL, true, 0xde800000UL)]
	[InlineData(4611686293305294849UL, true, 0xde800001UL)]
	public void IntegerToBinary32RoundsAtExactMidpoints(ulong magnitude, bool negative, ulong expectedBits)
	{
		var value = new BigInteger(magnitude);
		if (negative)
			value = -value;

		Assert.Equal(expectedBits, FloatingConstant.FromInteger(value, TypeSymbol.Float).Bits);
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
	/// Rounding a fixed-width unsigned integer directly to float avoids the
	/// binary64 midpoint introduced by a two-step cast.
	/// </summary>
	[Fact]
	public void ExplicitIntegerToFloatRoundsDirectly()
	{
		var context = new BindingContext();
		var integer = new IntegerLiteralExpressionSyntax(default, 9223372586610589697UL, "ulong");
		var cast = new UnaryExpressionSyntax(default, "(float)", integer);

		Assert.True(NumericConversionSemantics.TryGetFloatingConstant(cast, TypeSymbol.Double, context, out var value));
		Assert.Equal(0x5f000001, BitConverter.SingleToInt32Bits((float)value));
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

		var result = ConstantExpressionEvaluator.Evaluate(outer, null, IntegerConstantPolicy.NumericProbe);
		var invalid = Assert.IsType<ConstantInvalid>(result.Value);
		Assert.Equal(diagnostic, invalid.DiagnosticId);
	}

	/// <summary>
	/// Truncation uses the destination's actual range; finite values outside
	/// that range and IEEE exceptional values are invalid, not saturated.
	/// </summary>
	[Theory]
	[InlineData(127.9, "sbyte", 127L)]
	[InlineData(-128.9, "sbyte", -128L)]
	[InlineData(-0.9, "byte", 0L)]
	[InlineData(255.9, "byte", 255L)]
	[InlineData(128.0, "sbyte", null)]
	[InlineData(-129.0, "sbyte", null)]
	[InlineData(256.0, "byte", null)]
	[InlineData(-1.0, "byte", null)]
	[InlineData(double.PositiveInfinity, "int", null)]
	[InlineData(double.NaN, "int", null)]
	[InlineData(9223372036854775808.0, "long", null)]
	public void FloatingToIntegerConstantChecksTruncatedRange(double value, string target, long? expected)
	{
		var context = new BindingContext();
		var literal = new DoubleLiteralExpressionSyntax(default, value);
		var cast = new UnaryExpressionSyntax(default, $"({target})", literal);

		var result = ConstantExpressionEvaluator.Evaluate(cast, context, IntegerConstantPolicy.NumericProbe);
		if (expected is null)
		{
			var invalid = Assert.IsType<ConstantInvalid>(result.Value);
			Assert.Equal(DiagnosticIds.FloatingToIntegerConstantOutOfRange, invalid.DiagnosticId);
			return;
		}

		var integer = Assert.IsType<IntegerConstant>(result.Value);
		Assert.Equal(new BigInteger(expected.Value), integer.Value);
		Assert.Equal(context.ResolveType(target), integer.Type);
	}

	/// <summary>
	/// A native constant with no selected target is dependent, while an
	/// oversized expression consumes only its own request's budget.
	/// </summary>
	[Fact]
	public void ConstantResultsDistinguishDependentAndResourceLimit()
	{
		var native = new IntegerLiteralExpressionSyntax(default, 1, "nint");
		var dependent = ConstantExpressionEvaluator.Evaluate(native, null, IntegerConstantPolicy.NumericProbe);
		Assert.IsType<ConstantDependent>(dependent.Value);

		ExpressionSyntax deep = new IntegerLiteralExpressionSyntax(default, 1);
		for (var i = 0; i < 512; i++)
		{
			deep = new UnaryExpressionSyntax(default, "+", deep);
		}

		var exhausted = ConstantExpressionEvaluator.Evaluate(deep, null, IntegerConstantPolicy.NumericProbe);
		Assert.IsType<ConstantResourceLimit>(exhausted.Value);

		var retry = ConstantExpressionEvaluator.Evaluate(new IntegerLiteralExpressionSyntax(default, 1), null, IntegerConstantPolicy.NumericProbe);
		Assert.Equal(BigInteger.One, Assert.IsType<IntegerConstant>(retry.Value).Value);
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
	/// Explicit floating arguments must widen from their rounded source value,
	/// exactly like declaration-bound defaults, before LLVM call formation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FloatingCallArgumentsMatchCanonicalDefaults(string optimization)
	{
		const string caseName = "FloatingCallArguments";
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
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

		var result = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.EdgeOperand);
		Assert.Equal(new BigInteger(expected), Assert.IsType<IntegerConstant>(result.Value).Value);
	}

	/// <summary>
	/// Independently constructed targets with the same effective layout and policy
	/// compare and hash by value, while any effective difference stays distinct.
	/// </summary>
	[Fact]
	public void TargetContextUsesEffectiveValueEquality()
	{
		var first = TargetContext.Create("x86_64-pc-linux-gnu", 8, "e-m:e-p:64:64");
		var second = TargetContext.Create("x86_64-pc-linux-gnu", 8, "e-m:e-p:64:64");
		Assert.Equal(first, second);
		Assert.Equal(first.GetHashCode(), second.GetHashCode());
		Assert.NotEqual(first, TargetContext.Create("x86_64-pc-windows-msvc", 8, "e-m:e-p:64:64"));
		Assert.NotEqual(first, TargetContext.Create("i686-pc-linux-gnu", 4, "e-m:e-p:32:32"));
		Assert.NotEqual(first, TargetContext.Create("x86_64-pc-linux-gnu", 8, "e-m:e-p:64:64", allowNativeAggregates: false));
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
		Assert.Equal(new BigInteger(-1), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, context, default).Value).Value);

		var targetRevision = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		targetRevision.ConfigureTarget(TargetContext.Create("x86_64-pc-linux-gnu", 8));
		Assert.Equal(new BigInteger(4294967295UL), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, maximum, targetRevision, default).Value).Value);
		Assert.Equal(0L, targetRevision.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Reuses);
		Assert.Equal(1L, targetRevision.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);

		var literal = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, literal, "+", literal);
		var parentBinding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		context.ResolvedBinaryExpressions.Add(sum, parentBinding);
		var operand = new IntegerConstant(TypeSymbol.Int, BigInteger.One, 32);
		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(parentBinding, operand, operand, context, default).Value).Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);

		var declarationRevision = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		var freshLiteral = new IntegerLiteralExpressionSyntax(default, 1);
		var freshSum = new BinaryExpressionSyntax(default, freshLiteral, "+", freshLiteral);
		var freshBinding = BinaryExpressionBinder.Bind(declarationRevision, freshSum, TypeSymbol.Int, TypeSymbol.Int);
		declarationRevision.ResolvedBinaryExpressions.Add(freshSum, freshBinding);
		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateBinary(freshBinding, operand, operand, declarationRevision, default).Value).Value);
		Assert.Equal(0L, declarationRevision.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Reuses);
		Assert.Equal(1L, declarationRevision.SemanticQueries.GetFamilyStatistics("constant.operation.binary").Computations);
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

		Assert.Equal(BigInteger.One, Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, first, context, default).Value).Value);
		Assert.Equal(BigInteger.One, Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, sameValue, context, default).Value).Value);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);
		Assert.Equal(1L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Hits);

		Assert.Equal(new BigInteger(2), Assert.IsType<IntegerConstant>(ConstantOperationQueries.EvaluateUnary(cast, otherValue, context, default).Value).Value);
		Assert.IsType<ConstantUnsupported>(ConstantOperationQueries.EvaluateUnary(cast, otherType, context, default).Value);
		Assert.Equal(3L, context.SemanticQueries.GetFamilyStatistics("constant.operation.unary").Computations);
	}

	/// <summary>
	/// Nested constant evaluation records the definition, target, storage, and enum
	/// queries it reads so reuse validation observes every contributing family.
	/// </summary>
	[Fact]
	public void ConstantDependencies_RecordDefinitionTargetAndConstantReferences()
	{
		var context = new BindingContext();
		var structure = new StructTypeSymbol("DependencyLayout", [new StructFieldSymbol("Value", TypeSymbol.Long)]);
		context.StructTypes[structure.Name] = structure;
		using var reads = context.SemanticQueries.BeginReadCapture();
		var size = ConstantExpressionEvaluator.EvaluateLayout(
			new SizeofExpressionSyntax(default, "DependencyLayout"), context, structure);
		Assert.Equal(new BigInteger(8), Assert.IsType<IntegerConstant>(size.Value).Value);
		var layoutDependencies = reads.Complete();
		Assert.Contains(layoutDependencies, dependency => dependency.Key is QueryRequest { Name: "constant.storage" });
		Assert.Contains(layoutDependencies, dependency => dependency.Key is QueryRequest { Name: "layout.concrete" });

		var enumeration = new EnumTypeSymbol("DependencyEnum",
			[new EnumVariantSymbol("Value", 3)], TypeSymbol.Int);
		context.EnumTypes[enumeration.Name] = enumeration;
		using var enumReads = context.SemanticQueries.BeginReadCapture();
		var metadata = ConstantExpressionEvaluator.EvaluateEnumMetadata(
			enumeration, "Max", context, IntegerConstantPolicy.GlobalInitializer);
		Assert.Equal(new BigInteger(3), Assert.IsType<IntegerConstant>(metadata.Value).Value);
		var enumDependencies = enumReads.Complete();
		Assert.Contains(enumDependencies, dependency => dependency.Key is QueryRequest { Name: "constant.enum.metadata" });
		Assert.All(enumDependencies.OfType<QueryDependency>().Where(dependency => dependency.Key is QueryRequest),
			dependency => Assert.True(((QueryRequest)dependency.Key).Reusable));

		var literal = new IntegerLiteralExpressionSyntax(default, 1);
		var cast = new UnaryExpressionSyntax(default, "(long)", literal);
		using var operationReads = context.SemanticQueries.BeginReadCapture();
		Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.Evaluate(cast, context, IntegerConstantPolicy.NumericProbe).Value);
		var operationDependencies = operationReads.Complete();
		Assert.DoesNotContain(operationDependencies, dependency => dependency.Key is QueryRequest { Name: "constant.operation.unary", Reusable: true });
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
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(max, context, out var initialMax));
		Assert.Equal(3L, initialMax);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(count, context, out var initialCount));
		Assert.Equal(2L, initialCount);

		enumeration.IsFlags = true;
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(max, context, out var flaggedMax));
		Assert.Equal(3L, flaggedMax);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(count, context, out var flaggedCount));
		Assert.Equal(1L, flaggedCount);

		variants[1] = new EnumVariantSymbol("B", 8);
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(max, context, out var revisedMax));
		Assert.Equal(8L, revisedMax);
		Assert.True(context.SemanticQueries.GetFamilyStatistics("constant.enum.metadata").Computations >= 3);

		var next = new BindingContext(context.SemanticQueries.ApplyChanges(new QueryInputs()));
		var fresh = new EnumTypeSymbol("RevisableEnum", [new EnumVariantSymbol("A", 1), new EnumVariantSymbol("B", 8)], TypeSymbol.Int)
		{
			IsFlags = true,
		};
		next.EnumTypes[fresh.Name] = fresh;
		var freshMax = new MemberAccessExpressionSyntax(default, new IdentifierExpressionSyntax(default, fresh.Name), "Max");
		Assert.True(ConstantExpressionEvaluator.TryEvaluateInteger(freshMax, next, out var reusedMax));
		Assert.Equal(8L, reusedMax);
		Assert.True(next.SemanticQueries.GetFamilyStatistics("constant.enum.metadata").Reuses > 0);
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

		Assert.Null(context.TryEvaluateArrayExtent("int[]", "not-a-number", null));
		Assert.Equal(4L, context.TryEvaluateArrayExtent("int[4]", "4", null));

		var deep = DeepUnary(512);
		Assert.Null(DefaultArgumentBinder.Bind(
			new ParameterSyntax(default, "int", "value", defaultValue: deep), TypeSymbol.Int, context));
		Assert.Null(new StaticInitializerPlanner(context).Build(TypeSymbol.Int, deep));

		var budgetSnapshot = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(1, 100));
		var budgetContext = new BindingContext(budgetSnapshot);
		var exhaustedLayout = ConstantExpressionEvaluator.EvaluateLayout(
			new SizeofExpressionSyntax(default, "int"), budgetContext, TypeSymbol.Int);
		Assert.IsType<ConstantResourceLimit>(exhaustedLayout.Value);
	}

	/// <summary>
	/// Mixed signed and unsigned constant operations agree with runtime execution
	/// at every optimization level for literals, variables, and globals.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void MixedSignedUnsignedConstantOperationsMatchRuntime(string optimization)
	{
		const string caseName = "MixedSignedUnsignedParity";
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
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
			ConstantExpressionEvaluator.Evaluate(less, context, IntegerConstantPolicy.GlobalInitializer).Value).Value);

		var largeUnsigned = new IntegerLiteralExpressionSyntax(default, 4000000000UL, "uint");
		var nativeNegativeOne = new UnaryExpressionSyntax(default, "-",
			new IntegerLiteralExpressionSyntax(default, 1UL, "nint"));
		var greater = new BinaryExpressionSyntax(default, largeUnsigned, ">", nativeNegativeOne);
		var expected = pointerBytes == 8;
		Assert.Equal(expected, Assert.IsType<BooleanConstant>(
			ConstantExpressionEvaluator.Evaluate(greater, context, IntegerConstantPolicy.GlobalInitializer).Value).Value);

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
		var result = ConstantExpressionEvaluator.Evaluate(expression, null, IntegerConstantPolicy.NumericProbe);
		var invalid = Assert.IsType<ConstantInvalid>(result.Value);
		Assert.Equal(expectedDiagnostic, invalid.DiagnosticId);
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

	/// <summary>
	/// Dynamic integer edge failures compile and trap at runtime rather than
	/// producing compile-time constant diagnostics.
	/// </summary>
	[Theory]
	[InlineData("RuntimeDivisionByZero", "-O0")]
	[InlineData("RuntimeDivisionByZero", "-O3")]
	[InlineData("RuntimeRemainderByZero", "-O0")]
	[InlineData("RuntimeRemainderByZero", "-O3")]
	[InlineData("RuntimeDivisionSignedMinOverflow", "-O0")]
	[InlineData("RuntimeDivisionSignedMinOverflow", "-O3")]
	[InlineData("RuntimeRemainderSignedMinOverflow", "-O0")]
	[InlineData("RuntimeRemainderSignedMinOverflow", "-O3")]
	[InlineData("RuntimeShiftCountTooLarge", "-O0")]
	[InlineData("RuntimeShiftCountTooLarge", "-O3")]
	[InlineData("RuntimeShiftCountNegative", "-O0")]
	[InlineData("RuntimeShiftCountNegative", "-O3")]
	public void NamedScenario_RuntimeIntegerEdgeTraps(string caseName, string optimization)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");
		var (runCode, _) = ExecuteBinary(caseName, Category);
		Assert.NotEqual(0, runCode);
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

	/// <summary>
	/// A provisional numeric probe neither publishes binary bindings nor mutates
	/// diagnostics; final evaluation still requires an explicit published binding.
	/// </summary>
	[Fact]
	public void NamedScenario_ConstantProbeIsolation_DoesNotMutateBindingState()
	{
		var context = new BindingContext();
		var left = new IntegerLiteralExpressionSyntax(default, 2147483647);
		var right = new IntegerLiteralExpressionSyntax(default, 1);
		var sum = new BinaryExpressionSyntax(default, left, "+", right);

		var probe = ConstantExpressionEvaluator.Evaluate(sum, context, IntegerConstantPolicy.NumericProbe);
		Assert.Equal(new BigInteger(int.MinValue), Assert.IsType<IntegerConstant>(probe.Value).Value);
		Assert.Empty(context.ResolvedBinaryExpressions);
		Assert.False(context.Diagnostics.HasErrors);

		var missing = ConstantExpressionEvaluator.Evaluate(
			sum,
			context,
			IntegerConstantPolicy.GlobalInitializer,
			requirePublishedBinaryBindings: true);
		Assert.IsType<ConstantUnsupported>(missing.Value);
		Assert.Empty(context.ResolvedBinaryExpressions);

		var binding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		Assert.True(binding.IsSuccess);
		context.ResolvedBinaryExpressions.Add(sum, binding);
		var published = ConstantExpressionEvaluator.Evaluate(
			sum,
			context,
			IntegerConstantPolicy.GlobalInitializer,
			requirePublishedBinaryBindings: true);
		Assert.Equal(new BigInteger(int.MinValue), Assert.IsType<IntegerConstant>(published.Value).Value);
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
		var bound = Cvolo.Analysis.Constants.DefaultArgumentBinder.Bind(parameter, TypeSymbol.Double, new BindingContext());
		Assert.NotNull(bound);
		Assert.Equal(Cvolo.Analysis.Symbols.BoundDefaultArgumentKind.Floating, bound.Kind);
		Assert.Equal("double", bound.TypeName);
		Assert.Equal("16777216", bound.Value);
		Assert.Equal("4170000000000000", bound.FloatingBits);
		Assert.Equal("16777216", bound.DisplayText);
	}

	private static ExpressionSyntax DeepUnary(int depth)
	{
		ExpressionSyntax expression = new IntegerLiteralExpressionSyntax(default, 1);
		for (var i = 0; i < depth; i++)
		{
			expression = new UnaryExpressionSyntax(default, "+", expression);
		}

		return expression;
	}
}
