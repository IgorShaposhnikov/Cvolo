using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability;
using Cvolo.Observability.Abstractions;
using Cvolo.Packaging;
using Cvolo.Projects;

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
	/// Instrumented with a <c>bind.project</c> operation (§38): parse spans come from
	/// ParserAdapter, pass spans from Binder, and degraded/faulted states are recorded
	/// honestly without changing semantics (§12).
	/// </summary>
	public static AnalyzedProject AnalyzeSnapshot(ProjectSnapshot snapshot)
	{
		var observer = snapshot.Observer;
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
			// are owned by ProjectSnapshot's Lazy and must not change (never mask, §12).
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

		// Bind once to disambiguate declarations in their real namespace/type
		// environment. Reparse only proven ambiguities and bind that final AST
		// once more; ordinary editing needs only the original single bind.
		for (var pass = 0; pass < 2; pass++)
		{
			binderContext = null;
			binderDiagnostics = null;
			if (units.Count == 0 && snapshot.ExternalUnits.Count == 0)
				break;

			var binder = new Binder(snapshot.SemanticQueries);
			binder.Context.ConfigureTarget(WorkspaceSemanticInputs.ReadTarget(snapshot.CompilationInputs));

			// Map AST units to compilation contexts for the binder.
			foreach (var unit in units)
			{
				if (unit.Context is not null)
					binder.Context.FileContexts[unit] = unit.Context;
			}

			// Package/artifact units carry the same declarations the compiler binds. Add them to
			// the bound unit set and classify them exactly as the compiler driver does.
			// A newly typed empty duplicate must never replace the already
			// established layout of a richer struct in another editor document.
			// This ordering affects Tooling's recovery binding only; every
			// duplicate still receives the compiler's CVL4054 diagnostic.
			var allUnits = units
				.OrderByDescending(unit => (unit.NamespaceDeclaration?.Members ?? unit.Members)
					.OfType<StructDeclarationSyntax>().Sum(declaration => declaration.Fields.Count))
				.ThenBy(unit => unit.Context?.FilePath, StringComparer.OrdinalIgnoreCase)
				.ToList();
			for (var externalIndex = 0; externalIndex < snapshot.ExternalUnits.Count; externalIndex++)
			{
				var external = pass == 0 ? snapshot.ExternalUnits[externalIndex] : snapshot.ExternalUnits[externalIndex].CreateIndependentUnit();
				var package = WorkspaceSemanticInputs.ReadPackage(snapshot.CompilationInputs, externalIndex);
				allUnits.Add(external.Unit);
				binder.Context.FileContexts[external.Unit] = external.Unit.Context;
				if (package.IsApi)
				{
					binder.Context.ExternalPackageUnits.Add(external.Unit);
					if (external.DefaultabilityCertificates is { Count: > 0 } certificates)
					{
						foreach (var (typeName, cert) in certificates)
							binder.Context.ImportedDefaultCertificates[typeName] = new ImportedDefaultCertificate(cert.State, cert.Reason, cert.Fingerprint);
					}

					if (external.StructLayouts is { Count: > 0 } layouts)
					{
						foreach (var (_, plan) in layouts)
						{
							binder.Context.LayoutService.RegisterImportedPlan(plan, new PackageModuleKey(package.PackageId ?? throw new InvalidOperationException("Resolved package ID is missing."), package.Version ?? throw new InvalidOperationException("Resolved package version is missing.")));
						}
					}
				}
				else
					binder.Context.PackageTemplateUnits.Add(external.Unit);

				if (package.PackageId is { } externalPackageId && external.Unit.Context is { } externalContext)
					{
						binder.Context.RegisterPackageUnit(externalContext, externalPackageId, package.Version ?? throw new InvalidOperationException("Resolved package version is missing."), package.ArtifactFingerprint, requiresProducerLayout: package.IsApi && external.StructLayouts is { Count: > 0 });
						if (external.AbiContracts is not null)
							binder.Context.RegisterImportedAbiContracts(externalContext, external.AbiContracts);
					}
			}

			binder.Context.BaseSourcePaths.UnionWith(snapshot.BaseSourceFiles.Select(Path.GetFullPath));

			try
			{
				binder.Bind(allUnits, observer, bindOperationId);
				binder.Context.ValidateImportedAbiContracts();
				binderContext = binder.Context;
			}
			catch (NullReferenceException) when (parseDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
			{
				// A malformed editor buffer can yield an incomplete syntax graph.
				// Never cache the exception in ProjectSnapshot's Lazy analysis:
				// that would break unrelated semantic-token, inlay-hint, signature,
				// and CodeLens requests for the entire snapshot until the next edit.
				// Do not expose a half-bound context; keep the original parser
				// diagnostics and the independently available syntax-only services.
				binderContext = null;
				degradedReason = "binder_exception_with_parse_errors";

				// Degradation is recorded as such — never as a successful analysis (§12).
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
							parseDiagnostics.Count(d => d.Severity == DiagnosticSeverity.Error).ToString()),
					],
				});
			}

			if (binderContext is not null)
			{
				binderDiagnostics = binder.Diagnostics;
				if (pass == 0 && AmbiguousDeclarationRecovery.TryRecover(
					snapshot, binderContext, unitsByDocument) is { } repaired)
				{
					(units, unitsByDocument, parseDiagnostics) = repaired;
					snapshot.RestartSemanticQueriesForRecovery();
					continue;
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
			if (snapshot.IsPartial)
			{
				// Missing package declarations can change the candidate set for a call.
				// Preserve the finding and its original severity; the editor may present
				// its uncertainty without treating the incomplete universe as valid.
				var callArguments = new HashSet<(DocumentId Document, int Start, int Length)>();
				foreach (var (documentId, unit) in unitsByDocument)
				{
					foreach (var call in Descendants(unit).OfType<CallExpressionSyntax>())
					{
						if (call.FunctionName.Contains('.', StringComparison.Ordinal))
							callArguments.Add((documentId, call.ArgumentListSpan.Start, call.ArgumentListSpan.Length));
					}
				}

				// The unresolved receiver diagnostic shares its id with other unknown
				// type expressions. Only the argument span of a dotted call identifies
				// the call-resolution path; do not classify every CVL4129 as provisional.
				semantic = semantic.Select(diagnostic =>
				{
					var isCallResolution = diagnostic.Id is DiagnosticIds.UnresolvedFunctionCall or DiagnosticIds.NoOverloadOfFunctionMatchesArgumentTypes
						|| (diagnostic.Id == DiagnosticIds.UnknownTypeInExpression
							&& callArguments.Contains((diagnostic.Location.DocumentId, diagnostic.Location.Span.Start, diagnostic.Location.Span.Length)));
					if (diagnostic.Severity == DiagnosticSeverity.Error && isCallResolution)
						return diagnostic with { IsProvisional = true };

					return diagnostic;
				}).ToArray();
			}

			// A syntax error in one editor document must never mute legitimate
			// semantic errors in every other open document of the project.
			// Only semantic errors *inside the damaged document* need recovery
			// filtering; unaffected documents retain their normal diagnostics.
			var syntaxErrorDocuments = parseDiagnostics
				.Where(d => d.Severity == DiagnosticSeverity.Error)
				.Select(d => d.Location.DocumentId)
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
							} && target.Span.Start >= 0 && target.Span.Length > 0)
							writtenTargets.Add((documentId, target.Span.Start, target.Span.Length));
					}
				}

				var keptSemantic = semantic.Where(d =>
					// Parser-clean documents can be semantically invalid even
					// while a neighboring file is incomplete in the editor.
					!syntaxErrorDocuments.Contains(d.Location.DocumentId)
					|| d.Id == DiagnosticIds.DuplicateTypeDefinition
					|| (d.Id == DiagnosticIds.CannotAssignToImmutableVariable
						&& writtenTargets.Contains((
							d.Location.DocumentId,
							d.Location.Span.Start,
							d.Location.Span.Length)))).ToList();

				// Suppression is a real diagnostics-contract decision — make it visible (§38).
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
				allDiagnostics.AddRange(semantic);
		}

		return new AnalyzedProject
		{
			ResultDiagnostics = allDiagnostics,
			Units = units,
			UnitsByDocument = unitsByDocument,
			BinderContext = binderContext,
		};
	}
	/// <summary>Walk only original/recovered AST nodes, never lexer guesses.</summary>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode? node)
	{
		if (node is null)
			yield break;
		yield return node;
		foreach (var child in node.GetChildren())
			foreach (var descendant in Descendants(child))
				yield return descendant;
	}

}
