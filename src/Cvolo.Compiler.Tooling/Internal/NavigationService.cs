using Cvolo.Analysis;
using Cvolo.Analysis.Completion;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Observability.Abstractions;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;
using CompilationContext = Cvolo.Core.Diagnostics.CompilationContext;
using CoreTextSpan = Cvolo.Core.Diagnostics.TextSpan;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Public entry points for the tooling navigation API. Each call resolves against exactly the
/// snapshot it is given; no newer snapshot, disk state, or mutable workspace state is consulted.
/// </summary>
internal static class NavigationService
{
	/// <summary>
	/// Resolves the symbol at a document position against the snapshot navigation index.
	/// </summary>
	internal static SymbolLookupResult? GetSymbol(ProjectSnapshot snapshot, DocumentSnapshot document, int position)
	{
		return snapshot.GetNavigationIndex().Lookup(document.Id, position);
	}

	/// <summary>
	/// Collects the declarations defining a snapshot-local symbol while tracing the lookup.
	/// </summary>
	internal static IReadOnlyList<SymbolDefinition> GetDefinitions(ProjectSnapshot snapshot, SymbolId symbol)
	{
		var observer = snapshot.Observer.Safe();
		var scope = observer.BeginOperation(new OperationStart
		{
			Event = "navigation.definition.started",
			Stage = "navigation.definition",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L0,
			SnapshotId = snapshot.SnapshotId,
		});

		try
		{
			var definitions = snapshot.GetNavigationIndex().Definitions(symbol);
			scope.Complete(
				definitions.Count > 0 ? "found" : "not_found",
				attributes: [new KeyValuePair<string, string>("definitionCount", definitions.Count.ToString())]);

			return definitions;
		}
		catch
		{
			scope.Complete("faulted", reason: "exception");

			throw;
		}
	}

	/// <summary>
	/// Collects package source declarations mapped to a snapshot-local symbol and records the mapping decision.
	/// </summary>
	internal static IReadOnlyList<PackageSourceDefinition> GetPackageSourceDefinitions(ProjectSnapshot snapshot, SymbolId symbol)
	{
		var definitions = snapshot.GetNavigationIndex().PackageSourceDefinitions(symbol);
		var observer = snapshot.Observer.Safe();
		if (observer.IsEnabled(CompilerEventKind.Decision, DiagnosticDetail.L1))
		{
			observer.Emit(new CompilerEvent
			{
				Event = "navigation.source_map",
				Kind = CompilerEventKind.Decision,
				Detail = DiagnosticDetail.L1,
				Stage = "navigation.source_map",
				Outcome = definitions.Count > 0 ? "mapped" : "unmapped",
				SnapshotId = snapshot.SnapshotId,
				Attributes = [new KeyValuePair<string, string>("definitionCount", definitions.Count.ToString())],
			});
		}

		return definitions;
	}

	/// <summary>
	/// Returns the document outline symbols recorded for a snapshot document while tracing the lookup.
	/// </summary>
	internal static IReadOnlyList<DocumentSymbolInfo> GetDocumentSymbols(ProjectSnapshot snapshot, DocumentId document)
	{
		var observer = snapshot.Observer.Safe();
		var scope = observer.BeginOperation(new OperationStart
		{
			Event = "document_symbols.started",
			Stage = "document_symbols",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L0,
			SnapshotId = snapshot.SnapshotId,
		});

		try
		{
			var symbols = snapshot.GetNavigationIndex().DocumentSymbols(document);
			scope.Complete(
				"success",
				attributes: [new KeyValuePair<string, string>("symbolCount", symbols.Count.ToString())]);

			return symbols;
		}
		catch
		{
			scope.Complete("faulted", reason: "exception");

			throw;
		}
	}
}

/// <summary>
/// Snapshot-scoped index of semantic symbols. Declaration entries are built structurally from the
/// parsed syntax; occurrence resolution delegates to the compiler's own binding
/// (<see cref="CompletionQuery.ResolveSymbol"/>) and is therefore never matched by raw text.
/// </summary>
internal sealed class NavigationIndex
{
	/// <summary>
	/// The monitor that serializes lazy binding-context access on this index.
	/// </summary>
	private readonly object _binderGate = new();

	/// <summary>
	/// The snapshot-local token embedded in identifiers issued by this index.
	/// </summary>
	private readonly Guid _token = Guid.NewGuid();

	/// <summary>
	/// The project snapshot whose declarations are indexed.
	/// </summary>
	private readonly ProjectSnapshot _snapshot;

	/// <summary>
	/// The analyzed project providing syntax units and binding data.
	/// </summary>
	private readonly AnalyzedProject _analysis;

	/// <summary>
	/// The retained binder context used for occurrence resolution, when available.
	/// </summary>
	private readonly BindingContext? _binderContext;

	/// <summary>
	/// The declaration entries keyed by their syntax declaration node.
	/// </summary>
	private readonly Dictionary<SyntaxNode, Entry> _byDeclaration = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// The declaration entries keyed by their snapshot-local numeric identifier.
	/// </summary>
	private readonly Dictionary<int, Entry> _byId = new();

	/// <summary>
	/// The document outline trees keyed by document identifier.
	/// </summary>
	private readonly Dictionary<DocumentId, IReadOnlyList<DocumentSymbolInfo>> _outlines = new();

	/// <summary>
	/// The interface conformance target entries keyed by their concrete declaration entry.
	/// </summary>
	private readonly Dictionary<Entry, Entry> _conformanceTargets = new();

	/// <summary>
	/// The package source definitions keyed by their source definition identifier.
	/// </summary>
	private readonly Dictionary<int, List<PackageSourceDefinition>> _packageSourceDefinitions = new();

	/// <summary>
	/// The built-in declaration entries keyed by their distinct declaration name.
	/// </summary>
	private readonly Dictionary<string, Entry> _builtinByName = new(StringComparer.Ordinal);

	/// <summary>
	/// The exported declaration names keyed by their syntax declaration node.
	/// </summary>
	private readonly Dictionary<SyntaxNode, string?> _exports = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// The next numeric declaration entry identifier to allocate.
	/// </summary>
	private int _nextId;

	/// <summary>
	/// Builds the declaration, package-source, conformance, and outline indexes for one snapshot.
	/// </summary>
	private NavigationIndex(ProjectSnapshot snapshot)
	{
		_snapshot = snapshot;
		var observer = snapshot.Observer.Safe();
		var indexScope = observer.BeginOperation(new OperationStart
		{
			Event = "declaration_index.started",
			Stage = "index.declarations",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L1,
			SnapshotId = snapshot.SnapshotId,
		});
		_analysis = snapshot.GetAnalysis();
		_binderContext = _analysis.BinderContext;
		BuildDeclarations();
		BuildExternalDeclarations();
		BuildPackageSourceDefinitions();
		BuildConformanceRedirects();
		BuildOutlines();
		indexScope.Complete("success", attributes:
		[
			new KeyValuePair<string, string>("declarationCount", _byId.Count.ToString()),
			new KeyValuePair<string, string>("outlineCount", _outlines.Count.ToString()),
		]);
	}

	/// <summary>
	/// Creates the navigation index for the given snapshot.
	/// </summary>
	internal static NavigationIndex Build(ProjectSnapshot snapshot)
	{
		return new(snapshot);
	}

