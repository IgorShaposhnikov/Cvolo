using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

public sealed class CharacterLiteralExpressionSyntax(TextSpan span, int value) : ExpressionSyntax(span)
{
	public override SyntaxKind Kind => SyntaxKind.CharLiteralExpression;

	/// <summary>
	/// Unicode scalar value denoted by the literal, or zero for a recovered malformed literal.
	/// </summary>
	public int Value { get; } = value;

	public override IEnumerable<SyntaxNode> GetChildren() => [];
}
