using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A binary operator expression with left and right operands.
/// </summary>
public sealed class BinaryExpressionSyntax(TextSpan span, ExpressionSyntax left, string op, ExpressionSyntax right) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a binary expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.BinaryExpression;

	/// <summary>
	/// The left operand expression.
	/// </summary>
	public ExpressionSyntax Left { get; } = left;

	/// <summary>
	/// The written operator text.
	/// </summary>
	public string Operator { get; } = op;

	/// <summary>
	/// The right operand expression.
	/// </summary>
	public ExpressionSyntax Right { get; } = right;

	/// <summary>
	/// Returns the left and right operand expressions as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Left;
		yield return Right;
	}
}
