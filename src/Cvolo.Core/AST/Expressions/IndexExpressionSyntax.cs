using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// An index access expression that indexes into a left expression with an index expression.
/// </summary>
public sealed class IndexExpressionSyntax(TextSpan span, ExpressionSyntax left, ExpressionSyntax index) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of an index expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.IndexExpression;

	/// <summary>
	/// The indexed expression.
	/// </summary>
	public ExpressionSyntax Left { get; } = left;

	/// <summary>
	/// The index expression selecting an element.
	/// </summary>
	public ExpressionSyntax Index { get; } = index;

	/// <summary>
	/// Returns the indexed expression and index as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Left;
		yield return Index;
	}
}
