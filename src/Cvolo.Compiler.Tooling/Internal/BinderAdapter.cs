using Cvolo.Analysis;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// The immutable result of analyzing a <see cref="ProjectSnapshot"/>: the tooling diagnostics, the
/// parsed AST units, the per-document unit map, and the retained binder <see cref="BindingContext"/>
/// used by completion queries.
/// </summary>
internal sealed class AnalyzedProject
{
	/// <summary>
	/// The combined parse and bind diagnostics, matching the compiler pipeline's gating exactly.
	/// </summary>
	public required IReadOnlyList<Diagnostic> ResultDiagnostics { get; init; }

	/// <summary>
	/// The AST units that parsed successfully, in snapshot document order.
	/// </summary>
	public required IReadOnlyList<CompilationUnitSyntax> Units { get; init; }

	/// <summary>
	/// The parsed unit per document, or null for documents whose text failed to parse.
	/// </summary>
	public required IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument { get; init; }

	/// <summary>
	/// The retained binder context (non-null whenever at least one document parsed), or null.
	/// </summary>
	public required BindingContext? BinderContext { get; init; }

	/// <summary>
	/// Shared immutable publication facts for this analysis revision, including
	/// explicit HIR/MIR inspection outcomes and recovery status.
	/// </summary>
	public required SemanticSnapshot? SemanticSnapshot { get; init; }
}

/// <summary>
/// Internal bridge over the analysis binder: runs the compiler's parse + bind pipeline over a
/// <see cref="ProjectSnapshot"/> and yields tooling diagnostics for the whole project, retaining the
/// bound <see cref="BindingContext"/> for completion queries.
/// </summary>
internal static class BinderAdapter
{
	/// <summary>
	/// Analyzes <paramref name="snapshot"/> by parsing all documents and binding the parsed units
	/// (so the binder context is available to completion even when an unrelated document has parse
	/// errors). Bind diagnostics are only merged into the result when no parse errors remain,
	/// preserving the existing diagnostics contract.
	/// Instrumented with a <c>bind.project</c> operation (Â§38): parse spans come from
	/// ParserAdapter, pass spans from Binder, and degraded/faulted states are recorded
	/// honestly without changing semantics (Â§12).
	/// </summary>
	public static AnalyzedProject AnalyzeSnapshot(ProjectSnapshot snapshot)
	{
		var observer = snapshot.Observer.Safe();
		var snapshotId = snapshot.SnapshotId;

		using var analysisScope = observer.BeginOperation(new OperationStart
		{
			Event = "operation.started",
			Stage = "bind.project",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L1,
			OperationId = snapshotId is { } id ? id + ":bind" : null,
			AnalysisId = snapshotId,
			SnapshotId = snapshotId,
			Attributes = [new KeyValuePair<string, string>("documentCount", snapshot.Documents.Count.ToString())],
		});

		AnalyzedProject result;

		try
		{
			result = AnalyzeCore(snapshot, observer, analysisScope.OperationId, out var degradedReason);

			if (degradedReason is null)
			{
				analysisScope.Complete("success");
			}
			else
			{
				analysisScope.Complete("degraded", reason: degradedReason);
			}
		}
		catch (Exception ex)
		{
			// Record the fault honestly and rethrow: exception caching/propagation semantics
			// are owned by ProjectSnapshot's Lazy and must not change (never mask, Â§12).
			observer.Emit(new CompilerEvent
			{
				Event = "analysis.faulted",
				Kind = CompilerEventKind.Phase,
				Detail = DiagnosticDetail.L0,
				Stage = "bind.project",
				Outcome = "faulted",
				Reason = "exception",
				AnalysisId = snapshotId,
				SnapshotId = snapshotId,
				Attributes = ExceptionFacts.Describe(ex, includeStack: false),
			});
			analysisScope.Complete("faulted", reason: "exception");

			throw;
		}

		return result;
	}

