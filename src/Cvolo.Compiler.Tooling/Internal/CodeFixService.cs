using Cvolo.Analysis;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Analysis.VisibilityChecks;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using CoreDiagnosticIds = Cvolo.Core.Diagnostics.DiagnosticIds;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Public entry points for compiler-provided code fixes. Every call resolves against exactly the
/// snapshot it is given; no newer snapshot, disk state, or mutable workspace state is consulted.
/// </summary>
internal static class CodeFixService
{
	/// <summary>
	/// Returns the code fixes intersecting a range in one snapshot document.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot whose code fix index is queried.
	/// </param>
	/// <param name="document">
	/// The document identifier to query.
	/// </param>
	/// <param name="range">
	/// The source range where quick fixes are requested.
	/// </param>
	/// <returns>
	/// The code fixes intersecting the requested range.
	/// </returns>
	internal static IReadOnlyList<CodeFixInfo> GetCodeFixes(ProjectSnapshot snapshot, DocumentId document, TextSpan range)
	{
		return snapshot.GetCodeFixIndex().GetCodeFixes(document, range);
	}

	/// <summary>
	/// Resolves one snapshot-owned code fix into its concrete source edits.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot that owns the fix.
	/// </param>
	/// <param name="fix">
	/// The code fix identifier to resolve.
	/// </param>
	/// <returns>
	/// The resolved edits or a failure explaining why the fix is unavailable.
	/// </returns>
	internal static CodeFixResolution ResolveCodeFix(ProjectSnapshot snapshot, CodeFixId fix)
	{
		return snapshot.GetCodeFixIndex().Resolve(fix);
	}
}

/// <summary>
/// One compiler-provided code fix suggestion with its title and edit set.
/// </summary>
internal sealed record CodeFixSuggestion(string Title, IReadOnlyList<CodeFixEdit> Edits);

/// <summary>
/// Snapshot-scoped index of compiler-provided code fixes. Entries are built once per snapshot from
/// the same immutable diagnostics the rest of the semantic API surfaces.
/// </summary>
internal sealed class CodeFixIndex
{
	/// <summary>
	/// The snapshot-local token embedded in every identifier issued by this index.
	/// </summary>
	private readonly Guid _token = Guid.NewGuid();

	/// <summary>
	/// The indexed code fix entries keyed by their snapshot-local numeric identifier.
	/// </summary>
	private readonly Dictionary<int, CodeFixEntry> _byId = new();

	/// <summary>
	/// The indexed code fix entries grouped by their owning document.
	/// </summary>
	private readonly Dictionary<DocumentId, List<CodeFixEntry>> _byDocument = new();

	/// <summary>
	/// The next numeric code fix identifier to allocate.
	/// </summary>
	private int _nextId;

	/// <summary>
	/// Creates an empty snapshot-scoped code fix index.
	/// </summary>
	private CodeFixIndex()
	{
	}

	/// <summary>
	/// Builds the code fix index by collecting registry suggestions for every document diagnostic.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot whose diagnostics are indexed.
	/// </param>
	/// <returns>
	/// The populated code fix index for the snapshot.
	/// </returns>
	internal static CodeFixIndex Build(ProjectSnapshot snapshot)
	{
		var index = new CodeFixIndex();

		foreach (var documentId in snapshot.DocumentIds)
		{
			var document = snapshot.GetDocument(documentId);

			foreach (var diagnostic in document.GetDiagnostics())
			{
				if (!CodeFixRegistry.TryCreate(document, diagnostic, out var suggestions))
					continue;

				foreach (var suggestion in suggestions)
				{
					index.Add(documentId, diagnostic, suggestion.Title, suggestion.Edits);
				}
			}
		}

		return index;
	}

	/// <summary>
	/// Adds one code fix entry unless the same title and diagnostic span are already recorded for
	/// the document.
	/// </summary>
	/// <param name="documentId">
	/// The document that owns the diagnostic and fix.
	/// </param>
	/// <param name="diagnostic">
	/// The diagnostic associated with the fix.
	/// </param>
	/// <param name="title">
	/// The user-facing quick fix title.
	/// </param>
	/// <param name="edits">
	/// The source edits produced by the fix.
	/// </param>
	private void Add(DocumentId documentId, Diagnostic diagnostic, string title, IReadOnlyList<CodeFixEdit> edits)
	{
		// A single root cause can raise several diagnostics at the same span (for example one
		// missing-initializer diagnostic per field). They yield the same fix, so keep one entry.
		if (_byDocument.TryGetValue(documentId, out var existing))
		{
			var hasDuplicate = existing.Any(entry => entry.Title == title && entry.Diagnostic.Location.Span == diagnostic.Location.Span);
			if (hasDuplicate)
			{
				return;
			}
		}

		var id = new CodeFixId(_token, _nextId++);
		var entry = new CodeFixEntry(id, title, diagnostic, edits);

		_byId[id.Value] = entry;

		if (!_byDocument.TryGetValue(documentId, out var entries))
		{
			entries = [];
			_byDocument[documentId] = entries;
		}

		entries.Add(entry);
	}

