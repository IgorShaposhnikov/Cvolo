using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Expressions;

/// <summary>
/// An array replication expression that repeats a value expression a computed number of times.
/// </summary>
public sealed class ArrayReplicationExpressionSyntax(TextSpan span, ExpressionSyntax value, ExpressionSyntax count) : ExpressionSyntax(span)
{
	/// <summary>
	/// The syntax kind of an array replication expression.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ArrayReplicationExpression;

	/// <summary>
	/// The value expression repeated by the replication.
	/// </summary>
	public ExpressionSyntax Value { get; } = value;

	/// <summary>
	/// The expression giving the replication count.
	/// </summary>
	public ExpressionSyntax Count { get; } = count;

	/// <summary>
	/// Returns the value and count expressions as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Value;
		yield return Count;
	}
}
