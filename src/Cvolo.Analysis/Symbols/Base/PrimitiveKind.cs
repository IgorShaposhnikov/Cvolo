namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Primitive semantic categories, independent of their spelling and target representation.
/// Numeric values are part of the external type key schema.
/// </summary>
public enum PrimitiveKind
{
	None = 0,
	Void = 1,
	Int = 2,
	UInt = 3,
	Long = 4,
	ULong = 5,
	Short = 6,
	UShort = 7,
	Byte = 8,
	SByte = 9,
	NInt = 10,
	NUInt = 11,
	Float = 12,
	Double = 13,
	Bool = 14,
	String = 15,
	Char = 16,
	Null = 17,
	NChar = 18
}
