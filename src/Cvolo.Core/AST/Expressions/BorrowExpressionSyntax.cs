using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A borrow expression that creates a reference to its operand.
/// </summary>
public sealed class BorrowExpressionSyntax(TextSpan span, ExpressionSyntax expression, bool isMutable) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a borrow expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.BorrowExpression;

	/// <summary>
	/// The expression being borrowed.
	/// </summary>
	public ExpressionSyntax Expression { get; } = expression;

	/// <summary>
	/// True when the borrow is mutable.
	/// </summary>
	public bool IsMutable { get; } = isMutable;

	/// <summary>
	/// Returns the borrowed expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Expression;
	}
}
