using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A counted for loop with an initializer, condition, increment, and body.
/// </summary>
public sealed class ForStatementSyntax(
	TextSpan span,
	VariableDeclarationSyntax initializer,
	ExpressionSyntax condition,
	ExpressionSyntax increment,
	SyntaxNode body,
	string? label = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a for statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ForStatement;

	/// <summary>
	/// The loop initializer declaration.
	/// </summary>
	public VariableDeclarationSyntax Initializer { get; } = initializer;

	/// <summary>
	/// The condition evaluated before each iteration.
	/// </summary>
	public ExpressionSyntax Condition { get; } = condition;

	/// <summary>
	/// The increment expression evaluated after each iteration.
	/// </summary>
	public ExpressionSyntax Increment { get; } = increment;

	/// <summary>
	/// The loop body statement.
	/// </summary>
	public SyntaxNode Body { get; } = body;

	/// <summary>
	/// The optional loop label.
	/// </summary>
	public string? Label { get; } = label;

	/// <summary>
	/// Returns the initializer, condition, increment, and body as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Initializer;
		yield return Condition;
		yield return Increment;
		yield return Body;
	}
}
