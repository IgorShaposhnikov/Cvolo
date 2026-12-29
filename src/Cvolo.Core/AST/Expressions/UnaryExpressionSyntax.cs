using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A unary operator expression with an operator and a single operand.
/// </summary>
public sealed class UnaryExpressionSyntax(TextSpan span, string op, ExpressionSyntax operand) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a unary expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.UnaryExpression;

	/// <summary>
	/// The written unary operator text.
	/// </summary>
	public string Operator { get; } = op;

	/// <summary>
	/// The operand expression.
	/// </summary>
	public ExpressionSyntax Operand { get; } = operand;

	/// <summary>
	/// Returns the operand expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Operand;
	}
}
