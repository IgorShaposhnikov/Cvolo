using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A heap allocation expression that allocates storage for its operand.
/// </summary>
public sealed class HeapAllocationExpressionSyntax(TextSpan span, ExpressionSyntax expression) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a heap allocation expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.HeapAllocationExpression;

	/// <summary>
	/// The expression describing the allocated value.
	/// </summary>
	public ExpressionSyntax Expression { get; } = expression;

	/// <summary>
	/// Returns the allocated expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Expression;
	}
}
