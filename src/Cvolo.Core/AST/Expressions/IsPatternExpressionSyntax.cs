using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// Union variant pattern-match test: <c>operand is Some value</c> or <c>operand is None</c>.
/// Produces a <c>bool</c>; when <paramref name="boundName"/> is present, the variant payload
/// is bound to that name in the enclosing scope.
/// </summary>
public sealed class IsPatternExpressionSyntax(TextSpan span, ExpressionSyntax operand, string variantName, string? boundName = null) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a pattern-match expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.IsPatternExpression;

	/// <summary>
	/// The expression tested against the union variant.
	/// </summary>
	public ExpressionSyntax Operand { get; } = operand;

	/// <summary>
	/// The variant name matched by the pattern.
	/// </summary>
	public string VariantName { get; } = variantName;

	/// <summary>
	/// The optional name binding the matched variant payload.
	/// </summary>
	public string? BoundName { get; } = boundName;

	/// <summary>
	/// Returns the tested operand as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Operand;
	}
}
