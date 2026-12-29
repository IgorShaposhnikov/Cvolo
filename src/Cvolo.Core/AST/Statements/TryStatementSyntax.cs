using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Statements;

/// <summary>
/// A try statement with catch clauses, an optional finally block, and prebinding cleanup metadata.
/// </summary>
public sealed class TryStatementSyntax(TextSpan span, BlockStatementSyntax body, IReadOnlyList<CatchClauseSyntax> catchClauses, BlockStatementSyntax? finallyBody = null,
	IReadOnlyDictionary<int, BlockStatementSyntax>? errorExitCleanups = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a try statement.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.TryStatement;

	/// <summary>
	/// The primary try body.
	/// </summary>
	public BlockStatementSyntax Body { get; } = body;

	/// <summary>
	/// The catch clauses tried in order when the body raises an error.
	/// </summary>
	public IReadOnlyList<CatchClauseSyntax> CatchClauses { get; } = catchClauses;

	/// <summary>
	/// The optional <c>finally</c> block, which runs on every exit from the try/catch.
	/// </summary>
	public BlockStatementSyntax? FinallyBody { get; } = finallyBody;

	/// <summary>
	/// Private prebinding execution metadata: cleanup snapshots at potential
	/// direct Result steps, indexed by the rewritten body statement ordinal.
	/// The parser supplies none. These are not source children and only a
	/// selected checked Err edge may activate a snapshot. Rewriters preserve
	/// the ordinal mapping and rewrite the generated actions explicitly.
	/// </summary>
	public IReadOnlyDictionary<int, BlockStatementSyntax> ErrorExitCleanups { get; } =
		new System.Collections.ObjectModel.ReadOnlyDictionary<int, BlockStatementSyntax>(
			errorExitCleanups is null ? new Dictionary<int, BlockStatementSyntax>() : new Dictionary<int, BlockStatementSyntax>(errorExitCleanups));

	/// <summary>
	/// Returns the try body, catch clauses, and optional finally body as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		yield return Body;

		foreach (var clause in CatchClauses)
		{
			yield return clause;
		}

		if (FinallyBody is not null)
		{
			yield return FinallyBody;
		}
	}
}
