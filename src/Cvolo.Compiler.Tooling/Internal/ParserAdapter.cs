using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Internal bridge over the syntax parser: parses every document into Core AST units and
/// converts parser diagnostics into tooling diagnostics, mapping each source file to its <see cref="DocumentId"/>.
/// </summary>
internal static class ParserAdapter
{
	/// <summary>
	/// Parses a generation-owned syntax tree. Binder mutations must never reach another
	/// snapshot through a process-wide cache of live AST nodes.
	/// </summary>
	private static (CompilationUnitSyntax? Unit, DiagnosticBag Diagnostics) ParseOne(string filePath, string text)
	{
		var context = new CompilationContext(text, filePath);
		var parser = new AntlrSyntaxParser();
		var unit = parser.Parse(context);

		return (unit, parser.Diagnostics);
	}

	/// <summary>
	/// Parses all <paramref name="documents"/> (one parser instance per document).
	/// Returns the non-null AST units, the per-document unit map (null where a document failed to
	/// parse), and the combined parse diagnostics across all documents.
	/// </summary>
	public static (IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics) ParseAll(IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents)
	{
		return Parse(documents, NoopCompilerObserver.Instance);
	}

	/// <summary>
	/// Parses all documents with observability, emitting one <c>parse.document</c> span per
	/// document inside a <c>parse.project</c> span (Ã‚Â§38) without changing parse results.
	/// </summary>
	public static (IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics) ParseAll(IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents, ICompilerObserver observer, QueryInputs? inputs = null)
	{
		return Parse(documents, observer, inputs);
	}

	/// <summary>
	/// Parses all <paramref name="documents"/> into generation-owned syntax. Every call allocates fresh <see cref="CompilationUnitSyntax"/> instances so that no live
	/// syntax object is shared between two independently bindable generations.
	/// </summary>
	public static (IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics) ParseFresh(IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents)
	{
		return Parse(documents, NoopCompilerObserver.Instance);
	}

	/// <summary>
	/// Parses all documents fresh with observability, producing the same results as
	/// <see cref="ParseFresh(IReadOnlyDictionary{DocumentId, DocumentSnapshot})"/>.
	/// </summary>
	public static (IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics) ParseFresh(IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents, ICompilerObserver observer, QueryInputs? inputs = null)
	{
		return Parse(documents, observer, inputs);
	}

	/// <summary>
	/// Runs the parse pipeline for all documents, tracking project and per-document observability
	/// spans while collecting converted diagnostics.
	/// </summary>
	/// <param name="documents">
	/// The documents to parse.
	/// </param>
	/// <param name="observer">
	/// The observer that receives parse spans.
	/// </param>
	/// <param name="inputs">
	/// Optional workspace semantic inputs that supply document content instead of the snapshot text.
	/// </param>
	/// <returns>
	/// The parsed units, the per-document unit map, and the combined tooling diagnostics.
	/// </returns>
	private static (IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics) Parse(IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents, ICompilerObserver observer, QueryInputs? inputs = null)
	{
		observer = observer.Safe();
		var units = new List<CompilationUnitSyntax>();
		var unitsByDocument = new Dictionary<DocumentId, CompilationUnitSyntax?>();
		var allDiagnostics = new List<Diagnostic>();
		var docByFilePath = new Dictionary<string, DocumentId>(StringComparer.OrdinalIgnoreCase);

		foreach (var (docId, doc) in documents)
		{
			docByFilePath[doc.FilePath] = docId;
		}

		using var projectScope = observer.BeginOperation(new OperationStart
		{
			Event = "parse.project.started",
			Stage = "parse.project",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L1,
			Attributes = [new KeyValuePair<string, string>("documentCount", documents.Count.ToString())],
		});

		var projectErrorCount = 0;

		foreach (var (docId, doc) in documents)
		{
			using var documentScope = observer.BeginOperation(new OperationStart
			{
				Event = "parse.document.started",
				Stage = "parse.document",
				Kind = CompilerEventKind.Phase,
				Detail = DiagnosticDetail.L1,
				ParentOperationId = projectScope.OperationId,
			});

			var source = inputs is null
				? new WorkspaceSemanticInputs.DocumentInput(doc.FilePath, doc.Text.ToString())
				: WorkspaceSemanticInputs.ReadDocument(inputs, docId);
			var (unit, diagnostics) = ParseOne(source.FilePath, source.Content);

			unitsByDocument[docId] = unit;

			if (unit is not null)
			{
				units.Add(unit);
			}

			var converted = DiagnosticAdapter.ConvertDiagnostics(diagnostics, docByFilePath);
			allDiagnostics.AddRange(converted);

			var errorCount = 0;

			foreach (var diagnostic in converted)
			{
				if (diagnostic.Severity == DiagnosticSeverity.Error)
				{
					errorCount++;
				}
			}

			projectErrorCount += errorCount;
			documentScope.Complete(
				errorCount == 0 ? "success" : "failed",
				attributes:
				[
					new KeyValuePair<string, string>("errorCount", errorCount.ToString()),
					new KeyValuePair<string, string>("hasUnit", (unit is not null).ToString()),
				]);
		}

		projectScope.Complete(
			"success",
			attributes:
			[
				new KeyValuePair<string, string>("documentCount", documents.Count.ToString()),
				new KeyValuePair<string, string>("unitCount", units.Count.ToString()),
				new KeyValuePair<string, string>("errorCount", projectErrorCount.ToString()),
			]);

		return (units, unitsByDocument, allDiagnostics);
	}
}