	/// <summary>
	/// Returns the indexed code fixes for a document that intersect the requested range.
	/// </summary>
	/// <param name="documentId">
	/// The document identifier to query.
	/// </param>
	/// <param name="range">
	/// The source range where quick fixes are requested.
	/// </param>
	/// <returns>
	/// The intersecting code fixes.
	/// </returns>
	internal IReadOnlyList<CodeFixInfo> GetCodeFixes(DocumentId documentId, TextSpan range)
	{
		if (!_byDocument.TryGetValue(documentId, out var entries))
			return [];

		var result = new List<CodeFixInfo>();

		foreach (var entry in entries)
		{
			if (Intersects(entry.Diagnostic.Location.Span, range))
			{
				result.Add(new CodeFixInfo(entry.Id, entry.Title, [entry.Diagnostic]));
			}
		}

		return result;
	}

	/// <summary>
	/// Resolves one fix identifier owned by this index into its edit set.
	/// </summary>
	/// <param name="fix">
	/// The code fix identifier to resolve.
	/// </param>
	/// <returns>
	/// The rename-safe success with edits or a failure when the identifier is stale or empty.
	/// </returns>
	internal CodeFixResolution Resolve(CodeFixId fix)
	{
		if (fix.SnapshotToken != _token || !_byId.TryGetValue(fix.Value, out var entry))
			return new CodeFixFailure("The code fix is not available for this project state.");

		if (entry.Edits.Count == 0)
			return new CodeFixFailure("The code fix produced no changes.");

		return new CodeFixSuccess(entry.Edits);
	}

	/// <summary>
	/// Checks whether a fix identifier belongs to this index and snapshot token.
	/// </summary>
	/// <param name="fix">
	/// The code fix identifier to check.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the identifier is owned by this index; otherwise
	/// <see langword="false"/>.
	/// </returns>
	internal bool Owns(CodeFixId fix)
	{
		return fix.SnapshotToken == _token && _byId.ContainsKey(fix.Value);
	}

	/// <summary>
	/// Checks whether two text spans overlap.
	/// </summary>
	/// <param name="left">
	/// The first span to compare.
	/// </param>
	/// <param name="right">
	/// The second span to compare.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the spans intersect; otherwise <see langword="false"/>.
	/// </returns>
	private static bool Intersects(TextSpan left, TextSpan right)
	{
		return left.Start <= right.End && right.Start <= left.End;
	}

	/// <summary>
	/// One indexed code fix entry with its snapshot-local identity and diagnostic context.
	/// </summary>
	private sealed record CodeFixEntry(CodeFixId Id, string Title, Diagnostic Diagnostic, IReadOnlyList<CodeFixEdit> Edits);
}

/// <summary>
/// Compiler-owned registry of diagnostics that have a semantics-safe quick fix. Titles and edit
/// sets are produced here so the language server never hardcodes a diagnostic id or reconstructs a
/// fix from diagnostic message text.
/// </summary>
internal static class CodeFixRegistry
{
	/// <summary>
	/// Creates the registered code fix suggestions for one snapshot diagnostic.
	/// </summary>
	/// <param name="document">
	/// The document containing the diagnostic.
	/// </param>
	/// <param name="diagnostic">
	/// The diagnostic whose fix suggestions are requested.
	/// </param>
	/// <param name="suggestions">
	/// Receives the suggestions produced for the diagnostic, or an empty list when unsupported.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when at least one fix kind matched the diagnostic; otherwise
	/// <see langword="false"/>.
	/// </returns>
	internal static bool TryCreate(DocumentSnapshot document, Diagnostic diagnostic, out IReadOnlyList<CodeFixSuggestion> suggestions)
	{
		switch (diagnostic.Id)
		{
			case CoreDiagnosticIds.DoubleLiteralToFloatAssignment:
				return TryCreateFloatSuffixFix(document, diagnostic, out suggestions);

			case CoreDiagnosticIds.UnresolvedFunctionCall:
				return TryCreateAddUsingFix(document, diagnostic, out suggestions);

			case CoreDiagnosticIds.MissingInitializerForFieldOfStruct:
				return TryCreateMissingFieldFix(document, diagnostic, out suggestions);

			default:
				suggestions = [];

				return false;
		}
	}

