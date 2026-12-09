using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;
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

}
