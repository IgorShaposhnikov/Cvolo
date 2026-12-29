using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Base;

/// <summary>
/// The common base for every syntax node in the Cvolo tree.
/// </summary>
public abstract class SyntaxNode(TextSpan span)
{
	/// <summary>
	/// The kind that identifies this node in the syntax tree.
	/// </summary>
	public abstract SyntaxKind Kind { get; }

	/// <summary>
	/// The source span covered by this node.
	/// </summary>
	public TextSpan Span { get; set; } = span;

	/// <summary>
	/// Returns the immediate child nodes in source order.
	/// </summary>
	public abstract IEnumerable<SyntaxNode> GetChildren();
}