	/// <summary>
	/// Resolves the symbol at a position in a document, recording operation and decision events.
	/// </summary>
	internal SymbolLookupResult? Lookup(DocumentId document, int position)
	{
		if (!_snapshot.TryGetDocument(document, out _))
			throw new KeyNotFoundException($"Document {document} not found in this snapshot.");

		var observer = _snapshot.Observer.Safe();
		var scope = observer.BeginOperation(new OperationStart
		{
			Event = "symbols.resolve.started",
			Stage = "symbols.resolve",
			Kind = CompilerEventKind.Phase,
			Detail = DiagnosticDetail.L1,
			SnapshotId = _snapshot.SnapshotId,
			Attributes = [new KeyValuePair<string, string>("position", position.ToString())],
		});

		string? missReason;
		string? resolvedKind;
		bool viaConformanceRedirect;
		SymbolLookupResult? result;

		try
		{
			result = LookupCore(document, position, observer, out missReason, out resolvedKind, out viaConformanceRedirect);
		}
		catch
		{
			scope.Complete("faulted", reason: "exception");

			throw;
		}

		var outcome = result is null ? "not_found" : "found";
		var terminalAttributes = new List<KeyValuePair<string, string>>
		{
			new("resolvedKind", resolvedKind ?? "unknown"),
			new("viaConformanceRedirect", viaConformanceRedirect ? "true" : "false"),
		};

		if (missReason is not null)
		{
			terminalAttributes.Add(new("missReason", missReason));
		}

		scope.Complete(outcome, attributes: terminalAttributes);

		if (observer.IsEnabled(CompilerEventKind.Decision, DiagnosticDetail.L1))
		{
			observer.Emit(new CompilerEvent
			{
				Event = "decision.made",
				Kind = CompilerEventKind.Decision,
				Detail = DiagnosticDetail.L1,
				Stage = "symbols.resolve",
				Outcome = outcome,
				Reason = missReason,
				SnapshotId = _snapshot.SnapshotId,
				Attributes =
				[
					new("position", position.ToString()),
					new("resolvedKind", resolvedKind ?? "unknown"),
					new("viaConformanceRedirect", viaConformanceRedirect ? "true" : "false"),
				],
			});
		}

		return result;
	}

	/// <summary>
	/// Resolves the symbol at a document position and reports the lookup outcome through the out parameters.
	/// </summary>
	private SymbolLookupResult? LookupCore(
		DocumentId document,
		int position,
		ICompilerObserver observer,
		out string? missReason,
		out string? resolvedKind,
		out bool viaConformanceRedirect)
	{
		missReason = null;
		resolvedKind = null;
		viaConformanceRedirect = false;

		if (_binderContext is null || !_analysis.UnitsByDocument.TryGetValue(document, out var unit) || unit is null)
		{
			missReason = "no_bound_unit";

			return null;
		}

		if (LookupBuiltinOperator(unit, position) is { } builtinResult)
		{
			resolvedKind = "builtin_operator";

			return builtinResult;
		}

		var binderContext = _binderContext;
		var resolved = HostObservationGate.Run(
			observer,
			_binderGate,
			"binder_context.lock_wait",
			() => CompletionQuery.ResolveSymbol(binderContext, unit, position));

		if (resolved is null)
		{
			missReason = "unresolved";

			return null;
		}

		if (!_byDeclaration.TryGetValue(resolved.Declaration, out var entry))
		{
			missReason = "not_in_declaration_index";

			return null;
		}

		// An extension method that implements an interface member navigates to the interface's
		// declaration (F12). Calls to the method keep the implementation: only the declaration
		// name itself, which is inside the method's own name span, is redirected.
		if (TryGetConformanceTarget(resolved, entry, position, out var redirectedEntry))
		{
			entry = redirectedEntry;
			viaConformanceRedirect = true;
		}

		resolvedKind = resolved.Kind.ToString();

		return new SymbolLookupResult(
			entry.Id,
			new TextSpan(resolved.SubjectSpan.Start, resolved.SubjectSpan.Length),
			MapKind(resolved.Kind),
			resolved.Name,
			resolved.DisplayText,
			resolved.Documentation,
			NativeInteropFor(resolved.Declaration));
	}

	/// <summary>
	/// Checks whether a resolved extension method declaration should redirect to an interface member
	/// when its own name span contains the queried position.
	/// </summary>
	private bool TryGetConformanceTarget(
		ResolvedSymbol resolved,
		Entry entry,
		int position,
		out Entry redirectedEntry)
	{
		redirectedEntry = entry;

		if (resolved.Declaration is not FunctionDeclarationSyntax method)
			return false;

		if (position < method.NameSpan.Start || position > method.NameSpan.End)
			return false;

		if (!_conformanceTargets.TryGetValue(entry, out var interfaceEntry))
			return false;

		redirectedEntry = interfaceEntry;

		return true;
	}

	/// <summary>
	/// Resolves a symbol at a position without hover-grade enrichment, for whole-project passes
	/// such as CodeLens reference counting. A navigable symbol returns an entry exactly as in
	/// <see cref="Lookup"/>, while <paramref name="resolved"/> additionally reaches locals and
	/// parameters, which the navigation index never sees.
	/// </summary>
	internal SymbolLookupResult? LookupOccurrence(DocumentId document, int position, out ResolvedSymbol? resolved)
	{
		resolved = null;

		if (_binderContext is null || !_analysis.UnitsByDocument.TryGetValue(document, out var unit) || unit is null)
			return null;

		resolved = CompletionQuery.ResolveSymbol(_binderContext, unit, position, includeDocumentationAndType: false);

		if (resolved is null || !_byDeclaration.TryGetValue(resolved.Declaration, out var entry))
			return null;

		return new SymbolLookupResult(
			entry.Id,
			new TextSpan(resolved.SubjectSpan.Start, resolved.SubjectSpan.Length),
			MapKind(resolved.Kind),
			resolved.Name,
			resolved.DisplayText,
			resolved.Documentation,
			NativeInteropFor(resolved.Declaration));
	}

	/// <summary>
	/// The compiler-resolved type of the symbol at <paramref name="position"/>, when the
	/// compiler's own binding proves one. This is the single place the type crosses from the
	/// analysis layer into Tooling; callers must treat a null as "unavailable" rather than
	/// infer a type themselves (Â§25, Â§54).
	/// </summary>
	internal TypeSymbol? TypeAt(DocumentId document, int position)
	{
		if (!_snapshot.TryGetDocument(document, out _))
			throw new KeyNotFoundException($"Document {document} not found in this snapshot.");

		if (_binderContext is null || !_analysis.UnitsByDocument.TryGetValue(document, out var unit) || unit is null)
			return null;

		return CompletionQuery.ResolveSymbol(_binderContext, unit, position)?.ResolvedType;
	}

	/// <summary>
	/// Finds a builtin operator keyword at the position, matching sizeof, alignof, and offsetof expressions.
	/// </summary>
	private SymbolLookupResult? LookupBuiltinOperator(SyntaxNode unit, int position)
	{
		foreach (var node in Descendants(unit))
		{
			var name = node switch
			{
				SizeofExpressionSyntax => "sizeof",
				AlignofExpressionSyntax => "alignof",
				OffsetofExpressionSyntax => "offsetof",
				_ => null,
			};

			if (name is null || position < node.Span.Start || position >= node.Span.Start + name.Length)
				continue;

			if (!_builtinByName.TryGetValue(name, out var entry))
				continue;

			return new SymbolLookupResult(
				entry.Id,
				new TextSpan(node.Span.Start, name.Length),
				entry.Kind,
				name,
				entry.Name,
				null,
				null);
		}

		return null;
	}

