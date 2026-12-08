using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis;

/// <summary>
/// Completed local flow diagnostics and the exact query observations made
/// by the existing solver. The solver still reads revision-local semantic
/// state directly, so this is not a cross-revision reusable flow result.
/// </summary>
internal sealed record BodyFlowAnalysisResult(IReadOnlyList<QueryDiagnostic> Diagnostics, IReadOnlyList<QueryDependency> Reads);

public sealed partial class BindingContext
{
	private readonly Dictionary<FunctionDeclarationSyntax, IReadOnlyList<QueryDependency>> _bodyBindingReads = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<FunctionDeclarationSyntax, BodyFlowAnalysisResult> _bodyFlowResults = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Associates the completed root-block observations with its exact current
	/// declaration. A failed binding never publishes the observation scope.
	/// </summary>
	internal void RecordBodyBindingReads(FunctionDeclarationSyntax declaration, IReadOnlyList<QueryDependency> reads)
	{
		_bodyBindingReads[declaration] = reads;
	}

	internal IReadOnlyList<QueryDependency> GetBodyBindingReads(FunctionDeclarationSyntax declaration)
	{
		return _bodyBindingReads.GetValueOrDefault(declaration) ?? Array.Empty<QueryDependency>();
	}

	internal void RecordBodyFlowAnalysis(FunctionDeclarationSyntax declaration, BodyFlowAnalysisResult result)
	{
		_bodyFlowResults[declaration] = result;
	}

	internal BodyFlowAnalysisResult? GetBodyFlowAnalysis(FunctionDeclarationSyntax declaration)
	{
		return _bodyFlowResults.GetValueOrDefault(declaration);
	}
}
