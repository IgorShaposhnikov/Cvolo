using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A return statement with an optional result expression.
/// </summary>
public sealed class ReturnStatementSyntax(TextSpan span, ExpressionSyntax? expression) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a return statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ReturnStatement;

	/// <summary>
	/// The returned expression, or null for a bare return.
	/// </summary>
	public ExpressionSyntax? Expression { get; } = expression;

	/// <summary>
	/// Stable identity of an explicit return whose cleanup was spliced
	/// before subsequent source rewrites rebuilt the terminal statement.
	/// </summary>
	public ReturnStatementSyntax? CleanupOrigin { get; init; }

	/// <summary>
	/// Returns the result expression when present.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		if (Expression is not null)
		{
			yield return Expression;
		}
	}
}
