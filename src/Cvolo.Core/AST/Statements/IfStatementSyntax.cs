using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A conditional if statement with an optional else clause.
/// </summary>
public sealed class IfStatementSyntax(
	TextSpan span,
	ExpressionSyntax condition,
	SyntaxNode thenStatement,
	ElseClauseSyntax? elseClause) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an if statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.IfStatement;

	/// <summary>
	/// The condition evaluated before choosing a branch.
	/// </summary>
	public ExpressionSyntax Condition { get; } = condition;

	/// <summary>
	/// The statement executed when the condition is true.
	/// </summary>
	public SyntaxNode ThenStatement { get; } = thenStatement;

	/// <summary>
	/// The optional else clause executed when the condition is false.
	/// </summary>
	public ElseClauseSyntax? ElseClause { get; } = elseClause;

	/// <summary>
	/// Returns the condition, then branch, and optional else clause as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Condition;
		yield return ThenStatement;

		if (ElseClause is not null)
		{
			yield return ElseClause;
		}
	}
}

/// <summary>
/// The else branch attached to an if statement.
/// </summary>
public sealed class ElseClauseSyntax(TextSpan span, BlockStatementSyntax body) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind used for an else clause body.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.BlockStatement;

	/// <summary>
	/// The executable else branch body.
	/// </summary>
	public BlockStatementSyntax Body { get; } = body;

	/// <summary>
	/// Returns the else branch body as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Body;
	}
}
