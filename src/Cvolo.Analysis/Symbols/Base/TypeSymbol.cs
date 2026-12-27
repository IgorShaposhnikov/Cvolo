using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.Symbols.Base;

public class TypeSymbol(string name, TypeIdentity? identity = null) : IEquatable<TypeSymbol>
{
	public virtual string Name { get; } = name;

	/// <summary>
	/// Immutable semantic key; display names and completed declaration facts do not participate in equality.
	/// </summary>
	public TypeIdentity Identity { get; } = identity ?? TypeIdentity.NewDeclaration();

	/// <summary>
	/// The definition and bound arguments of a dependent application, separate from its display name.
	/// Null for ordinary declarations and concrete runtime types.
	/// </summary>
	public OpenGenericApplication? OpenApplication { get; internal init; }

	/// <summary>
	/// Declaration-bound Error attribute, propagated to applications of that declaration.
	/// </summary>
	internal bool IsDeclaredError { get; set; }

	private Visibility _visibility = Visibility.Internal;
	/// <summary>
	/// Effective declaration visibility. Shared primitive descriptors have
	/// no declaration visibility to change and must remain immutable across
	/// compilation universes. Nominal symbols retain builder-local visibility.
	/// </summary>
	public Visibility Visibility
	{
		get => _visibility;
		set
		{
			if (Identity.Primitive != PrimitiveKind.None)
			{
				if (value != _visibility)
					throw new InvalidOperationException("Cannot change visibility of a primitive type.");

				return;
			}

			_visibility = value;
		}
	}

	public static readonly TypeSymbol Void = new("void", TypeIdentity.ForPrimitive(PrimitiveKind.Void));
	public static readonly TypeSymbol Int = new("int", TypeIdentity.ForPrimitive(PrimitiveKind.Int));
	public static readonly TypeSymbol UInt = new("uint", TypeIdentity.ForPrimitive(PrimitiveKind.UInt));
	public static readonly TypeSymbol Long = new("long", TypeIdentity.ForPrimitive(PrimitiveKind.Long));
	public static readonly TypeSymbol ULong = new("ulong", TypeIdentity.ForPrimitive(PrimitiveKind.ULong));
	public static readonly TypeSymbol Short = new("short", TypeIdentity.ForPrimitive(PrimitiveKind.Short));
	public static readonly TypeSymbol UShort = new("ushort", TypeIdentity.ForPrimitive(PrimitiveKind.UShort));
	public static readonly TypeSymbol Byte = new("byte", TypeIdentity.ForPrimitive(PrimitiveKind.Byte));
	public static readonly TypeSymbol SByte = new("sbyte", TypeIdentity.ForPrimitive(PrimitiveKind.SByte));
	public static readonly TypeSymbol NInt = new("nint", TypeIdentity.ForPrimitive(PrimitiveKind.NInt));
	public static readonly TypeSymbol NUInt = new("nuint", TypeIdentity.ForPrimitive(PrimitiveKind.NUInt));
	public static readonly TypeSymbol Float = new("float", TypeIdentity.ForPrimitive(PrimitiveKind.Float));
	public static readonly TypeSymbol Double = new("double", TypeIdentity.ForPrimitive(PrimitiveKind.Double));
	public static readonly TypeSymbol Bool = new("bool", TypeIdentity.ForPrimitive(PrimitiveKind.Bool));
	public static readonly TypeSymbol String = new("string", TypeIdentity.ForPrimitive(PrimitiveKind.String));
	public static readonly TypeSymbol Char = new("char", TypeIdentity.ForPrimitive(PrimitiveKind.Char));
	public static readonly TypeSymbol NChar = new("nchar", TypeIdentity.ForPrimitive(PrimitiveKind.NChar));
	public static readonly TypeSymbol Null = new("null", TypeIdentity.ForPrimitive(PrimitiveKind.Null));

	public static TypeSymbol? FromName(string name) => name switch
	{
		"void" => Void,
		"int" => Int,
		"uint" => UInt,
		"long" => Long,
		"ulong" => ULong,
		"short" => Short,
		"ushort" => UShort,
		"byte" => Byte,
		"sbyte" => SByte,
		"nint" => NInt,
		"nuint" => NUInt,
		"float" => Float,
		"double" => Double,
		"bool" => Bool,
		"string" => String,
		"char" => Char,
		"nchar" => NChar,
		"null" => Null,
		_ => null,
	};

	public static bool IsSignedIntegerType(TypeSymbol t)
	{
		return t.Identity.Primitive is PrimitiveKind.SByte or PrimitiveKind.Short or PrimitiveKind.Int or PrimitiveKind.Long or PrimitiveKind.NInt;
	}

	public static bool IsIntegerType(TypeSymbol t)
	{
		return IsNumericIntegerType(t) || t.Identity.Primitive is PrimitiveKind.Char or PrimitiveKind.NChar;
	}

	/// <summary>
	/// True for ordinary numeric integer types that participate in arithmetic and numeric overloads.
	/// Unicode scalar char and native C character nchar are intentionally excluded.
	/// </summary>
	public static bool IsArithmeticIntegerType(TypeSymbol t)
	{
		return IsNumericIntegerType(t);
	}

	public static bool IsCharacterType(TypeSymbol t)
	{
		return t.Identity.Primitive is PrimitiveKind.Char or PrimitiveKind.NChar;
	}

	/// <summary>
	/// True when an explicit scalar value is a valid Unicode scalar for the Cvolo char type.
	/// Surrogates and values above U+10FFFF are rejected.
	/// </summary>
	public static bool IsUnicodeScalar(int value)
	{
		return value >= 0 && value <= 0x10FFFF && (value < 0xD800 || value > 0xDFFF);
	}

	public static bool IsNumericIntegerType(TypeSymbol t)
	{
		return t.Identity.Primitive is PrimitiveKind.SByte or PrimitiveKind.Byte or PrimitiveKind.Short or PrimitiveKind.UShort or PrimitiveKind.Int or PrimitiveKind.UInt or PrimitiveKind.Long or PrimitiveKind.ULong or PrimitiveKind.NInt or PrimitiveKind.NUInt;
	}

	public static bool IsFloatingPointType(TypeSymbol t)
	{
		return t.Identity.Primitive is PrimitiveKind.Float or PrimitiveKind.Double;
	}

	/// <summary>Semantic type of an ordinary integer literal, including suffixes.</summary>
	public static TypeSymbol IntegerLiteralType(ulong value, string? literalType)
	{
		return literalType switch
		{
			"uint" => UInt,
			"long" => Long,
			"ulong" => ULong,
			_ => value <= (ulong)int.MaxValue ? Int : Long,
		};
	}

	public static int IntegerBitWidth(TypeSymbol t) => t.Identity.Primitive switch
	{
		PrimitiveKind.SByte or PrimitiveKind.Byte or PrimitiveKind.NChar => 8,
		PrimitiveKind.Char => 32,
		PrimitiveKind.Short or PrimitiveKind.UShort => 16,
		PrimitiveKind.Int or PrimitiveKind.UInt => 32,
		PrimitiveKind.Long or PrimitiveKind.ULong => 64,
		PrimitiveKind.NInt or PrimitiveKind.NUInt => throw new InvalidOperationException("Native integer width requires a target context."),
		_ => 0,
	};

	public bool Equals(TypeSymbol? other)
	{
		return other is not null && Identity.Equals(other.Identity);
	}

	public sealed override bool Equals(object? obj)
	{
		return Equals(obj as TypeSymbol);
	}

	public sealed override int GetHashCode()
	{
		return Identity.GetHashCode();
	}
	public override string ToString() => Name;
}
