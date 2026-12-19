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
	private static readonly QueryDefinition<TerminalShape, bool> Returns = new("body.terminal-return",
		(query, shape) => EvaluateShape(shape, branch => query.Require(Returns, branch)), revisionIndependent: true);
	// The key and reported diagnostic are built from immutable values, so a complete
	// error can be reused across revisions only when its exact origins also match.
	private static readonly QueryDefinition<ReturnContract, bool> RequiredReturn = new("body.return-contract", EvaluateContract,
		revisionIndependent: true, diagnosticsRevisionIndependent: true);

	internal static bool EndsWithReturn(QuerySnapshot snapshot, SyntaxNode body)
	{
		return snapshot.Get(Returns, Capture(body));
	}

	internal static bool Evaluate(SyntaxNode body)
	{
		return EvaluateUncached(Capture(body));
	}

	internal static QueryResult<bool> Check(QuerySnapshot snapshot, FunctionDeclarationSyntax declaration, string filePath, bool isMethod)
	{
		var key = new ReturnContract(Capture(declaration.Body!), filePath, declaration.NameSpan, declaration.Name, declaration.ReturnType, isMethod);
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
			TryStatementSyntax attempt => new TerminalShape(false,
				new[] { Capture(attempt.Body) }.Concat(attempt.CatchClauses.Select(clause => Capture(clause.Body)))),
			_ => new TerminalShape(false, [])
		};
	}

	private static bool EvaluateUncached(TerminalShape shape)
	{
		return EvaluateShape(shape, EvaluateUncached);
	}

	private static bool EvaluateShape(TerminalShape shape, Func<TerminalShape, bool> evaluateBranch)
	{
		return shape.IsReturn || (shape.Branches.Count > 0 && shape.Branches.All(evaluateBranch));
	}

	private static bool EvaluateContract(QueryContext query, ReturnContract key)
	{
		if (query.Require(Returns, key.Shape))
			return true;

		var kind = key.IsMethod ? "Method" : "Function";
		var id = key.IsMethod
			? DiagnosticIds.MethodIsDeclaredToReturnButIsMissingAReturnStatement
			: DiagnosticIds.FunctionIsDeclaredToReturnButIsMissingAReturnStatement;
		query.Report(new QueryDiagnostic(key.FilePath, key.Span, id,
			$"{kind} '{key.Name}' is declared to return '{key.ReturnType}' but is missing a return statement.", DiagnosticSeverity.Error));
		query.SetStatus(QueryResultStatus.SemanticError);
		return false;
	}

	private sealed record ReturnContract(TerminalShape Shape, string FilePath, TextSpan Span, string Name, string ReturnType, bool IsMethod);

	private sealed class TerminalShape(bool isReturn, IEnumerable<TerminalShape> branches) : IEquatable<TerminalShape>
	{
		public bool IsReturn { get; } = isReturn;
		public IReadOnlyList<TerminalShape> Branches { get; } = Array.AsReadOnly(branches.ToArray());

		public bool Equals(TerminalShape? other)
		{
			return other is not null && IsReturn == other.IsReturn && Branches.SequenceEqual(other.Branches);
		}

		public override bool Equals(object? obj)
		{
			return obj is TerminalShape other && Equals(other);
		}

		public override int GetHashCode()
		{
			var hash = new HashCode();
			hash.Add(IsReturn);
			foreach (var branch in Branches)
				hash.Add(branch);

			return hash.ToHashCode();
		}
	}
}
