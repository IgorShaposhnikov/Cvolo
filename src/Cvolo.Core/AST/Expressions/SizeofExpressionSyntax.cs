using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// `sizeof&lt;T&gt;()` — a compile-time operator that constant-folds to the complete
/// object size of `T` as a `nuint`, including internal and trailing padding.
/// </summary>
public sealed class SizeofExpressionSyntax(TextSpan span, string typeName) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of a sizeof expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.SizeOfExpression;

	/// <summary>
	/// The type whose size is queried.
	/// </summary>
	public string TypeName { get; } = typeName;

	/// <summary>
	/// Sizeof expressions have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield break;
	}
}
