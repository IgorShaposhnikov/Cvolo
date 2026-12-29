using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A string literal expression holding its decoded string value.
/// </summary>
public sealed class StringLiteralExpressionSyntax(TextSpan span, string value) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a string literal expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.StringLiteralExpression;

	/// <summary>
	/// The decoded string value.
	/// </summary>
	public string Value { get; } = value;

	/// <summary>
	/// String literals have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
