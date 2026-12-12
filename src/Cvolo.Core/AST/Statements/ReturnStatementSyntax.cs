using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

public sealed class ReturnStatementSyntax(TextSpan span, ExpressionSyntax? expression) : SyntaxNode(span)
{
	public override SyntaxKind Kind => SyntaxKind.ReturnStatement;

	public ExpressionSyntax? Expression { get; } = expression;

	/// <summary>
	/// Stable identity of an explicit return whose cleanup was spliced
	/// before subsequent source rewrites rebuilt the terminal statement.
	/// </summary>
	public ReturnStatementSyntax? CleanupOrigin { get; init; }

	public override IEnumerable<SyntaxNode> GetChildren()
	{
		if (Expression is not null) yield return Expression;
	}
}
