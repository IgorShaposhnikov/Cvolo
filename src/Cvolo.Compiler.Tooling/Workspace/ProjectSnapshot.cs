using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling.Completion;
using Cvolo.Compiler.Tooling.Internal;
using Cvolo.Core.AST.Base;
using Cvolo.Observability.Abstractions;
using Cvolo.Projects;

namespace Cvolo.Compiler.Tooling;

/// <summary>
/// An immutable snapshot of a project's documents at a point in time.
/// Snapshots support concurrent reads and branching via <see cref="WithDocument"/>;
/// analysis is lazy and computed once per snapshot. Each snapshot owns its semantic query store:
/// callers dispose snapshots they own, or hold a <see cref="Pin"/> lease on a snapshot whose live
/// results must stay retained while an owner disposes it. Branching never transfers ownership.
/// </summary>
public sealed class ProjectSnapshot : IDisposable
{
	private readonly object _ownershipGate = new();
	private readonly HashSet<PinLease> _activePins = [];
	private bool _disposed;
	private readonly IReadOnlyDictionary<DocumentId, DocumentSnapshot> _documents;
	private readonly IReadOnlyList<ExternalSemanticUnit> _externalUnits;
	private readonly IReadOnlyList<PackageSourceDocument> _packageSources;

	/// <summary>
	/// Optional pre-parsed compilation units used instead of parsing documents on demand.
	/// </summary>
	private readonly (IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics)? _preparsed;
	private readonly ObservedLazy<AnalyzedProject> _lazyAnalysis;
	private readonly ObservedLazy<AnalyzedProject> _lazyDeclarationAnalysis;
	private readonly ObservedLazy<NavigationIndex> _lazyNavigation;
	private readonly ObservedLazy<CodeFixIndex> _lazyCodeFixes;
	private readonly ObservedLazy<OccurrenceIndex> _lazyOccurrences;
	private readonly ObservedLazy<IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?>> _lazyParsedUnits;
	private readonly ICompilerObserver _eventObserver;
	private string? _snapshotId;

	/// <summary>
	/// The retained semantic query store owned by this snapshot.
	/// </summary>
	internal QuerySnapshot SemanticQueries { get; private set; }

	/// <summary>
	/// The captured compilation inputs this snapshot binds and analyzes against.
	/// </summary>
	internal QueryInputs CompilationInputs { get; }

	/// <summary>
	/// The identifier of the project this snapshot belongs to.
	/// </summary>
	public ProjectId ProjectId { get; }

	/// <summary>
	/// The document identifiers, in snapshot order.
	/// </summary>
	public IReadOnlyList<DocumentId> DocumentIds { get; }

	/// <summary>
	/// The documents keyed by <see cref="DocumentId"/>.
	/// </summary>
	public IReadOnlyDictionary<DocumentId, DocumentSnapshot> Documents
	{
		get => _documents;
	}

	/// <summary>
	/// The observer this snapshot reports lazy-analysis lifecycle to. Never null: snapshots
	/// without a host-injected observer use the shared no-op instance (§30, §47).
	/// </summary>
	internal ICompilerObserver Observer { get; }

	/// <summary>
	/// Stable identity of this snapshot in telemetry. No identity is allocated while
	/// recording is off, but an existing snapshot can acquire one if recording is
	/// enabled later (§56, OBS-AUD-002). Concurrent first reads publish one winner;
	/// switching recording off again never changes an assigned identity.
	/// </summary>
	public string? SnapshotId
	{
		get
		{
			var existing = Volatile.Read(ref _snapshotId);
			if (existing is not null || !Observer.Safe().IsEnabled(CompilerEventKind.Phase, DiagnosticDetail.L0))
			{
				return existing;
			}

			var created = "snap-" + Guid.NewGuid().ToString("N");

			return Interlocked.CompareExchange(ref _snapshotId, created, null) ?? created;
		}
	}

