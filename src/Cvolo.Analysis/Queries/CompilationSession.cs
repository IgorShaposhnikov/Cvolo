using System.Collections.Immutable;
using Cvolo.Analysis.Layout;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Analysis.Queries;

/// <summary>One explicitly captured source input in the managed semantic session domain.</summary>
public sealed record CompilationSourceInput(string FilePath, string ArtifactPath, string Source, SourceOrigin Origin);

/// <summary>One explicitly captured package/external-unit input in the managed session domain.</summary>
public sealed record CompilationPackageInput(string Kind, string PackageId, string Version, string? ArtifactFingerprint,
	string FilePath, string Source, string? Contracts)
{
	/// <summary>Whether this input represents a package template rather than the producer API surface.</summary>
	public bool IsTemplate { get; init; }

	/// <summary>Serialized producer API payload captured for this package revision, when available.</summary>
	public string? Api { get; init; }

	/// <summary>Explicit template closure identity captured for this package revision, when available.</summary>
	public string? TemplateClosure { get; init; }

	/// <summary>Implementation revision identity captured for this package revision, when available.</summary>
	public string? ImplementationRevision { get; init; }
}

/// <summary>Explicit policy domain; absence of a policy is not inferred from ambient host state.</summary>
public sealed record CompilationSessionPolicy(bool StrictOption, bool LegacyVisibility, ImmutableArray<string> BaseSourcePaths,
	ImmutableArray<string> SystemSourcePaths);

/// <summary>Immutable target capture used by the shared semantic session.</summary>
public sealed record CompilationTargetInput(string Triple, int PointerBytes, string? DataLayout);



/// <summary>
/// Common managed input builder for CLI/check/run, package compilation and direct binder sessions.
/// Every captured value is an explicit input entry; the session never manufactures an empty
/// input map and never derives semantic inputs from host state after creation.
/// </summary>
public sealed class CompilationSession : IDisposable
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

	internal static QueryInput<CompilationSourceInput> SourceInputKey(string artifactPath)
	{
		return new(SourceKeyName(artifactPath, 0));
	}

	internal static string SourceKeyName(string artifactPath, int occurrence)
	{
		if (occurrence == 0)
			return $"{SourceKey.Name}:{artifactPath}";

		return $"{SourceKey.Name}:{artifactPath}#{occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
	}

	internal static string PackageKeyName(CompilationPackageInput package, int occurrence)
	{
		var identity = $"{PackageKey.Name}:{package.Kind}:{package.PackageId}@{package.Version}:{package.FilePath}";
		if (occurrence == 0)
			return identity;

		return $"{identity}#{occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
	}

	internal static CompilationModuleClosure ReadModuleClosureValue(QuerySnapshot snapshot)
	{
		return snapshot.Get(ModuleClosureQuery, "session");
	}

	internal static string ReadModuleClosure(QuerySnapshot snapshot)
	{
		return CompilationInputDomain.SerializeClosure(ReadModuleClosureValue(snapshot));
	}

	private readonly QuerySnapshot _snapshot;
	private bool _disposed;

	private CompilationSession(QuerySnapshot snapshot, TargetContext target, int sourceCount, int packageCount)
	{
		_snapshot = snapshot;
		Target = target;
		SourceCount = sourceCount;
		PackageCount = packageCount;
	}

	public TargetContext Target { get; }
	public int SourceCount { get; }
	public int PackageCount { get; }

	internal QuerySnapshot Snapshot => _snapshot;
	internal QueryInputs CapturedInputs => _snapshot.Inputs;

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
		return new CompilationSession(snapshot, target, sourceList.Count, packageList.Count);
	}

	/// <summary>Creates a binder whose semantic query snapshot is this session and whose target is already fixed.</summary>
	public Binder CreateBinder()
	{
		var binder = new Binder(_snapshot);
		binder.Context.ConfigureTarget(Target);
		return binder;
	}

	/// <summary>Creates a new revision snapshot preserving input stamps only for full value equality.</summary>
	internal CompilationSession ApplyChanges(TargetContext target, IEnumerable<CompilationSourceInput> sources,
		IEnumerable<CompilationPackageInput>? packages = null, CompilationSessionPolicy? policy = null)
	{
		return Create(target, sources, packages, policy, previous: this);
	}

	public void Dispose()
	{
		if (_disposed)
			return;

		_disposed = true;
		_snapshot.Dispose();
	}
}
