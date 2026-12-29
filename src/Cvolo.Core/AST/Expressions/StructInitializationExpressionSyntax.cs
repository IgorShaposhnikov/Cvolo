using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// A named member initializer used by struct initialization expressions.
/// </summary>
public sealed class MemberInitializerSyntax(TextSpan span, string memberName, ExpressionSyntax expression) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind used for member initializers.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.Parameter;

	/// <summary>
	/// The name of the initialized member.
	/// </summary>
	public string MemberName { get; } = memberName;

	/// <summary>
	/// The value expression assigned to the member.
	/// </summary>
	public ExpressionSyntax Expression { get; } = expression;

	/// <summary>
	/// Returns the value expression as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Expression;
	}
}

/// <summary>
/// A braced struct initialization expression with its target type and member initializers.
/// </summary>
public sealed class StructInitializationExpressionSyntax(
	TextSpan span,
	string structTypeName,
	IReadOnlyList<MemberInitializerSyntax> initializers) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a struct initialization expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.StructInitializationExpression;

	/// <summary>
	/// The target struct type name.
	/// </summary>
	public string StructTypeName { get; } = structTypeName;

	/// <summary>
	/// The member initializers in source order.
	/// </summary>
	public IReadOnlyList<MemberInitializerSyntax> Initializers { get; } = initializers;

	/// <summary>
	/// Returns the member initializers as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Initializers;
	}
}
