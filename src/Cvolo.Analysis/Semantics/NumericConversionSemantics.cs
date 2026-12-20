using System.Numerics;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Canonical numeric conversion rules for implicit integer-to-floating coercion.
/// Runtime conversions are allowed only when the entire source integer domain is exactly
/// representable. Proven integer constants may additionally convert when that concrete value is
/// exactly representable in the target IEEE format.
/// </summary>
public static class NumericConversionSemantics
{
	private const int FloatPrecision = 24;
	private const int DoublePrecision = 53;

	/// <summary>
	/// Describes a previously accepted nonidentity numeric conversion.
	/// This does not decide applicability or admit a new conversion.
	/// </summary>
	internal static BinaryOperandConversion? DescribeAcceptedConversion(TypeSymbol source, TypeSymbol target)
	{
		if (source.Equals(target))
			return null;

		BinaryNumericConversionKind? kind = (TypeSymbol.IsNumericIntegerType(source), TypeSymbol.IsNumericIntegerType(target), TypeSymbol.IsFloatingPointType(target)) switch
		{
			(true, true, _) => BinaryNumericConversionKind.IntegerWidth,
			(true, false, true) => BinaryNumericConversionKind.IntegerToFloating,
			_ when source.Equals(TypeSymbol.Float) && target.Equals(TypeSymbol.Double) => BinaryNumericConversionKind.FloatToDouble,
			_ => null
		};

		return kind is { } selected ? new BinaryOperandConversion(source, source, target, Dereference: false, selected) : null;
	}

	public static bool IsImplicitConversionAllowed(TypeSymbol target, TypeSymbol source, ExpressionSyntax? expression = null, BindingContext? context = null)
	{
		if (target.Equals(source))
			return true;

		if (TypeSymbol.IsNumericIntegerType(target) && TypeSymbol.IsNumericIntegerType(source))
			return true;

		if (target.Equals(TypeSymbol.Double) && TypeSymbol.IsFloatingPointType(source))
			return true;

		if (TypeSymbol.IsFloatingPointType(target) && TypeSymbol.IsNumericIntegerType(source))
		{
			if (expression is not null && TryEvaluateIntegerConstant(expression, context, out var constant, out var typedSource))
			{
				if (typedSource is not null && (typedSource.Equals(TypeSymbol.NInt) || typedSource.Equals(TypeSymbol.NUInt)))
					return false;

				return IsExactlyRepresentable(constant, target);
			}

			if (source.Equals(TypeSymbol.NInt) || source.Equals(TypeSymbol.NUInt))
				return false;

			return IsIntegerDomainExactlyRepresentable(source, target);
		}

		return false;
	}

	public static bool TryEvaluateIntegerConstant(ExpressionSyntax expression, BindingContext? context, out BigInteger value, out TypeSymbol? typedSource)
	{
		if (ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.NumericProbe) is IntegerConstant integer)
		{
			value = integer.Value;
			// Preserve the existing direct-layout implicit conversion exception.
			typedSource = IsDirectLayout(expression) ? null : integer.Type;
			return true;
		}

