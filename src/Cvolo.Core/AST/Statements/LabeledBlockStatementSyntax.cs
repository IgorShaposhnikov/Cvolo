using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A block statement preceded by a label usable by break and continue targets.
/// </summary>
public sealed class LabeledBlockStatementSyntax(TextSpan span, string label, BlockStatementSyntax body) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a labeled block statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.LabeledBlockStatement;

	/// <summary>
	/// The declared block label.
	/// </summary>
	public string Label { get; } = label;

	/// <summary>
	/// The labeled block body.
	/// </summary>
	public BlockStatementSyntax Body { get; } = body;

	/// <summary>
	/// Returns the labeled block body as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [Body];
	}
}
