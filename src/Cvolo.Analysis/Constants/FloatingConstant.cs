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
	private FloatingConstant(TypeSymbol type, ulong bits)
	{
		Type = type;
		Bits = bits;
	}

	internal TypeSymbol Type { get; }
	internal ulong Bits { get; }
	internal double Value => Type.Equals(TypeSymbol.Float)
		? BitConverter.Int32BitsToSingle(unchecked((int)Bits))
		: BitConverter.Int64BitsToDouble(unchecked((long)Bits));

	/// <summary>
	/// Forms a floating constant at the specified precision, including signed zero.
	/// </summary>
	internal static FloatingConstant FromDouble(double value, TypeSymbol type)
	{
		if (type.Equals(TypeSymbol.Float))
			return FromSingle((float)value);

		if (!type.Equals(TypeSymbol.Double))
			throw new ArgumentException("Expected a floating type.", nameof(type));

		return new FloatingConstant(type, unchecked((ulong)BitConverter.DoubleToInt64Bits(value)));
	}

	private static FloatingConstant FromSingle(float value)
	{
		return new FloatingConstant(TypeSymbol.Float, unchecked((uint)BitConverter.SingleToInt32Bits(value)));
	}

	/// <summary>
	/// Converts a normalized Cvolo integer directly to its destination format.
	/// Integer-to-binary32 must not round through an intermediate binary64.
	/// </summary>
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
		if (!binding.IsSuccess || binding.IsUserDefined || binding.BuiltinOperatorKind != BuiltinBinaryOperatorKind.FloatingArithmetic
			|| binding.OperationType is not { } type || !left.Type.Equals(type) || !right.Type.Equals(type))
		{
			throw new InvalidOperationException("Floating arithmetic requires the selected operation and converted operands.");
		}

		if (type.Equals(TypeSymbol.Float))
		{
			var l = (float)left.Value;
			var r = (float)right.Value;
			var result = binding.Operator switch
			{
				"+" => l + r,
				"-" => l - r,
				"*" => l * r,
				"/" => l / r,
				"%" => l % r,
				_ => throw new InvalidOperationException("Unsupported floating operation.")
			};

			return FromSingle(result);
		}

		var doubleLeft = left.Value;
		var doubleRight = right.Value;
		var doubleResult = binding.Operator switch
		{
			"+" => doubleLeft + doubleRight,
			"-" => doubleLeft - doubleRight,
			"*" => doubleLeft * doubleRight,
			"/" => doubleLeft / doubleRight,
			"%" => doubleLeft % doubleRight,
			_ => throw new InvalidOperationException("Unsupported floating operation.")
		};

		return FromDouble(doubleResult, type);
	}

	/// <summary>
	/// Uses the ordered IEEE predicates selected by ordinary runtime lowering.
	/// All comparisons, including inequality, are false for a NaN operand.
	/// </summary>
	internal static BooleanConstant EvaluateComparison(ResolvedBinaryExpression binding, FloatingConstant left, FloatingConstant right)
	{
		if (!binding.IsSuccess || binding.IsUserDefined || binding.BuiltinOperatorKind != BuiltinBinaryOperatorKind.FloatingComparison
			|| binding.OperationType is not { } type || !left.Type.Equals(type) || !right.Type.Equals(type))
		{
			throw new InvalidOperationException("Floating comparison requires the selected operation and converted operands.");
		}

		var l = left.Value;
		var r = right.Value;
		if (double.IsNaN(l) || double.IsNaN(r))
			return new BooleanConstant(false);

		return new BooleanConstant(binding.Operator switch
		{
			"==" => l == r,
			"!=" => l != r,
			"<" => l < r,
			"<=" => l <= r,
			">" => l > r,
			">=" => l >= r,
			_ => throw new InvalidOperationException("Unsupported floating comparison.")
		});
	}

}