	/// <summary>
	/// Initializes the snapshot state and creates the lazy analysis slots over the captured inputs.
	/// </summary>
	private ProjectSnapshot(
		ProjectId projectId,
		IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents,
		IReadOnlyList<ExternalSemanticUnit> externalUnits,
		IReadOnlyList<PackageSourceDocument> packageSources,
		IReadOnlyList<string> baseSourceFiles,
		(IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics)? preparsed,
		ICompilerObserver? observer,
		ProjectSnapshot? previous,
		QueryCacheMode? queryMode,
		WorkspaceSemanticInputs.TargetInput? target)
	{
		ProjectId = projectId;
		_documents = documents;
		_externalUnits = externalUnits;
		_packageSources = packageSources;
		BaseSourceFiles = baseSourceFiles;
		_preparsed = preparsed;
		Observer = observer ?? NoopCompilerObserver.Instance;
		_eventObserver = Observer.Safe();
		CompilationInputs = WorkspaceSemanticInputs.Capture(documents, externalUnits, baseSourceFiles, previous?.CompilationInputs, target);
		SemanticQueries = CompilationSession.CreateWorkspaceSnapshot(CompilationInputs, previous?.SemanticQueries, _eventObserver, queryMode);
		// Preserve eager identity when recording is already enabled; defer it otherwise.
		var initialSnapshotId = SnapshotId;
		DocumentIds = [.. documents.Keys];
		_lazyAnalysis = new ObservedLazy<AnalyzedProject>(
			() => BinderAdapter.AnalyzeSnapshot(this),
			_eventObserver,
			"analysis",
			initialSnapshotId,
			this);
		_lazyDeclarationAnalysis = new ObservedLazy<AnalyzedProject>(
			() => BinderAdapter.AnalyzeDeclarationsSnapshot(this),
			_eventObserver,
			"declarations",
			initialSnapshotId,
			this);
		_lazyNavigation = new ObservedLazy<NavigationIndex>(
			() => NavigationIndex.Build(this),
			_eventObserver,
			"navigation",
			initialSnapshotId,
			this);
		_lazyCodeFixes = new ObservedLazy<CodeFixIndex>(
			() => CodeFixIndex.Build(this),
			_eventObserver,
			"code_fixes",
			initialSnapshotId,
			this);
		_lazyOccurrences = new ObservedLazy<OccurrenceIndex>(
			() => OccurrenceIndex.Build(this),
			_eventObserver,
			"occurrences",
			initialSnapshotId,
			this);
		_lazyParsedUnits = new ObservedLazy<IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?>>(
			() => ParserAdapter.ParseFresh(_documents, _eventObserver, CompilationInputs).UnitsByDocument,
			_eventObserver,
			"parsed_units",
			initialSnapshotId,
			this);
	}

	/// <summary>
	/// Creates a snapshot that owns its documents and assigns this snapshot as their owner.
	/// </summary>
	internal static ProjectSnapshot CreateOwned(
		ProjectId projectId,
		IReadOnlyDictionary<DocumentId, DocumentSnapshot> documents,
		IReadOnlyList<ExternalSemanticUnit>? externalUnits = null,
		IReadOnlyList<PackageSourceDocument>? packageSources = null,
		IReadOnlyList<string>? baseSourceFiles = null,
		(IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics)? preparsed = null,
		ICompilerObserver? observer = null,
		ProjectSnapshot? previous = null,
		QueryCacheMode? queryMode = null,
		WorkspaceSemanticInputs.TargetInput? target = null)
	{
		var snapshot = new ProjectSnapshot(projectId, documents, externalUnits ?? [], packageSources ?? [], baseSourceFiles ?? [], preparsed, observer, previous, queryMode, target);

		foreach (var document in snapshot.Documents.Values)
		{
			document.OwningSnapshot = snapshot;
		}

		return snapshot;
	}

	/// <summary>
	/// Returns the parsed syntax for every document in this snapshot. When the snapshot was built
	/// from a frozen capture its generation-owned parse is returned directly; otherwise a fresh
	/// parse is created without sharing AST objects across snapshots.
	/// </summary>
	internal (IReadOnlyList<CompilationUnitSyntax> Units, IReadOnlyDictionary<DocumentId, CompilationUnitSyntax?> UnitsByDocument, IReadOnlyList<Diagnostic> Diagnostics) ParseAll()
	{
		return _preparsed ?? ParserAdapter.ParseAll(_documents, _eventObserver, CompilationInputs);
	}

	/// <summary>
	/// Forces the full semantic analysis of this snapshot and returns an opaque handle proving the
	/// snapshot is ready to answer semantic queries. This is synchronous and blocking; callers must
	/// only invoke it on a bounded worker.
	/// </summary>
	public AnalysisReadyHandleV1 PrepareAnalysisV1()
	{
		_ = GetAnalysis();

		return new AnalysisReadyHandleV1(this);
	}

