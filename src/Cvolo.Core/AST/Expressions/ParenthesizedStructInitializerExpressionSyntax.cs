using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A parenthesized struct initializer expression using colon member initializers.
/// </summary>
public sealed class ParenthesizedStructInitializerExpressionSyntax(TextSpan span, IReadOnlyList<MemberInitializerSyntax> initializers) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a parenthesized struct initializer.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ParenthesizedStructInitializerExpression;

	/// <summary>
	/// The member initializers in source order.
	/// </summary>
	public IReadOnlyList<MemberInitializerSyntax> Initializers { get; } = initializers;

	/// <summary>
	/// The containing struct type resolved during compile-time validation.
	/// </summary>
	public string? ResolvedStructTypeName { get; set; }

	/// <summary>
	/// Returns the member initializers as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Initializers;
	}
}
