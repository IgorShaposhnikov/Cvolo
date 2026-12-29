using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A boolean literal expression holding either true or false.
/// </summary>
public sealed class BooleanLiteralExpressionSyntax(TextSpan span, bool value) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a boolean literal expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.BooleanLiteralExpression;

	/// <summary>
	/// The literal boolean value.
	/// </summary>
	public bool Value { get; } = value;

	/// <summary>
	/// Boolean literals have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