	/// <summary>
	/// Pins this snapshot's retained semantic results against bounded eviction and defers
	/// disposal of those results until the returned lease is disposed. The lease is independent
	/// of the snapshot owner's lifetime: disposing it after the owner disposes the snapshot
	/// completes the deferred release. New pin requests after owner disposal are rejected.
	/// </summary>
	public IDisposable Pin()
	{
		lock (_ownershipGate)
		{
			if (_disposed)
				throw new ObjectDisposedException(nameof(ProjectSnapshot));

			var lease = new PinLease(this, SemanticQueries.Pin());
			_activePins.Add(lease);

			return lease;
		}
	}

	/// <summary>
	/// Whether this snapshot owner has been disposed. Disposal may still be waiting for the
	/// final live pin lease to release its retained semantic results.
	/// </summary>
	public bool IsDisposed
	{
		get
		{
			lock (_ownershipGate)
			{
				return _disposed;
			}
		}
	}

	/// <summary>
	/// Whether at least one live pin lease currently retains this snapshot's semantic results.
	/// </summary>
	internal bool IsPinned
	{
		get
		{
			lock (_ownershipGate)
			{
				return _activePins.Count > 0;
			}
		}
	}

	/// <summary>
	/// Releases this snapshot's owned semantic query store. Immutable documents and values already
	/// returned to consumers remain valid, and a later demand on an unpinned snapshot recomputes
	/// transparently. A live pin lease defers graph release until that consumer releases it.
	/// </summary>
	public void Dispose()
	{
		lock (_ownershipGate)
		{
			if (_disposed)
				return;

			_disposed = true;
			SemanticQueries.Dispose();
		}
	}

	/// <summary>
	/// Discards the provisional binding store before the recovery pass.
	/// Called only by the single lazy-analysis producer; the recovered
	/// universe must not inherit local handles or staged results from the
	/// rejected parse. Frozen document and producer inputs stay unchanged.
	/// The replaced store is disposed after any live pin lease is transferred
	/// to the replacement store, so pinned consumers retain both safely.
	/// </summary>
	internal void RestartSemanticQueriesForRecovery()
	{
		lock (_ownershipGate)
		{
			var previous = SemanticQueries;
			var replacement = CompilationSession.CreateWorkspaceSnapshot(CompilationInputs, previous: null, observer: _eventObserver, mode: previous.Mode);

			foreach (var lease in _activePins)
			{
				lease.AddStorePin(replacement.Pin());
			}

			SemanticQueries = replacement;
			previous.Dispose();
		}
	}

	/// <summary>
	/// Returns the lazily computed full semantic analysis of this snapshot.
	/// </summary>
	internal AnalyzedProject GetAnalysis()
	{
		return _lazyAnalysis.Value;
	}

	/// <summary>
	/// Declaration-level analysis for tooling requests whose answer depends
	/// only on type and field declarations. Never triggers the full body
	/// validation and body-graph publication pipeline.
	/// </summary>
	internal AnalyzedProject GetDeclarationAnalysis()
	{
		return _lazyDeclarationAnalysis.Value;
	}

	/// <summary>
	/// Returns the lazily built navigation index for this snapshot.
	/// </summary>
	internal NavigationIndex GetNavigationIndex()
	{
		return _lazyNavigation.Value;
	}

	/// <summary>
	/// Returns the lazily built code-fix index for this snapshot.
	/// </summary>
	internal CodeFixIndex GetCodeFixIndex()
	{
		return _lazyCodeFixes.Value;
	}

	/// <summary>
	/// The one project-wide semantic occurrence index for this snapshot. It is built on first use by
	/// a feature that needs many symbols at once, so a document with a hundred declarations does not
	/// trigger a hundred project scans.
	/// </summary>
	internal OccurrenceIndex GetOccurrenceIndex()
	{
		return _lazyOccurrences.Value;
	}

	/// <summary>
	/// The parsed syntax of every document, keyed by <see cref="DocumentId"/>, where a document that
	/// failed to parse maps to null. Purely syntactic features such as folding and smart selection
	/// use this so they never force a full semantic analysis of the project.
	/// </summary>
	internal bool TryGetParsedUnit(DocumentId document, out CompilationUnitSyntax? unit)
	{
		return _lazyParsedUnits.Value.TryGetValue(document, out unit);
	}

	/// <summary>
	/// The non-file semantic units (package/artifact API units) that participate in this
	/// snapshot's binding. They have no <see cref="DocumentId"/> and never appear in
	/// <see cref="Documents"/>.
	/// </summary>
	internal IReadOnlyList<ExternalSemanticUnit> ExternalUnits
	{
		get => _externalUnits;
	}