		value = BigInteger.Zero;
		typedSource = null;
		return false;
	}

	public static bool TryGetFloatingConstant(ExpressionSyntax expression, TypeSymbol target, BindingContext? context, out double value)
	{
		if (!TypeSymbol.IsFloatingPointType(target))
		{
			value = 0;
			return false;
		}

		var result = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.NumericProbe);
		if (result is IntegerConstant integer
			&& (IsDirectLayout(expression) || (!integer.Type.Equals(TypeSymbol.NInt) && !integer.Type.Equals(TypeSymbol.NUInt)))
			&& IsExactlyRepresentable(integer.Value, target))
		{
			value = FloatingConstant.FromInteger(integer.Value, target).Value;
			return true;
		}

		if (result is FloatingConstant floating && IsImplicitConversionAllowed(target, floating.Type))
		{
			value = FloatingConstant.FromDouble(floating.Value, target).Value;
			return true;
		}

		value = 0;
		return false;
	}

	/// <summary>
	/// Compatibility projection for a global boolean initializer. The
	/// expression is interpreted only by the common typed evaluator.
	/// </summary>
	public static bool TryGetBooleanConstant(ExpressionSyntax expression, BindingContext context, out bool value)
	{
		if (ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer) is BooleanConstant boolean)
		{
			value = boolean.Value;
			return true;
		}

		value = false;
		return false;
	}

	/// <summary>
	/// Direct layout operators retain their established exact-conversion policy.
	/// </summary>
	private static bool IsDirectLayout(ExpressionSyntax expression)
	{
		return expression is SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax;
	}

	/// <summary>
	/// Bounds on the floating operand before truncation toward zero.
	/// The lower endpoint is inclusive only when the exact minimum-minus-one
	/// cannot be represented in the source format and rounds to the minimum.
	/// Ordered comparisons against these endpoints also reject NaN and infinity.
	/// </summary>
	public static (double Lower, bool LowerInclusive, double UpperExclusive) GetFloatingIntegerRange(TypeSymbol source, int width, bool signed)
	{
		if (!TypeSymbol.IsFloatingPointType(source) || width is not (8 or 16 or 32 or 64))
			throw new ArgumentException("Expected a floating source and supported integer destination width.");

		var upper = Math.ScaleB(1d, signed ? width - 1 : width);
		if (!signed)
			return (-1d, false, upper);

		var minimum = -upper;
		var lower = minimum - 1d;
		if (source.Equals(TypeSymbol.Float))
			lower = (float)lower;

		return (lower, lower == minimum, upper);
	}

	private static bool IsIntegerDomainExactlyRepresentable(TypeSymbol source, TypeSymbol target)
	{
		if (!TypeSymbol.IsFloatingPointType(target))
			return false;

		var precision = target.Equals(TypeSymbol.Float) ? FloatPrecision : DoublePrecision;
		return source.Identity.Primitive switch
		{
			PrimitiveKind.SByte or PrimitiveKind.Byte or PrimitiveKind.Short or PrimitiveKind.UShort => true,
			PrimitiveKind.Int or PrimitiveKind.UInt => precision >= DoublePrecision,
			_ => false,
		};
	}

	internal static bool IsExactlyRepresentable(BigInteger value, TypeSymbol target)
	{
		var precision = target.Equals(TypeSymbol.Float) ? FloatPrecision : DoublePrecision;
		var magnitude = BigInteger.Abs(value);
		if (magnitude.IsZero)
			return true;

		var bitLength = GetBitLength(magnitude);
		if (bitLength <= precision)
			return true;

		var discardedBits = bitLength - precision;
		var mask = (BigInteger.One << discardedBits) - BigInteger.One;
		return (magnitude & mask).IsZero;
	}

	private static int GetBitLength(BigInteger value)
	{
		var bits = 0;
		while (value > BigInteger.Zero)
		{
			value >>= 1;
			bits++;
		}

		return bits;
	}

	/// <summary>
	/// Recognizes a cast written as a unary operator of the form <c>(typeName)</c>, which is how the
	/// frontend encodes an explicit numeric cast.
	/// </summary>
	public static bool TryParseCastOperator(string op, out string typeName)
	{
		if (op.Length >= 2 && op[0] == '(' && op[^1] == ')')
		{
			typeName = op[1..^1];
			return typeName.Length > 0;
		}

		typeName = string.Empty;
		return false;
	}

	/// <summary>
	/// Applies an explicit cast's defined wrapping semantics: truncate to the target integer width
	/// and reinterpret the bit pattern under the target's signedness (§8.2.1).
	/// </summary>
	public static BigInteger TruncateIntegerToType(BigInteger value, TypeSymbol type)
	{
		return TruncateIntegerToType(value, type, null);
	}

	/// <summary>
	/// Normalizes bound integer constants using the compilation target for native integers.
	/// The context-free overload retains its existing behavior until its callers are migrated.
	/// </summary>
	private static BigInteger TruncateIntegerToType(BigInteger value, TypeSymbol type, BindingContext? context)
	{
		if (context is null && (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt)))
			throw new InvalidOperationException("Native integer conversion requires a target context.");
		var width = context is null ? TypeSymbol.IntegerBitWidth(type) : context.Target.GetIntegerBitWidth(type);

		return IntegerConstantOperations.Normalize(value, width, TypeSymbol.IsSignedIntegerType(type));
	}

}
