using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// An array initialization expression with its element expressions in source order.
/// </summary>
public sealed class ArrayInitializationExpressionSyntax(TextSpan span, IReadOnlyList<ExpressionSyntax> elements) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of an array initialization expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ArrayInitializationExpression;

	/// <summary>
	/// The element expressions in source order.
	/// </summary>
	public IReadOnlyList<ExpressionSyntax> Elements { get; } = elements;

	/// <summary>
	/// Returns the array element expressions as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Elements;
	}
}