	/// <summary>
	/// Enumerates all non-null descendants of a syntax node in depth-first order.
	/// </summary>
	private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
	{
		foreach (var child in node.GetChildren())
		{
			if (child is null)
				continue;

			yield return child;

			foreach (var descendant in Descendants(child))
			{
				yield return descendant;
			}
		}
	}

	/// <summary>
	/// Returns the local declarations of a snapshot-local symbol, rejecting foreign or unknown identities.
	/// </summary>
	internal IReadOnlyList<SymbolDefinition> Definitions(SymbolId symbol)
	{
		if (symbol.SnapshotToken != _token)
		{
			EmitMappingRejected("foreign_snapshot");

			return [];
		}

		if (!_byId.TryGetValue(symbol.Value, out var entry))
		{
			EmitMappingRejected("unknown_symbol");

			return [];
		}

		return entry.Definitions;
	}

	/// <summary>
	/// Records that a definition mapping was refused (foreign or unknown symbol) so an empty F12
	/// result is always explainable from the trace rather than indistinguishable from "no definitions".
	/// </summary>
	private void EmitMappingRejected(string reason)
	{
		var observer = _snapshot.Observer.Safe();
		if (!observer.IsEnabled(CompilerEventKind.Decision, DiagnosticDetail.L1))
			return;

		observer.Emit(new CompilerEvent
		{
			Event = "definition.mapping.rejected",
			Kind = CompilerEventKind.Decision,
			Detail = DiagnosticDetail.L1,
			Stage = "navigation.definition",
			Outcome = "rejected",
			Reason = reason,
			SnapshotId = _snapshot.SnapshotId,
		});
	}

	/// <summary>
	/// Returns the package source definitions mapped to a snapshot-local symbol, or an empty list for foreign or unknown symbols.
	/// </summary>
	internal IReadOnlyList<PackageSourceDefinition> PackageSourceDefinitions(SymbolId symbol)
	{
		if (symbol.SnapshotToken != _token)
			return [];

		return _packageSourceDefinitions.TryGetValue(symbol.Value, out var definitions) ? definitions : [];
	}

	/// <summary>
	/// The declaration symbol that names a type with the given leaf name, used when a value's
	/// compiler-resolved type must be mapped back to the declaration it was named after. The type
	/// declared in <paramref name="preferred"/> wins, so a reader who asks about a value in one
	/// document is sent to the type declared next to it rather than to a same-named type elsewhere.
	/// Only source-owned declarations are considered: a primitive has no source to navigate to.
	/// </summary>
	internal SymbolId? FindTypeSymbol(string leafName, DocumentId? preferred = null)
	{
		SymbolId? fallback = null;

		foreach (var entry in _byId.Values)
		{
			if (!IsTypeKind(entry.Kind) || !string.Equals(entry.Name, leafName, StringComparison.Ordinal))
				continue;

			if (fallback is null && entry.Definitions.Count > 0)
			{
				fallback = entry.Id;
			}

			if (preferred is { } document)
			{
				foreach (var definition in entry.Definitions)
				{
					if (definition.DocumentId == document)
						return entry.Id;
				}
			}
		}

		return fallback;
	}

	/// <summary>
	/// Checks whether a tooling symbol kind names a type declaration that can be navigated to.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the kind is a source-visible type kind; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsTypeKind(ToolingSymbolKind kind)
	{
		return kind is
			ToolingSymbolKind.Struct or ToolingSymbolKind.Union or ToolingSymbolKind.Enum
			or ToolingSymbolKind.Interface or ToolingSymbolKind.Protocol or ToolingSymbolKind.Delegate
			or ToolingSymbolKind.TypeAlias or ToolingSymbolKind.OtherType;
	}

	/// <summary>
	/// Checks whether a symbol identity belongs to this index snapshot.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the symbol token matches this snapshot and the id exists; otherwise <see langword="false"/>.
	/// </returns>
	internal bool Owns(SymbolId symbol)
	{
		return symbol.SnapshotToken == _token && _byId.ContainsKey(symbol.Value);
	}

	/// <summary>
	/// Checks whether a symbol identity is owned by this snapshot and backed by at least one source declaration.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the symbol has source definitions and is not compiler-builtin; otherwise <see langword="false"/>.
	/// </returns>
	internal bool IsSourceOwned(SymbolId symbol)
	{
		if (!Owns(symbol))
		{
			return false;
		}

		var entry = _byId[symbol.Value];
		if (entry.Definitions.Count == 0)
		{
			return false;
		}

		return !entry.IsBuiltin;
	}

	/// <summary>
	/// Returns the compiler syntax declaration that owns a snapshot-local symbol identity.
	/// This stays internal to Tooling and is used by rename preflight validation; compiler
	/// syntax never crosses the public Tooling boundary.
	/// </summary>
	internal SyntaxNode? Declaration(SymbolId symbol)
	{
		if (!Owns(symbol))
			return null;

		var entry = _byId[symbol.Value];

		foreach (var pair in _byDeclaration)
		{
			if (ReferenceEquals(pair.Value, entry))
				return pair.Key;
		}

		return null;
	}

	/// <summary>
	/// Returns the document outline symbols recorded for a document in this snapshot.
	/// </summary>
	internal IReadOnlyList<DocumentSymbolInfo> DocumentSymbols(DocumentId document)
	{
		if (!_snapshot.TryGetDocument(document, out _))
			throw new KeyNotFoundException($"Document {document} not found in this snapshot.");

		return _outlines.TryGetValue(document, out var outline) ? outline : [];
	}

	/// <summary>
	/// Every source declaration name in this snapshot, paired with the symbol it declares. Editor
	/// features that must know which occurrences are declarations read this once instead of calling
	/// <see cref="Definitions"/> per symbol.
	/// </summary>
	internal IEnumerable<(SymbolId Symbol, DocumentId DocumentId, TextSpan SelectionSpan)> AllDefinitions()
	{
		foreach (var entry in _byId.Values)
		{
			foreach (var definition in entry.Definitions)
			{
				yield return (entry.Id, definition.DocumentId, definition.SelectionSpan);
			}
		}
	}

	/// <summary>
	/// The compiler-resolved native-interop metadata attached to a declaration, or null when the
	/// declaration has no foreign linkage. Only already-bound facts are reported.
	/// </summary>
	internal NativeInteropMetadata? NativeInteropFor(SymbolId symbol)
	{
		return Declaration(symbol) is { } declaration ? NativeInteropFor(declaration) : null;
	}

	/// <summary>
	/// Registers using aliases, members, parameters, and locals for every analyzed document in the snapshot.
	/// </summary>
	private void BuildDeclarations()
	{
		foreach (var (documentId, unit) in _analysis.UnitsByDocument)
		{
			if (unit is null)
				continue;

			var source = _snapshot.GetDocument(documentId).Text.ToString();

			foreach (var directive in unit.Usings)
			{
				IndexUsingDirective(documentId, source, directive);
			}

			if (unit.NamespaceDeclaration is { } unitNamespace)
			{
				foreach (var directive in unitNamespace.Usings)
				{
					IndexUsingDirective(documentId, source, directive);
				}
			}

			foreach (var member in Members(unit))
			{
				IndexMember(documentId, source, member);
			}
		}
	}

