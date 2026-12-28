using System.Collections.Immutable;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// One explicitly captured source input in the managed semantic session domain.
/// </summary>
public sealed record CompilationSourceInput(string FilePath, string ArtifactPath, string Source, SourceOrigin Origin);

/// <summary>
/// One explicitly captured package/external-unit input in the managed session domain.
/// </summary>
public sealed record CompilationPackageInput(string Kind, string PackageId, string Version, string? ArtifactFingerprint,
	string FilePath, string Source, string? Contracts)
{
	/// <summary>
	/// Whether this input represents a package template rather than the producer API surface.
	/// </summary>
	public bool IsTemplate { get; init; }

	/// <summary>
	/// Serialized producer API payload captured for this package revision, when available.
	/// </summary>
	public string? Api { get; init; }

	/// <summary>
	/// Explicit template closure identity captured for this package revision, when available.
	/// </summary>
	public string? TemplateClosure { get; init; }

	/// <summary>
	/// Implementation revision identity captured for this package revision, when available.
	/// </summary>
	public string? ImplementationRevision { get; init; }
}

/// <summary>
/// Explicit policy domain; absence of a policy is not inferred from ambient host state.
/// </summary>
public sealed record CompilationSessionPolicy(bool StrictOption, bool LegacyVisibility, ImmutableArray<string> BaseSourcePaths,
	ImmutableArray<string> SystemSourcePaths);

/// <summary>
/// Immutable target capture used by the shared semantic session.
/// </summary>
public sealed record CompilationTargetInput(string Triple, int PointerBytes, string? DataLayout);

/// <summary>
/// Common managed input builder for CLI/check/run, package compilation and direct binder sessions.
/// Every captured value is an explicit input entry; the session never manufactures an empty
/// input map and never derives semantic inputs from host state after creation.
/// </summary>
public sealed partial class CompilationSession : IDisposable
{
	internal static readonly QueryInput<CompilationTargetInput> TargetKey = new("compilation.target.session");
	internal static readonly QueryInput<CompilationModuleClosure> ModuleClosureKey = new("compilation.module-closure.session");
	internal static readonly QueryInput<CompilationSessionPolicy> PolicyKey = new("compilation.policy.session");
	internal static readonly QueryInput<CompilationSourceInput> SourceKey = new("compilation.source.session");
	internal static readonly QueryInput<CompilationPackageInput> PackageKey = new("compilation.package.session");
	internal static readonly QueryInput<ImmutableArray<string>> SourceKeysKey = new("compilation.source.session.keys");
	internal static readonly QueryInput<ImmutableArray<string>> PackageKeysKey = new("compilation.package.session.keys");

	/// <summary>
	/// Production query family consuming the complete explicit module/input closure.
	/// The closure is deliberately not read by narrow body queries, which depend on their
	/// own source key plus target/policy/package structure so unrelated edits can reuse results.
	/// </summary>
	internal static readonly QueryDefinition<string, CompilationModuleClosure> ModuleClosureQuery = new("compilation.module-closure.read",
		(query, _) => query.Read(ModuleClosureKey), revisionIndependent: true);

	/// <summary>
	/// Creates the session input key for the first occurrence of a source artifact path.
	/// </summary>
	/// <param name="artifactPath">
	/// The artifact path identifying the captured source input.
	/// </param>
	/// <returns>
	/// The typed session input key for the artifact path.
	/// </returns>
	internal static QueryInput<CompilationSourceInput> SourceInputKey(string artifactPath)
	{
		return new(SourceKeyName(artifactPath, 0));
	}

	/// <summary>
	/// Builds the session input key name for one artifact occurrence.
	/// </summary>
	/// <param name="artifactPath">
	/// The artifact path identifying the captured source input.
	/// </param>
	/// <param name="occurrence">
	/// Zero-based occurrence index for duplicate artifact paths.
	/// </param>
	/// <returns>
	/// The key name with an occurrence suffix when the occurrence is not the first.
	/// </returns>
	internal static string SourceKeyName(string artifactPath, int occurrence)
	{
		if (occurrence == 0)
			return $"{SourceKey.Name}:{artifactPath}";

		return $"{SourceKey.Name}:{artifactPath}#{occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
	}

