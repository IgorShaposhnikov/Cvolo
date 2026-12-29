using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A member access expression selecting a named member from an expression.
/// </summary>
public sealed class MemberAccessExpressionSyntax(TextSpan span, ExpressionSyntax expression, string memberName, string op = ".") : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a member access expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.MemberAccessExpression;

	/// <summary>
	/// The expression that owns the accessed member.
	/// </summary>
	public ExpressionSyntax Expression { get; } = expression;

	/// <summary>
	/// The accessed member name.
	/// </summary>
	public string MemberName { get; } = memberName;

	/// <summary>
	/// The written access operator, which defaults to a dot.
	/// </summary>
	public string Operator { get; } = op;

	/// <summary>
	/// Returns the owning expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Expression;
	}
}
