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
		{
			return null;
		}

		BinaryNumericConversionKind? kind = (
			TypeSymbol.IsNumericIntegerType(source),
			TypeSymbol.IsNumericIntegerType(target),
			TypeSymbol.IsFloatingPointType(target)) switch
		{
			(true, true, _) => BinaryNumericConversionKind.IntegerWidth,
			(true, false, true) => BinaryNumericConversionKind.IntegerToFloating,
			_ when source.Equals(TypeSymbol.Float) && target.Equals(TypeSymbol.Double) => BinaryNumericConversionKind.FloatToDouble,
			_ => null
		};
		if (kind is not { } selected)
		{
			return null;
		}

		return new BinaryOperandConversion(source, source, target, Dereference: false, selected);
	}

	/// <summary>
	/// Checks whether an implicit conversion from the source type to the target type is allowed.
	/// </summary>
	public static bool IsImplicitConversionAllowed(
		TypeSymbol target,
		TypeSymbol source,
		ExpressionSyntax? expression = null,
		BindingContext? context = null)
	{
		if (target.Equals(source))
		{
			return true;
		}

		if (TypeSymbol.IsNumericIntegerType(target) && TypeSymbol.IsNumericIntegerType(source))
		{
			return true;
		}

		if (target.Equals(TypeSymbol.Double) && TypeSymbol.IsFloatingPointType(source))
		{
			return true;
		}

		if (!TypeSymbol.IsFloatingPointType(target) || !TypeSymbol.IsNumericIntegerType(source))
		{
			return false;
		}

		if (expression is not null && TryEvaluateIntegerConstant(expression, context, out var constant, out var typedSource))
		{
			if (IsNativeInteger(typedSource))
			{
				return false;
			}

			return IsExactlyRepresentable(constant, target);
		}

		if (IsNativeInteger(source))
		{
			return false;
		}

		return IsIntegerDomainExactlyRepresentable(source, target);
	}

	/// <summary>
	/// Tries to evaluate an expression as an integer constant and records its source type.
	/// </summary>
	public static bool TryEvaluateIntegerConstant(
		ExpressionSyntax expression,
		BindingContext? context,
		out BigInteger value,
		out TypeSymbol? typedSource)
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

	/// <summary>
	/// Tries to evaluate an expression as a floating-point constant exactly representable in the target type.
	/// </summary>
	public static bool TryGetFloatingConstant(
		ExpressionSyntax expression,
		TypeSymbol target,
		BindingContext? context,
		out double value)
	{
		if (!TypeSymbol.IsFloatingPointType(target))
		{
			value = 0;

			return false;
		}

		var result = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.NumericProbe);
		if (result is IntegerConstant integer && IsRepresentableIntegerConstant(expression, integer, target))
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
	/// Checks whether the type is a native-sized signed or unsigned integer.
	/// </summary>
	private static bool IsNativeInteger(TypeSymbol? type)
	{
		if (type is null)
		{
			return false;
		}

		return type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt);
	}

	/// <summary>
	/// Checks whether an integer constant is representable in the target floating-point type,
	/// preserving the direct-layout exception for native integer types.
	/// </summary>
	private static bool IsRepresentableIntegerConstant(
		ExpressionSyntax expression,
		IntegerConstant integer,
		TypeSymbol target)
	{
		if (!IsDirectLayout(expression) && IsNativeInteger(integer.Type))
		{
			return false;
		}

		return IsExactlyRepresentable(integer.Value, target);
	}

	/// <summary>
	/// Bounds on the floating operand before truncation toward zero.
	/// The lower endpoint is inclusive only when the exact minimum-minus-one
	/// cannot be represented in the source format and rounds to the minimum.
	/// Ordered comparisons against these endpoints also reject NaN and infinity.
	/// </summary>
	public static (double Lower, bool LowerInclusive, double UpperExclusive) GetFloatingIntegerRange(
		TypeSymbol source,
		int width,
		bool signed)
	{
		if (!TypeSymbol.IsFloatingPointType(source) || width is not (8 or 16 or 32 or 64))
		{
			throw new ArgumentException("Expected a floating source and supported integer destination width.");
		}

		var upper = Math.ScaleB(1d, signed ? width - 1 : width);

		if (!signed)
		{
			return (-1d, false, upper);
		}

		var minimum = -upper;
		var lower = minimum - 1d;

		if (source.Equals(TypeSymbol.Float))
		{
			lower = (float)lower;
		}

		return (lower, lower == minimum, upper);
	}

	/// <summary>
	/// Checks whether the entire source integer domain fits exactly in the target floating-point type.
	/// </summary>
	private static bool IsIntegerDomainExactlyRepresentable(TypeSymbol source, TypeSymbol target)
	{
		if (!TypeSymbol.IsFloatingPointType(target))
		{
			return false;
		}

		var precision = target.Equals(TypeSymbol.Float) ? FloatPrecision : DoublePrecision;

		return source.Identity.Primitive switch
		{
			PrimitiveKind.SByte or PrimitiveKind.Byte or PrimitiveKind.Short or PrimitiveKind.UShort => true,
			PrimitiveKind.Int or PrimitiveKind.UInt => precision >= DoublePrecision,
			_ => false
		};
	}

	/// <summary>
	/// Checks whether the exact integer magnitude is representable in the target floating-point type.
	/// </summary>
	internal static bool IsExactlyRepresentable(BigInteger value, TypeSymbol target)
	{
		var precision = target.Equals(TypeSymbol.Float) ? FloatPrecision : DoublePrecision;
		var magnitude = BigInteger.Abs(value);
		if (magnitude.IsZero)
		{
			return true;
		}

		var bitLength = GetBitLength(magnitude);
		if (bitLength <= precision)
		{
			return true;
		}

		var discardedBits = bitLength - precision;
		var mask = (BigInteger.One << discardedBits) - BigInteger.One;

		return (magnitude & mask).IsZero;
	}

	/// <summary>
	/// Counts the significant bits in a positive big integer.
	/// </summary>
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
}