	/// <summary>
	/// Builds the session input key name for one package occurrence.
	/// </summary>
	/// <param name="package">
	/// The package input whose identity forms the key name.
	/// </param>
	/// <param name="occurrence">
	/// Zero-based occurrence index for duplicate package identities.
	/// </param>
	/// <returns>
	/// The key name with an occurrence suffix when the occurrence is not the first.
	/// </returns>
	internal static string PackageKeyName(CompilationPackageInput package, int occurrence)
	{
		var identity = $"{PackageKey.Name}:{package.Kind}:{package.PackageId}@{package.Version}:{package.FilePath}";

		if (occurrence == 0)
			return identity;

		return $"{identity}#{occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
	}

	/// <summary>
	/// Reads the captured module closure value from a query snapshot.
	/// </summary>
	internal static CompilationModuleClosure ReadModuleClosureValue(QuerySnapshot snapshot)
	{
		return snapshot.Get(ModuleClosureQuery, "session");
	}

	/// <summary>
	/// Reads and serializes the captured module closure for revision identity.
	/// </summary>
	internal static string ReadModuleClosure(QuerySnapshot snapshot)
	{
		return CompilationInputDomain.SerializeClosure(ReadModuleClosureValue(snapshot));
	}

	private readonly QuerySnapshot _snapshot;
	private readonly CompilationSessionPolicy _policy;
	private Binder? _binder;
	private CompilationService? _attachedService;
	private bool _disposed;

	/// <summary>
	/// Attaches the shared compilation service that publishes snapshots for this session.
	/// </summary>
	internal void AttachService(CompilationService service)
	{
		_attachedService = service;
	}

	/// <summary>
	/// Initializes a session around an already constructed snapshot and captured counts.
	/// </summary>
	private CompilationSession(QuerySnapshot snapshot, TargetContext target, CompilationSessionPolicy policy, int sourceCount, int packageCount)
	{
		_snapshot = snapshot;
		_policy = policy;
		Target = target;
		SourceCount = sourceCount;
		PackageCount = packageCount;
	}

	public TargetContext Target { get; }

	public CompilationSessionPolicy Policy
	{
		get => _policy;
	}

	public int SourceCount { get; }
	public int PackageCount { get; }

	/// <summary>
	/// Stable identity of the exact captured input/target/policy revision.
	/// No host clock, process hash, or mutable ambient value participates.
	/// </summary>
	public string Revision
	{
		get => CompilationInputDomain.DigestClosure(ReadModuleClosureValue(_snapshot));
	}

	internal QuerySnapshot Snapshot
	{
		get => _snapshot;
	}

	internal QueryInputs CapturedInputs
	{
		get => _snapshot.Inputs;
	}

	/// <summary>
	/// Creates a managed session from explicit target, source, package, and policy inputs.
	/// </summary>
	/// <param name="target">
	/// The target profile fixed for the session.
	/// </param>
	/// <param name="sources">
	/// The explicit source inputs captured by the session.
	/// </param>
	/// <param name="packages">
	/// Optional explicit package inputs captured alongside the sources.
	/// </param>
	/// <param name="policy">
	/// Optional session policy; an empty non-strict policy is used when omitted.
	/// </param>
	/// <param name="previous">
	/// Optional previous session whose equal inputs retain their stamps.
	/// </param>
	/// <param name="additionalInputs">
	/// Optional additional untyped inputs captured into the same domain.
	/// </param>
	/// <param name="observer">
	/// Optional compiler observer attached to the query snapshot.
	/// </param>
	/// <returns>
	/// The created session owning its query snapshot.
	/// </returns>
	public static CompilationSession Create(TargetContext target, IEnumerable<CompilationSourceInput> sources,
		IEnumerable<CompilationPackageInput>? packages = null, CompilationSessionPolicy? policy = null,
		CompilationSession? previous = null, IReadOnlyDictionary<string, object?>? additionalInputs = null, ICompilerObserver? observer = null)
	{
		ArgumentNullException.ThrowIfNull(target);
		ArgumentNullException.ThrowIfNull(sources);

		var sourceList = sources.ToList();
		var packageList = packages?.ToList() ?? [];
		var effectivePolicy = policy ?? new CompilationSessionPolicy(false, false, [], []);
		var previousInputs = previous?._snapshot.Inputs;
		var inputs = CompilationInputDomain.Capture(target, sourceList, packageList, effectivePolicy, previousInputs, additionalInputs: additionalInputs);
		var snapshot = CompilationInputDomain.CreateSnapshot(inputs, previous?._snapshot, observer);

		return new CompilationSession(snapshot, target, effectivePolicy, sourceList.Count, packageList.Count);
	}

