using System.Numerics;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// Result of a selected integer operation. Invalid edges carry their specific
/// failure; unsupported operations never publish a numeric value.
/// </summary>
internal readonly record struct IntegerConstantOperationResult(BigInteger? Value, IntegerEdgeConstantFailure Failure);

/// <summary>
/// Primitive fixed-width integer semantics shared by static consumers.
/// The binding selects the operation and conversions; the target supplies widths.
/// Context admissibility and checked physical size arithmetic remain separate.
/// </summary>
internal static class IntegerConstantOperations
{
	/// <summary>
	/// Converts a mathematical integer to the selected width and interpretation.
	/// </summary>
	internal static BigInteger Normalize(BigInteger value, int width, bool signed)
	{
		if (width <= 0)
			throw new ArgumentOutOfRangeException(nameof(width));

		var modulus = BigInteger.One << width;
		var bits = value % modulus;
		if (bits.Sign < 0)
			bits += modulus;

		if (signed && bits >= (BigInteger.One << (width - 1)))
			bits -= modulus;

		return bits;
	}

	/// <summary>
	/// Evaluates an already selected builtin arithmetic operation, normalizing
	/// both operands before interpreting division or remainder and the result
	/// at its bound width before any destination conversion.
	/// </summary>
	internal static IntegerConstantOperationResult EvaluateArithmetic(ResolvedBinaryExpression binding, BigInteger left, BigInteger right, TargetContext target)
	{
		if (!binding.IsSuccess || binding.IsUserDefined
			|| binding.BuiltinOperatorKind != BuiltinBinaryOperatorKind.IntegerArithmetic
			|| binding.OperationType is not { } type || !TypeSymbol.IsNumericIntegerType(type))
		{
			return new(null, IntegerEdgeConstantFailure.None);
		}

		var width = target.GetIntegerBitWidth(type);
		var signed = !binding.UseUnsignedIntegerSemantics && TypeSymbol.IsSignedIntegerType(type);
		left = Normalize(left, width, signed);
		right = Normalize(right, width, signed);

		if (binding.Operator is "/" or "%")
		{
			if (right.IsZero)
				return new(null, IntegerEdgeConstantFailure.DivisionByZero);

			if (signed && left == -(BigInteger.One << (width - 1)) && right == -1)
				return new(null, IntegerEdgeConstantFailure.SignedMinDivMinusOne);
		}

		BigInteger result;
		switch (binding.Operator)
		{
			case "+":
				result = left + right;
				break;
			case "-":
				result = left - right;
				break;
			case "*":
				result = left * right;
				break;
			case "/":
				result = left / right;
				break;
			case "%":
				result = left % right;
				break;
			default:
				return new(null, IntegerEdgeConstantFailure.None);
		}

		return new(Normalize(result, width, TypeSymbol.IsSignedIntegerType(type)), IntegerEdgeConstantFailure.None);
	}
}
