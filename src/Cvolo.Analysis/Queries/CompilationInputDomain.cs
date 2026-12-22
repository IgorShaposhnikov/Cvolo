using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cvolo.Analysis.Layout;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Analysis.Queries;

/// <summary>
/// Shared explicit input-domain builder and snapshot factory used by managed sessions,
/// standalone binder/layout entry points and workspace/tooling snapshots.
/// </summary>
internal static class CompilationInputDomain
{
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		WriteIndented = false,
	};

	internal static QueryInputs Capture(
		TargetContext target,
		IReadOnlyList<CompilationSourceInput> sources,
		IReadOnlyList<CompilationPackageInput> packages,
		CompilationSessionPolicy policy,
		QueryInputs? previous,
		Func<QueryInputs, QueryInputs?, QueryInputs>? extend = null,
		IReadOnlyDictionary<string, object?>? additionalInputs = null)
	{
		var inputs = new QueryInputs();
		var targetValue = new CompilationTargetInput(target.Triple, target.PointerBytes, target.DataLayout);
		inputs = inputs.Capture(CompilationSession.TargetKey, targetValue, previous);
		inputs = inputs.Capture(CompilationSession.PolicyKey, policy, previous);

		var sourceKeyNames = ImmutableArray.CreateBuilder<string>(sources.Count);
		var sourceOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
		var sourceNames = new List<string>(sources.Count);
		for (var index = 0; index < sources.Count; index++)
		{
			var source = sources[index];
			var occurrence = sourceOccurrences.TryGetValue(source.ArtifactPath, out var seen) ? seen : 0;
			sourceOccurrences[source.ArtifactPath] = occurrence + 1;
			var keyName = CompilationSession.SourceKeyName(source.ArtifactPath, occurrence);
			sourceKeyNames.Add(keyName);
			sourceNames.Add(keyName);
			var key = new QueryInput<CompilationSourceInput>(keyName);
			inputs = inputs.Capture(key, source, previous);
		}

		inputs = inputs.Capture(CompilationSession.SourceKeysKey, sourceKeyNames.ToImmutable(), previous);

		var packageKeyNames = ImmutableArray.CreateBuilder<string>(packages.Count);
		var packageOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var index = 0; index < packages.Count; index++)
		{
			var package = packages[index];
			var baseIdentity = $"{package.Kind}:{package.PackageId}@{package.Version}:{package.FilePath}";
			var occurrence = packageOccurrences.TryGetValue(baseIdentity, out var seen) ? seen : 0;
			packageOccurrences[baseIdentity] = occurrence + 1;
			var keyName = CompilationSession.PackageKeyName(package, occurrence);
			packageKeyNames.Add(keyName);
			var key = new QueryInput<CompilationPackageInput>(keyName);
			inputs = inputs.Capture(key, package, previous);
		}

		inputs = inputs.Capture(CompilationSession.PackageKeysKey, packageKeyNames.ToImmutable(), previous);

		var closure = BuildClosure(target, sources, packages, policy, sourceKeyNames.ToImmutable(), packageKeyNames.ToImmutable(),
			additionalInputs?.Keys.OrderBy(key => key, StringComparer.Ordinal).ToImmutableArray() ?? ImmutableArray<string>.Empty);
		inputs = inputs.Capture(CompilationSession.ModuleClosureKey, closure, previous);

		if (additionalInputs is not null)
		{
			foreach (var pair in additionalInputs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
			{
				var key = new QueryInput<object?>(pair.Key);
				inputs = inputs.Capture(key, pair.Value, previous);
			}
		}

		return extend is null ? inputs : extend(inputs, previous);
	}

	internal static CompilationModuleClosure BuildClosure(TargetContext target, IReadOnlyList<CompilationSourceInput> sources,
		IReadOnlyList<CompilationPackageInput> packages, CompilationSessionPolicy policy, ImmutableArray<string> sourceKeys,
		ImmutableArray<string> packageKeys, ImmutableArray<string> additionalInputKeys)
	{
		var sourceClosures = sources.Select(source => new CompilationSourceClosure(source.FilePath, source.ArtifactPath,
			source.Origin, ContentDigest(source.Source))).ToImmutableArray();
		var packageClosures = packages.Select(package => new CompilationPackageClosure(package.Kind, package.PackageId,
			package.Version, package.ArtifactFingerprint, package.FilePath, ContentDigest(package.Source), package.Contracts,
			package.IsTemplate, package.Api, package.TemplateClosure, package.ImplementationRevision)).ToImmutableArray();
		return new CompilationModuleClosure(2, new CompilationTargetInput(target.Triple, target.PointerBytes, target.DataLayout),
			policy, sourceClosures, packageClosures, sourceKeys, packageKeys, additionalInputKeys);
	}

	internal static CompilationModuleClosure CreateFallbackClosure(TargetContext target, CompilationSessionPolicy policy)
	{
		return BuildClosure(target, [], [], policy, ImmutableArray<string>.Empty, ImmutableArray<string>.Empty, ImmutableArray<string>.Empty);
	}

	internal static string SerializeClosure(CompilationModuleClosure closure)
	{
		return JsonSerializer.Serialize(closure, JsonOptions);
	}

	internal static string DigestClosure(CompilationModuleClosure closure)
	{
		return ContentDigest(SerializeClosure(closure));
	}

	internal static QuerySnapshot CreateSnapshot(QueryInputs inputs, QuerySnapshot? previous = null, ICompilerObserver? observer = null, QueryCacheMode? mode = null)
	{
		return new QuerySnapshot(inputs, previous, observer, mode: mode);
	}

	internal static QuerySnapshot CreateStandaloneSnapshot(ICompilerObserver? observer = null)
	{
		var target = TargetContext.Create("host", IntPtr.Size);
		var inputs = Capture(target, [], [], new CompilationSessionPolicy(false, false, [], []), null);
		return CreateSnapshot(inputs, observer: observer);
	}

	internal static QuerySnapshot CreateTargetSnapshot(TargetContext target, ICompilerObserver? observer = null)
	{
		ArgumentNullException.ThrowIfNull(target);
		var inputs = Capture(target, [], [], new CompilationSessionPolicy(false, false, [], []), null);
		return CreateSnapshot(inputs, observer: observer);
	}

	internal static string SerializeContracts(object? defaultability, object? layouts, object? unions, object? defaults, object? abi, object? evidence = null)
	{
		return JsonSerializer.Serialize(new
		{
			Defaultability = defaultability,
			Layouts = layouts,
			Unions = unions,
			Defaults = defaults,
			Abi = abi,
			Evidence = evidence
		}, JsonOptions);
	}

	internal static string ContentDigest(string content)
	{
		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
		return Convert.ToHexStringLower(bytes);
	}
}