	/// <summary>
	/// Produces the float-literal suffix fix for a double-to-float assignment diagnostic.
	/// </summary>
	/// <param name="document">
	/// The document containing the literal.
	/// </param>
	/// <param name="diagnostic">
	/// The diagnostic locating the literal span.
	/// </param>
	/// <param name="suggestions">
	/// Receives the suffix suggestion.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a valid literal span yields a suggestion; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool TryCreateFloatSuffixFix(DocumentSnapshot document, Diagnostic diagnostic, out IReadOnlyList<CodeFixSuggestion> suggestions)
	{
		suggestions = [];

		var span = diagnostic.Location.Span;

		if (span.Length <= 0 || span.End > document.Text.Length)
			return false;

		var literal = document.Text.GetText(span);

		if (literal.Length == 0 || literal.EndsWith('f') || literal.EndsWith('F'))
			return false;

		var edit = new CodeFixEdit(document.Id, new TextSpan(span.End, 0), "f");
		suggestions = [new CodeFixSuggestion("Add 'f' suffix to make it a float literal", [edit])];

		return true;
	}

	/// <summary>
	/// Produces using-directive candidates for an unresolved function call when a declaring
	/// namespace can be determined.
	/// </summary>
	/// <param name="document">
	/// The requesting document.
	/// </param>
	/// <param name="diagnostic">
	/// The unresolved-call diagnostic whose argument list locates the call.
	/// </param>
	/// <param name="suggestions">
	/// Receives the using-directive suggestions.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when candidate namespaces were found; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool TryCreateAddUsingFix(DocumentSnapshot document, Diagnostic diagnostic, out IReadOnlyList<CodeFixSuggestion> suggestions)
	{
		suggestions = [];

		var snapshot = document.OwningSnapshot;

		if (snapshot is null)
			return false;

		var analysis = snapshot.GetAnalysis();

		if (!analysis.UnitsByDocument.TryGetValue(document.Id, out var unit) || unit is null)
			return false;

		var functionName = FindCalledFunctionName(unit, diagnostic.Location.Span, document.Text);

		if (functionName is null)
			return false;

		if (functionName.Length == 0)
			return false;

		if (functionName.Contains('.', StringComparison.Ordinal))
			return false;

		var candidates = FindDeclaringNamespaces(snapshot, analysis, unit, functionName);

		if (candidates.Count == 0)
			return false;

		var text = document.Text;
		var newline = text.ToString().Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
		var insertAt = FindUsingInsertionPoint(unit, text);
		var result = new List<CodeFixSuggestion>(candidates.Count);

		foreach (var candidate in candidates)
		{
			var edit = new CodeFixEdit(document.Id, new TextSpan(insertAt, 0), $"using {candidate};{newline}");
			result.Add(new CodeFixSuggestion($"Add 'using {candidate};'", [edit]));
		}

		suggestions = result;

		return true;
	}

