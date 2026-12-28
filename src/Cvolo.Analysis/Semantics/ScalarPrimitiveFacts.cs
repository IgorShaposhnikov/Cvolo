using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Primitive categories shared by selected scalar descriptors and their
/// frozen HIR verifier. Native width is supplied by the binding target;
/// character storage retains the existing scalar contract.
/// </summary>
public static class ScalarPrimitiveFacts
{
	/// <summary>
	/// Checks whether the primitive is a signed integer type, including native signed integers.
	/// </summary>
	internal static bool IsSignedInteger(TypeIdentity type)
	{
		return type.Primitive is PrimitiveKind.SByte or PrimitiveKind.Short or PrimitiveKind.Int or PrimitiveKind.Long or PrimitiveKind.NInt;
	}

	/// <summary>
	/// Checks whether the primitive is an integer type that participates in numeric arithmetic.
	/// </summary>
	internal static bool IsNumericInteger(TypeIdentity type)
	{
		if (IsSignedInteger(type))
		{
			return true;
		}

		return type.Primitive is PrimitiveKind.Byte or PrimitiveKind.UShort or PrimitiveKind.UInt
			or PrimitiveKind.ULong or PrimitiveKind.NUInt;
	}

	/// <summary>
	/// Checks whether the primitive is any integer type, including character types.
	/// </summary>
	internal static bool IsInteger(TypeIdentity type)
	{
		return IsNumericInteger(type) || type.Primitive is PrimitiveKind.Char or PrimitiveKind.NChar;
	}

	/// <summary>
	/// True when the primitive participates in ordinary numeric arithmetic.
	/// </summary>
	internal static bool IsArithmeticInteger(TypeIdentity type)
	{
		return IsNumericInteger(type);
	}

	/// <summary>
	/// Checks whether the primitive is one of the floating-point types.
	/// </summary>
	internal static bool IsFloating(TypeIdentity type)
	{
		return type.Primitive is PrimitiveKind.Float or PrimitiveKind.Double;
	}

	/// <summary>
	/// Identifies the scalar primitives shared by binding and physical lowering.
	/// </summary>
	public static bool IsScalar(TypeIdentity type)
	{
		if (IsInteger(type))
		{
			return true;
		}

		if (IsFloating(type))
		{
			return true;
		}

		return type.Primitive == PrimitiveKind.Bool;
	}

	/// <summary>
	/// Returns the bit width of an integer or character primitive, or zero when it is not an integer type.
	/// </summary>
	internal static int IntegerWidth(TypeIdentity type, int nativeBits)
	{
		return type.Primitive switch
		{
			PrimitiveKind.Byte or PrimitiveKind.SByte or PrimitiveKind.NChar => 8,
			PrimitiveKind.Char => 32,
			PrimitiveKind.Short or PrimitiveKind.UShort => 16,
			PrimitiveKind.Int or PrimitiveKind.UInt => 32,
			PrimitiveKind.Long or PrimitiveKind.ULong => 64,
			PrimitiveKind.NInt or PrimitiveKind.NUInt when nativeBits is 32 or 64 => nativeBits,
			_ => 0
		};
	}
}
