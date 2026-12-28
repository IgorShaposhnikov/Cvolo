using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Coordinates flow analysis across concrete top-level and exported function bodies.
/// </summary>
public sealed class FlowAnalysisPass
{
	private readonly DefiniteAssignmentAnalyzer _definiteAssignment;
	private readonly BindingContext _context;
	private readonly IMirOwnershipFlowFactsSource _graphFactsSource;

	/// <summary>
	/// Creates the flow pass with the required source of verified graph facts
	/// for exact diagnostic projection.
	/// </summary>
	internal FlowAnalysisPass(BindingContext context, IMirOwnershipFlowFactsSource graphFactsSource)
	{
		_context = context;
		_graphFactsSource = graphFactsSource;
		_definiteAssignment = new DefiniteAssignmentAnalyzer(context);
	}

	/// <summary>
	/// Runs flow analysis while preserving compilation-unit namespace context for diagnostics and type resolution.
	/// </summary>
	public void Process(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			using var resolution = _context.EnterResolutionEnvironment(unit);
			var members = _context.CurrentNamespace is not null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				// Generic bodies are analyzed once as templates. Their concrete specializations are
				// synthesized later from the same spans, so skipping templates would leave active-
				// variant diagnostics unemitted for generic functions.
				if (member is FunctionDeclarationSyntax function)
				{
					AnalyzeAndPublish(function, unit);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					foreach (var exportedFunction in exportBlock.Functions)
					{
						AnalyzeAndPublish(exportedFunction, unit);
					}
				}
			}
		}
	}

	/// <summary>
	/// Publishes diagnostics only after the solver has completed the body. Later
	/// ownership diagnostics can still suppress the same spans as before.
	/// </summary>
	private void AnalyzeAndPublish(FunctionDeclarationSyntax function, CompilationUnitSyntax unit)
	{
		if (!function.HasBody)
			return;

		var graphFacts = _graphFactsSource.Resolve(function);
		var analysisResult = _definiteAssignment.Analyze(function, graphFacts);
		var file = _context.FileContexts[unit];

		foreach (var diagnostic in analysisResult.Diagnostics)
		{
			_context.Diagnostics.Report(file, diagnostic.Span, diagnostic.Message, diagnostic.Id);
		}

		_context.RecordBodyFlowAnalysis(function, analysisResult);
	}
}
