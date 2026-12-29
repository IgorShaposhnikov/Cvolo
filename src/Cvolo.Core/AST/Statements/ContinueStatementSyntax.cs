using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A continue statement that optionally targets a labeled loop.
/// </summary>
public sealed class ContinueStatementSyntax(TextSpan span, string? label = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a continue statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ContinueStatement;

	/// <summary>
	/// The target loop label, or null when continuing the nearest enclosing loop.
	/// </summary>
	public string? Label { get; } = label;

	/// <summary>
	/// Continue statements have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
