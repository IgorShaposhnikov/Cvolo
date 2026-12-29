using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A statement that evaluates a single expression for its side effects or value.
/// </summary>
public sealed class ExpressionStatementSyntax(TextSpan span, ExpressionSyntax expression) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an expression statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ExpressionStatement;

	/// <summary>
	/// The expression evaluated by the statement.
	/// </summary>
	public ExpressionSyntax Expression { get; } = expression;

	/// <summary>
	/// Returns the evaluated expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Expression;
	}
}
