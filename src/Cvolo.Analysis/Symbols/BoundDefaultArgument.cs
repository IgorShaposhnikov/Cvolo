using System.Globalization;
using System.Numerics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Symbols;

/// <summary>The canonical value shape stored for a bound ordinary parameter default.</summary>
public enum BoundDefaultArgumentKind
{
	Integer,
	Boolean,
	Character,
	Floating,
	String,
	DefaultValue,
	EnumValue,
}

/// <summary>
/// A declaration-bound, caller-independent ordinary default. The stored value is canonical: a
/// caller never re-evaluates the declaration expression in its own lexical scope. A fresh syntax
/// node is created for each insertion so AST ownership stays local to the selected call.
/// </summary>
public sealed record BoundDefaultArgument(
	BoundDefaultArgumentKind Kind,
	string TypeName,
	string Value,
	string? EnumTypeName = null)
{
	/// <summary>
	/// Exact binary32/binary64 payload, encoded in invariant hexadecimal.
	/// Legacy metadata without this additive field retains its roundtrip text.
	/// </summary>
	public string? FloatingBits { get; init; }

	/// <summary>
	/// Stable producer type identity and exact variant storage bits.
	/// Detached and legacy defaults may lack the external key.
	/// </summary>
	public string? EnumIdentity { get; init; }
	public string? EnumBits { get; init; }

	public ExpressionSyntax CreateExpression(TextSpan span)
		=> Kind switch
		{
			BoundDefaultArgumentKind.Integer => CreateIntegerExpression(span),
			BoundDefaultArgumentKind.Boolean => new BooleanLiteralExpressionSyntax(span, bool.Parse(Value)),
			BoundDefaultArgumentKind.Character => new CharacterLiteralExpressionSyntax(span, int.Parse(Value, CultureInfo.InvariantCulture)),
			BoundDefaultArgumentKind.Floating => new DoubleLiteralExpressionSyntax(
				span,
				GetFloatingValue(),
				string.Equals(TypeName, "float", StringComparison.Ordinal)),
			BoundDefaultArgumentKind.String => new StringLiteralExpressionSyntax(span, Value),
			BoundDefaultArgumentKind.DefaultValue => new DefaultExpressionSyntax(span, TypeName),
			BoundDefaultArgumentKind.EnumValue => new MemberAccessExpressionSyntax(
				span,
				new IdentifierExpressionSyntax(span, EnumTypeName ?? TypeName),
				Value),
			_ => throw new InvalidOperationException($"Unsupported bound default kind '{Kind}'."),
		};

	public string DisplayText
		=> Kind switch
		{
			BoundDefaultArgumentKind.String => $"\"{Value}\"",
			BoundDefaultArgumentKind.Character => $"'{Value}'",
			BoundDefaultArgumentKind.EnumValue => $"{(EnumTypeName ?? TypeName)}.{Value}",
			BoundDefaultArgumentKind.DefaultValue => TypeName == "default" ? "default" : $"default({TypeName})",
			_ => Value,
		};

	/// <summary>
	/// Validates the representation without resolving a type in the consumer's
	/// lexical environment. Native target width and nominal identity are checked
	/// by the declaration binding that consumes this payload.
	/// </summary>
	public bool HasValidPayload()
	{
		if (string.IsNullOrWhiteSpace(TypeName) || Value is null || (Kind != BoundDefaultArgumentKind.Floating && FloatingBits is not null))
			return false;

		if (Kind != BoundDefaultArgumentKind.EnumValue && (EnumTypeName is not null || EnumIdentity is not null || EnumBits is not null))
			return false;

		return Kind switch
		{
			BoundDefaultArgumentKind.Integer => IsValidInteger(),
			BoundDefaultArgumentKind.Boolean => TypeName == "bool" && Value is ("true" or "false"),
			BoundDefaultArgumentKind.Character => TypeName == "char" && int.TryParse(Value, NumberStyles.None, CultureInfo.InvariantCulture, out var scalar) && TypeSymbol.IsUnicodeScalar(scalar),
			BoundDefaultArgumentKind.Floating => TryGetFloatingValue(out _),
			BoundDefaultArgumentKind.String => TypeName == "string",
			BoundDefaultArgumentKind.DefaultValue => !string.IsNullOrWhiteSpace(Value),
			BoundDefaultArgumentKind.EnumValue => EnumTypeName == TypeName && !string.IsNullOrWhiteSpace(Value)
				&& (EnumIdentity is null || (EnumIdentity.StartsWith("type-key-v1:", StringComparison.Ordinal) && EnumBits is not null))
				&& (EnumBits is null || (EnumBits.Length == 16 && ulong.TryParse(EnumBits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))),
			_ => false
		};
	}

	/// <summary>
	/// Checks canonical decimal integer text against the fixed-width range or the portable
	/// 64-bit transport range for native integer payloads. The destination binding validates
	/// native values against the selected target width, including narrower 32-bit targets.
	/// </summary>
	private bool IsValidInteger()
	{
		var (width, signed) = TypeName switch
		{
			"sbyte" => (8, true),
			"byte" or "char" => (8, false),
			"short" => (16, true),
			"ushort" => (16, false),
			"int" => (32, true),
			"uint" => (32, false),
			"long" or "nint" => (64, true),
			"ulong" or "nuint" => (64, false),
			_ => (0, false)
		};

		if (width == 0 || !BigInteger.TryParse(Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
			|| value.ToString(CultureInfo.InvariantCulture) != Value)
		{
			return false;
		}

		var limit = BigInteger.One << (signed ? width - 1 : width);
		return value >= (signed ? -limit : BigInteger.Zero) && value < limit;
	}

	/// <summary>
	/// Decodes exact bits and verifies that the accompanying display text
	/// describes the same destination value, including the sign of zero.
	/// </summary>
	private bool TryGetFloatingValue(out double value)
	{
		value = 0;
		if (TypeName is not ("float" or "double")
			|| !double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var text))
		{
			return false;
		}

		var single = TypeName == "float";
		if (FloatingBits is null)
		{
			value = single ? (double)(float)text : text;
			return true;
		}

		if (FloatingBits.Length != (single ? 8 : 16)
			|| !ulong.TryParse(FloatingBits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var bits))
		{
			return false;
		}

		value = single ? BitConverter.Int32BitsToSingle(unchecked((int)bits)) : BitConverter.Int64BitsToDouble(unchecked((long)bits));
		var expected = single ? (double)(float)text : text;
		return double.IsNaN(value) ? double.IsNaN(expected) : BitConverter.DoubleToInt64Bits(value) == BitConverter.DoubleToInt64Bits(expected);
	}

	private double GetFloatingValue()
	{
		if (TryGetFloatingValue(out var value))
			return value;

		throw new InvalidOperationException("Invalid canonical floating default payload.");
	}

	private ExpressionSyntax CreateIntegerExpression(TextSpan span)
	{
		var negative = Value.StartsWith('-');
		var magnitude = ulong.Parse(negative ? Value[1..] : Value, CultureInfo.InvariantCulture);
		var literal = new IntegerLiteralExpressionSyntax(span, magnitude, NumericLiteralType(TypeName));
		ExpressionSyntax value = negative ? new UnaryExpressionSyntax(span, "-", literal) : literal;
		if (TypeName is "nint" or "nuint")
		{
			return new UnaryExpressionSyntax(span, $"({TypeName})", value);
		}

		return value;
	}

	private static string? NumericLiteralType(string typeName)
		=> typeName switch
		{
			"uint" => "uint",
			"long" => "long",
			"ulong" => "ulong",
			"nint" => "long",
			"nuint" => "ulong",
			_ => null,
		};
}