	/// <summary>
	/// Registers a <c>using Alias = Namespace.Path;</c> directive as a navigable symbol. Only the
	/// alias form has an identity of its own; a plain <c>using</c> names a namespace, not a binding.
	/// </summary>
	private void IndexUsingDirective(DocumentId documentId, string source, UsingDirectiveSyntax directive)
	{
		if (!directive.IsAlias || string.IsNullOrEmpty(directive.AliasName))
			return;

		var selection = ResolveAliasSelectionSpan(directive);

		Register(documentId, source, directive, directive.AliasName!, ToolingSymbolKind.NamespaceAlias, selection);
	}

	/// <summary>
	/// Converts a directive's alias span into a valid navigation span, or null when the parser did not record one.
	/// </summary>
	private static CoreTextSpan? ResolveAliasSelectionSpan(UsingDirectiveSyntax directive)
	{
		if (directive.AliasSpan is not { } aliasSpan)
			return null;

		if (aliasSpan.Start < 0 || aliasSpan.Length < 0)
			return null;

		return new CoreTextSpan(aliasSpan.Start, aliasSpan.Length);
	}

	/// <summary>
	/// Adds package API declarations to the snapshot navigation identity map. External declarations
	/// intentionally have no local <see cref="SymbolDefinition"/> because they originate in package
	/// metadata rather than an editable workspace document.
	/// </summary>
	private void BuildExternalDeclarations()
	{
		foreach (var external in _snapshot.ExternalUnits)
		{
			foreach (var member in Members(external.Unit))
			{
				IndexExternalMember(member, external);
			}
		}
	}

	/// <summary>
	/// Package API declarations participate in semantic lookup but do not have a local document
	/// definition. Indexing their syntax nodes still gives hover/navigation a stable snapshot-local
	/// symbol identity; GetDefinitions correctly returns an empty list for such external symbols.
	/// </summary>
	private void IndexExternalMember(SyntaxNode node, ExternalSemanticUnit external)
	{
		switch (node)
		{
			case FunctionDeclarationSyntax function:
				RegisterExternal(function, function.Name, ToolingSymbolKind.Function, external: external);

				foreach (var parameter in function.Parameters)
				{
					RegisterExternal(parameter, parameter.Name, ToolingSymbolKind.Parameter, external: external);
				}

				break;

			case StructDeclarationSyntax structDeclaration:
				RegisterExternal(structDeclaration, structDeclaration.Name, ToolingSymbolKind.Struct, external: external);

				foreach (var field in structDeclaration.Fields)
				{
					RegisterExternal(field, field.Name, ToolingSymbolKind.Field, structDeclaration.Name, external);
				}

				break;

			case UnionDeclarationSyntax unionDeclaration:
				RegisterExternal(unionDeclaration, unionDeclaration.Name, ToolingSymbolKind.Union, external: external);

				foreach (var field in unionDeclaration.Fields)
				{
					RegisterExternal(field, field.Name, ToolingSymbolKind.Field, unionDeclaration.Name, external);
				}

				break;

			case EnumDeclarationSyntax enumDeclaration:
				RegisterExternal(enumDeclaration, enumDeclaration.Name, ToolingSymbolKind.Enum, external: external);

				foreach (var variant in enumDeclaration.Variants)
				{
					RegisterExternal(variant, variant.Name, ToolingSymbolKind.EnumMember, enumDeclaration.Name, external);
				}

				break;

			case DelegateDeclarationSyntax delegateDeclaration:
				RegisterExternal(delegateDeclaration, delegateDeclaration.Name, ToolingSymbolKind.Delegate, external: external);

				break;

			case GlobalVariableDeclarationSyntax global:
				RegisterExternal(global, global.Name, ToolingSymbolKind.Global, external: external);

				break;

			case TypeAliasDeclarationSyntax typeAlias:
				RegisterExternal(typeAlias, typeAlias.Name, ToolingSymbolKind.TypeAlias, external: external);

				break;
		}
	}

	/// <summary>
	/// Maps external package declarations to matching package source declarations and records their spans.
	/// </summary>
	private void BuildPackageSourceDefinitions()
	{
		if (_snapshot.PackageSources.Count == 0)
			return;

		var sourceFunctions = new List<PackageSourceFunction>();
		var sourceGlobals = new List<PackageSourceGlobal>();

		foreach (var document in _snapshot.PackageSources)
		{
			var context = new CompilationContext(document.Source, document.FilePath);
			var parser = new AntlrSyntaxParser();
			var unit = parser.Parse(context);
			if (unit is null || parser.Diagnostics.HasErrors)
				continue;

			var namespaceName = unit.NamespaceDeclaration?.Name;

			foreach (var member in Members(unit))
			{
				if (member is FunctionDeclarationSyntax { Visibility: Visibility.Public } function)
				{
					sourceFunctions.Add(new PackageSourceFunction(document, function, namespaceName));
				}
				else if (member is GlobalVariableDeclarationSyntax { Visibility: Visibility.Public } global)
				{
					sourceGlobals.Add(new PackageSourceGlobal(document, global, namespaceName));
				}
			}
		}

		foreach (var entry in _byId.Values)
		{
			if (entry.PackageId is null || entry.PackageVersion is null)
				continue;

			if (entry.ExternalGlobal is { } externalGlobal)
			{
				var global = sourceGlobals
					.Where(candidate => MatchesExternalGlobal(candidate, entry, externalGlobal))
					.OrderBy(candidate => IsApiSource(candidate.Document.RelativePath) ? 0 : 1)
					.ThenBy(candidate => candidate.Document.RelativePath, StringComparer.Ordinal)
					.FirstOrDefault();
				if (global is not null)
				{
					if (!_packageSourceDefinitions.TryGetValue(entry.Id.Value, out var globalDefinitions))
					{
						globalDefinitions = [];
						_packageSourceDefinitions[entry.Id.Value] = globalDefinitions;
					}

					var span = global.Global.Span;
					var nameSpan = ComputeNameSpan(global.Document.Source, span, global.Global.Name);
					globalDefinitions.Add(new PackageSourceDefinition(
						global.Document.FilePath,
						global.Document.Source,
						new TextSpan(Math.Max(span.Start, 0), Math.Max(span.Length, 0)),
						nameSpan));
				}

				continue;
			}

			if (entry.ExternalFunction is not { } externalFunction)
				continue;

			var match = sourceFunctions
				.Where(candidate => MatchesExternalFunction(candidate, entry, externalFunction))
				.OrderBy(candidate => IsApiSource(candidate.Document.RelativePath) ? 0 : 1)
				.ThenBy(candidate => candidate.Document.RelativePath, StringComparer.Ordinal)
				.FirstOrDefault();
			if (match is null)
				continue;

			if (!_packageSourceDefinitions.TryGetValue(entry.Id.Value, out var definitions))
			{
				definitions = [];
				_packageSourceDefinitions[entry.Id.Value] = definitions;
			}

			definitions.Add(new PackageSourceDefinition(
				match.Document.FilePath,
				match.Document.Source,
				new TextSpan(Math.Max(match.Function.Span.Start, 0), Math.Max(match.Function.Span.Length, 0)),
				new TextSpan(Math.Max(match.Function.NameSpan.Start, 0), Math.Max(match.Function.NameSpan.Length, 0))));
		}
	}

