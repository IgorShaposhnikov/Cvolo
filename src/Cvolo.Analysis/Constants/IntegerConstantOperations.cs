using System.Numerics;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Constants;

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
	internal static BigInteger Normalize(BigInteger integerValue, int width, bool signed)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);

		var modulus = BigInteger.One << width;
		var bits = integerValue % modulus;
		if (bits.Sign < 0)
		{
			bits += modulus;
		}

		if (signed && bits >= (BigInteger.One << (width - 1)))
		{
			bits -= modulus;
		}

		return bits;
	}

	/// <summary>
	/// Checks a declaration-domain integer before forming its storage bits.
	/// Unlike ordinary arithmetic, enum discriminants cannot wrap into range.
	/// </summary>
	internal static ConstantResult FormEnumInteger(BigInteger integerValue, TypeSymbol storage)
	{
		var width = GetWidth(storage, null);
		if (width == 0)
		{
			return new ConstantInvalid(
				$"Enum underlying storage '{storage.Name}' requires a fixed-width integer type.",
				DiagnosticIds.InvalidUnderlyingStorageTypeForEnumAllowedStorageTypesIntUin);
		}

		var signed = TypeSymbol.IsSignedIntegerType(storage);
		var limit = BigInteger.One << (signed ? width - 1 : width);
		if (integerValue < (signed ? -limit : BigInteger.Zero) || integerValue >= limit)
		{
			return new ConstantInvalid(
				$"Enum value '{integerValue}' is outside the range of '{storage.Name}'.",
				DiagnosticIds.VariantInEnumMustBeAssignedACompileTimeConstantIntegerValue);
		}

		return new IntegerConstant(storage, integerValue, width);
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
			BigInteger? dividend = left is { } dividendValue ? Normalize(dividendValue, width, signed) : null;

			return ClassifyDivision(dividend, divisor, signed, width);
		}

		if (binding.IntegerEdgeCheckShiftCountDomain && binding.LeftConversion is { } conversion)
		{
			var width = GetWidth(conversion.ValueType, target);
			if (width != 0)
			{
				if (operand.Sign < 0 || operand >= width)
					return IntegerEdgeConstantFailure.InvalidShiftCount;
			}
		}

		return IntegerEdgeConstantFailure.None;
	}

	/// <summary>
	/// Evaluates an already selected builtin arithmetic operation, normalizing
	/// both operands before interpreting division or remainder and the result
	/// at its bound width before any destination conversion.
	/// </summary>
	internal static ConstantResult EvaluateArithmetic(ResolvedBinaryExpression binding, BigInteger left, BigInteger right, TargetContext? target)
	{
		if (GetSelectedArithmeticType(binding) is not { } type)
			return new ConstantUnsupported("Operation is not selected builtin integer arithmetic.");

		var width = GetWidth(type, target);
		if (width == 0)
			return new ConstantDependent("Integer operation requires the target width.", type.Identity);

		if (binding.IntegerEdgeCheckShiftCountDomain && binding.LeftConversion is { } conversion)
		{
			if (GetWidth(conversion.ValueType, target) == 0)
			{
				return new ConstantDependent("Shift requires the target width.", conversion.ValueType.Identity);
			}
		}

		var failure = ClassifyEdge(binding, left, right, target);
		if (failure != IntegerEdgeConstantFailure.None)
			return InvalidEdge(failure);

		var signed = !binding.UseUnsignedIntegerSemantics && TypeSymbol.IsSignedIntegerType(type);
		left = Normalize(left, width, signed);
		right = Normalize(right, width, signed);

		BigInteger result;
		switch (binding.Operator)
		{
			case "+":
			case "-":
			case "*":
			case "/":
			case "%":
				result = EvaluateMathematicalArithmetic(binding.Operator, left, right);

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
				var useArithmeticShift = binding.BuiltinOperatorKind == BuiltinBinaryOperatorKind.ShiftRightArithmetic;
				result = Normalize(left, width, useArithmeticShift) >> (int)right;

				break;

			default:
				return new ConstantUnsupported("Integer operator is not supported.");
		}

		return new IntegerConstant(
			type,
			Normalize(result, width, TypeSymbol.IsSignedIntegerType(type)),
			width);
	}

	/// <summary>
	/// Compares already normalized operands after their selected width
	/// conversion. Widening uses source signedness; the common predicate
	/// interprets the resulting bits as signed or unsigned.
	/// </summary>
	internal static ConstantResult EvaluateComparison(ResolvedBinaryExpression binding, BigInteger left, BigInteger right, TargetContext? target)
	{
		if (GetSelectedComparisonType(binding) is not { } type)
			return new ConstantUnsupported("Operation is not a selected integer comparison.");

		var width = GetWidth(type, target);
		if (width == 0)
			return new ConstantDependent("Integer comparison requires the target width.", type.Identity);

		var signed = !binding.IsUnsignedIntegerComparison;
		var comparison = Normalize(left, width, signed).CompareTo(Normalize(right, width, signed));

		return new BooleanConstant(binding.Operator switch
		{
			"==" => comparison == 0,
			"!=" => comparison != 0,
			"<" => comparison < 0,
			"<=" => comparison <= 0,
			">" => comparison > 0,
			">=" => comparison >= 0,
			_ => throw new InvalidOperationException("Unsupported integer comparison."),
		});
	}

	/// <summary>
	/// The existing extent language uses signed 64-bit intermediate values,
	/// not ordinary fixed-width expression promotions. Check every result
	/// before it can become a valid physical size.
	/// </summary>
	internal static ConstantResult EvaluateCheckedExtent(string op, long left, long right)
	{
		if (op is not ("+" or "-" or "*" or "/" or "%"))
			return new ConstantUnsupported("Operation is not admitted by checked extent arithmetic.");

		if (op is "/" or "%")
		{
			var failure = ClassifyDivision(left, right, true, 64);
			if (failure != IntegerEdgeConstantFailure.None)
				return InvalidEdge(failure);
		}

		return FormExtent(EvaluateMathematicalArithmetic(op, left, right));
	}

	/// <summary>
	/// Reject overflow rather than truncate an extent intermediate.
	/// </summary>
	internal static ConstantResult FormExtent(BigInteger integerValue)
	{
		if (integerValue < long.MinValue || integerValue > long.MaxValue)
			return new ConstantInvalid("Checked extent arithmetic overflow.");

		return new IntegerConstant(TypeSymbol.Long, integerValue, 64);
	}

	/// <summary>
	/// Returns the selected integer result type when the descriptor names an
	/// admitted builtin integer arithmetic, bitwise or shift operation.
	/// </summary>
	private static TypeSymbol? GetSelectedArithmeticType(ResolvedBinaryExpression binding)
	{
		if (!binding.IsSuccess || binding.IsUserDefined)
			return null;

		if (binding.BuiltinOperatorKind is not (
			BuiltinBinaryOperatorKind.IntegerArithmetic
			or BuiltinBinaryOperatorKind.IntegerBitwise
			or BuiltinBinaryOperatorKind.ShiftLeft
			or BuiltinBinaryOperatorKind.ShiftRightArithmetic
			or BuiltinBinaryOperatorKind.ShiftRightLogical))
		{
			return null;
		}

		if (binding.OperationType is not { } type)
			return null;

		if (!TypeSymbol.IsIntegerType(type))
			return null;

		return type;
	}

	/// <summary>
	/// Returns the selected integer result type when the descriptor names an
	/// admitted builtin integer comparison.
	/// </summary>
	private static TypeSymbol? GetSelectedComparisonType(ResolvedBinaryExpression binding)
	{
		if (!binding.IsSuccess || binding.IsUserDefined)
			return null;

		if (binding.BuiltinOperatorKind != BuiltinBinaryOperatorKind.IntegerComparison)
			return null;

		if (binding.OperationType is not { } type)
			return null;

		if (!TypeSymbol.IsIntegerType(type))
			return null;

		return type;
	}

	/// <summary>
	/// Retains the existing diagnostic identity of an invalid primitive edge.
	/// </summary>
	private static ConstantInvalid InvalidEdge(IntegerEdgeConstantFailure failure)
	{
		return failure switch
		{
			IntegerEdgeConstantFailure.DivisionByZero =>
				new("Integer division or remainder by zero.", DiagnosticIds.DivisionByZeroConstant),
			IntegerEdgeConstantFailure.SignedMinDivMinusOne =>
				new("Signed minimum divided by minus one.", DiagnosticIds.SignedMinDivisionOverflow),
			IntegerEdgeConstantFailure.InvalidShiftCount =>
				new("Integer shift count is outside its domain.", DiagnosticIds.InvalidShiftCountConstant),
			_ => throw new InvalidOperationException("Expected an invalid integer edge."),
		};
	}

	/// <summary>
	/// Shared division and remainder edge predicate. The inputs already have
	/// the selected arithmetic interpretation; the extent policy uses signed 64 bits.
	/// </summary>
	private static IntegerEdgeConstantFailure ClassifyDivision(BigInteger? left, BigInteger right, bool signed, int width)
	{
		if (right.IsZero)
			return IntegerEdgeConstantFailure.DivisionByZero;

		if (signed && right == -1)
		{
			if (left is { } dividend && dividend == -(BigInteger.One << (width - 1)))
				return IntegerEdgeConstantFailure.SignedMinDivMinusOne;
		}

		return IntegerEdgeConstantFailure.None;
	}

	/// <summary>
	/// Single exact arithmetic implementation. The caller selects the operation,
	/// checks division edges and applies either wrapping or checked extent policy.
	/// </summary>
	private static BigInteger EvaluateMathematicalArithmetic(string op, BigInteger left, BigInteger right)
	{
		return op switch
		{
			"+" => left + right,
			"-" => left - right,
			"*" => left * right,
			"/" => left / right,
			"%" => left % right,
			_ => throw new InvalidOperationException("Unsupported integer arithmetic operation."),
		};
	}
}
