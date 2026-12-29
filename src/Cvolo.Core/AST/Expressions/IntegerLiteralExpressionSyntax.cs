using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// An integer literal. <see cref="Value"/> always holds the magnitude; the
/// result is sized by <see cref="LiteralType"/> ("uint"/"long"/"ulong"), or
/// inferred from range when it is null.
/// </summary>
public sealed class IntegerLiteralExpressionSyntax(TextSpan span, ulong value, string? literalType = null) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of an integer literal expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.IntegerLiteralExpression;

	/// <summary>
	/// The magnitude of the integer literal.
	/// </summary>
	public ulong Value { get; } = value;

	/// <summary>
	/// The explicit literal type suffix, or null when the type is inferred from range.
	/// </summary>
	public string? LiteralType { get; } = literalType;

	/// <summary>
	/// Integer literals have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
