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
	private readonly IMirOwnershipFlowFacts? graphFacts;

	/// <summary>
	/// Creates the ordinary flow pass. MIR graph facts are absent until an
	/// authoritative verified graph is supplied by the explicit overload.
	/// </summary>
	public FlowAnalysisPass(BindingContext context)
	{
		this.context = context;
		_definiteAssignment = new DefiniteAssignmentAnalyzer(context);
	}

	/// <summary>
	/// Creates a flow pass that consumes authoritative verified MIR graph
	/// facts instead of relying only on bounded syntax compatibility flow.
	/// </summary>
	internal FlowAnalysisPass(BindingContext context, IMirOwnershipFlowFacts? graphFacts)
	{
		this.context = context;
		this.graphFacts = graphFacts;
		_definiteAssignment = new DefiniteAssignmentAnalyzer(context);
	}

	/// <summary>
	/// Runs flow analysis while preserving compilation-unit namespace context for diagnostics and type resolution.
	/// </summary>
	public void Process(IEnumerable<CompilationUnitSyntax> units)
	{
		context.RequireLegacySourceResolution("Legacy source flow analysis");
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

		var result = _definiteAssignment.Analyze(function, graphFacts);
		var file = context.FileContexts[unit];
		foreach (var diagnostic in result.Diagnostics)
			context.Diagnostics.Report(file, diagnostic.Span, diagnostic.Message, diagnostic.Id);

		context.RecordBodyFlowAnalysis(function, result);
	}
}
