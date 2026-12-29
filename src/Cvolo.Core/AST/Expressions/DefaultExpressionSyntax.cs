using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A default value expression with an optional explicit type name.
/// </summary>
public sealed class DefaultExpressionSyntax(TextSpan span, string? typeName) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a default expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.DefaultExpression;

	/// <summary>
	/// The explicit type name passed to default, or null for the untyped form.
	/// </summary>
	public string? TypeName { get; } = typeName;

	/// <summary>
	/// Default expressions have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield break;
	}
}
