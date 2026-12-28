namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Primitive semantic categories, independent of their spelling and target representation.
/// Numeric values are part of the external type key schema.
/// </summary>
public enum PrimitiveKind
{
	/// <summary>
	/// Marks a type that is not a built-in primitive.
	/// </summary>
	None = 0,

	/// <summary>
	/// The void return type.
	/// </summary>
	Void = 1,

	/// <summary>
	/// The signed 32-bit integer type.
	/// </summary>
	Int = 2,

	/// <summary>
	/// The unsigned 32-bit integer type.
	/// </summary>
	UInt = 3,

	/// <summary>
	/// The signed 64-bit integer type.
	/// </summary>
	Long = 4,

	/// <summary>
	/// The unsigned 64-bit integer type.
	/// </summary>
	ULong = 5,

	/// <summary>
	/// The signed 16-bit integer type.
	/// </summary>
	Short = 6,

	/// <summary>
	/// The unsigned 16-bit integer type.
	/// </summary>
	UShort = 7,

	/// <summary>
	/// The unsigned 8-bit integer type.
	/// </summary>
	Byte = 8,

	/// <summary>
	/// The signed 8-bit integer type.
	/// </summary>
	SByte = 9,

	/// <summary>
	/// The target-sized signed native integer type.
	/// </summary>
	NInt = 10,

	/// <summary>
	/// The target-sized unsigned native integer type.
	/// </summary>
	NUInt = 11,

	/// <summary>
	/// The 32-bit IEEE floating-point type.
	/// </summary>
	Float = 12,

	/// <summary>
	/// The 64-bit IEEE floating-point type.
	/// </summary>
	Double = 13,

	/// <summary>
	/// The boolean truth-value type.
	/// </summary>
	Bool = 14,

	/// <summary>
	/// The immutable UTF-16 string type.
	/// </summary>
	String = 15,

	/// <summary>
	/// The Unicode scalar character type.
	/// </summary>
	Char = 16,

	/// <summary>
	/// The type of the null literal.
	/// </summary>
	Null = 17,

	/// <summary>
	/// The native C character type.
	/// </summary>
	NChar = 18
}