	/// <summary>
	/// Analyzes only declaration-level facts for a snapshot. Used by tooling
	/// requests (such as aggregate field-name completion) whose result depends
	/// on type and field declarations but not on any function body. Body
	/// validation, flow, safety, ownership, and body-graph publication remain
	/// untouched for callers that request the full analysis.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot whose declarations are analyzed.
	/// </param>
	/// <returns>
	/// The declaration-level analysis result without body validation or semantic publication.
	/// </returns>
	public static AnalyzedProject AnalyzeDeclarationsSnapshot(ProjectSnapshot snapshot)
	{
		var (units, unitsByDocument, parseDiagnostics) = snapshot.ParseAll();
		BindingContext? binderContext = null;

		if (units.Count != 0 || snapshot.ExternalUnits.Count != 0)
		{
			var (compilation, allUnits) = PrepareCompilation(snapshot, units, pass: 0);
			if (allUnits.Count != 0)
			{
				compilation.BindDeclarations(allUnits);
			}

			binderContext = compilation.Binder.Context;
		}

		var diagnostics = parseDiagnostics.ToList();

		if (binderContext is not null)
		{
			var docByFilePath = snapshot.Documents.ToDictionary(
				documentEntry => documentEntry.Value.FilePath,
				documentEntry => documentEntry.Key,
				StringComparer.OrdinalIgnoreCase);
			diagnostics.AddRange(DiagnosticAdapter.ConvertDiagnostics(
				binderContext.Diagnostics,
				docByFilePath));
		}

		return new AnalyzedProject
		{
			ResultDiagnostics = diagnostics,
			Units = units,
			UnitsByDocument = unitsByDocument,
			BinderContext = binderContext,
			SemanticSnapshot = null,
		};
	}

	/// <summary>
	/// Creates the shared compilation service and prepares the source and package units for a
	/// binding pass over a snapshot.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot supplying semantic queries, packages, and base sources.
	/// </param>
	/// <param name="units">
	/// The parsed compilation units to register.
	/// </param>
	/// <param name="pass">
	/// The binding pass index; later passes use independent package units.
	/// </param>
	/// <returns>
	/// The prepared compilation service and the ordered unit list to bind.
	/// </returns>
	private static (CompilationService Compilation, List<CompilationUnitSyntax> AllUnits) PrepareCompilation(
		ProjectSnapshot snapshot, IReadOnlyList<CompilationUnitSyntax> units, int pass)
	{
		var compilation = CompilationService.FromQuerySnapshot(
			snapshot.SemanticQueries,
			WorkspaceSemanticInputs.ReadTarget(snapshot.CompilationInputs));

		// Map AST units to compilation contexts for the binder.
		foreach (var unit in units)
		{
			if (unit.Context is not null)
			{
				compilation.RegisterSourceUnit(unit, unit.Context);
			}
		}

		// Package/artifact units carry the same declarations the compiler binds. Add them to
		// the bound unit set and classify them exactly as the compiler driver does.
		// A newly typed empty duplicate must never replace the already
		// established layout of a richer struct in another editor document.
		// This ordering affects Tooling's recovery binding only; every
		// duplicate still receives the compiler's CVL4054 diagnostic.
		var allUnits = units
			.OrderByDescending(unit =>
				(unit.NamespaceDeclaration?.Members ?? unit.Members)
					.OfType<StructDeclarationSyntax>()
					.Sum(declaration => declaration.Fields.Count))
			.ThenBy(unit => unit.Context?.FilePath, StringComparer.OrdinalIgnoreCase)
			.ToList();
		var packageInputs = new List<WorkspacePackageBindingInput>(snapshot.ExternalUnits.Count);

		for (var externalIndex = 0; externalIndex < snapshot.ExternalUnits.Count; externalIndex++)
		{
			var external = pass == 0 ? snapshot.ExternalUnits[externalIndex] : snapshot.ExternalUnits[externalIndex].CreateIndependentUnit();
			var package = WorkspaceSemanticInputs.ReadPackage(snapshot.CompilationInputs, externalIndex);
			var defaults = external.GetImportedDefaultabilityCertificates();
			IReadOnlyDictionary<string, ImportedDefaultCertificate>? certificates = defaults?.ToDictionary(
				certificate => certificate.Key,
				certificate => new ImportedDefaultCertificate(certificate.Value.State, certificate.Value.Reason, certificate.Value.Fingerprint),
				StringComparer.Ordinal);

			packageInputs.Add(new WorkspacePackageBindingInput(
				external.Unit,
				package.IsApi,
				package.PackageId,
				package.Version,
				package.ArtifactFingerprint,
				certificates,
				external.StructLayouts,
				external.UnionLayouts,
				external.AbiContracts));
		}

		compilation.RegisterWorkspacePackages(packageInputs, allUnits, snapshot.BaseSourceFiles);

		return (compilation, allUnits);
	}

