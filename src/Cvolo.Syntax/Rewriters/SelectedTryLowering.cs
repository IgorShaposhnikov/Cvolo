using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Syntax.Rewriters;

/// <summary>
/// Compatibility inputs from the completed semantic try plan. This adapter
/// retains source occurrences and canonical type spellings only to construct
/// the private legacy execution view; it never performs overload selection.
/// </summary>
public sealed record SelectedTryStep(string OkType, string ErrorKey, bool IsRaw, BlockStatementSyntax? ErrorCleanup = null)
{
	/// <summary>
	/// A checked discarded owner ends at the statement boundary, not
	/// at the end of the entire try body.
	/// </summary>
	public bool DiscardOwnedResult { get; init; }

	/// <summary>
	/// The checked value step transfers its whole active success owner.
	/// The temporary Result no longer owns that payload after the read.
	/// </summary>
	public bool ConsumeOwnedSuccess { get; init; }

	/// <summary>
	/// The Err edge transfers its active owner to the selected dispatch slot.
	/// </summary>
	public bool ConsumeOwnedError { get; init; }
}

/// <summary>
/// One selected catch clause from the semantic try plan, carrying its source
/// clause and the error key and variant selected for dispatch.
/// </summary>
public sealed record SelectedTryCatch(CatchClauseSyntax Clause, string? ErrorKey, string? Variant, bool CoversError = false)
{
	/// <summary>
	/// The named handler takes the owner from its selected dispatch slot.
	/// </summary>
	public bool ConsumeOwnedBinding { get; init; }
}

/// <summary>
/// Complete selected try plan input: the source start, checked steps, catch
/// clauses, and canonical error type spellings used by lowering.
/// </summary>
public sealed record SelectedTryLowering(int SourceStart, IReadOnlyDictionary<CallExpressionSyntax, SelectedTryStep> Steps,
	IReadOnlyList<SelectedTryCatch> Catches, IReadOnlyDictionary<string, string> ErrorTypes);

/// <summary>
/// Private execution view and the exact generated guards whose binary Result
/// shape allows the flow solver to refine the complementary variant.
/// </summary>
public sealed record SelectedTryExecution(BlockStatementSyntax Body, IReadOnlyDictionary<IsPatternExpressionSyntax, string> ResultGuards,
	IReadOnlyList<SyntaxNode> Entry, BlockStatementSyntax Steps, IReadOnlyList<SelectedTryHandler> Handlers, BlockStatementSyntax? FinallyBody)
{
	/// <summary>
	/// Exact generated error exits of this selected try. They leave the
	/// success region after its registered defers have run.
	/// </summary>
	public IReadOnlyList<BreakStatementSyntax> ErrorExits { get; init; } = [];

	/// <summary>
	/// Maps the selected source call to its exact generated Err exit.
	/// Raw Result transport has no entry.
	/// </summary>
	public IReadOnlyDictionary<CallExpressionSyntax, BreakStatementSyntax> ErrorExitsByCall { get; init; }
		= new Dictionary<CallExpressionSyntax, BreakStatementSyntax>(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Exact generated consuming payload reads and their temporary roots.
	/// This is a projection of the selected checked transfer, not a
	/// permission to consume an arbitrary tagged member.
	/// </summary>
	public IReadOnlyDictionary<MemberAccessExpressionSyntax, string> ConsumedPayloads { get; init; }
		= new Dictionary<MemberAccessExpressionSyntax, string>(ReferenceEqualityComparer.Instance);
}

/// <summary>
/// Exact generated handler entry and its remaining error-domain coverage.
/// Flow consumes this mapping rather than guessing correlations between
/// the compatibility fail flag, error tag and payload slots.
/// </summary>
public sealed record SelectedTryHandler(string? ErrorKey, bool CoversError, ExpressionSyntax? Condition, BlockStatementSyntax Body);

/// <summary>
/// Ordered compatibility operations of one selected catch seam. The first
/// declaration evaluates its operand exactly once; the guard identifies the
/// complementary Result variant for the flow solver.
/// </summary>
public sealed record SelectedCatchExecution(VariableDeclarationSyntax Temporary, IReadOnlyList<SyntaxNode> Statements, IsPatternExpressionSyntax Guard)
{
	/// <summary>
	/// The generated consuming read on the successful continuation, if
	/// the statement has a result destination.
	/// </summary>
	public MemberAccessExpressionSyntax? SuccessPayload { get; init; }

	/// <summary>
	/// The exact Err-edge declaration which takes a whole resource from
	/// the temporary. Ordinary non-owning patterns retain their guard binding.
	/// </summary>
	public VariableDeclarationSyntax? OwnedErrorBinding { get; init; }
}
