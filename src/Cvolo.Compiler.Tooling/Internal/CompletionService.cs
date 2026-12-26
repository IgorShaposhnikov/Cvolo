using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Antlr4.Runtime;
using Cvolo.Syntax.Antlr;
using AnalysisKind = Cvolo.Analysis.Completion.CompletionKind;
using AnalysisContext = Cvolo.Analysis.Completion.CompletionQueryContext;

using Cvolo.Compiler.Tooling.Completion;
using Cvolo.Analysis;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Analysis.Completion;
using Cvolo.Observability;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Orchestrates a completion request: token-level context (span, prefix, comment/literal, type-only
/// position), the shared per-project analysis (parsed units + bound context), the analysis-side
/// semantic query, keyword candidates, and final prefix filtering, type-context narrowing, overload
/// expansion, deterministic ordering, and on-demand resolution of callable candidates.
/// </summary>
internal static class CompletionService
{
	/// <summary>
	/// Maps each binder context (one per distinct analysis) to a stable opaque token so completion
	/// item ids minted against an analysis stay unambiguous and are rejected by any other analysis,
	/// including the probes used for member recovery.
	/// </summary>
	private static readonly ConditionalWeakTable<BindingContext, BinderToken> BinderTokenTable = new();

	private sealed class BinderToken
	{
		public required Guid Value { get; init; }
	}

	/// <summary>
	/// Computes the completion result for <paramref name="doc"/> at <paramref name="position"/> using
	/// <paramref name="project"/>'s already-established analysis. Never throws for recoverable editor
	/// input: comments, literals and unrecoverable parse contexts yield an empty candidate list with a
	/// valid replacement span. The whole request is one observable <c>completion.document</c> span (L0).
	/// </summary>
	public static CompletionResult Compute(ProjectSnapshot project, DocumentSnapshot doc, int position)
	{
		var observer = project.Observer.Safe();
		var scope = observer.BeginOperation(new OperationStart
		{
			Event = "completion.document.started",
			Stage = "completion.document",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L0,
			SnapshotId = project.SnapshotId,
		});

		try
		{
			var provenance = new CompletionProvenance();
			var result = ComputeCore(project, doc, position, provenance);
			EmitRecoveryDecision(observer, project, provenance, result);
			scope.Complete("success", attributes:
			[
				new KeyValuePair<string, string>("candidateCount", result.Candidates.Count.ToString()),
			]);
			return result;
		}
		catch (Exception)
		{
			scope.Complete("faulted", reason: "exception");
			throw;
		}
	}

	/// <summary>
	/// Provenance of the semantic query for one completion request: the original parse status
	/// before any recovery, the fallback/probe (if any) that shaped the final query context, and
	/// the resulting context (§32 <c>decision.completion.recovery</c>).
	/// </summary>
	private sealed class CompletionProvenance
	{
		/// <summary>Original parse status: lexical (no analysis requested), unit_present, or no_unit.</summary>
		public string ParseStatus { get; set; } = "lexical";

		/// <summary>Last applied recovery, shaping the final context: none | unit_probe | member_probe | member_fallback | initializer_probe | initializer_fallback.</summary>
		public string Recovery { get; set; } = "none";

		/// <summary>Final semantic query context, or not_run when no semantic query executed.</summary>
		public string QueryContext { get; set; } = "not_run";
	}

	private static void EmitRecoveryDecision(
		ICompilerObserver observer, ProjectSnapshot project, CompletionProvenance provenance, CompletionResult result)
	{
		if (provenance.ParseStatus == "lexical"
			|| !observer.IsEnabled(CompilerEventKind.Decision, DiagnosticDetail.L1))
		{
			return;
		}

		var outcome = provenance.Recovery == "none"
			? "none"
			: provenance.Recovery.Contains("fallback", StringComparison.Ordinal)
				? "fallback"
				: "probe";

		observer.Emit(new CompilerEvent
		{
			Event = "decision.completion.recovery",
			Kind = CompilerEventKind.Decision,
			Detail = DiagnosticDetail.L1,
			Priority = EventPriority.P1,
			Stage = "completion.document",
			Outcome = outcome,
			Reason = provenance.Recovery,
			SnapshotId = project.SnapshotId,
			Attributes =
			[
				new KeyValuePair<string, string>("parseStatus", provenance.ParseStatus),
				new KeyValuePair<string, string>("queryContext", provenance.QueryContext),
				new KeyValuePair<string, string>("candidateCount", result.Candidates.Count.ToString()),
			],
		});
	}

	private static CompletionResult ComputeCore(ProjectSnapshot project, DocumentSnapshot doc, int position, CompletionProvenance provenance)
	{
		var textContext = CompletionTextContext.Analyze(doc.Text, position);
		var span = textContext.ReplacementSpan;

		if (textContext.IsCommentOrLiteral)
			return new CompletionResult(span, []);
		// Immediately after "extension " the parser may have no extension node
		// yet. Offer only names introduced by real type-declaration tokens;
		// arbitrary capitalized identifiers and expression functions are not
		// extension targets. Prefer the closest preceding declaration.
		var beforeExtensionCaret = doc.Text.ToString()[..position];
		var targetMatch = Regex.Match(beforeExtensionCaret,
			@"(?<![A-Za-z0-9_])extension[ \t]+(?<target>[A-Za-z_][A-Za-z0-9_]*)?$");
		if (targetMatch.Success && !textContext.IsAttributeContext)
		{
			var prefix = targetMatch.Groups["target"].Value;
			var lexer = new CvoloLexer(new AntlrInputStream(doc.Text.ToString()));
			lexer.RemoveErrorListeners();
			var stream = new CommonTokenStream(lexer);
			stream.Fill();
			var typeNames = new List<(string Name, int Offset)>();
			var tokens = stream.GetTokens()
				.Where(t => t.Channel == Lexer.DefaultTokenChannel && t.Type != TokenConstants.EOF)
				.ToArray();
			for (var i = 0; i + 1 < tokens.Length; i++)
			{
				if (tokens[i].StartIndex >= targetMatch.Index) break;
				if (tokens[i].Type is not (CvoloLexer.STRUCT or CvoloLexer.UNION
					or CvoloLexer.INTERFACE or CvoloLexer.PROTOCOL
					or CvoloLexer.ENUM))
					continue;
				if (tokens[i + 1].Type == CvoloLexer.Identifier
					&& tokens[i + 1].Text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
					typeNames.Add((tokens[i + 1].Text, tokens[i + 1].StartIndex));
			}
			var types = typeNames.OrderByDescending(item => item.Offset)
				.DistinctBy(item => item.Name)
				.Select(item => new Completion.CompletionCandidate(
					null, item.Name, item.Name, Completion.CompletionKind.Type,
					null, null, CompletionResolvableFields.None))
				.ToArray();
			return new CompletionResult(span, types);
		}

		// A brand new file often contains only a half-typed declaration keyword.
		// No compilation unit exists yet, so do not depend on semantic recovery
		// to offer the compiler's authoritative top-level keyword list.
		var beforeCaret = doc.Text.ToString()[..position].Trim();
		if (beforeCaret.Length > 0
			&& string.Equals(beforeCaret, textContext.Prefix, StringComparison.Ordinal)
			&& !textContext.IsMemberAccessContext
			&& !textContext.IsAttributeContext)
		{
			var declarations = CompletionKeywordProvider.For(AnalysisContext.Declaration)
				.Where(word => word.StartsWith(textContext.Prefix, StringComparison.OrdinalIgnoreCase))
				.Select(word => new Completion.CompletionCandidate(
					null, word, word, Completion.CompletionKind.Keyword,
					null, null, CompletionResolvableFields.None))
				.ToArray();
			return new CompletionResult(span, declarations);
		}
		if (textContext.IsTryHandlerContext)
		{
			var words = new[] { "catch", "finally" };
			var handlers = words
				.Where(word => word.StartsWith(textContext.Prefix, StringComparison.OrdinalIgnoreCase))
				.Select(word => new Completion.CompletionCandidate(
					null, word, word, Completion.CompletionKind.Keyword,
					null, null, CompletionResolvableFields.None))
				.ToArray();
			return new CompletionResult(span, handlers);
		}

		// Inside an extension body a `~` can only begin a destructor named after the extended
		// type. Offer the full `~Type() { ... }` stub as a structured insertion template with a
		// plain-text fallback, so the developer gets the declaration skeleton in one Tab.
		if (textContext.IsDestructorContext)
		{
			var destructorCandidates = new List<Completion.CompletionCandidate>();
			if (textContext.DestructorTypeName.Length > 0)
			{
				var name = textContext.DestructorTypeName;
				var plainStub = $"~{name}() {{\n    \n}}";
				var plan = new CompletionInsertionPlan(
				[
					new CompletionLiteral($"~{name}() {{"),
					new CompletionLiteral("\n    "),
					new CompletionPlaceholder(""),
					new CompletionLiteral("\n}"),
				]);
				destructorCandidates.Add(new Completion.CompletionCandidate(
					null, $"~{name}()", plainStub, Completion.CompletionKind.Method,
					null, plan, CompletionResolvableFields.None));
			}

			return new CompletionResult(span, destructorCandidates);
		}

		// Inside an attribute list `[...]` offer the compiler's built-in attribute names using the
		// canonical suffix-stripped spelling (`Error`, not `ErrorAttribute`). The attribute surface
		// replaces the general declaration/keyword list, which is noise there.
		if (textContext.IsAttributeContext)
		{
			var attributeCandidates = new List<Completion.CompletionCandidate>();
			foreach (var name in DeclarationPass.IntrinsicAttributeNames)
			{
				if (!name.StartsWith(textContext.Prefix, StringComparison.OrdinalIgnoreCase))
					continue;

				attributeCandidates.Add(new Completion.CompletionCandidate(
					null, name, name, Completion.CompletionKind.Type,
					null, null, CompletionResolvableFields.None));
			}

			return new CompletionResult(span, attributeCandidates);
		}

		AnalyzedProject analysis;
		CompilationUnitSyntax? unit;
		var queryPosition = position;
		AnalyzedProject? analyzedForCandidates = null;
		AnalysisContext queryContext = AnalysisContext.None;
		IReadOnlyList<Analysis.Completion.CompletionCandidate> queryCandidates = [];

		var declarationInitializer = TryDeclarationInitializerQuery(project, doc, position, textContext);
		if (declarationInitializer is { } fast)
		{
			analysis = fast.Project;
			unit = fast.Unit;
			provenance.ParseStatus = "unit_present";
			analyzedForCandidates = analysis;
			queryContext = fast.Context;
			queryCandidates = fast.Candidates;
		}
		else
		{
			analysis = project.GetAnalysis();

			unit = analysis.UnitsByDocument.TryGetValue(doc.Id, out var parsed)
				? parsed
				: null;
			provenance.ParseStatus = unit is not null ? "unit_present" : "no_unit";

			if (unit is null)
			{
				var recovered = TryRecoverUnit(project, doc, position);
				if (recovered is null)
				{
					// An incomplete struct/union field may make the parser abandon the
					// whole unit. Its lexical type slot is still known and the lexer is
					// authoritative for primitive type keywords; keep completion useful.
					if (textContext.IsTypeContext)
					{
						var typeKeywords = CompletionKeywordProvider.TypeKeywordList
							.Where(keyword => keyword.StartsWith(textContext.Prefix, StringComparison.OrdinalIgnoreCase))
							.Select(keyword => new Completion.CompletionCandidate(
								null, keyword, keyword, Completion.CompletionKind.Keyword,
								null, null, CompletionResolvableFields.None))
							.ToArray();
						return new CompletionResult(span, typeKeywords);
					}
					// The primary parse produced no unit. A member-shaped or aggregate-initializer
					// request can still be recovered by the probes below; anything else degrades to empty.
					if (textContext.IsStatementStartContext)
					{
						var statementKeywords = CompletionKeywordProvider.For(AnalysisContext.Statement)
							.Where(keyword => keyword.StartsWith(textContext.Prefix, StringComparison.OrdinalIgnoreCase))
							.Select(keyword => new Completion.CompletionCandidate(
								null, keyword, keyword, Completion.CompletionKind.Keyword,
								null, null, CompletionResolvableFields.None))
							.ToArray();
						return new CompletionResult(span, statementKeywords);
					}
					if (!textContext.IsMemberAccessContext && !textContext.IsAggregateInitializerName)
						return new CompletionResult(span, []);
				}
				else
				{
					analysis = recovered.Value.Project;
					unit = recovered.Value.Unit;
					queryPosition = recovered.Value.Position;
					analyzedForCandidates = analysis;
					provenance.Recovery = "unit_probe";
				}
			}
			else
			{
				analyzedForCandidates = analysis;
			}

			// A parse error at the cursor can leave the whole project unbound (null binder
			// context). That must not suppress a recoverable member request; the probe below
			// runs a parseable snapshot instead.
			if (unit is not null && analysis.BinderContext is { } binderContext)
				(queryContext, queryCandidates) = RunQuery(project.Observer, binderContext, unit, queryPosition, textContext.IsAggregateInitializerValue);
		}

		// A malformed statement block can have a partial unit but no semantic
		// binder. Preserve only compiler-defined statement keywords in that case.
		if (queryContext == AnalysisContext.None && textContext.IsStatementStartContext)
			queryContext = AnalysisContext.Statement;

		// A declaration name slot (`Window |`, `Window g|`) is not an expression or statement
		// position. An incomplete declaration produces no declaration node, so the query would
		// otherwise fall through to the ambient value surface and leak unrelated functions and
		// globals into a slot that only names a variable. Suppress those candidates.
		if (textContext.IsDeclarationNameContext)
		{
			queryContext = AnalysisContext.DeclarationName;
			queryCandidates = [];
		}

		// A realistic editor buffer often ends at `receiver.|` / `receiver.mem|` with no
		// following semicolon yet. ANTLR can still return a non-null partial compilation unit,
		// but that unit may omit the MemberAccessExpression node. In that case a normal query
		// would be misclassified as Statement/Expression and leak globals/keywords after '.',
		// e.g. an unknown `v.v|` could suggest `value` / `var`. Lexical context is authoritative
		// only for deciding that this is member-shaped; receiver binding and candidates remain
		// entirely compiler-owned. Probe a parseable snapshot even when the original unit exists.
		if (textContext.IsMemberAccessContext && queryContext != AnalysisContext.Member)
		{
			var recovered = TryRecoverMemberQuery(project, doc, position);
			if (recovered is { } recoveredResult)
			{
				analyzedForCandidates = recoveredResult.Project;
				queryContext = recoveredResult.Context;
				queryCandidates = recoveredResult.Candidates;
				provenance.Recovery = "member_probe";
			}

			// Never degrade a member-shaped request to the general completion surface. If
			// recovery cannot bind a member access, an empty member result is safer and matches
			// the language-server contract for an unresolved receiver.
			if (queryContext != AnalysisContext.Member)
			{
				queryContext = AnalysisContext.Member;
				queryCandidates = [];
				provenance.Recovery = "member_fallback";
			}
		}

		// An incomplete aggregate initializer (`Player { Body = 1, | }`, `Player { d| }`) can
		// lose its initializer node to parser error recovery, so the query would otherwise fall
		// through to the ambient value surface and leak globals, functions, or keywords into a
		// slot that only names a field. Probe a parseable snapshot and offer the aggregate's own
		// fields instead.
		if (textContext.IsAggregateInitializerName
			&& (queryContext != AnalysisContext.Initializer || queryCandidates.Count == 0))
		{
			var recovered = TryRecoverInitializerQuery(project, doc, position);
			if (recovered is { } recoveredResult)
			{
				analyzedForCandidates = recoveredResult.Project;
				queryContext = recoveredResult.Context;
				queryCandidates = recoveredResult.Candidates;
				provenance.Recovery = "initializer_probe";
			}

			// Once the cursor is known to sit in a field-name slot, an unresolved aggregate
			// must never degrade to the ambient value surface (globals, functions, keywords).
			// An empty initializer result is the safe fallback.
			if (queryContext != AnalysisContext.Initializer)
			{
				queryContext = AnalysisContext.Initializer;
				queryCandidates = [];
				provenance.Recovery = "initializer_fallback";
			}
		}

		var candidates = new List<Completion.CompletionCandidate>();
		var seen = new HashSet<(string Label, Completion.CompletionKind Kind)>();
		var groupedCallableCandidates = queryCandidates
			.Where(candidate => candidate.Kind is AnalysisKind.Function or AnalysisKind.Method && candidate.CallableGroupKey is not null)
			.Select(candidate => (candidate.Label, candidate.Kind))
			.ToHashSet();
		var expandedCallableCandidates = new HashSet<(string Label, AnalysisKind Kind)>();

		foreach (var candidate in queryCandidates)
		{
			if (!candidate.Label.StartsWith(textContext.Prefix, StringComparison.OrdinalIgnoreCase))
				continue;

			var kind = MapKind(candidate.Kind);

			// Callable candidates are expanded into one candidate per overload so distinct
			// overloads stay distinct in the editor (LSP-7 supersedes the earlier label+kind
			// collapse for callables). Detail distinguishes them; insertion stays single-source.
			if (candidate.Kind is AnalysisKind.Function or AnalysisKind.Method)
			{
				// If the semantic query supplied an exact callable-group key for this source label,
				// discard any weaker fallback candidate with the same spelling. This protects member
				// completion from returning one rich semantic item plus one legacy/plain duplicate.
				if (candidate.CallableGroupKey is null && groupedCallableCandidates.Contains((candidate.Label, candidate.Kind)))
					continue;

				// A semantic label is expanded at most once. Distinct overloads remain separate inside
				// that exact compiler-selected group; unrelated owners are never merged by short name.
				if (candidate.CallableGroupKey is not null && !expandedCallableCandidates.Add((candidate.Label, candidate.Kind)))
					continue;

				if (!seen.Add((candidate.Label, kind)))
					continue;

				var expanded = analyzedForCandidates?.BinderContext is { } expansionContext
					? ExpandOverloads(expansionContext, candidate.CallableGroupKey, candidate.Label, kind, doc.Text, span)
					: null;
				if (expanded is not null)
				{
					candidates.AddRange(expanded);
					continue;
				}
			}
			else if (!seen.Add((candidate.Label, kind)))
			{
				continue;
			}

			candidates.Add(new Completion.CompletionCandidate(
				null, candidate.Label, candidate.InsertText, kind,
				candidate.Detail, null, CompletionResolvableFields.None));
		}

		// A declaration-only type slot in an unfinished struct or union may
		// still have a partial unit with query context None. The lexer already
		// identified the type position; supply the compiler's primitive types
		// regardless of whether semantic analysis recovered the incomplete field.
		if (textContext.IsTypeContext)
		{
			foreach (var keyword in CompletionKeywordProvider.TypeKeywordList)
			{
				if (keyword.StartsWith(textContext.Prefix, StringComparison.OrdinalIgnoreCase)
					&& seen.Add((keyword, Completion.CompletionKind.Keyword)))
				{
					candidates.Add(new Completion.CompletionCandidate(
						null, keyword, keyword, Completion.CompletionKind.Keyword,
						null, null, CompletionResolvableFields.None));
				}
			}
		}

		// Semantic recovery may classify a half-written identifier as an
		// expression, even though its lexical position begins a statement
		// (e.g. "if (true) { d| }"). The semantic context still supplies
		// symbols, but the compiler's statement keyword set is authoritative
		// at that boundary. Do not turn member or initializer contexts into
		// statements: those have dedicated completion contracts.
		var keywordContext = textContext.IsStatementStartContext
			&& queryContext is not (AnalysisContext.Member or AnalysisContext.Initializer or AnalysisContext.DeclarationName)
			? AnalysisContext.Statement
			: queryContext;
		foreach (var keyword in CompletionKeywordProvider.For(keywordContext))
		{
			if (!keyword.StartsWith(textContext.Prefix, StringComparison.OrdinalIgnoreCase))
				continue;

			if (!seen.Add((keyword, Completion.CompletionKind.Keyword)))
				continue;

			candidates.Add(new Completion.CompletionCandidate(
				null, keyword, keyword, Completion.CompletionKind.Keyword,
				null, null, CompletionResolvableFields.None));
		}

		// A raw-pointer field rejects `null` in safe code, so do not offer a keyword the compiler
		// will refuse. An unsafe or embedded raw-pointer slot still accepts it.
		if (textContext.IsAggregateInitializerValue
			&& textContext.AggregateInitializerFieldName is { } slotField
			&& textContext.AggregateInitializerTypeName is { } slotType
			&& unit is { } slotUnit
			&& analysis.BinderContext is { } slotContext
			&& CompletionQuery.IsRawPointerInitializerField(slotContext, slotType, slotField)
			&& !CompletionQuery.IsWithinUnsafeRegion(slotUnit, position))
		{
			candidates.RemoveAll(candidate =>
				candidate.Kind == Completion.CompletionKind.Keyword && candidate.Label == "null");
		}

		candidates.RemoveAll(candidate =>
			candidate.Kind == Completion.CompletionKind.Function &&
			candidate.Label is "sizeof" or "alignof" or "offsetof");

		// A field-name slot whose typed prefix matches none of the aggregate's fields must not
		// collapse to an empty list: that hides the creatable fields entirely. Fall back to the
		// remaining eligible fields, tagged with a client filter text that keeps them visible
		// under the typed prefix while the replacement range stays the typed prefix. A filtering
		// client (VS Code) would otherwise drop every item that does not match its own query.
		if (queryContext == AnalysisContext.Initializer
			&& !candidates.Any(candidate =>
				candidate.Kind is Completion.CompletionKind.StructField or Completion.CompletionKind.UnionVariant))
		{
			foreach (var candidate in queryCandidates)
			{
				if (candidate.Kind is not (AnalysisKind.StructField or AnalysisKind.UnionVariant))
					continue;

				var kind = MapKind(candidate.Kind);
				if (!seen.Add((candidate.Label, kind)))
					continue;

				candidates.Add(new Completion.CompletionCandidate(
					null, candidate.Label, candidate.InsertText, kind,
					candidate.Detail, null, CompletionResolvableFields.None,
					textContext.Prefix + candidate.Label));
			}
		}

		if (textContext.IsTypeContext || textContext.IsTypeArgumentContext)
		{
			// A type position keeps only type names, namespaces and type keywords. A generic
			// argument additionally excludes `void` (and any non-value type) because no value can
			// have type void, while a declaration type position may still name a return type.
			Func<string, bool> isKeywordAllowed = textContext.IsTypeArgumentContext
				? CompletionKeywordProvider.IsValueTypeKeyword
				: CompletionKeywordProvider.IsTypeKeyword;

			candidates.RemoveAll(candidate =>
				candidate.Kind != Completion.CompletionKind.Type &&
				candidate.Kind != Completion.CompletionKind.Namespace &&
				!(candidate.Kind == Completion.CompletionKind.Keyword && isKeywordAllowed(candidate.Label)));
		}

		provenance.QueryContext = queryContext.ToString();
		return new CompletionResult(span, candidates);
	}

	/// <summary>
	/// Resolves the lazily-resolvable fields of a callable completion candidate against exactly
	/// <paramref name="snapshot"/>. A null or unknown id (a foreign snapshot's id, a stale token, or
	/// an out-of-range ordinal) deterministically yields no result rather than an error.
	/// </summary>
	internal static CompletionResolvedInfo? Resolve(ProjectSnapshot snapshot, CompletionItemId itemId)
	{
		var analysis = snapshot.GetAnalysis();
		if (analysis.BinderContext is not { } context)
			return null;

		if (!BinderTokenTable.TryGetValue(context, out var token) || token.Value != itemId.SnapshotToken)
			return null;

		var all = EnumerateAll(context);
		if ((uint)itemId.Value >= (uint)all.Count)
			return null;

		var function = all[itemId.Value];
		return new CompletionResolvedInfo(DetailOf(context, function), DocumentationOf(context, function));
	}

	/// <summary>
	/// Turns a deduplicated callable query candidate into one candidate per overload. A single
	/// callable still gets an identity so its documentation and detail stay resolvable; only a null
	/// <paramref name="context"/> or an unknown label keeps the callers' single candidate path.
	/// </summary>
	private static List<Completion.CompletionCandidate>? ExpandOverloads(
		BindingContext? context, string? callableGroupKey, string label, Completion.CompletionKind kind, SourceText text, TextSpan span)
	{
		if (context is null || callableGroupKey is null
			|| !GroupFor(context, callableGroupKey, out var functions)
			|| functions.Count == 0)
		{
			return null;
		}

		var all = EnumerateAll(context);
		var token = TokenFor(context);
		var onlyOne = functions.Count == 1;
		var result = new List<Completion.CompletionCandidate>(functions.Count);
		foreach (var function in functions)
		{
			var ordinal = all.IndexOf(function);
			CompletionItemId? itemId = ordinal >= 0 ? new CompletionItemId(token, ordinal) : null;
			var plan = BuildInsertionPlan(label, function, text, span);
			result.Add(new Completion.CompletionCandidate(
				itemId,
				label,
				RenderPlainText(plan, label),
				kind,
				DetailOf(context, function),
				plan,
				CompletionResolvableFields.Detail | CompletionResolvableFields.Documentation));
		}

		return result;
	}

	/// <summary>
	/// Resolves one callable overload group by its exact compiler-selected key. Instance
	/// extension groups and associated groups live in separate tables, so a key names exactly
	/// one of them and the two forms never merge.
	/// </summary>
	private static bool GroupFor(BindingContext context, string key, out List<FunctionSymbol> functions)
	{
		if (context.OverloadedFunctions.TryGetValue(key, out var instance))
		{
			functions = instance;
			return true;
		}

		if (context.AssociatedFunctions.TryGetValue(key, out var associated))
		{
			functions = associated;
			return true;
		}
		functions = [];
		return false;
	}

	private static List<FunctionSymbol> EnumerateAll(BindingContext context)
	{
		var result = new List<FunctionSymbol>();
		foreach (var entry in context.OverloadedFunctions.OrderBy(e => e.Key, StringComparer.Ordinal))
			result.AddRange(entry.Value);
		foreach (var entry in context.AssociatedFunctions.OrderBy(e => e.Key, StringComparer.Ordinal))
			result.AddRange(entry.Value);
		return result;
	}

	private static Guid TokenFor(BindingContext context)
		=> BinderTokenTable.GetValue(context, static _ => new BinderToken { Value = Guid.NewGuid() }).Value;

	/// <summary>
	/// The initial distinguishing detail for a callable candidate: return type, source name, and
	/// parameter types. Computed identically at enumeration and at resolution time so a resolved
	/// value never contradicts the initial response.
	/// </summary>
	private static string DetailOf(BindingContext context, FunctionSymbol function)
	{
		var parameters = function.DeclaredParameters
			.Select(parameter => parameter.HasDefault
				? $"{parameter.Type.Name} {parameter.Name} = {parameter.DefaultArgument!.DisplayText}"
				: $"{parameter.Type.Name} {parameter.Name}");
		return $"{function.ReturnType.Name} {SourceNameOf(context, function)}({string.Join(", ", parameters)})";
	}

	/// <summary>
	/// Builds a structured call template tailored to the exact completion site so punctuation is
	/// never doubled: when the user has just opened the call (`name(` or `name(|`), the plan
	/// supplies the arguments and the final cursor but no leading or trailing parenthesis; when the
	/// call is closed or being edited mid-arguments, no plan is produced.
	/// </summary>

	private static CompletionInsertionPlan? BuildInsertionPlan(string label, FunctionSymbol function, SourceText text, TextSpan span)
	{
		var next = span.End;
		while (next < text.Length && char.IsWhiteSpace(text[next]))
			next++;
		var parenAfterName = next < text.Length && text[next] == '(';

		if (span.Length == 0)
		{
			var prev = span.Start - 1;
			while (prev >= 0 && char.IsWhiteSpace(text[prev]))
				prev--;
			if (prev >= 0 && text[prev] == '(')
			{
				// Freshly opened call: `name(|`. The cursor is right inside the parens with no
				// arguments, so the template fills the arguments without repeating anything.
				var segments = new List<CompletionInsertSegment>();
				AppendParameterPlaceholders(segments, function);
				segments.Add(new CompletionFinalCursor());
				return new CompletionInsertionPlan(segments);
			}

			if (IsInsideOpenCall(text, span.Start))
				return null;
		}

		if (parenAfterName)
		{
			// The open parenthesis was just typed after the name (`name|(`): the replacement span
			// covers the name, so keep the label, supply the arguments, and stop short of the
			// closing parenthesis to avoid doubling what the user may already have typed.
			var segments = new List<CompletionInsertSegment> { new CompletionLiteral(label) };
			AppendParameterPlaceholders(segments, function);
			segments.Add(new CompletionFinalCursor());
			return new CompletionInsertionPlan(segments);
		}

		var fullCall = new List<CompletionInsertSegment> { new CompletionLiteral(label), new CompletionLiteral("(") };
		AppendParameterPlaceholders(fullCall, function);
		fullCall.Add(new CompletionLiteral(")"));
		fullCall.Add(new CompletionFinalCursor());
		return new CompletionInsertionPlan(fullCall);
	}

	/// <summary>
	/// Appends one placeholder per declared parameter of <paramref name="function"/>, separated by
	/// literal ", " segments. Optional slots carry their canonical default as the placeholder text.
	/// </summary>
	private static void AppendParameterPlaceholders(List<CompletionInsertSegment> segments, FunctionSymbol function)
	{
		var first = true;
		foreach (var parameter in function.DeclaredParameters)
		{
			if (!first)
				segments.Add(new CompletionLiteral(", "));
			first = false;
			segments.Add(new CompletionPlaceholder(parameter.HasDefault ? parameter.DefaultArgument!.DisplayText : parameter.Name));
		}
	}

	private static string RenderPlainText(CompletionInsertionPlan? plan, string fallback)
	{
		if (plan is null)
			return fallback;

		string? label = null;
		var opensCall = false;

		foreach (var segment in plan.SnippetSegments)
		{
			if (segment is not CompletionLiteral literal)
				continue;

			label ??= literal.Text;
			if (literal.Text == "(")
				opensCall = true;
		}

		if (label is null)
			return string.Empty;

		return opensCall ? label + "()" : label;
	}

	/// <summary>
	/// Determines whether <paramref name="position"/> sits inside the arguments of an already-open
	/// call (an unmatched '(' before it with no intervening ')').
	/// </summary>
	private static bool IsInsideOpenCall(SourceText text, int position)
	{
		var depth = 0;
		for (var i = position - 1; i >= 0; i--)
		{
			var ch = text[i];
			if (ch == ')')
				depth++;
			else if (ch == '(')
			{
				if (depth == 0)
					return true;
				depth--;
			}
		}

		return false;
	}

	private static string? DocumentationOf(BindingContext context, FunctionSymbol function)
	{
		if (FindDeclaration(context, function) is not { } found
			|| !context.FileContexts.TryGetValue(found.Unit, out var fileContext))
		{
			return null;
		}

		return ExtractDocumentation(fileContext.Source, found.Node.Span.Start);
	}

	/// <summary>
	/// Locates the declaration node of a bound function by re-deriving the binder's own mangled
	/// names (same arithmetic as the binder, so no occurrence is matched by raw text).
	/// </summary>
	private static (CompilationUnitSyntax Unit, SyntaxNode Node)? FindDeclaration(BindingContext context, FunctionSymbol function)
	{
		foreach (var unit in context.FileContexts.Keys)
		{
			var ns = unit.NamespaceDeclaration?.Name;
			if (unit.NamespaceDeclaration is { } namespaceDeclaration)
			{
				foreach (var member in namespaceDeclaration.Members)
				{
					if (MatchNode(context, member, ns, function) is { } node)
						return (unit, node);
				}
			}

			foreach (var member in unit.Members)
			{
				if (MatchNode(context, member, ns, function) is { } node)
					return (unit, node);
			}
		}

		return null;
	}

	private static SyntaxNode? MatchNode(BindingContext context, SyntaxNode node, string? ns, FunctionSymbol function)
	{
		switch (node)
		{
			case FunctionDeclarationSyntax func:
				{
					var baseName = func.Name is "main" or "Main" ? "main" : context.GetMangledName(func.Name, ns);
					return TryResolveParameters(context, func.Parameters) is { } types
						&& string.Equals(context.GetOverloadedMangledName(baseName, types), function.Name, StringComparison.Ordinal)
						? node
						: null;
				}
			case ExtensionDeclarationSyntax extension:
				{
					var extendedType = context.ResolveType(context.NormalizeGenericName(extension.ExtendedTypeName));
					foreach (var method in extension.Methods)
					{
						var baseName = context.GetMangledName($"{extension.ExtendedTypeName}.{method.Name}", ns);
						if (extendedType is not null && TryResolveParameters(context, method.Parameters) is { } types)
						{
							// An associated callable is registered without the synthetic receiver, so
							// its signature must be compared against the declared parameters only.
							IReadOnlyList<TypeSymbol> signatureTypes = types;
							if (!method.IsAssociated)
							{
								var withReceiver = new List<TypeSymbol>(types.Count + 1)
							{
								new PointerTypeSymbol(extendedType, isMutable: false),
							};
								withReceiver.AddRange(types);
								signatureTypes = withReceiver;
							}

							if (string.Equals(context.GetOverloadedMangledName(baseName, signatureTypes), function.Name, StringComparison.Ordinal))
								return method;
						}
					}

					foreach (var constructor in extension.Constructors)
					{
						var baseName = context.GetMangledName(extension.ExtendedTypeName, ns);
						if (TryResolveParameters(context, constructor.Parameters) is { } types
							&& string.Equals(context.GetOverloadedMangledName(baseName, types), function.Name, StringComparison.Ordinal))
						{
							return constructor;
						}
					}

					return null;
				}
			default:
				return null;
		}
	}

	private static IReadOnlyList<TypeSymbol>? TryResolveParameters(BindingContext context, IReadOnlyList<ParameterSyntax> parameters)
	{
		var types = new List<TypeSymbol>(parameters.Count);
		foreach (var parameter in parameters)
		{
			var type = context.ResolveType(context.NormalizeGenericName(parameter.Type));
			if (type is null)
				return null;

			types.Add(type);
		}

		return types;
	}

	/// <summary>
	/// Extracts the contiguous <c>///</c> documentation block immediately preceding a source
	/// position. Ordinary <c>//</c> comments are intentionally ignored: only Cvolo documentation
	/// comments participate in completion/signature documentation.
	/// </summary>
	private static string? ExtractDocumentation(string source, int position)
	{
		if (position <= 0 || position > source.Length)
			return null;

		// AST declaration/parameter spans start at the first token rather than at indentation.
		// Normalize to the physical line start before scanning the immediately preceding /// block.
		var scan = position;
		while (scan > 0 && source[scan - 1] is not '\r' and not '\n')
			scan--;

		var lines = new Stack<string>();
		while (scan > 0)
		{
			var lineEnd = scan;
			while (lineEnd > 0 && source[lineEnd - 1] is '\r' or '\n')
				lineEnd--;

			var lineStart = lineEnd;
			while (lineStart > 0 && source[lineStart - 1] is not '\r' and not '\n')
				lineStart--;

			var line = source[lineStart..lineEnd].Trim();
			if (line.Length == 0 || !line.StartsWith("///", StringComparison.Ordinal))
				break;

			lines.Push(line[3..].Trim());
			scan = lineStart;
		}

		return lines.Count == 0 ? null : string.Join("\n", lines);
	}

	private static string LeafKey(string name)
	{
		var dot = name.LastIndexOf('.');
		return dot < 0 ? name : name[(dot + 1)..];
	}

	private static string SourceNameOf(BindingContext context, FunctionSymbol function)
	{
		// Prefer the compiler-owned source declaration spelling. Extension method symbols contain
		// receiver information in their mangled symbol name (for example Name_refNamespace_Type),
		// which must never leak into editor-facing completion detail.
		if (FindDeclaration(context, function) is { Node: FunctionDeclarationSyntax declaration })
			return declaration.Name;

		if (FindDeclaration(context, function) is { Node: ConstructorDeclarationSyntax constructor })
			return constructor.StructName;

		var name = LeafKey(function.Name);
		var nonThis = function.Parameters.Where(parameter => parameter.Name != "this").ToList();
		var suffix = string.Concat(nonThis.Select(parameter => "_" + MangleTypeName(parameter.Type.Name)));
		if (suffix.Length == 0)
			suffix = "_void";

		return name.EndsWith(suffix, StringComparison.Ordinal)
			? name[..^suffix.Length]
			: name;
	}

	private static string MangleTypeName(string name) =>
		name.Replace("<", "_")
			.Replace(">", "_")
			.Replace("[", "Arr")
			.Replace("]", "")
			.Replace(" ", "")
			.Replace(",", "_")
			.Replace(".", "_")
			.Replace("*", "Ptr");

	private const int ExplicitAggregateFieldCompletionThreshold = 100_000;

	/// <summary>
	/// Large-file aggregate field-name completion only needs the aggregate's
	/// declared fields, not body validation, flow, ownership, or body-graph
	/// publication. Try the declaration-only analysis first on documents past
	/// the explicit-completion threshold; the caller falls back to full
	/// analysis whenever the declaration query cannot answer the request.
	/// </summary>
	private static (AnalyzedProject Project, CompilationUnitSyntax Unit, AnalysisContext Context,
		IReadOnlyList<Analysis.Completion.CompletionCandidate> Candidates)? TryDeclarationInitializerQuery(
		ProjectSnapshot project, DocumentSnapshot doc, int position, CompletionTextContext textContext)
	{
		if (doc.Text.Length <= ExplicitAggregateFieldCompletionThreshold
			|| !textContext.IsAggregateInitializerName
			|| textContext.IsAggregateInitializerValue
			|| textContext.IsMemberAccessContext)
		{
			return null;
		}

		var declarations = project.GetDeclarationAnalysis();
		if (declarations.BinderContext is not { } binderContext
			|| !declarations.UnitsByDocument.TryGetValue(doc.Id, out var unit)
			|| unit is null)
		{
			return null;
		}

		Analysis.Completion.CompletionQueryResult result;
		try
		{
			result = CompletionQuery.Compute(binderContext, unit, position, inAggregateInitializerValue: false);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			// A declaration-only context is a fast path; any query that needs
			// full binding facts falls back to the complete analysis.
			return null;
		}

		if (result.Context != AnalysisContext.Initializer || result.Candidates.Count == 0)
		{
			return null;
		}

		return (declarations, unit, result.Context, result.Candidates);
	}

	private static (AnalysisContext Context, IReadOnlyList<Analysis.Completion.CompletionCandidate> Candidates) RunQuery(
		ICompilerObserver observer, BindingContext binderContext, CompilationUnitSyntax unit, int position, bool inAggregateInitializerValue = false)
	{
		// Completion queries derive their request-local resolution data from the immutable
		// snapshot publication; no process-wide or per-context monitor serializes them.
		var result = CompletionQuery.Compute(binderContext, unit, position, inAggregateInitializerValue);
		return (result.Context, result.Candidates);
	}

	private static (AnalyzedProject Project, AnalysisContext Context, IReadOnlyList<Analysis.Completion.CompletionCandidate> Candidates)? TryRecoverMemberQuery(
		ProjectSnapshot project, DocumentSnapshot doc, int position)
	{
		foreach (var probeText in CompletionTextContext.GetMemberProbeTexts(doc.Text, position))
		{
			var probed = project.WithDocument(doc.Id, SourceText.From(probeText)).GetAnalysis();
			if (probed.BinderContext is not { } binder)
				continue;

			if (!probed.UnitsByDocument.TryGetValue(doc.Id, out var unit) || unit is null)
				continue;

			var result = RunQuery(project.Observer, binder, unit, position);
			if (result.Context == AnalysisContext.Member)
				return (probed, result.Context, result.Candidates);
		}

		return null;
	}

	private static (AnalyzedProject Project, AnalysisContext Context, IReadOnlyList<Analysis.Completion.CompletionCandidate> Candidates)? TryRecoverInitializerQuery(
		ProjectSnapshot project, DocumentSnapshot doc, int position)
	{
		foreach (var probeText in CompletionTextContext.GetInitializerProbeTexts(doc.Text, position))
		{
			var probed = project.WithDocument(doc.Id, SourceText.From(probeText)).GetAnalysis();
			if (probed.BinderContext is not { } binder)
				continue;

			if (!probed.UnitsByDocument.TryGetValue(doc.Id, out var unit) || unit is null)
				continue;

			var result = RunQuery(project.Observer, binder, unit, position);
			if (result.Context == AnalysisContext.Initializer)
				return (probed, result.Context, result.Candidates);
		}

		return null;
	}

	private static (AnalyzedProject Project, CompilationUnitSyntax Unit, int Position)? TryRecoverUnit(
		ProjectSnapshot project, DocumentSnapshot doc, int position)
	{
		foreach (var (probeText, probePosition) in CompletionTextContext.GetProbeTexts(doc.Text, position))
		{
			var probed = project.WithDocument(doc.Id, SourceText.From(probeText)).GetAnalysis();
			if (probed.BinderContext is null ||
				!probed.UnitsByDocument.TryGetValue(doc.Id, out var probedUnit) ||
				probedUnit is null)
			{
				continue;
			}

			return (probed, probedUnit, probePosition);
		}

		return null;
	}

	internal static Completion.CompletionKind MapKind(AnalysisKind kind) => kind switch
	{
		AnalysisKind.Local => Completion.CompletionKind.Local,
		AnalysisKind.Parameter => Completion.CompletionKind.Parameter,
		AnalysisKind.Global => Completion.CompletionKind.Global,
		AnalysisKind.Function => Completion.CompletionKind.Function,
		AnalysisKind.Method => Completion.CompletionKind.Method,
		AnalysisKind.Type => Completion.CompletionKind.Type,
		AnalysisKind.Namespace => Completion.CompletionKind.Namespace,
		AnalysisKind.StructField => Completion.CompletionKind.StructField,
		AnalysisKind.UnionVariant => Completion.CompletionKind.UnionVariant,
		AnalysisKind.EnumVariant => Completion.CompletionKind.EnumVariant,
		AnalysisKind.EnumMetadata => Completion.CompletionKind.EnumMetadata,
		AnalysisKind.ArrayLength => Completion.CompletionKind.ArrayLength,
		_ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled analysis CompletionKind.")
	};
}
