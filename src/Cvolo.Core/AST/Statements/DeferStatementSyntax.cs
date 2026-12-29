using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A defer statement that schedules a body to run when its target scope exits.
/// </summary>
public sealed class DeferStatementSyntax(
	TextSpan span,
	SyntaxNode body,
	string? label = null,
	bool lexicalCapture = false,
	bool boundaryAware = false) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a defer statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.DeferStatement;

	/// <summary>
	/// Non-null for a targeted defer (`defer label { ... };`): the body is anchored to the
	/// nearest enclosing block labeled `label` rather than the immediately enclosing block.
	/// Null anchors to the immediately enclosing block.
	/// </summary>
	public string? TargetLabel { get; } = label;

	/// <summary>
	/// The deferred body executed on scope exit.
	/// </summary>
	public SyntaxNode Body { get; } = body;

	/// <summary>
	/// Compiler-internal flag (spec section 4.4 <c>CaptureMode = Lexical</c>) retained for
	/// legacy syntax adapters: no value-capture temporaries are generated at registration
	/// time; the body observes the live state of enclosing bindings when it actually executes.
	/// </summary>
	public bool IsLexicalCapture { get; } = lexicalCapture;

	/// <summary>
	/// Compiler-internal flag (spec section 4.4 <c>ScopeExitMode = BoundaryAware</c>). Set only on
	/// the synthesized <c>finally</c> defer: on an exit edge crossing nested scopes the body
	/// runs only after every inner scope's cleanup has completed.
	/// </summary>
	public bool IsBoundaryAware { get; } = boundaryAware;

	/// <summary>
	/// Returns the deferred body as a child node.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return [Body];
	}
}
