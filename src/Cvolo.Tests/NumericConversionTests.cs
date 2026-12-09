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

}
