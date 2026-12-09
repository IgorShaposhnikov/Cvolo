using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Syntax.Rewriters;

/// <summary>
/// Compatibility inputs from the completed semantic try plan. This adapter
/// retains source occurrences and canonical type spellings only to construct
/// the private legacy execution view; it never performs overload selection.
/// </summary>
public sealed record SelectedTryStep(string OkType, string ErrorKey, bool IsRaw);

public sealed record SelectedTryCatch(CatchClauseSyntax Clause, string? ErrorKey, string? Variant);

public sealed record SelectedTryLowering(int SourceStart, IReadOnlyDictionary<CallExpressionSyntax, SelectedTryStep> Steps,
	IReadOnlyList<SelectedTryCatch> Catches, IReadOnlyDictionary<string, string> ErrorTypes);

/// <summary>
/// Private execution view and the exact generated guards whose binary Result
/// shape allows the flow solver to refine the complementary variant.
/// </summary>
public sealed record SelectedTryExecution(BlockStatementSyntax Body, IReadOnlyList<IsPatternExpressionSyntax> ResultGuards);
