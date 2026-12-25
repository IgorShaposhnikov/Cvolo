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
	private readonly BindingContext context;
	private readonly IMirOwnershipFlowFactsSource graphFactsSource;

	/// <summary>
	/// Creates the flow pass with the required source of verified graph facts
	/// for exact diagnostic projection.
	/// </summary>
	internal FlowAnalysisPass(BindingContext context, IMirOwnershipFlowFactsSource graphFactsSource)
	{
		this.context = context;
		this.graphFactsSource = graphFactsSource;
		_definiteAssignment = new DefiniteAssignmentAnalyzer(context);
	}

	/// <summary>
	/// Runs flow analysis while preserving compilation-unit namespace context for diagnostics and type resolution.
	/// </summary>
	public void Process(IEnumerable<CompilationUnitSyntax> units)
	{
		foreach (var unit in units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);
			var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				// Generic bodies are analyzed once as templates. Their concrete specializations are
				// synthesized later from the same spans, so skipping templates would leave active-
				// variant diagnostics unemitted for generic functions.
				if (member is FunctionDeclarationSyntax func)
				{
					AnalyzeAndPublish(func, unit);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					foreach (var exportFunc in exportBlock.Functions)
					{
						AnalyzeAndPublish(exportFunc, unit);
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

		var graphFacts = graphFactsSource.Resolve(function);
		var result = _definiteAssignment.Analyze(function, graphFacts);
		var file = context.FileContexts[unit];
		foreach (var diagnostic in result.Diagnostics)
			context.Diagnostics.Report(file, diagnostic.Span, diagnostic.Message, diagnostic.Id);

		context.RecordBodyFlowAnalysis(function, result);
	}
}
