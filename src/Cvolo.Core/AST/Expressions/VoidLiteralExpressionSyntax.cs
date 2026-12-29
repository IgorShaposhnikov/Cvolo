using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// The void literal expression.
/// </summary>
public sealed class VoidLiteralExpressionSyntax(TextSpan span) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a void literal expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.VoidLiteralExpression;

	/// <summary>
	/// Void literals have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield break;
	}
}
