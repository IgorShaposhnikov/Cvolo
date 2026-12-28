using System.Numerics;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Constants;

/// <summary>
/// A concrete floating value with its selected semantic format and exact bits.
/// Widening binary32 to binary64 preserves its already rounded source value.
/// </summary>
internal readonly struct FloatingConstant
{
	/// <summary>
	/// Stores exact IEEE bits together with their selected floating semantic type.
	/// </summary>
	private FloatingConstant(TypeSymbol type, ulong bits)
	{
		Type = type;
		Bits = bits;
	}

	/// <summary>
	/// The selected floating semantic type that defines the bit width.
	/// </summary>
	internal TypeSymbol Type { get; }

	/// <summary>
	/// The exact IEEE bit pattern for <see cref="Type"/>.
	/// </summary>
	internal ulong Bits { get; }

	/// <summary>
	/// Decodes the exact bits as the widest IEEE value of the selected type.
	/// </summary>
	internal double Value
	{
		get => Type.Equals(TypeSymbol.Float)
			? BitConverter.Int32BitsToSingle(unchecked((int)Bits))
			: BitConverter.Int64BitsToDouble(unchecked((long)Bits));
	}

	/// <summary>
	/// Forms a floating constant at the specified precision, including signed zero.
	/// </summary>
	/// <param name="value">
	/// The mathematical value to round to the requested destination precision.
	/// </param>
	/// <param name="type">
	/// The destination floating type, which must be <c>float</c> or <c>double</c>.
	/// </param>
	/// <returns>
	/// A constant containing the exact IEEE bits of the rounded value.
	/// </returns>
	internal static FloatingConstant FromDouble(double value, TypeSymbol type)
	{
		if (type.Equals(TypeSymbol.Float))
			return FromSingle((float)value);

		if (!type.Equals(TypeSymbol.Double))
			throw new ArgumentException("Expected a floating type.", nameof(type));

		return new FloatingConstant(type, unchecked((ulong)BitConverter.DoubleToInt64Bits(value)));
	}

	/// <summary>
	/// Rounds a single-precision value into its exact IEEE storage bits.
	/// </summary>
	/// <returns>
	/// A constant whose selected type is <c>float</c>.
	/// </returns>
	private static FloatingConstant FromSingle(float value)
	{
		return new FloatingConstant(TypeSymbol.Float, unchecked((uint)BitConverter.SingleToInt32Bits(value)));
	}

	/// <summary>
	/// Converts a normalized Cvolo integer directly to its destination format.
	/// Integer-to-binary32 must not round through an intermediate binary64.
	/// </summary>
	/// <param name="value">
	/// The normalized integer magnitude or signed value to convert directly.
	/// </param>
	/// <param name="type">
	/// The destination floating type that determines the rounding precision.
	/// </param>
	/// <returns>
	/// A constant containing the exact IEEE bits at the destination precision.
	/// </returns>
	internal static FloatingConstant FromInteger(BigInteger value, TypeSymbol type)
	{
		if (value.Sign < 0)
		{
			var signed = (long)value;

			return type.Equals(TypeSymbol.Float) ? FromSingle((float)signed) : FromDouble(signed, type);
		}

		var unsigned = (ulong)value;

		return type.Equals(TypeSymbol.Float) ? FromSingle((float)unsigned) : FromDouble(unsigned, type);
	}

	/// <summary>
	/// Interprets the selected primitive operation at its own precision.
	/// Both operands have already undergone their selected numeric conversions.
	/// </summary>
	internal static FloatingConstant EvaluateArithmetic(ResolvedBinaryExpression binding, FloatingConstant left, FloatingConstant right)
	{
		var operationType = GetSelectedOperationType(
			binding,
			BuiltinBinaryOperatorKind.FloatingArithmetic,
			left,
			right);

		if (operationType is null)
		{
			throw new InvalidOperationException("Floating arithmetic requires the selected operation and converted operands.");
		}

		if (operationType.Equals(TypeSymbol.Float))
		{
			var leftValue = (float)left.Value;
			var rightValue = (float)right.Value;
			var result = binding.Operator switch
			{
				"+" => leftValue + rightValue,
				"-" => leftValue - rightValue,
				"*" => leftValue * rightValue,
				"/" => leftValue / rightValue,
				"%" => leftValue % rightValue,
				_ => throw new InvalidOperationException("Unsupported floating operation.")
			};

			return FromSingle(result);
		}

		var leftDouble = left.Value;
		var rightDouble = right.Value;
		var doubleResult = binding.Operator switch
		{
			"+" => leftDouble + rightDouble,
			"-" => leftDouble - rightDouble,
			"*" => leftDouble * rightDouble,
			"/" => leftDouble / rightDouble,
			"%" => leftDouble % rightDouble,
			_ => throw new InvalidOperationException("Unsupported floating operation.")
		};

		return FromDouble(doubleResult, operationType);
	}

	/// <summary>
	/// Uses the ordered IEEE predicates selected by ordinary runtime lowering.
	/// All comparisons, including inequality, are false for a NaN operand.
	/// </summary>
	internal static BooleanConstant EvaluateComparison(ResolvedBinaryExpression binding, FloatingConstant left, FloatingConstant right)
	{
		var operationType = GetSelectedOperationType(
			binding,
			BuiltinBinaryOperatorKind.FloatingComparison,
			left,
			right);

		if (operationType is null)
		{
			throw new InvalidOperationException(
				"Floating comparison requires the selected operation and converted operands.");
		}

		var leftValue = left.Value;
		var rightValue = right.Value;
		if (double.IsNaN(leftValue) || double.IsNaN(rightValue))
			return new BooleanConstant(false);

		return new BooleanConstant(binding.Operator switch
		{
			"==" => leftValue == rightValue,
			"!=" => leftValue != rightValue,
			"<" => leftValue < rightValue,
			"<=" => leftValue <= rightValue,
			">" => leftValue > rightValue,
			">=" => leftValue >= rightValue,
			_ => throw new InvalidOperationException("Unsupported floating comparison.")
		});
	}

	/// <summary>
	/// Validates that a binding is a successful selected floating operation over
	/// operands already converted to its operation type.
	/// </summary>
	/// <param name="operatorKind">
	/// The primitive floating operator family expected for the operation.
	/// </param>
	/// <returns>
	/// The selected operation type shared by the binding and both operands, or
	/// <see langword="null"/> when the binding does not match the expected shape.
	/// </returns>
	private static TypeSymbol? GetSelectedOperationType(
		ResolvedBinaryExpression binding,
		BuiltinBinaryOperatorKind operatorKind,
		FloatingConstant left,
		FloatingConstant right)
	{
		if (!binding.IsSuccess)
			return null;

		if (binding.IsUserDefined)
			return null;

		if (binding.BuiltinOperatorKind != operatorKind)
			return null;

		if (binding.OperationType is not { } operationType)
			return null;

		if (!left.Type.Equals(operationType))
			return null;

		if (!right.Type.Equals(operationType))
			return null;

		return operationType;
	}
}
