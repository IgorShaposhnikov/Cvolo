using System.Collections.Immutable;
using System.Text.Json;
using Cvolo.Analysis.Layout;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Queries;

/// <summary>One explicitly captured source input in the managed semantic session domain.</summary>
public sealed record CompilationSourceInput(string FilePath, string ArtifactPath, string Source, SourceOrigin Origin);

/// <summary>One explicitly captured package/external-unit input in the managed session domain.</summary>
public sealed record CompilationPackageInput(string Kind, string PackageId, string Version, string? ArtifactFingerprint,
	string FilePath, string Source, string? Contracts);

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
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		WriteIndented = false,
	};

	internal static readonly QueryInput<CompilationTargetInput> TargetKey = new("compilation.target.session");
	internal static readonly QueryInput<string> ModuleClosureKey = new("compilation.module-closure.session");
	internal static readonly QueryInput<CompilationSessionPolicy> PolicyKey = new("compilation.policy.session");
	internal static readonly QueryInput<CompilationSourceInput> SourceKey = new("compilation.source.session");
	internal static readonly QueryInput<CompilationPackageInput> PackageKey = new("compilation.package.session");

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
		CompilationSession? previous = null, IReadOnlyDictionary<string, object?>? additionalInputs = null)
	{
		ArgumentNullException.ThrowIfNull(target);
		ArgumentNullException.ThrowIfNull(sources);

		var sourceList = sources.ToList();
		var packageList = packages?.ToList() ?? [];
		var effectivePolicy = policy ?? new CompilationSessionPolicy(false, false, [], []);
		var previousInputs = previous?._snapshot.Inputs;
		var inputs = new QueryInputs();

		var targetValue = new CompilationTargetInput(target.Triple, target.PointerBytes, target.DataLayout);
		inputs = inputs.Capture(TargetKey, targetValue, previousInputs);
		inputs = inputs.Capture(PolicyKey, effectivePolicy, previousInputs);
		for (var index = 0; index < sourceList.Count; index++)
		{
			var source = sourceList[index];
			var key = new QueryInput<CompilationSourceInput>($"{SourceKey.Name}:{index}");
			inputs = inputs.Capture(key, source, previousInputs);
		}

		for (var index = 0; index < packageList.Count; index++)
		{
			var package = packageList[index];
			var key = new QueryInput<CompilationPackageInput>($"{PackageKey.Name}:{index}");
			inputs = inputs.Capture(key, package, previousInputs);
		}

		var closure = JsonSerializer.Serialize(new
		{
			Target = targetValue,
			Policy = effectivePolicy,
			Sources = sourceList.Select((source, index) => new { Index = index, source.FilePath, source.ArtifactPath, source.Origin, Length = source.Source.Length }),
			Packages = packageList.Select((package, index) => new { Index = index, package.Kind, package.PackageId, package.Version, package.ArtifactFingerprint, package.FilePath, Length = package.Source.Length, package.Contracts }),
		}, JsonOptions);
		inputs = inputs.Capture(ModuleClosureKey, closure, previousInputs);
		if (additionalInputs is not null)
		{
			foreach (var pair in additionalInputs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
				inputs = inputs.With(new QueryInput<object?>(pair.Key), pair.Value);
		}

		var snapshot = new QuerySnapshot(inputs, previous?._snapshot);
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
