using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A character literal expression holding its Unicode scalar value.
/// </summary>
public sealed class CharacterLiteralExpressionSyntax(TextSpan span, int value) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a character literal expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.CharLiteralExpression;

	/// <summary>
	/// Unicode scalar value denoted by the literal, or zero for a recovered malformed literal.
	/// </summary>
	public int Value { get; } = value;

	/// <summary>
	/// Character literals have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