	/// <summary>
	/// The package source documents retained by this snapshot.
	/// </summary>
	internal IReadOnlyList<PackageSourceDocument> PackageSources
	{
		get => _packageSources;
	}

	/// <summary>
	/// The base SDK source files that contributed to this snapshot's binding.
	/// </summary>
	internal IReadOnlyList<string> BaseSourceFiles { get; }

	/// <summary>
	/// Returns the source declarations of <paramref name="symbol"/> within this snapshot. A symbol
	/// id obtained from a different snapshot yields an empty result.
	/// </summary>
	public IReadOnlyList<SymbolDefinition> GetDefinitions(SymbolId symbol)
	{
		return NavigationService.GetDefinitions(this, symbol);
	}

	/// <summary>
	/// Returns the source declarations of <paramref name="symbol"/> inside captured package sources.
	/// </summary>
	public IReadOnlyList<PackageSourceDefinition> GetPackageSourceDefinitions(SymbolId symbol)
	{
		return NavigationService.GetPackageSourceDefinitions(this, symbol);
	}

	/// <summary>
	/// Returns the concrete places that satisfy the contract named by <paramref name="symbol"/>:
	/// the extensions that implement an interface (or one of its members), and the concrete types
	/// that conform to a protocol (or provide one of its members) by the compiler's own conformance
	/// rules. A symbol that is not a contract yields an empty result.
	/// </summary>
	public IReadOnlyList<ToolingImplementation> GetImplementations(SymbolId symbol)
	{
		return ImplementationNavigation.GetImplementations(this, symbol);
	}

	/// <summary>
	/// Returns the code fixes whose primary spans intersect <paramref name="range"/> in a document.
	/// </summary>
	public IReadOnlyList<CodeFixInfo> GetCodeFixes(DocumentId document, TextSpan range)
	{
		if (!_documents.ContainsKey(document))
			throw new KeyNotFoundException($"Document {document} not found in this snapshot.");

		return CodeFixService.GetCodeFixes(this, document, range);
	}

	/// <summary>
	/// Resolves the complete edit set of a compiler-provided code fix against this snapshot.
	/// </summary>
	public CodeFixResolution ResolveCodeFix(CodeFixId fix)
	{
		return CodeFixService.ResolveCodeFix(this, fix);
	}

	/// <summary>
	/// Attempts to find a captured package source document by its absolute path.
	/// </summary>
	public bool TryGetPackageSource(string filePath, out PackageSourceDocument source)
	{
		ArgumentNullException.ThrowIfNull(filePath);

		var candidate = Path.GetFullPath(filePath);
		var comparison = OperatingSystem.IsWindows()
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;

		foreach (var item in _packageSources)
		{
			if (string.Equals(item.FilePath, candidate, comparison))
			{
				source = item;

				return true;
			}
		}

		source = null!;

		return false;
	}

