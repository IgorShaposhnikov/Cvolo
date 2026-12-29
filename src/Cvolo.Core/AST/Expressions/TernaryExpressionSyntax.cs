using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A conditional ternary expression with condition, then branch, and else branch.
/// </summary>
public sealed class TernaryExpressionSyntax(
	TextSpan span,
	ExpressionSyntax condition,
	ExpressionSyntax thenExpression,
	ExpressionSyntax elseExpression) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a ternary expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.TernaryExpression;

	/// <summary>
	/// The condition evaluated to choose a branch.
	/// </summary>
	public ExpressionSyntax Condition { get; } = condition;

	/// <summary>
	/// The expression selected when the condition is true.
	/// </summary>
	public ExpressionSyntax ThenExpression { get; } = thenExpression;

	/// <summary>
	/// The expression selected when the condition is false.
	/// </summary>
	public ExpressionSyntax ElseExpression { get; } = elseExpression;

	/// <summary>
	/// Returns the condition and both branches as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Condition;
		yield return ThenExpression;
		yield return ElseExpression;
	}
}
