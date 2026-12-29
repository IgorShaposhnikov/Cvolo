using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// An unsafe statement block that permits unsafe operations within its body.
/// </summary>
public sealed class UnsafeBlockStatementSyntax(TextSpan span, BlockStatementSyntax body) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of an unsafe block statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.UnsafeBlockStatement;

	/// <summary>
	/// The block executed inside the unsafe context.
	/// </summary>
	public BlockStatementSyntax Body { get; } = body;

	/// <summary>
	/// Returns the unsafe block body as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Body;
	}
}
