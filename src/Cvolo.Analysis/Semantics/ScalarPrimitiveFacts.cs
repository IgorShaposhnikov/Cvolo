using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Primitive categories shared by selected scalar descriptors and their
/// frozen HIR verifier. Native width is supplied by the binding target;
/// character storage retains the current pre-INC10 contract.
/// </summary>
public static class ScalarPrimitiveFacts
{
	internal static bool IsSignedInteger(TypeIdentity type)
	{
		return type.Primitive is PrimitiveKind.SByte or PrimitiveKind.Short or PrimitiveKind.Int or PrimitiveKind.Long or PrimitiveKind.NInt;
	}

	internal static bool IsNumericInteger(TypeIdentity type)
	{
		return IsSignedInteger(type) || type.Primitive is PrimitiveKind.Byte or PrimitiveKind.UShort or PrimitiveKind.UInt
			or PrimitiveKind.ULong or PrimitiveKind.NUInt;
	}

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

	internal static bool IsFloating(TypeIdentity type)
	{
		return type.Primitive is PrimitiveKind.Float or PrimitiveKind.Double;
	}

	/// <summary>
	/// Identifies the scalar primitives shared by binding and physical lowering.
	/// </summary>
	public static bool IsScalar(TypeIdentity type)
	{
		return IsInteger(type) || IsFloating(type) || type.Primitive == PrimitiveKind.Bool;
	}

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
