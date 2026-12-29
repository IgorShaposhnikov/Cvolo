using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// `alignof&lt;T&gt;()` — a compile-time operator that constant-folds to the required
/// object-storage alignment of `T` as a `nuint` under the active target layout.
/// </summary>
public sealed class AlignofExpressionSyntax(TextSpan span, string typeName) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of an alignof expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.AlignOfExpression;

	/// <summary>
	/// The type whose alignment is queried.
	/// </summary>
	public string TypeName { get; } = typeName;

	/// <summary>
	/// Alignof expressions have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield break;
	}
}