	/// <summary>
	/// Offers to fill in the fields a struct literal omitted. The fix is only produced when every
	/// missing field is proven defaultable by the compiler: a local field is analyzed on the spot,
	/// and an imported field must carry a defaultability certificate that still matches the
	/// imported declaration. If any missing field cannot be proven (or lives in an unknown state),
	/// no fix is offered rather than synthesizing a value the language would not accept.
	/// </summary>
	private static bool TryCreateMissingFieldFix(DocumentSnapshot document, Diagnostic diagnostic, out IReadOnlyList<CodeFixSuggestion> suggestions)
	{
		suggestions = [];

		var snapshot = document.OwningSnapshot;

		if (snapshot is null)
			return false;

		var analysis = snapshot.GetAnalysis();

		if (analysis.BinderContext is not { } context)
			return false;

		if (!analysis.UnitsByDocument.TryGetValue(document.Id, out var unit) || unit is null)
			return false;

		var target = diagnostic.Location.Span;
		StructInitializationExpressionSyntax? initializer = null;

		foreach (var node in Descendants(unit))
		{
			if (node is not StructInitializationExpressionSyntax candidate)
			{
				continue;
			}

			if (candidate.Span.Start != target.Start)
			{
				continue;
			}

			if (candidate.Span.Length != target.Length)
			{
				continue;
			}

			initializer = candidate;

			break;
		}

		if (initializer is null)
			return false;

		using var resolution = context.EnterResolutionEnvironment(unit);

		if (context.ResolveType(context.NormalizeGenericName(initializer.StructTypeName)) is not StructTypeSymbol structType)
			return false;

		var supplied = new HashSet<string>(StringComparer.Ordinal);

		foreach (var member in initializer.Initializers)
		{
			supplied.Add(member.MemberName);
		}

		var declaringUnit = GetDeclaringUnit(context, structType);
		var analyzer = context.Defaultability;
		var missing = new List<StructFieldSymbol>();

		foreach (var field in structType.Fields)
		{
			if (supplied.Contains(field.Name))
				continue;

			if (!VisibilityChecker.IsAccessible(field.Visibility, context.CurrentUnit, declaringUnit))
				continue;

			if (!IsProvenDefaultable(context, analyzer, field.Type))
				return false;

			missing.Add(field);
		}

		if (missing.Count == 0)
			return false;

		var literal = document.Text.GetText(new TextSpan(initializer.Span.Start, initializer.Span.Length));
		var closeBrace = literal.LastIndexOf('}');

		if (closeBrace < 0)
			return false;

		var insertAt = initializer.Span.Start + closeBrace;
		var separator = initializer.Initializers.Count > 0 ? ", " : " ";
		var inserted = string.Join(", ", missing.Select(field => $"{field.Name} = default({field.Type.Name})"));
		var edit = new CodeFixEdit(document.Id, new TextSpan(insertAt, 0), separator + inserted);
		var title = missing.Count == 1
			? "Initialize missing field with a default value"
			: "Initialize missing fields with default values";

		suggestions = [new CodeFixSuggestion(title, [edit])];

		return true;
	}

	/// <summary>
	/// Checks whether a field type is proven defaultable either through an imported certificate or
	/// by the current declaration's defaultability analyzer.
	/// </summary>
	/// <param name="context">
	/// The binder context providing imported certificate resolution.
	/// </param>
	/// <param name="analyzer">
	/// The defaultability analyzer for local declarations.
	/// </param>
	/// <param name="type">
	/// The field type to validate.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the compiler proves the type defaultable; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsProvenDefaultable(BindingContext context, DefaultabilityAnalyzer analyzer, TypeSymbol type)
	{
		if (ImportedDefaultCertificateResolver.IsImported(context, type))
		{
			if (!ImportedDefaultCertificateResolver.TryResolve(context, type, out var eligible, out _, out var fingerprintMatches))
				return false;

			if (!eligible)
				return false;

			return fingerprintMatches;
		}

		var plan = analyzer.GetDefaultPlan(
			type,
			GeneralFormationContext.Instance,
			SafetyTier.Safe,
			candidate => ImportedDefaultCertificateResolver.IsImported(context, candidate));

		return plan.IsEligible;
	}

	/// <summary>
	/// Finds the compilation unit that declares a struct type, including its generic template.
	/// </summary>
	/// <param name="context">
	/// The binder context providing symbol unit lookup.
	/// </param>
	/// <param name="type">
	/// The semantic type whose declaring unit is requested.
	/// </param>
	/// <returns>
	/// The declaring compilation unit, or <see langword="null"/> when it is external or unavailable.
	/// </returns>
	private static CompilationUnitSyntax? GetDeclaringUnit(BindingContext context, TypeSymbol type)
	{
		if (context.SymbolUnits.TryGetValue(type.Name, out var direct))
			return direct;

		var genericIndex = type.Name.IndexOf('<');

		if (genericIndex > 0 && context.SymbolUnits.TryGetValue(type.Name[..genericIndex], out var template))
			return template;

		return null;
	}

	/// <summary>
	/// Finds the called function name whose argument list matches the diagnostic span.
	/// </summary>
	/// <param name="unit">
	/// The compilation unit to search.
	/// </param>
	/// <param name="argumentListSpan">
	/// The argument list span reported by the diagnostic.
	/// </param>
	/// <param name="text">
	/// The source text associated with the unit.
	/// </param>
	/// <returns>
	/// The called function name, or <see langword="null"/> when no matching call is found.
	/// </returns>
	private static string? FindCalledFunctionName(CompilationUnitSyntax unit, TextSpan argumentListSpan, SourceText text)
	{
		foreach (var node in Descendants(unit))
		{
			if (node is not CallExpressionSyntax call)
				continue;

			if (call.ArgumentListSpan.Start != argumentListSpan.Start)
				continue;

			if (call.ArgumentListSpan.Length != argumentListSpan.Length)
				continue;

			return call.FunctionName;
		}

		return null;
	}

