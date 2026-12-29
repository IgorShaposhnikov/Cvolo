using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A heap array allocation expression with its element type and count expression.
/// </summary>
public sealed class HeapArrayAllocationExpressionSyntax(TextSpan span, string elementTypeName, ExpressionSyntax countExpression) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a heap array allocation expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.HeapArrayAllocationExpression;

	/// <summary>
	/// The element type name of the allocated array.
	/// </summary>
	public string ElementTypeName { get; } = elementTypeName;

	/// <summary>
	/// The expression giving the number of elements to allocate.
	/// </summary>
	public ExpressionSyntax CountExpression { get; } = countExpression;

	/// <summary>
	/// Returns the count expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return CountExpression;
	}
}
