using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A break statement that optionally targets a labeled loop or block.
/// </summary>
public sealed class BreakStatementSyntax(TextSpan span, string? label = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a break statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.BreakStatement;

	/// <summary>
	/// The target label, or null when breaking the nearest enclosing loop or switch.
	/// </summary>
	public string? TargetLabel { get; } = label;

	/// <summary>
	/// Break statements have no child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [];
	}
}