	/// <summary>
	/// Finds namespaces that declare a matching function and are not already active in the
	/// requesting unit.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing external unit sources.
	/// </param>
	/// <param name="analysis">
	/// The analyzed project providing local compilation units.
	/// </param>
	/// <param name="requestingUnit">
	/// The unit whose active usings and namespace are excluded.
	/// </param>
	/// <param name="functionName">
	/// The unresolved function name to search for.
	/// </param>
	/// <returns>
	/// The candidate namespace names sorted ordinally.
	/// </returns>
	private static List<string> FindDeclaringNamespaces(ProjectSnapshot snapshot, AnalyzedProject analysis, CompilationUnitSyntax requestingUnit, string functionName)
	{
		var active = new HashSet<string>(StringComparer.Ordinal);

		foreach (var directive in requestingUnit.Usings)
		{
			if (!directive.IsExposed && !directive.IsAlias)
			{
				active.Add(directive.NamespaceName);
			}
		}

		if (requestingUnit.NamespaceDeclaration is { } ownNamespace)
		{
			foreach (var directive in ownNamespace.Usings)
			{
				if (!directive.IsExposed && !directive.IsAlias)
				{
					active.Add(directive.NamespaceName);
				}
			}

			active.Add(ownNamespace.Name);
		}

		var found = new HashSet<string>(StringComparer.Ordinal);

		foreach (var unit in EnumerateUnits(snapshot, analysis))
		{
			var namespaceName = unit.NamespaceDeclaration?.Name;
			var members = unit.NamespaceDeclaration?.Members ?? unit.Members;

			if (string.IsNullOrEmpty(namespaceName) || active.Contains(namespaceName))
				continue;

			foreach (var member in members)
			{
				if (member is FunctionDeclarationSyntax function && string.Equals(function.Name, functionName, StringComparison.Ordinal))
				{
					found.Add(namespaceName);

					break;
				}
			}
		}

		var result = new List<string>(found);
		result.Sort(StringComparer.Ordinal);

		return result;
	}

	/// <summary>
	/// Enumerates all local and external compilation units available for namespace lookup.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing external units.
	/// </param>
	/// <param name="analysis">
	/// The analyzed project providing parsed local units.
	/// </param>
	/// <returns>
	/// The local units followed by the external units.
	/// </returns>
	private static IEnumerable<CompilationUnitSyntax> EnumerateUnits(ProjectSnapshot snapshot, AnalyzedProject analysis)
	{
		foreach (var unit in analysis.Units)
		{
			yield return unit;
		}

		foreach (var external in snapshot.ExternalUnits)
		{
			yield return external.Unit;
		}
	}

	/// <summary>
	/// Finds the offset where a new using directive should be inserted after existing directives.
	/// </summary>
	/// <param name="unit">
	/// The compilation unit whose using lists are inspected.
	/// </param>
	/// <param name="text">
	/// The source text used to determine line-ending boundaries.
	/// </param>
	/// <returns>
	/// The insertion offset after the last existing using directive.
	/// </returns>
	private static int FindUsingInsertionPoint(CompilationUnitSyntax unit, SourceText text)
	{
		var lastEnd = -1;

		foreach (var directive in unit.Usings)
		{
			lastEnd = Math.Max(lastEnd, directive.Span.End);
		}

		if (unit.NamespaceDeclaration is { } ns)
		{
			foreach (var directive in ns.Usings)
			{
				lastEnd = Math.Max(lastEnd, directive.Span.End);
			}
		}

		if (lastEnd < 0)
			return 0;

		if (lastEnd + 1 < text.Length && text[lastEnd] == '\r' && text[lastEnd + 1] == '\n')
			return lastEnd + 2;

		if (lastEnd < text.Length && text[lastEnd] == '\n')
			return lastEnd + 1;

		return lastEnd;
	}

	/// <summary>
	/// Enumerates a syntax node and all descendants in parent-first order.
	/// </summary>
	/// <param name="root">
	/// The root node whose descendants are enumerated.
	/// </param>
	/// <returns>
	/// The descendants in traversal order.
	/// </returns>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode root)
	{
		foreach (var child in root.GetChildren())
		{
			yield return child;

			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}
}