	/// <summary>
	/// Runs the two-pass parse and bind pipeline, publishes inspection facts for successful
	/// binds, and reconciles semantic diagnostics on damaged documents.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot being analyzed.
	/// </param>
	/// <param name="observer">
	/// The observer that receives bind and degradation events.
	/// </param>
	/// <param name="bindOperationId">
	/// The active project bind operation identifier.
	/// </param>
	/// <param name="degradedReason">
	/// Receives the degradation reason when binding falls back to syntax-only analysis.
	/// </param>
	/// <returns>
	/// The analyzed project result for the snapshot.
	/// </returns>
	private static AnalyzedProject AnalyzeCore(ProjectSnapshot snapshot, ICompilerObserver observer, string? bindOperationId, out string? degradedReason)
	{
		degradedReason = null;
		var allDiagnostics = new List<Diagnostic>();
		var docByFilePath = new Dictionary<string, DocumentId>(StringComparer.OrdinalIgnoreCase);

		foreach (var (docId, doc) in snapshot.Documents)
		{
			docByFilePath[doc.FilePath] = docId;
		}

		// Parse all files (generation-owned text when the snapshot came from a frozen capture).
		var (units, unitsByDocument, parseDiagnostics) = snapshot.ParseAll();

		BindingContext? binderContext = null;
		DiagnosticBag? binderDiagnostics = null;
		SemanticSnapshot? semanticSnapshot = null;

		// Bind once to disambiguate declarations in their real namespace/type
		// environment. Reparse only proven ambiguities and bind that final AST
		// once more; ordinary editing needs only the original single bind.
		for (var pass = 0; pass < 2; pass++)
		{
			binderContext = null;
			binderDiagnostics = null;
			semanticSnapshot = null;

			if (units.Count == 0 && snapshot.ExternalUnits.Count == 0)
				break;

			var (compilation, allUnits) = PrepareCompilation(snapshot, units, pass);
			var binder = compilation.Binder;

			try
			{
				compilation.BindAndValidateImports(allUnits, observer, bindOperationId);
				binderContext = binder.Context;
			}
			catch (NullReferenceException) when (parseDiagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
			{
				// A malformed editor buffer can yield an incomplete syntax graph.
				// Never cache the exception in ProjectSnapshot's Lazy analysis:
				// that would break unrelated semantic-token, inlay-hint, signature,
				// and CodeLens requests for the entire snapshot until the next edit.
				// Do not expose a half-bound context; keep the original parser
				// diagnostics and the independently available syntax-only services.
				binderContext = null;
				semanticSnapshot = null;
				degradedReason = "binder_exception_with_parse_errors";

				// Degradation is recorded as such â€” never as a successful analysis (Â§12).
				observer.Emit(new CompilerEvent
				{
					Event = "analysis.degraded",
					Kind = CompilerEventKind.Phase,
					Detail = DiagnosticDetail.L0,
					Stage = "bind.project",
					Outcome = "analysis_unavailable",
					Reason = "binder_exception_with_parse_errors",
					OperationId = bindOperationId,
					AnalysisId = snapshot.SnapshotId,
					SnapshotId = snapshot.SnapshotId,
					Attributes =
					[
						new KeyValuePair<string, string>("fallback", "syntax_only"),
						new KeyValuePair<string, string>(
							"parseErrorCount",
							parseDiagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToString()),
					],
				});
			}

			if (binderContext is not null)
			{
				binderDiagnostics = binder.Diagnostics;
				semanticSnapshot = compilation.PublishInspectionSnapshot();

				if (pass == 0)
				{
					if (AmbiguousDeclarationRecovery.TryRecover(snapshot, binderContext, unitsByDocument) is { } repaired)
					{
						(units, unitsByDocument, parseDiagnostics) = repaired;
						snapshot.RestartSemanticQueriesForRecovery();

						continue;
					}
				}
			}

			break;
		}

		allDiagnostics.AddRange(parseDiagnostics);

		// Parser recovery diagnostics own damaged spans. During parse errors
		// publish only provenance-stable duplicate-type binder findings, not
		// synthetic follow-on errors from incomplete statements.
		if (binderContext is not null && binderDiagnostics is not null)
		{
			var semantic = DiagnosticAdapter.ConvertDiagnostics(binderDiagnostics, docByFilePath);
			// A syntax error in one editor document must never mute legitimate
			// semantic errors in every other open document of the project.
			// Only semantic errors *inside the damaged document* need recovery
			// filtering; unaffected documents retain their normal diagnostics.
			var syntaxErrorDocuments = parseDiagnostics
				.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
				.Select(diagnostic => diagnostic.Location.DocumentId)
				.ToHashSet();
			if (syntaxErrorDocuments.Count > 0)
			{
				// The parser may have repaired a malformed declaration head such as
				// 'Begi\nx = Init();'. Its error must not hide the independent
				// immutability violation on the *real* assignment to x.
				//
				// Retain only diagnostics on a corresponding written assignment
				// target in the final recovered tree. Never publish a semantic
				// error solely because ANTLR synthesized a missing token.
				var writtenTargets = new HashSet<(DocumentId Document, int Start, int Length)>();

				foreach (var (documentId, unit) in unitsByDocument)
				{
					if (unit is null)
						continue;

					foreach (var node in Descendants(unit))
					{
						if (node is BinaryExpressionSyntax
							{
								Operator: "=",
								Left: IdentifierExpressionSyntax target
							})
						{
							if (target.Span.Start < 0)
							{
								continue;
							}

							if (target.Span.Length <= 0)
							{
								continue;
							}

							writtenTargets.Add((documentId, target.Span.Start, target.Span.Length));
						}
					}
				}

				var keptSemantic = semantic
					.Where(diagnostic => ShouldKeepSemanticDiagnostic(diagnostic, syntaxErrorDocuments, writtenTargets))
					.ToList();

				// Suppression is a real diagnostics-contract decision â€” make it visible (Â§38).
				var suppressedCount = semantic.Count - keptSemantic.Count;
				if (suppressedCount > 0)
				{
					observer.Emit(new CompilerEvent
					{
						Event = "bind.diagnostics_suppressed",
						Kind = CompilerEventKind.Phase,
						Detail = DiagnosticDetail.L1,
						Stage = "bind.project",
						Outcome = "suppressed",
						OperationId = bindOperationId,
						AnalysisId = snapshot.SnapshotId,
						SnapshotId = snapshot.SnapshotId,
						Attributes =
						[
							new KeyValuePair<string, string>("suppressedCount", suppressedCount.ToString()),
							new KeyValuePair<string, string>("cause", "parse_errors_in_damaged_documents"),
						],
					});
				}

				allDiagnostics.AddRange(keptSemantic);
			}
			else
			{
				allDiagnostics.AddRange(semantic);
			}
		}

		return new AnalyzedProject
		{
			ResultDiagnostics = allDiagnostics,
			Units = units,
			UnitsByDocument = unitsByDocument,
			BinderContext = binderContext,
			SemanticSnapshot = semanticSnapshot,
		};
	}

	/// <summary>
	/// Decides whether a semantic diagnostic survives recovery when its document also has parse
	/// errors, retaining parser-clean documents and proven assignment-immutability findings.
	/// </summary>
	/// <param name="diagnostic">
	/// The semantic diagnostic being filtered.
	/// </param>
	/// <param name="syntaxErrorDocuments">
	/// The documents that contain parse errors.
	/// </param>
	/// <param name="writtenTargets">
	/// The written assignment targets present in the recovered trees.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the diagnostic must be kept; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool ShouldKeepSemanticDiagnostic(
		Diagnostic diagnostic,
		HashSet<DocumentId> syntaxErrorDocuments,
		HashSet<(DocumentId Document, int Start, int Length)> writtenTargets)
	{
		// Parser-clean documents can be semantically invalid even
		// while a neighboring file is incomplete in the editor.
		if (!syntaxErrorDocuments.Contains(diagnostic.Location.DocumentId))
			return true;

		if (diagnostic.Id == DiagnosticIds.DuplicateTypeDefinition)
			return true;

		if (diagnostic.Id != DiagnosticIds.CannotAssignToImmutableVariable)
			return false;

		return writtenTargets.Contains((
			diagnostic.Location.DocumentId,
			diagnostic.Location.Span.Start,
			diagnostic.Location.Span.Length));
	}

	/// <summary>
	/// Walks only original or recovered AST nodes, never lexer guesses.
	/// </summary>
	/// <param name="node">
	/// The root node to traverse, or <see langword="null"/> when no node is available.
	/// </param>
	/// <returns>
	/// The root node followed by every descendant in traversal order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode? node)
	{
		if (node is null)
			yield break;

		yield return node;

		foreach (var child in node.GetChildren())
		{
			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}
}
