using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// `nameof(expression)` — a compile-time operator that constant-folds to the
/// trailing, un-mangled name of the referenced symbol as a string literal.
/// </summary>
public sealed class NameofExpressionSyntax(TextSpan span, ExpressionSyntax argument) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a nameof expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.NameOfExpression;

	/// <summary>
	/// The expression whose symbol name is returned.
	/// </summary>
	public ExpressionSyntax Argument { get; } = argument;

	/// <summary>
	/// Returns the referenced expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Argument;
	}
}