	/// <summary>
	/// Returns the captured source documents belonging to the given package id and version.
	/// </summary>
	public IReadOnlyList<PackageSourceDocument> GetPackageSources(string packageId, string version)
	{
		ArgumentNullException.ThrowIfNull(packageId);
		ArgumentNullException.ThrowIfNull(version);

		var result = new List<PackageSourceDocument>();

		foreach (var source in _packageSources)
		{
			if (!string.Equals(source.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (string.Equals(source.Version, version, StringComparison.Ordinal))
			{
				result.Add(source);
			}
		}

		return result;
	}

	/// <summary>
	/// Resolves the lazily-resolvable fields of a callable completion candidate whose initial
	/// items were computed against this snapshot. A completion item id obtained from a different
	/// snapshot (or an unrecognized one) deterministically yields null rather than an error.
	/// </summary>
	public CompletionResolvedInfo? ResolveCompletion(CompletionItemId itemId)
	{
		return CompletionService.Resolve(this, itemId);
	}

	/// <summary>
	/// Returns project-source occurrences semantically bound to <paramref name="symbol"/> in this snapshot.
	/// </summary>
	public IReadOnlyList<SymbolReference> GetReferences(SymbolId symbol, bool includeDeclaration = false)
	{
		return ReferenceRenameService.GetReferences(this, symbol, includeDeclaration);
	}

	/// <summary>
	/// Computes a complete semantic rename plan without mutating this snapshot.
	/// </summary>
	public RenameResult RenameSymbol(SymbolId symbol, string newName)
	{
		ArgumentNullException.ThrowIfNull(newName);

		return ReferenceRenameService.Rename(this, symbol, newName);
	}

	/// <summary>
	/// Returns deterministic developer HIR inspection dumps for the source
	/// declarations in <paramref name="document"/>. Concrete, recovery,
	/// dependent and missing publications remain explicitly distinguished.
	/// This managed inspection surface does not reference or require LLVM.
	/// </summary>
	public IReadOnlyList<ToolingHirDump> GetHirDump(DocumentId document)
	{
		if (!_documents.ContainsKey(document))
			throw new KeyNotFoundException($"Document {document} not found in this snapshot.");

		return HirDumpService.GetHirDump(this, document);
	}

	/// <summary>
	/// Returns deterministic developer MIR inspection dumps for the source
	/// declarations in <paramref name="document"/>. Verified and elaborated
	/// graphs remain distinct from explicit unavailable lowering results.
	/// This managed inspection surface does not reference or require LLVM.
	/// </summary>
	public IReadOnlyList<ToolingMirDump> GetMirDump(DocumentId document)
	{
		if (!_documents.ContainsKey(document))
			throw new KeyNotFoundException($"Document {document} not found in this snapshot.");

		return MirDumpService.GetMirDump(this, document);
	}

	/// <summary>
	/// Returns the editor CodeLens entries for one document: a semantic reference count per named
	/// declaration (zero included), a compact layout summary per concrete type, and native-linkage
	/// facts for declarations with resolved interop metadata. The whole document is answered from one
	/// batched snapshot pass.
	/// </summary>
	public IReadOnlyList<ToolingCodeLensInfo> GetCodeLenses(DocumentId document, ToolingCodeLensOptions? options = null)
	{
		if (!_documents.ContainsKey(document))
			throw new KeyNotFoundException($"Document {document} not found in this snapshot.");

		return CodeLensService.GetCodeLenses(this, document, options ?? ToolingCodeLensOptions.Default);
	}

	/// <summary>
	/// Returns the type layout the caret at <paramref name="position"/> resolves to, or null when the
	/// position is not on a concrete type with an authoritative layout.
	/// </summary>
	public TypeLayoutInspection? GetTypeLayoutAtPosition(DocumentId document, int position)
	{
		if (!_documents.ContainsKey(document))
			return null;

		return CodeLensService.GetTypeLayoutAtPosition(this, _documents[document], position);
	}

	/// <summary>
	/// Returns the layout of the type named by a stored subject, re-resolved against this snapshot, or
	/// null when the name no longer resolves to a concrete type. A viewer keeps only the subject it was
	/// given and asks again through here after the project changes, so the facts it shows are never
	/// carried across a snapshot.
	/// </summary>
	public TypeLayoutInspection? GetTypeLayoutBySubject(DocumentId document, string subject)
	{
		if (!_documents.ContainsKey(document))
			return null;

		return CodeLensService.GetTypeLayoutBySubject(this, _documents[document], subject);
	}

	/// <summary>
	/// Returns the declarations that define the semantic type the caret at <paramref name="position"/>
	/// resolves to, or an empty list when the position binds to no type that has a source declaration.
	/// This is Go to Type Definition: a local <c>layout</c> still has its own declaration as its ordinary
	/// definition, but its type definition is <c>struct Layout</c>.
	/// </summary>
	public IReadOnlyList<SymbolDefinition> GetTypeDefinitions(DocumentId document, int position)
	{
		if (!_documents.ContainsKey(document))
			return [];

		return TypeNavigation.GetTypeDefinitions(this, _documents[document], position);
	}

	/// <summary>
	/// Returns the contract declared at <paramref name="position"/> as a type-hierarchy item, or
	/// <see langword="null"/> when the position is not on an interface or protocol.
	/// </summary>
	public ToolingHierarchyItem? PrepareTypeHierarchy(DocumentId document, int position)
	{
		if (!_documents.ContainsKey(document))
			return null;

		return TypeHierarchyNavigation.At(this, _documents[document], position);
	}

	/// <summary>
	/// Re-resolves a contract by name for a <c>typeHierarchy/supertypes|subtypes</c> follow-up. The
	/// client carries the contract name rather than a snapshot-scoped symbol handle, so a follow-up
	/// always resolves against whatever snapshot is current (§42).
	/// </summary>
	public ToolingHierarchyItem? GetTypeHierarchyByKey(DocumentId document, string name)
	{
		if (!_documents.ContainsKey(document))
			return null;

		return TypeHierarchyNavigation.ByName(this, _documents[document], name);
	}

	/// <summary>
	/// Returns the direct declared bases of the contract named by <paramref name="symbol"/>.
	/// </summary>
	public IReadOnlyList<ToolingHierarchyItem> GetSupertypes(SymbolId symbol)
	{
		return TypeHierarchyNavigation.Supertypes(this, symbol);
	}

	/// <summary>
	/// Returns the contracts that directly declare the contract named by <paramref name="symbol"/> as a base.
	/// </summary>
	public IReadOnlyList<ToolingHierarchyItem> GetSubtypes(SymbolId symbol)
	{
		return TypeHierarchyNavigation.Subtypes(this, symbol);
	}

	/// <summary>
	/// Returns the document with the given <paramref name="documentId"/>.
	/// Throws <see cref="KeyNotFoundException"/> when the id is not in this snapshot.
	/// </summary>
	public DocumentSnapshot GetDocument(DocumentId documentId)
	{
		if (_documents.TryGetValue(documentId, out var snapshot))
			return snapshot;

		throw new KeyNotFoundException($"Document {documentId} not found in this snapshot.");
	}

	/// <summary>
	/// Attempts to retrieve the document with the given <paramref name="documentId"/>.
	/// Returns false when the id is not in this snapshot.
	/// </summary>
	public bool TryGetDocument(DocumentId documentId, out DocumentSnapshot document)
	{
		return _documents.TryGetValue(documentId, out document!);
	}

	/// <summary>
	/// Returns a new snapshot identical to this one except that the document identified by
	/// <paramref name="documentId"/> now has <paramref name="source"/> as its text.
	/// The caller's other documents keep their current text; this snapshot is never mutated.
	/// Throws <see cref="KeyNotFoundException"/> for an unknown id and
	/// <see cref="ArgumentNullException"/> for a null <paramref name="source"/>.
	/// </summary>
	public ProjectSnapshot WithDocument(DocumentId documentId, SourceText source)
	{
		return WithDocument(documentId, source, null);
	}

	/// <summary>
	/// Constructs a real edited workspace revision with a selected query retention
	/// policy, so acceptance tests exercise the ordinary parser and binder.
	/// </summary>
	internal ProjectSnapshot WithDocument(DocumentId documentId, SourceText source, QueryCacheMode? queryMode)
	{
		ArgumentNullException.ThrowIfNull(source);

		if (!_documents.TryGetValue(documentId, out var existing))
			throw new KeyNotFoundException($"Document {documentId} not found in this project.");

		var newDocuments = new Dictionary<DocumentId, DocumentSnapshot>(_documents.Count);

		foreach (var (id, old) in _documents)
		{
			var text = id == documentId ? source : old.Text;
			newDocuments[id] = new DocumentSnapshot(id, old.FilePath, text, null);
		}

		var externalUnits = _externalUnits
			.Select(unit => unit.CreateIndependentUnit())
			.ToArray();

		return CreateOwned(
			ProjectId,
			newDocuments,
			externalUnits,
			_packageSources,
			BaseSourceFiles,
			observer: Observer,
			previous: this,
			queryMode: queryMode);
	}

	/// <summary>
	/// Detaches one pin lease and disposes the store pins it retained outside the ownership gate.
	/// </summary>
	private void ReleasePin(PinLease lease)
	{
		List<IDisposable> storePins;

		lock (_ownershipGate)
		{
			if (!_activePins.Remove(lease))
				return;

			storePins = [.. lease.TakeStorePins()];
		}

		foreach (var storePin in storePins)
		{
			storePin.Dispose();
		}
	}

	/// <summary>
	/// Tracks one live pin lease and the store pins it must release when disposed.
	/// </summary>
	private sealed class PinLease(ProjectSnapshot owner, IDisposable firstStorePin) : IDisposable
	{
		private readonly List<IDisposable> _storePins = [firstStorePin];
		private int _disposed;

		/// <summary>
		/// Adds another store pin to release when this lease is disposed.
		/// </summary>
		public void AddStorePin(IDisposable storePin)
		{
			_storePins.Add(storePin);
		}

		/// <summary>
		/// Transfers ownership of the retained store pins to the caller and clears this lease.
		/// </summary>
		public List<IDisposable> TakeStorePins()
		{
			var pins = new List<IDisposable>(_storePins);
			_storePins.Clear();

			return pins;
		}

		/// <summary>
		/// Releases the lease once and detaches it from the owning snapshot.
		/// </summary>
		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) == 0)
			{
				owner.ReleasePin(this);
			}
		}
	}
}
