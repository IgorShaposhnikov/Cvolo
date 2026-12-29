using System.Numerics;
using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Tests;

// Regression coverage for lossless integer-to-floating implicit coercions and typed
// global initializers. Keep accepted fixtures focused on one conversion rule, and keep
// rejection fixtures checking the diagnostic family that protects the rule.
public sealed class NumericConversionRoundingAndRangeTests : NumericConversionTestBase
{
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
			var result = ConstantExpressionEvaluator.Evaluate(sum, context, policy, cancellation: TestContext.Current.CancellationToken);
			var integer = Assert.IsType<IntegerConstant>(result.Value);
			Assert.Equal(TypeSymbol.Int, integer.Type);
			Assert.Equal(new BigInteger(int.MinValue), integer.Value);
			Assert.Equal(32, integer.Width);
		}

		var extent = Assert.IsType<IntegerConstant>(ConstantExpressionEvaluator.Evaluate(sum, context, IntegerConstantPolicy.CheckedExtent, cancellation: TestContext.Current.CancellationToken).Value);
		Assert.Equal(TypeSymbol.Long, extent.Type);
		Assert.Equal(new BigInteger(2147483648L), extent.Value);
		Assert.Equal(64, extent.Width);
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

		var result = ConstantExpressionEvaluator.Evaluate(cast, context, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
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

		var probe = ConstantExpressionEvaluator.Evaluate(sum, context, IntegerConstantPolicy.NumericProbe, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(int.MinValue), Assert.IsType<IntegerConstant>(probe.Value).Value);
		Assert.Empty(context.Facts.BinaryExpressions);
		Assert.False(context.Diagnostics.HasErrors);

		var missing = ConstantExpressionEvaluator.Evaluate(
			sum,
			context,
			IntegerConstantPolicy.GlobalInitializer,
			requirePublishedBinaryBindings: true, cancellation: TestContext.Current.CancellationToken);
		Assert.IsType<ConstantUnsupported>(missing.Value);
		Assert.Empty(context.Facts.BinaryExpressions);

		var binding = BinaryExpressionBinder.Bind(context, sum, TypeSymbol.Int, TypeSymbol.Int);
		Assert.True(binding.IsSuccess);
		context.FactsWriter.BinaryExpressions.Add(sum, binding);
		var published = ConstantExpressionEvaluator.Evaluate(
			sum,
			context,
			IntegerConstantPolicy.GlobalInitializer,
			requirePublishedBinaryBindings: true, cancellation: TestContext.Current.CancellationToken);
		Assert.Equal(new BigInteger(int.MinValue), Assert.IsType<IntegerConstant>(published.Value).Value);
	}

}

