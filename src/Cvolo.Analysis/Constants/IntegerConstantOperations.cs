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
	/// A context-free probe may evaluate fixed-width primitives, but must not
	/// substitute a host width for an unresolved native type.
	/// </summary>
	internal static int GetWidth(TypeSymbol type, TargetContext? target)
	{
		if (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt))
			return target is null ? 0 : target.GetIntegerBitWidth(type);

		return TypeSymbol.IntegerBitWidth(type);
	}

	/// <summary>
	/// Classifies a provable invalid edge from the selected operation. A known
	/// zero divisor or invalid count suffices even with a dynamic left operand.
	/// </summary>
	internal static IntegerEdgeConstantFailure ClassifyEdge(ResolvedBinaryExpression binding, BigInteger? left, BigInteger? right, TargetContext? target)
	{
		if (!binding.IsSuccess || binding.IsUserDefined || right is not { } operand)
			return IntegerEdgeConstantFailure.None;

		if (binding.IntegerEdgeCheckDivisorNonZero && binding.OperationType is { } type)
		{
			var width = GetWidth(type, target);
			if (width == 0)
				return IntegerEdgeConstantFailure.None;

			var signed = binding.IntegerEdgeCheckSignedMinMinusOne;
			var divisor = Normalize(operand, width, signed);
			if (divisor.IsZero)
				return IntegerEdgeConstantFailure.DivisionByZero;

			if (signed && divisor == -1 && left is { } dividend
				&& Normalize(dividend, width, true) == -(BigInteger.One << (width - 1)))
			{
				return IntegerEdgeConstantFailure.SignedMinDivMinusOne;
			}
		}
		else if (binding.IntegerEdgeCheckShiftCountDomain && binding.LeftConversion is { } conversion)
		{
			var width = GetWidth(conversion.ValueType, target);
			if (width != 0 && (operand.Sign < 0 || operand >= width))
				return IntegerEdgeConstantFailure.InvalidShiftCount;
		}

		return IntegerEdgeConstantFailure.None;
	}

	/// <summary>
	/// Evaluates an already selected builtin arithmetic operation, normalizing
	/// both operands before interpreting division or remainder and the result
	/// at its bound width before any destination conversion.
	/// </summary>
	internal static IntegerConstantOperationResult EvaluateArithmetic(ResolvedBinaryExpression binding, BigInteger left, BigInteger right, TargetContext? target)
	{
		if (!binding.IsSuccess || binding.IsUserDefined
			|| binding.BuiltinOperatorKind is not (BuiltinBinaryOperatorKind.IntegerArithmetic or BuiltinBinaryOperatorKind.IntegerBitwise
				or BuiltinBinaryOperatorKind.ShiftLeft or BuiltinBinaryOperatorKind.ShiftRightArithmetic or BuiltinBinaryOperatorKind.ShiftRightLogical)
			|| binding.OperationType is not { } type || !TypeSymbol.IsNumericIntegerType(type))
		{
			return new(null, IntegerEdgeConstantFailure.None);
		}

		var width = GetWidth(type, target);
		if (width == 0)
			return new(null, IntegerEdgeConstantFailure.None);

		if (binding.IntegerEdgeCheckShiftCountDomain && binding.LeftConversion is { } conversion
			&& GetWidth(conversion.ValueType, target) == 0)
		{
			return new(null, IntegerEdgeConstantFailure.None);
		}

		var failure = ClassifyEdge(binding, left, right, target);
		if (failure != IntegerEdgeConstantFailure.None)
			return new(null, failure);

		var signed = !binding.UseUnsignedIntegerSemantics && TypeSymbol.IsSignedIntegerType(type);
		left = Normalize(left, width, signed);
		right = Normalize(right, width, signed);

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
			case "&":
				result = left & right;
				break;
			case "|":
				result = left | right;
				break;
			case "^":
				result = left ^ right;
				break;
			case "<<":
				result = left << (int)right;
				break;
			case ">>":
			case ">>>":
				var arithmetic = binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.ShiftRightArithmetic;
				result = Normalize(left, width, arithmetic) >> (int)right;
				break;
			default:
				return new(null, IntegerEdgeConstantFailure.None);
		}

		return new(Normalize(result, width, TypeSymbol.IsSignedIntegerType(type)), IntegerEdgeConstantFailure.None);
	}
}