	/// <summary>
	/// Adopts an already captured workspace query snapshot into the shared
	/// managed service. The caller retains disposal ownership of the query snapshot.
	/// </summary>
	internal static CompilationSession AttachSnapshot(QuerySnapshot snapshot, TargetContext target, CompilationSessionPolicy? policy = null,
		int sourceCount = 0, int packageCount = 0)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(target);

		return new CompilationSession(snapshot, target, policy ?? new CompilationSessionPolicy(false, false, [], []), sourceCount, packageCount);
	}

	/// <summary>
	/// Creates the workspace query snapshot through the shared managed input
	/// boundary instead of allowing tooling adapters to construct snapshots directly.
	/// </summary>
	internal static QuerySnapshot CreateWorkspaceSnapshot(QueryInputs inputs, QuerySnapshot? previous, ICompilerObserver? observer, QueryCacheMode? mode)
	{
		return CompilationInputDomain.CreateSnapshot(inputs, previous, observer, mode);
	}

	/// <summary>
	/// Creates a binder whose semantic query snapshot is this session and whose target
	/// is already fixed.
	/// </summary>
	public Binder CreateBinder()
	{
		if (_disposed)
		{
			throw new ObjectDisposedException(nameof(CompilationSession));
		}

		if (_binder is null)
		{
			_binder = new Binder(_snapshot);
			_binder.Context.ConfigureTarget(Target);
		}

		return _binder;
	}

	/// <summary>
	/// Publishes one immutable snapshot of the managed semantic facts already bound.
	/// </summary>
	public SemanticSnapshot PublishSnapshot()
	{
		return _attachedService?.PublishSnapshot() ?? CompilationService.Attach(this, CreateBinder()).PublishSnapshot();
	}

	/// <summary>
	/// Returns the declaration facts captured for a published snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<FunctionSymbol>> GetDeclarations(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetDeclarations();
	}

	/// <summary>
	/// Returns the canonical type facts captured for a published snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<TypeSymbol>> GetTypeFacts(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetTypeFacts();
	}

	/// <summary>
	/// Returns the captured layout for one type in a published snapshot.
	/// </summary>
	public SemanticFact<TypeLayout> GetLayout(SemanticSnapshot snapshot, TypeSymbol type)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetLayout(type);
	}

	/// <summary>
	/// Returns the captured ABI plan for one callable in a published snapshot.
	/// </summary>
	public SemanticFact<Cvolo.Analysis.ABI.AbiSignaturePlan> GetAbiPlan(SemanticSnapshot snapshot, FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetAbiPlan(callable);
	}

	/// <summary>
	/// Returns the explicit bound body result for one callable.
	/// </summary>
	public SemanticFact<BoundBodyFact> GetBoundBody(SemanticSnapshot snapshot, FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.FindDeclaration(callable) is { } declaration
			? snapshot.GetBoundBody(declaration)
			: SemanticFact<BoundBodyFact>.Unavailable("Callable has no declaration in this snapshot.");
	}

	/// <summary>
	/// Returns the lowered MIR fact for one callable.
	/// </summary>
	public SemanticFact<MirBodyFact> GetMir(SemanticSnapshot snapshot, FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.FindDeclaration(callable) is { } declaration
			? snapshot.GetMir(declaration)
			: SemanticFact<MirBodyFact>.Unavailable("Callable has no declaration in this snapshot.");
	}

	/// <summary>
	/// Returns the managed body analysis fact for one callable.
	/// </summary>
	public SemanticFact<BodyAnalysisFact> GetAnalysis(SemanticSnapshot snapshot, FunctionSymbol callable)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.FindDeclaration(callable) is { } declaration
			? snapshot.GetAnalysis(declaration)
			: SemanticFact<BodyAnalysisFact>.Unavailable("Callable has no declaration in this snapshot.");
	}

	/// <summary>
	/// Returns the explicit bound body result for one declaration.
	/// </summary>
	public SemanticFact<BoundBodyFact> GetBoundBody(SemanticSnapshot snapshot, Cvolo.Core.AST.Base.SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetBoundBody(declaration);
	}

	/// <summary>
	/// Returns the lowered MIR fact for one declaration.
	/// </summary>
	public SemanticFact<MirBodyFact> GetMir(SemanticSnapshot snapshot, Cvolo.Core.AST.Base.SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetMir(declaration);
	}

	/// <summary>
	/// Returns the managed body analysis fact for one declaration.
	/// </summary>
	public SemanticFact<BodyAnalysisFact> GetAnalysis(SemanticSnapshot snapshot, Cvolo.Core.AST.Base.SyntaxNode declaration)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetAnalysis(declaration);
	}

	/// <summary>
	/// Runs the shared full semantic check for a published snapshot.
	/// </summary>
	public CompilationCheckResult Check(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.Check();
	}

	/// <summary>
	/// Returns the explicit verified executable result for a published snapshot.
	/// </summary>
	public SemanticFact<VerifiedModule> VerifyExecutable(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.VerifyExecutable();
	}

	/// <summary>
	/// Returns the verified module only when the exact snapshot verified.
	/// </summary>
	public SemanticFact<VerifiedModule> GetVerifiedModule(SemanticSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		return snapshot.GetVerifiedModule();
	}

	/// <summary>
	/// Returns declaration facts for the currently published snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<FunctionSymbol>> GetDeclarations()
	{
		return PublishSnapshot().GetDeclarations();
	}

	/// <summary>
	/// Returns canonical type facts for the currently published snapshot.
	/// </summary>
	public SemanticFact<IReadOnlyList<TypeSymbol>> GetTypeFacts()
	{
		return PublishSnapshot().GetTypeFacts();
	}

	/// <summary>
	/// Returns the captured layout for one type in the current snapshot.
	/// </summary>
	public SemanticFact<TypeLayout> GetLayout(TypeSymbol type)
	{
		return PublishSnapshot().GetLayout(type);
	}

	/// <summary>
	/// Returns the captured ABI plan for one callable in the current snapshot.
	/// </summary>
	public SemanticFact<Cvolo.Analysis.ABI.AbiSignaturePlan> GetAbiPlan(FunctionSymbol callable)
	{
		return PublishSnapshot().GetAbiPlan(callable);
	}

	/// <summary>
	/// Returns the explicit bound body result for one declaration.
	/// </summary>
	public SemanticFact<BoundBodyFact> GetBoundBody(Cvolo.Core.AST.Base.SyntaxNode declaration)
	{
		return PublishSnapshot().GetBoundBody(declaration);
	}

	/// <summary>
	/// Returns the lowered MIR fact for one declaration.
	/// </summary>
	public SemanticFact<MirBodyFact> GetMir(Cvolo.Core.AST.Base.SyntaxNode declaration)
	{
		return PublishSnapshot().GetMir(declaration);
	}

	/// <summary>
	/// Returns the managed body analysis fact for one declaration.
	/// </summary>
	public SemanticFact<BodyAnalysisFact> GetAnalysis(Cvolo.Core.AST.Base.SyntaxNode declaration)
	{
		return PublishSnapshot().GetAnalysis(declaration);
	}

	/// <summary>
	/// Runs the shared full semantic check for the current snapshot.
	/// </summary>
	public CompilationCheckResult Check()
	{
		return PublishSnapshot().Check();
	}

	/// <summary>
	/// Returns the explicit verified executable result for the current snapshot.
	/// </summary>
	public SemanticFact<VerifiedModule> VerifyExecutable()
	{
		return PublishSnapshot().VerifyExecutable();
	}

	/// <summary>
	/// Returns the verified module only when the current snapshot verified.
	/// </summary>
	public SemanticFact<VerifiedModule> GetVerifiedModule()
	{
		return PublishSnapshot().GetVerifiedModule();
	}

	/// <summary>
	/// Creates a new revision snapshot preserving input stamps only for full value equality.
	/// </summary>
	internal CompilationSession ApplyChanges(TargetContext target, IEnumerable<CompilationSourceInput> sources,
		IEnumerable<CompilationPackageInput>? packages = null, CompilationSessionPolicy? policy = null)
	{
		return Create(target, sources, packages, policy, previous: this);
	}

	/// <summary>
	/// Disposes the session snapshot; attached services keep their own lifetime contract.
	/// </summary>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_snapshot.Dispose();
	}
}
