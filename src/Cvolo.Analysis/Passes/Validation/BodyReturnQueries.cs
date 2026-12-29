using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Evaluates the existing terminal-return rule over immutable syntax facts.
/// This is not a general control-flow completeness analysis.
/// </summary>
internal static class BodyReturnQueries
{
	private static readonly QueryDefinition<TerminalShape, bool> Returns = new(
		"body.terminal-return",
		EvaluateTerminalReturn,
		revisionIndependent: true);

	// The key and reported diagnostic are built from immutable values, so a complete
	// error can be reused across revisions only when its diagnostic origin is validated
	// against the current declaration and remapped by this family contract.
	private static readonly QueryReuseContract Contract = new(RemapDiagnostic: RemapDiagnostic);
	private static readonly QueryDefinition<ReturnContract, bool> RequiredReturn = new(
		"body.return-contract",
		EvaluateContract,
		revisionIndependent: true,
		diagnosticsRevisionIndependent: true,
		reuseContract: Contract);

	/// <summary>
	/// Returns whether the body shape ends with a return statement under the existing terminal rule.
	/// </summary>
	internal static bool EndsWithReturn(QuerySnapshot snapshot, SyntaxNode body)
	{
		return snapshot.Get(Returns, Capture(body));
	}

	/// <summary>
	/// Evaluates the terminal-return rule for a body without an active query snapshot.
	/// </summary>
	internal static bool Evaluate(SyntaxNode body)
	{
		return EvaluateUncached(Capture(body));
	}

	/// <summary>
	/// Evaluates the required-return contract for a function or method declaration.
	/// </summary>
	internal static QueryResult<bool> Check(
		QuerySnapshot snapshot,
		FunctionDeclarationSyntax declaration,
		string filePath,
		bool isMethod)
	{
		var key = new ReturnContract(
			Capture(declaration.Body!),
			filePath,
			declaration.NameSpan,
			declaration.Name,
			declaration.ReturnType,
			isMethod);

		return snapshot.GetResult(RequiredReturn, key);
	}

	/// <summary>
	/// Blocks contribute their final statement and try contributes its body and
	/// catch terminals. Finally and other statements preserve the existing rule.
	/// </summary>
	private static TerminalShape Capture(SyntaxNode node)
	{
		return node switch
		{
			BlockStatementSyntax block when block.Statements.Count > 0 => Capture(block.Statements[^1]),
			UnsafeBlockStatementSyntax unsafeBlock => Capture(unsafeBlock.Body),
			LabeledBlockStatementSyntax label when label.Body.Statements.Count > 0 => Capture(label.Body.Statements[^1]),
			ReturnStatementSyntax => new TerminalShape(true, []),
			TryStatementSyntax attempt => new TerminalShape(
				false,
				new[] { Capture(attempt.Body) }
					.Concat(attempt.CatchClauses.Select(clause => Capture(clause.Body)))),
			_ => new TerminalShape(false, [])
		};
	}

	/// <summary>
	/// Evaluates the terminal-return rule recursively without query caching.
	/// </summary>
	private static bool EvaluateUncached(TerminalShape shape)
	{
		return EvaluateShape(shape, EvaluateUncached);
	}

	/// <summary>
	/// Evaluates the cached terminal-return rule for a body shape.
	/// </summary>
	private static bool EvaluateTerminalReturn(QueryContext query, TerminalShape shape)
	{
		return EvaluateShape(shape, branch => query.Require(Returns, branch));
	}

	/// <summary>
	/// Evaluates a terminal shape as a return or a non-empty set of returning branches.
	/// </summary>
	private static bool EvaluateShape(TerminalShape shape, Func<TerminalShape, bool> evaluateBranch)
	{
		if (shape.IsReturn)
			return true;

		if (shape.Branches.Count == 0)
			return false;

		return shape.Branches.All(evaluateBranch);
	}

	/// <summary>
	/// Evaluates the cached required-return contract and reports a missing-return diagnostic on failure.
	/// </summary>
	private static bool EvaluateContract(QueryContext query, ReturnContract key)
	{
		if (query.Require(Returns, key.Shape))
			return true;

		query.Report(new QueryDiagnostic(
			key.FilePath,
			key.Span,
			DiagnosticId(key.IsMethod),
			Message(key),
			DiagnosticSeverity.Error));
		query.SetStatus(QueryResultStatus.SemanticError);

		return false;
	}

	/// <summary>
	/// Reattaches the cached missing-return diagnostic to the current declaration origin
	/// carried by the key. A changed diagnostic payload or foreign key rejects reuse.
	/// </summary>
	private static QueryDiagnostic? RemapDiagnostic(
		QuerySnapshot snapshot,
		QueryRequest request,
		QueryDiagnostic diagnostic)
	{
		if (request.Key is not ReturnContract key)
			return null;

		if (diagnostic.Severity != DiagnosticSeverity.Error)
			return null;

		if (!string.Equals(diagnostic.Id, DiagnosticId(key.IsMethod), StringComparison.Ordinal))
			return null;

		if (!string.Equals(diagnostic.Message, Message(key), StringComparison.Ordinal))
			return null;

		return diagnostic with { FilePath = key.FilePath, Span = key.Span };
	}

	/// <summary>
	/// Returns the missing-return diagnostic identifier for the declaration kind.
	/// </summary>
	private static string DiagnosticId(bool isMethod)
	{
		if (isMethod)
			return DiagnosticIds.MethodIsDeclaredToReturnButIsMissingAReturnStatement;

		return DiagnosticIds.FunctionIsDeclaredToReturnButIsMissingAReturnStatement;
	}

	/// <summary>
	/// Formats the missing-return diagnostic message for the declaration key.
	/// </summary>
	private static string Message(ReturnContract key)
	{
		var kind = key.IsMethod ? "Method" : "Function";

		return $"{kind} '{key.Name}' is declared to return '{key.ReturnType}' but is missing a return statement.";
	}

	/// <summary>
	/// Cached contract key for a required-return diagnostic.
	/// </summary>
	private sealed record ReturnContract(TerminalShape Shape, string FilePath, TextSpan Span, string Name, string ReturnType, bool IsMethod);

	/// <summary>
	/// Immutable terminal shape describing whether a body or branches end with a return.
	/// </summary>
	private sealed class TerminalShape(bool isReturn, IEnumerable<TerminalShape> branches) : IEquatable<TerminalShape>
	{
		/// <summary>
		/// Gets whether this shape terminates directly with a return statement.
		/// </summary>
		public bool IsReturn { get; } = isReturn;

		/// <summary>
		/// Gets the immutable branch shapes that must all return for this shape to return.
		/// </summary>
		public IReadOnlyList<TerminalShape> Branches { get; } = Array.AsReadOnly(branches.ToArray());

		/// <summary>
		/// Compares two terminal shapes by direct return flag and branch sequence.
		/// </summary>
		public bool Equals(TerminalShape? other)
		{
			if (other is null)
				return false;

			if (IsReturn != other.IsReturn)
				return false;

			return Branches.SequenceEqual(other.Branches);
		}

		/// <summary>
		/// Compares this terminal shape with another object when it is a terminal shape.
		/// </summary>
		public override bool Equals(object? obj)
		{
			return obj is TerminalShape other && Equals(other);
		}

		/// <summary>
		/// Computes an order-sensitive hash code over the return flag and branch shapes.
		/// </summary>
		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(IsReturn);

			foreach (var branch in Branches)
			{
				hash.Add(branch);
			}

			return hash.ToHashCode();
		}
	}
}
