using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// `typeof(type)` — a compile-time operator that constant-folds to a
/// `System.Type` value (a struct constant with an `id` and `name`).
/// </summary>
public sealed class TypeofExpressionSyntax(TextSpan span, string typeName) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a typeof expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.TypeOfExpression;

	/// <summary>
	/// The type whose runtime descriptor is produced.
	/// </summary>
	public string TypeName { get; } = typeName;

	/// <summary>
	/// Typeof expressions have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield break;
	}
}
