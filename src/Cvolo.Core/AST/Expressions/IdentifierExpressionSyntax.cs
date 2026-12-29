using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// An identifier reference expression naming a value or symbol.
/// </summary>
public sealed class IdentifierExpressionSyntax(TextSpan span, string name) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of an identifier expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.IdentifierExpression;

	/// <summary>
	/// The referenced identifier name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// Identifier expressions have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
