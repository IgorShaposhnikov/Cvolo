using System.Globalization;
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
	public ExpressionSyntax CreateExpression(TextSpan span)
		=> Kind switch
		{
			BoundDefaultArgumentKind.Integer => CreateIntegerExpression(span),
			BoundDefaultArgumentKind.Boolean => new BooleanLiteralExpressionSyntax(span, bool.Parse(Value)),
			BoundDefaultArgumentKind.Character => new CharacterLiteralExpressionSyntax(span, char.Parse(Value)),
			BoundDefaultArgumentKind.Floating => new DoubleLiteralExpressionSyntax(
				span,
				double.Parse(Value, CultureInfo.InvariantCulture),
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