	/// <summary>
	/// Checks whether a public package source global matches an external global declaration by package metadata, name, and normalized type.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the source global matches the external declaration; otherwise <see langword="false"/>.
	/// </returns>
	private static bool MatchesExternalGlobal(
		PackageSourceGlobal candidate,
		Entry entry,
		GlobalVariableDeclarationSyntax externalGlobal)
	{
		if (!string.Equals(candidate.Document.PackageId, entry.PackageId, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		if (!string.Equals(candidate.Document.Version, entry.PackageVersion, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(candidate.NamespaceName, entry.NamespaceName, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(candidate.Global.Name, externalGlobal.Name, StringComparison.Ordinal))
		{
			return false;
		}

		return string.Equals(
			NormalizeType(candidate.Global.Type),
			NormalizeType(externalGlobal.Type),
			StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a public package source function matches an external function declaration by package metadata and signature.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the source function matches the external declaration; otherwise <see langword="false"/>.
	/// </returns>
	private static bool MatchesExternalFunction(
		PackageSourceFunction candidate,
		Entry entry,
		FunctionDeclarationSyntax externalFunction)
	{
		if (!string.Equals(candidate.Document.PackageId, entry.PackageId, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		if (!string.Equals(candidate.Document.Version, entry.PackageVersion, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(candidate.NamespaceName, entry.NamespaceName, StringComparison.Ordinal))
		{
			return false;
		}

		return MatchesFunction(externalFunction, candidate.Function);
	}

	/// <summary>
	/// Checks whether an external function declaration matches a package source function by signature.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when name, return type, generic arity, and parameter types match; otherwise <see langword="false"/>.
	/// </returns>
	private static bool MatchesFunction(FunctionDeclarationSyntax external, FunctionDeclarationSyntax source)
	{
		if (!string.Equals(external.Name, source.Name, StringComparison.Ordinal))
			return false;

		if (!string.Equals(NormalizeType(external.ReturnType), NormalizeType(source.ReturnType), StringComparison.Ordinal))
			return false;

		if (external.GenericParameters.Count != source.GenericParameters.Count || external.Parameters.Count != source.Parameters.Count)
			return false;

		for (var i = 0; i < external.Parameters.Count; i++)
		{
			if (!string.Equals(NormalizeType(external.Parameters[i].Type), NormalizeType(source.Parameters[i].Type), StringComparison.Ordinal))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Removes whitespace from a type spelling so equivalent signatures compare equal.
	/// </summary>
	private static string NormalizeType(string value)
	{
		return string.Concat(value.Where(character => !char.IsWhiteSpace(character)));
	}

	/// <summary>
	/// Checks whether a package-relative path names the API metadata source file.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the file name is API.cvl, ignoring case; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsApiSource(string relativePath)
	{
		return string.Equals(Path.GetFileName(relativePath), "API.cvl", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Links each extension method that satisfies an interface conformance to the interface
	/// member declaration it implements, so go-to-definition on the method name lands on the
	/// contract. The match mirrors the compiler's own conformance check (name, return type and
	/// parameter types); unresolved or structural matches are skipped.
	/// </summary>
	private void BuildConformanceRedirects()
	{
		if (_binderContext is null)
			return;

		foreach (var (_, unit) in _analysis.UnitsByDocument)
		{
			if (unit is null)
				continue;

			foreach (var member in Members(unit))
			{
				if (member is not ExtensionDeclarationSyntax extension || string.IsNullOrEmpty(extension.ConformsTo))
					continue;

				if (ResolveInterfaceDeclaration(unit, extension.ConformsTo!) is not { } interfaceDeclaration)
					continue;

				foreach (var method in extension.Methods)
				{
					if (!_byDeclaration.TryGetValue(method, out var methodEntry))
						continue;

					var interfaceMember = interfaceDeclaration.Members.FirstOrDefault(candidate => Implements(method, candidate));
					if (interfaceMember is not null && _byDeclaration.TryGetValue(interfaceMember, out var interfaceEntry))
					{
						_conformanceTargets[methodEntry] = interfaceEntry;
					}
				}
			}
		}
	}

	/// <summary>
	/// Resolves the interface declaration named by a conformance clause inside the specified compilation unit's resolution environment.
	/// </summary>
	private InterfaceDeclarationSyntax? ResolveInterfaceDeclaration(CompilationUnitSyntax unit, string conformsTo)
	{
		var context = _binderContext!;
		using var resolution = context.EnterResolutionEnvironment(unit);

		if (context.ResolveType(context.NormalizeGenericName(conformsTo)) is not InterfaceTypeSymbol interfaceSymbol)
			return null;

		return context.InterfaceTemplates.TryGetValue(interfaceSymbol.Name, out var declaration) ? declaration : null;
	}

	/// <summary>
	/// Checks whether an extension method's signature matches an interface member declaration.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the method name, return type, parameter count, and parameter types match; otherwise <see langword="false"/>.
	/// </returns>
	private static bool Implements(FunctionDeclarationSyntax method, InterfaceMethodDeclarationSyntax member)
	{
		if (method.Name != member.Name || method.ReturnType != member.ReturnType)
			return false;

		if (method.Parameters.Count != member.Parameters.Count)
			return false;

		for (var i = 0; i < method.Parameters.Count; i++)
		{
			if (method.Parameters[i].Type != member.Parameters[i].Type)
				return false;
		}

		return true;
	}

	/// <summary>
	/// Registers a declaration and its nested parameters and locals in the navigation index.
	/// </summary>
	private void IndexMember(DocumentId documentId, string source, SyntaxNode node)
	{
		switch (node)
		{
			case FunctionDeclarationSyntax function:
				Register(documentId, source, function, function.Name, ToolingSymbolKind.Function, function.NameSpan);
				IndexParameters(documentId, source, function.Parameters);
				IndexLocals(documentId, source, function.Body);

				break;

			case ConstructorDeclarationSyntax constructor:
				Register(documentId, source, constructor, constructor.StructName, ToolingSymbolKind.Constructor, constructor.NameSpan);
				IndexParameters(documentId, source, constructor.Parameters);
				IndexLocals(documentId, source, constructor.Body);

				break;

			case ExtensionDeclarationSyntax extension:
				{
					var owner = Leaf(extension.ExtendedTypeName);
					Register(documentId, source, extension, $"extension {owner}", ToolingSymbolKind.OtherType, null);

					foreach (var method in extension.Methods)
					{
						Register(documentId, source, method, method.Name, DeclarationKind(method), method.NameSpan, owner);
						IndexParameters(documentId, source, method.Parameters, owner);
						IndexLocals(documentId, source, method.Body);
					}

					foreach (var constructor in extension.Constructors)
					{
						Register(documentId, source, constructor, constructor.StructName, ToolingSymbolKind.Constructor, constructor.NameSpan, owner);
						IndexParameters(documentId, source, constructor.Parameters, owner);
						IndexLocals(documentId, source, constructor.Body);
					}

					foreach (var destructor in extension.Destructors)
					{
						Register(documentId, source, destructor, destructor.StructName, ToolingSymbolKind.Destructor, null, owner);
					}

					foreach (var op in extension.Operators)
					{
						// An operator's name is punctuation, so the outline entry is presented as
						// `operator +` and its selection range is the operator token itself.
						Register(documentId, source, op, op.DisplayName, ToolingSymbolKind.Operator, op.OperatorSpan, owner);
						IndexParameters(documentId, source, op.Parameters, owner);
						IndexLocals(documentId, source, op.Body);
					}

					break;
				}

			case StructDeclarationSyntax structDeclaration:
				Register(documentId, source, structDeclaration, structDeclaration.Name, ToolingSymbolKind.Struct, null);

				foreach (var field in structDeclaration.Fields)
				{
					Register(documentId, source, field, field.Name, ToolingSymbolKind.Field, null, structDeclaration.Name);
				}

				break;

			case UnionDeclarationSyntax unionDeclaration:
				Register(documentId, source, unionDeclaration, unionDeclaration.Name, ToolingSymbolKind.Union, null);

				foreach (var field in unionDeclaration.Fields)
				{
					Register(documentId, source, field, field.Name, ToolingSymbolKind.Field, null, unionDeclaration.Name);
				}

				break;

			case EnumDeclarationSyntax enumDeclaration:
				Register(documentId, source, enumDeclaration, enumDeclaration.Name, ToolingSymbolKind.Enum, null);

				foreach (var variant in enumDeclaration.Variants)
				{
					Register(documentId, source, variant, variant.Name, ToolingSymbolKind.EnumMember, null, enumDeclaration.Name);
				}

				break;

			case InterfaceDeclarationSyntax interfaceDeclaration:
				Register(documentId, source, interfaceDeclaration, interfaceDeclaration.Name, ToolingSymbolKind.Interface, null);

				foreach (var member in interfaceDeclaration.Members)
				{
					Register(documentId, source, member, member.Name, ToolingSymbolKind.Method, null, interfaceDeclaration.Name);
				}

				break;

			case ProtocolDeclarationSyntax protocolDeclaration:
				Register(documentId, source, protocolDeclaration, protocolDeclaration.Name, ToolingSymbolKind.Protocol, null);

				foreach (var member in protocolDeclaration.Members)
				{
					Register(documentId, source, member, member.Name, ToolingSymbolKind.Method, null, protocolDeclaration.Name);
				}

				break;

			case DelegateDeclarationSyntax delegateDeclaration:
				Register(documentId, source, delegateDeclaration, delegateDeclaration.Name, ToolingSymbolKind.Delegate, null);

				break;

			case TypeAliasDeclarationSyntax typeAlias:
				Register(documentId, source, typeAlias, typeAlias.Name, ToolingSymbolKind.TypeAlias, null);

				break;

			case GlobalVariableDeclarationSyntax global:
				Register(documentId, source, global, global.Name, ToolingSymbolKind.Global, null);

				break;

			case ExternDeclarationSyntax externDeclaration:
				Register(documentId, source, externDeclaration, externDeclaration.Name, ToolingSymbolKind.Function, null);

				break;

			case ExternBlockSyntax externBlock:
				foreach (var function in externBlock.Functions)
				{
					Register(documentId, source, function, function.Name, ToolingSymbolKind.Function, null);
				}

				foreach (var global in externBlock.Globals)
				{
					Register(documentId, source, global, global.Name, ToolingSymbolKind.Global, null);
				}

				break;

			case ExposeExternBlockSyntax exposeBlock:
				// Each function of an `expose extern` block is an ordinary Cvolo function that also
				// receives a synthesized exported symbol, so it is indexed as a normal function and
				// the export direction is recorded alongside the block's calling convention.
				foreach (var function in exposeBlock.Functions)
				{
					_exports[function] = exposeBlock.CallingConvention;
					Register(documentId, source, function, function.Name, ToolingSymbolKind.Function, function.NameSpan);
					IndexParameters(documentId, source, function.Parameters);
					IndexLocals(documentId, source, function.Body);
				}

				break;
		}
	}

	/// <summary>
	/// Registers every parameter of a callable declaration under its owner type name.
	/// </summary>
	private void IndexParameters(DocumentId documentId, string source, IReadOnlyList<ParameterSyntax> parameters, string? owner = null)
	{
		foreach (var parameter in parameters)
		{
			Register(documentId, source, parameter, parameter.Name, ToolingSymbolKind.Parameter, null, owner);
		}
	}

	/// <summary>
	/// Registers local declarations in a syntax subtree, recursing through all non-null children.
	/// </summary>
	private void IndexLocals(DocumentId documentId, string source, SyntaxNode? node)
	{
		if (node is null)
			return;

		switch (node)
		{
			case VariableDeclarationSyntax variable:
				Register(documentId, source, variable, variable.Name, ToolingSymbolKind.Local, null);

				break;

			case ForEachStatementSyntax forEach:
				Register(documentId, source, forEach, forEach.ItemName, ToolingSymbolKind.Local, null);

				break;

			case CatchClauseSyntax clause when clause.BindingName is not null:
				Register(documentId, source, clause, clause.BindingName, ToolingSymbolKind.Local, null);

				break;

			case SwitchCaseSyntax switchCase when switchCase.VariableName is not null:
				Register(documentId, source, switchCase, switchCase.VariableName, ToolingSymbolKind.Local, null);

				break;
		}

		foreach (var child in node.GetChildren())
		{
			if (child is null)
				continue;

			IndexLocals(documentId, source, child);
		}
	}

	/// <summary>
	/// Registers a declaration identity and its definition span, returning the existing entry when the node was already indexed.
	/// </summary>
	private Entry Register(DocumentId documentId, string source, SyntaxNode declaration, string name, ToolingSymbolKind kind, CoreTextSpan? selection, string? owner = null)
	{
		if (_byDeclaration.TryGetValue(declaration, out var existing))
			return existing;

		var selectionSpan = selection is { } precise && precise.Start >= 0 && precise.Length >= 0
			? new TextSpan(precise.Start, precise.Length)
			: ComputeNameSpan(source, declaration.Span, name);

		var declarationSpan = new TextSpan(Math.Max(declaration.Span.Start, 0), Math.Max(declaration.Span.Length, 0));
		var entry = new Entry(new SymbolId(_token, _nextId++), name, kind, owner, isBuiltin: IsBuiltinDeclaration(declaration));
		entry.Definitions.Add(new SymbolDefinition(documentId, declarationSpan, selectionSpan));
		_byDeclaration[declaration] = entry;
		_byId[entry.Id.Value] = entry;

		if (entry.IsBuiltin && kind == ToolingSymbolKind.Function && !_builtinByName.ContainsKey(name))
		{
			_builtinByName[name] = entry;
		}

		return entry;
	}

	/// <summary>
	/// Checks whether a syntax declaration carries the builtin marker for its kind.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the declaration is builtin; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsBuiltinDeclaration(SyntaxNode declaration)
	{
		return declaration switch
		{
			FunctionDeclarationSyntax function => function.IsBuiltin,
			StructDeclarationSyntax structDeclaration => structDeclaration.IsBuiltin,
			UnionDeclarationSyntax unionDeclaration => unionDeclaration.IsBuiltin,
			EnumDeclarationSyntax enumDeclaration => enumDeclaration.IsBuiltin,
			ConstructorDeclarationSyntax constructor => constructor.IsBuiltin,
			DestructorDeclarationSyntax destructor => destructor.IsBuiltin,
			_ => false,
		};
	}

	/// <summary>
	/// Registers an external package declaration identity without a local document definition.
	/// </summary>
	private Entry RegisterExternal(
		SyntaxNode declaration,
		string name,
		ToolingSymbolKind kind,
		string? owner = null,
		ExternalSemanticUnit? external = null)
	{
		if (_byDeclaration.TryGetValue(declaration, out var existing))
			return existing;

		var entry = new Entry(
			new SymbolId(_token, _nextId++),
			name,
			kind,
			owner,
			external?.PackageId,
			external?.PackageVersion,
			external?.Unit.NamespaceDeclaration?.Name,
			declaration as FunctionDeclarationSyntax,
			declaration as GlobalVariableDeclarationSyntax);
		_byDeclaration[declaration] = entry;
		_byId[entry.Id.Value] = entry;

		return entry;
	}

	/// <summary>
	/// Derives native-interop metadata for a declaration from exports, delegate flags, unsafe unions, and foreign globals.
	/// </summary>
	private NativeInteropMetadata? NativeInteropFor(SyntaxNode declaration)
	{
		if (_exports.TryGetValue(declaration, out var exportConvention))
			return new NativeInteropMetadata(NativeInteropKind.Export, exportConvention ?? "C");

		if (declaration is DelegateDeclarationSyntax { IsNative: true } nativeDelegate)
		{
			return new NativeInteropMetadata(
				NativeInteropKind.NativeDelegate,
				nativeDelegate.CallingConvention ?? "C");
		}

		if (declaration is UnionDeclarationSyntax { IsUnsafe: true })
			return new NativeInteropMetadata(NativeInteropKind.RawUnion);

		if (declaration is not GlobalVariableDeclarationSyntax { IsForeign: true } global)
			return null;

		var boundGlobal = _binderContext?.GlobalVariables
			.FirstOrDefault(pair => ReferenceEquals(pair.Node, global)).Symbol;
		string? libraryName = boundGlobal?.LibraryName;
		string? importName = boundGlobal?.ImportName;
		string? winPath = boundGlobal?.WinPath;
		string? linuxPath = boundGlobal?.LinuxPath;
		string? macPath = boundGlobal?.MacPath;

		foreach (var attribute in global.Attributes)
		{
			if (attribute.Name is "ImportName" or "ImportNameAttribute")
			{
				if (attribute.Arguments.FirstOrDefault() is StringLiteralExpressionSyntax imported)
				{
					importName = imported.Value;
				}

				continue;
			}

			if (attribute.Name is not ("LibraryImport" or "LibraryImportAttribute"))
				continue;

			for (var i = 0; i < attribute.Arguments.Count; i++)
			{
				if (attribute.Arguments[i] is not StringLiteralExpressionSyntax literal)
					continue;

				var argumentName = i < attribute.ArgumentNames.Count ? attribute.ArgumentNames[i] : null;

				switch (argumentName)
				{
					case null when i == 0:
						libraryName = literal.Value;

						break;

					case "win":
						winPath = literal.Value;

						break;

					case "linux":
						linuxPath = literal.Value;

						break;

					case "mac":
						macPath = literal.Value;

						break;
				}
			}
		}

		return new NativeInteropMetadata(
			NativeInteropKind.ForeignGlobal,
			boundGlobal?.CallingConvention ?? global.CallingConvention ?? "C",
			importName,
			libraryName,
			winPath,
			linuxPath,
			macPath);
	}

	/// <summary>
	/// Builds sorted document outline trees for every document in the snapshot.
	/// </summary>
	private void BuildOutlines()
	{
		foreach (var (documentId, unit) in _analysis.UnitsByDocument)
		{
			if (unit is null)
			{
				_outlines[documentId] = [];

				continue;
			}

			var source = _snapshot.GetDocument(documentId).Text.ToString();
			var roots = new List<DocumentSymbolInfo>();

			foreach (var member in Members(unit))
			{
				if (member is ExternBlockSyntax externBlock)
				{
					foreach (var child in externBlock.Functions
						.Cast<SyntaxNode>()
						.Concat(externBlock.Globals))
					{
						if (MakeOutline(source, child) is { } externItem)
						{
							roots.Add(externItem);
						}
					}

					continue;
				}

				if (member is ExposeExternBlockSyntax exposeBlock)
				{
					foreach (var child in exposeBlock.Functions.Cast<SyntaxNode>())
					{
						if (MakeOutline(source, child) is { } exposedItem)
						{
							roots.Add(exposedItem);
						}
					}

					continue;
				}

				if (MakeOutline(source, member) is { } item)
				{
					roots.Add(item);
				}
			}

			_outlines[documentId] = [.. roots.OrderBy(root => root.Range.Start)];
		}
	}

	/// <summary>
	/// Creates an outline symbol for a registered declaration, including sorted child symbols and skipping unnamed declarations.
	/// </summary>
	private DocumentSymbolInfo? MakeOutline(string source, SyntaxNode node)
	{
		if (!_byDeclaration.TryGetValue(node, out var entry))
			return null;

		// A declaration that is still being typed can be missing its name. It is not a usable
		// outline entry, and LSP forbids a symbol with a falsy name, so the whole node is left out
		// rather than reported with a blank name (or repaired into a guessed one).
		if (string.IsNullOrWhiteSpace(entry.Name))
			return null;

		var children = new List<DocumentSymbolInfo>();

		foreach (var child in OutlineChildren(node))
		{
			if (MakeOutline(source, child) is { } childItem)
			{
				children.Add(childItem);
			}
		}

		return new DocumentSymbolInfo(
			entry.Id,
			entry.Name,
			CompletionQuery.DescribeDeclaration(node, entry.Name),
			entry.Kind,
			new TextSpan(node.Span.Start, node.Span.Length),
			entry.Definitions[0].SelectionSpan,
			[.. children.OrderBy(child => child.Range.Start)]);
	}

	/// <summary>
	/// Enumerates direct outline child nodes for a syntax declaration.
	/// </summary>
	private static IEnumerable<SyntaxNode> OutlineChildren(SyntaxNode node)
	{
		return node switch
		{
			StructDeclarationSyntax structDeclaration => structDeclaration.Fields,
			UnionDeclarationSyntax unionDeclaration => unionDeclaration.Fields,
			EnumDeclarationSyntax enumDeclaration => enumDeclaration.Variants,
			InterfaceDeclarationSyntax interfaceDeclaration => interfaceDeclaration.Members,
			ProtocolDeclarationSyntax protocolDeclaration => protocolDeclaration.Members,
			ExtensionDeclarationSyntax extension => ExtensionMembers(extension),
			_ => [],
		};
	}

	/// <summary>
	/// Enumerates the methods, constructors, destructors, and operators declared by an extension block.
	/// </summary>
	private static IEnumerable<SyntaxNode> ExtensionMembers(ExtensionDeclarationSyntax extension)
	{
		foreach (var method in extension.Methods)
		{
			yield return method;
		}

		foreach (var constructor in extension.Constructors)
		{
			yield return constructor;
		}

		foreach (var destructor in extension.Destructors)
		{
			yield return destructor;
		}

		foreach (var op in extension.Operators)
		{
			yield return op;
		}
	}

	/// <summary>
	/// Returns the top-level members of a compilation unit, preferring the declared namespace body when present.
	/// </summary>
	private static IEnumerable<SyntaxNode> Members(CompilationUnitSyntax unit)
	{
		return unit.NamespaceDeclaration is { } namespaceDeclaration ? namespaceDeclaration.Members : unit.Members;
	}

	/// <summary>
	/// Computes a name selection span within a declaration range, falling back to the declaration start when the name is not found.
	/// </summary>
	private static TextSpan ComputeNameSpan(string source, CoreTextSpan range, string name)
	{
		var start = Math.Clamp(range.Start, 0, source.Length);
		var end = Math.Clamp(range.End, start, source.Length);
		if (end <= start || name.Length == 0)
			return new TextSpan(start, 0);

		var slice = source[start..end];
		var index = slice.IndexOf(name, StringComparison.Ordinal);

		return index < 0
			? new TextSpan(start, Math.Min(name.Length, end - start))
			: new TextSpan(start + index, name.Length);
	}

	/// <summary>
	/// Classifies an extension member declaration. A leading-dot member has no synthetic receiver and
	/// is called through its owner type, so it is indexed as its own kind rather than as a
	/// receiver-backed extension method.
	/// </summary>
	private static ToolingSymbolKind DeclarationKind(FunctionDeclarationSyntax method)
	{
		return method switch
		{
			_ when method.Name.StartsWith('~') => ToolingSymbolKind.Destructor,
			_ when method.IsAssociated => ToolingSymbolKind.AssociatedFunction,
			_ => ToolingSymbolKind.ExtensionMethod,
		};
	}

	/// <summary>
	/// Maps a resolved compiler symbol kind to the tooling navigation kind.
	/// </summary>
	internal static ToolingSymbolKind MapKind(ResolvedSymbolKind kind)
	{
		return kind switch
		{
			ResolvedSymbolKind.Namespace => ToolingSymbolKind.Namespace,
			ResolvedSymbolKind.Module => ToolingSymbolKind.Module,
			ResolvedSymbolKind.Struct => ToolingSymbolKind.Struct,
			ResolvedSymbolKind.Union => ToolingSymbolKind.Union,
			ResolvedSymbolKind.Enum => ToolingSymbolKind.Enum,
			ResolvedSymbolKind.EnumMember => ToolingSymbolKind.EnumMember,
			ResolvedSymbolKind.Interface => ToolingSymbolKind.Interface,
			ResolvedSymbolKind.Protocol => ToolingSymbolKind.Protocol,
			ResolvedSymbolKind.Delegate => ToolingSymbolKind.Delegate,
			ResolvedSymbolKind.TypeAlias => ToolingSymbolKind.TypeAlias,
			ResolvedSymbolKind.NamespaceAlias => ToolingSymbolKind.NamespaceAlias,
			ResolvedSymbolKind.TypeParameter => ToolingSymbolKind.TypeParameter,
			ResolvedSymbolKind.Function => ToolingSymbolKind.Function,
			ResolvedSymbolKind.Method => ToolingSymbolKind.Method,
			ResolvedSymbolKind.ExtensionMethod => ToolingSymbolKind.ExtensionMethod,
			ResolvedSymbolKind.AssociatedFunction => ToolingSymbolKind.AssociatedFunction,
			ResolvedSymbolKind.Constructor => ToolingSymbolKind.Constructor,
			ResolvedSymbolKind.Destructor => ToolingSymbolKind.Destructor,
			ResolvedSymbolKind.Field => ToolingSymbolKind.Field,
			ResolvedSymbolKind.Parameter => ToolingSymbolKind.Parameter,
			ResolvedSymbolKind.Local => ToolingSymbolKind.Local,
			ResolvedSymbolKind.Global => ToolingSymbolKind.Global,
			ResolvedSymbolKind.Constant => ToolingSymbolKind.Constant,
			ResolvedSymbolKind.Operator => ToolingSymbolKind.Operator,
			ResolvedSymbolKind.OtherType => ToolingSymbolKind.OtherType,
			_ => ToolingSymbolKind.Unknown,
		};
	}

	/// <summary>
	/// Returns the final dotted segment of a qualified type name.
	/// </summary>
	private static string Leaf(string name)
	{
		var dot = name.LastIndexOf('.');

		return dot < 0 ? name : name[(dot + 1)..];
	}

	/// <summary>
	/// Pairs a public package source function with its source document and namespace.
	/// </summary>
	private sealed record PackageSourceFunction(
		PackageSourceDocument Document,
		FunctionDeclarationSyntax Function,
		string? NamespaceName);

	/// <summary>
	/// Pairs a public package source global with its source document and namespace.
	/// </summary>
	private sealed record PackageSourceGlobal(
		PackageSourceDocument Document,
		GlobalVariableDeclarationSyntax Global,
		string? NamespaceName);

	/// <summary>
	/// Holds the navigation identity, metadata, and local definitions assigned to one declaration.
	/// </summary>
	private sealed class Entry(
		SymbolId id,
		string name,
		ToolingSymbolKind kind,
		string? ownerTypeName,
		string? packageId = null,
		string? packageVersion = null,
		string? namespaceName = null,
		FunctionDeclarationSyntax? externalFunction = null,
		GlobalVariableDeclarationSyntax? externalGlobal = null,
		bool isBuiltin = false)
	{
		/// <summary>
		/// Snapshot-local symbol identity assigned to this declaration entry.
		/// </summary>
		public SymbolId Id { get; } = id;

		/// <summary>
		/// Declaration name presented in navigation and outline results.
		/// </summary>
		public string Name { get; } = name;

		/// <summary>
		/// Tooling symbol kind used to classify the declaration.
		/// </summary>
		public ToolingSymbolKind Kind { get; } = kind;

		/// <summary>
		/// Name of the enclosing type for extension members and fields, when applicable.
		/// </summary>
		public string? OwnerTypeName { get; } = ownerTypeName;

		/// <summary>
		/// Package identifier for declarations imported from package metadata.
		/// </summary>
		public string? PackageId { get; } = packageId;

		/// <summary>
		/// Package version for declarations imported from package metadata.
		/// </summary>
		public string? PackageVersion { get; } = packageVersion;

		/// <summary>
		/// Namespace declared by the package source that contributed this entry.
		/// </summary>
		public string? NamespaceName { get; } = namespaceName;

		/// <summary>
		/// External function declaration associated with this entry, when applicable.
		/// </summary>
		public FunctionDeclarationSyntax? ExternalFunction { get; } = externalFunction;

		/// <summary>
		/// External global declaration associated with this entry, when applicable.
		/// </summary>
		public GlobalVariableDeclarationSyntax? ExternalGlobal { get; } = externalGlobal;

		/// <summary>
		/// Indicates whether this entry represents a compiler-builtin declaration.
		/// </summary>
		public bool IsBuiltin { get; } = isBuiltin;

		/// <summary>
		/// Local source definitions registered for this entry.
		/// </summary>
		public List<SymbolDefinition> Definitions { get; } = [];
	}
}
