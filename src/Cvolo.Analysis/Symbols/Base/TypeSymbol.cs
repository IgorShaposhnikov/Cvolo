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

	/// <summary>Effective visibility of this type declaration (struct/union/enum/interface/protocol).</summary>
	public Visibility Visibility { get; set; } = Visibility.Internal;

	public static readonly TypeSymbol Void = new("void");
	public static readonly TypeSymbol Int = new("int");
	public static readonly TypeSymbol UInt = new("uint");
	public static readonly TypeSymbol Long = new("long");
	public static readonly TypeSymbol ULong = new("ulong");
	public static readonly TypeSymbol Short = new("short");
	public static readonly TypeSymbol UShort = new("ushort");
	public static readonly TypeSymbol Byte = new("byte");
	public static readonly TypeSymbol SByte = new("sbyte");
	public static readonly TypeSymbol NInt = new("nint");
	public static readonly TypeSymbol NUInt = new("nuint");
	public static readonly TypeSymbol Float = new("float");
	public static readonly TypeSymbol Double = new("double");
	public static readonly TypeSymbol Bool = new("bool");
	public static readonly TypeSymbol String = new("string");
	public static readonly TypeSymbol Char = new("char");
	public static readonly TypeSymbol Null = new("null");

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
		"null" => Null,
		_ => null,
	};

	public static bool IsSignedIntegerType(TypeSymbol t) => t.Name switch
	{
		"sbyte" or "short" or "int" or "long" or "nint" => true,
		_ => false,
	};

	public static bool IsIntegerType(TypeSymbol t) => t.Name switch
	{
		"sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" or "nint" or "nuint" or "char" => true,
		_ => false,
	};

	public static bool IsNumericIntegerType(TypeSymbol t) => t.Name switch
	{
		"sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" or "nint" or "nuint" => true,
		_ => false,
	};

	public static bool IsFloatingPointType(TypeSymbol t) => t.Name switch
	{
		"float" or "double" => true,
		_ => false,
	};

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

	public static int IntegerBitWidth(TypeSymbol t) => t.Name switch
	{
		"sbyte" or "byte" or "char" => 8,
		"short" or "ushort" => 16,
		"int" or "uint" => 32,
		"long" or "ulong" or "nint" or "nuint" => 64,
		_ => 0,
	};

	public static int PrimitiveByteSize(TypeSymbol t) => t.Name switch
	{
		"bool" or "sbyte" or "byte" or "char" => 1,
		"short" or "ushort" => 2,
		"int" or "uint" or "float" => 4,
		"long" or "ulong" or "nint" or "nuint" or "double" or "string" => 8,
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
