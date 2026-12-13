using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Exact backing selections for one source return. A non-null alternative
/// denotes two terminal alternatives: Backings belongs to the true arm,
/// ElseBackings to the false arm. An empty arm transfers nothing.
/// </summary>
public sealed record HeapReturnSelection(IReadOnlyList<VariableDeclarationSyntax> Backings,
	IReadOnlyList<VariableDeclarationSyntax>? ElseBackings = null)
{
	/// <summary>
	/// Backing releases on the verified terminal edge in cleanup order.
	/// Null denotes a historical selection without elaborated MIR evidence.
	/// </summary>
	public IReadOnlyList<VariableDeclarationSyntax>? ReleasedBackings { get; init; }

	/// <summary>
	/// The independent release obligations of the false terminal alternative.
	/// </summary>
	public IReadOnlyList<VariableDeclarationSyntax>? ElseReleasedBackings { get; init; }

	/// <summary>
	/// The return follows a branch containing only checked reference-slot
	/// rebindings or whole descriptor stores, optionally followed by pure
	/// reference copies or selected projected stores. Lower it on the original predecessors.
	/// </summary>
	public bool SplitPredecessor { get; init; }

	/// <summary>
	/// Number of consecutive reference-copy declarations between the
	/// branch and return. They execute once on the selected predecessor.
	/// </summary>
	public int PredecessorCopies => PredecessorStatements.Count(statement => statement is VariableDeclarationSyntax);

	/// <summary>
	/// Exact source operations replayed on the selected predecessor.
	/// A changed lowered suffix cannot reuse this selection.
	/// </summary>
	public IReadOnlyList<SyntaxNode> PredecessorStatements { get; init; } = [];

	/// <summary>
	/// Finds the checked terminal suffix in the actual lowered block.
	/// The source proof is indexed by its preserved return identity.
	/// </summary>
	public static (ReturnStatementSyntax Returned, HeapReturnSelection Selection, IReadOnlyList<SyntaxNode> Suffix)? FindSplit(
		BlockStatementSyntax block, int branchIndex, IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection>? plan)
	{
		if (plan is null)
			return null;

		var suffix = new List<SyntaxNode>();
		for (var index = branchIndex + 1; index < block.Statements.Count; index++)
		{
			var statement = block.Statements[index];
			if (statement is VariableDeclarationSyntax or ExpressionStatementSyntax)
			{
				suffix.Add(statement);
				continue;
			}

			if (statement is ReturnStatementSyntax returned
				&& plan.GetValueOrDefault(returned) is { SplitPredecessor: true } selection
				&& selection.PredecessorStatements.Count == suffix.Count
				&& selection.PredecessorStatements.Zip(suffix).All(pair => ReferenceEquals(pair.First, pair.Second)))
				return (returned, selection, suffix);

			break;
		}

		return null;
	}
}

/// <summary>
/// Readonly compatibility projection for one verified callable. Direct
/// jumps, normal scope completion and intermediate cleanup boundaries
/// each use their own edge obligations.
/// </summary>
public sealed record VerifiedHeapCleanupPlan(IReadOnlyDictionary<ReturnStatementSyntax, HeapReturnSelection> Returns,
	IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>> DirectJumpReleases,
	IReadOnlyDictionary<VariableDeclarationSyntax, VerifiedHeapScopeCompletion> NormalScopeReleases,
	IReadOnlyDictionary<CleanupExitSite, VerifiedHeapCleanupBoundary> RoutedReleases)
{
	/// <summary>
	/// A release-only projection for an otherwise unresolved callable.
	/// Returns is empty in this mode; no transfer is claimed for any
	/// of the remaining heap owners.
	/// </summary>
	public IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>? PartialTerminalReleases { get; init; }

	/// <summary>
	/// Active heap owners without a proved disposition at each partial
	/// terminal exit. These identities authorize neither a release nor
	/// a transfer. A checked empty set differs from a missing edge.
	/// </summary>
	public IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>? PartialTerminalUnresolved { get; init; }

	/// <summary>
	/// Conditional source returns with two verified terminal alternatives
	/// sharing the same partial release and unresolved program.
	/// </summary>
	public IReadOnlySet<ReturnStatementSyntax>? PartialSplitConditionalReturns { get; init; }

	/// <summary>
	/// Active unresolved backing owners on the final direct jump edge.
	/// Intermediate cleanup boundaries have separate obligations.
	/// </summary>
	public IReadOnlyDictionary<SyntaxNode, IReadOnlyList<VariableDeclarationSyntax>>? PartialDirectJumpUnresolved { get; init; }
}

/// <summary>
/// Exact ordered local cleanup of one intermediate edge, including
/// stack owners accompanying a verified heap release.
/// </summary>
public sealed record VerifiedHeapCleanupBoundary(IReadOnlyList<VariableDeclarationSyntax> Owners,
	IReadOnlyList<VariableDeclarationSyntax> ReleasedBackings)
{
	/// <summary>
	/// Active unresolved heap reservations leaving this intermediate
	/// boundary. They do not participate in its destruction program.
	/// </summary>
	public IReadOnlyList<VariableDeclarationSyntax> UnresolvedBackings { get; init; } = [];
}

/// <summary>
/// One normal lexical completion, keyed by its exact heap declaration
/// identities in cleanup order. Shared cleanup copies retain the original
/// declaration identity, never a name or source span.
/// Only ReleasedBackings authorizes destruction of backing storage.
/// </summary>
public sealed record VerifiedHeapScopeCompletion(IReadOnlyList<VariableDeclarationSyntax> Owners,
	IReadOnlyList<VariableDeclarationSyntax> ReleasedBackings)
{
	/// <summary>
	/// Active unresolved reservations on this normal completion, not the
	/// complement of releases among all declarations in the lexical scope.
	/// Complete verified scopes have no unresolved reservations.
	/// </summary>
	public IReadOnlyList<VariableDeclarationSyntax> UnresolvedBackings { get; init; } = [];
}
