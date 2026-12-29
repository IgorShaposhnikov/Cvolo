using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A floating-point literal. <see cref="IsFloat"/> is true when the `f`/`F`
/// suffix was present (otherwise the literal is a double).
/// </summary>
public sealed class DoubleLiteralExpressionSyntax(TextSpan span, double value, bool isFloat = false) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a floating-point literal expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.DoubleLiteralExpression;

	/// <summary>
	/// The literal floating-point value.
	/// </summary>
	public double Value { get; } = value;

	/// <summary>
	/// True when the literal carried an explicit float suffix.
	/// </summary>
	public bool IsFloat { get; } = isFloat;

	/// <summary>
	/// Floating-point literals have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
