using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A while loop with a condition, body, and optional label.
/// </summary>
public sealed class WhileStatementSyntax(TextSpan span, ExpressionSyntax condition, SyntaxNode body, string? label = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a while statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.WhileStatement;

	/// <summary>
	/// The condition evaluated before each iteration.
	/// </summary>
	public ExpressionSyntax Condition { get; } = condition;

	/// <summary>
	/// The loop body statement.
	/// </summary>
	public SyntaxNode Body { get; } = body;

	/// <summary>
	/// The optional loop label.
	/// </summary>
	public string? Label { get; } = label;

	/// <summary>
	/// Returns the condition and body as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Condition;
		yield return Body;
	}
}
