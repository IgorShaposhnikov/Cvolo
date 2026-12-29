using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// The null literal expression.
/// </summary>
public sealed class NullLiteralExpressionSyntax(TextSpan span) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a null literal expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.NullLiteralExpression;

	/// <summary>
	/// Null literals have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield break;
	}
}
