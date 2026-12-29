using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A statement block enclosed in braces, with provenance metadata for deferred cleanup copies.
/// </summary>
public sealed class BlockStatementSyntax(TextSpan span, IReadOnlyList<SyntaxNode> statements) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a block statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.BlockStatement;

	/// <summary>
	/// The statements contained in the block in source order.
	/// </summary>
	public IReadOnlyList<SyntaxNode> Statements { get; } = statements;

	/// <summary>
	/// Connects the original registration position to its legacy exit copies.
	/// It is syntax provenance only; the bound body owns the executable plan.
	/// </summary>
	public DeferSite? DeferredAction { get; init; }

	/// <summary>
	/// True when the block is the body of a defer registration.
	/// </summary>
	public bool IsDeferRegistration { get; init; }

	/// <summary>
	/// Marks a legacy exit copy of a selected try's finally region. The
	/// source finally remains the canonical action in bound HIR.
	/// </summary>
	public bool IsFinallyExitCopy { get; init; }

	/// <summary>
	/// Identifies the original explicit transfer and the action boundary
	/// within its splice. This does not authorize any ownership operation.
	/// </summary>
	public CleanupExitSite? CleanupExit { get; init; }

	/// <summary>
	/// Number of source segments in a syntactically expanded streaming interpolation.
	/// Null denotes an ordinary block; no overload or formatting decision is encoded here.
	/// </summary>
	public int? StreamInterpolationSegmentCount { get; init; }

	/// <summary>
	/// Returns the statements in the block as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		return Statements;
	}
}

/// <summary>
/// Exact source transfer and zero-based cleanup group position.
/// A counted or stacked drain occupies one boundary, not one per pop.
/// </summary>
public sealed record CleanupExitSite(SyntaxNode Transfer, int Ordinal);

/// <summary>
/// Identity shared by one source defer and its legacy splices. Capture
/// names designate the snapshots produced at the registration position.
/// </summary>
public sealed record DeferSite(IReadOnlyList<string> Captures, string? TargetLabel)
{
	/// <summary>
	/// Legacy execution must drain actual registrations rather than run
	/// one unconditional exit copy. This adapter is restricted to the sole
	/// capture-free targeted registration of a lexical owner.
	/// </summary>
	public bool IsCounted { get; init; }

	/// <summary>
	/// Identity of the owner stack shared by these legacy registration sites.
	/// The ordinal selects the matching exit copy after popping a registration.
	/// </summary>
	public DeferStack? Stack { get; init; }

	/// <summary>
	/// Position of this registration within its owning defer stack.
	/// </summary>
	public int StackIndex { get; init; }
}

/// <summary>
/// Lexical identity of one ordered legacy defer stack, independent of labels
/// and of the individual activations of its owning scope.
/// </summary>
public sealed class DeferStack
{
}
