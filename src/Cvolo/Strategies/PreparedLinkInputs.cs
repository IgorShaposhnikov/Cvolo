using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Packaging;

namespace Cvolo.Strategies;

/// <summary>
/// One logical native requirement and its originating module.
/// </summary>
internal sealed record NativeRequirement(NativeLibraryInfo Library, string Origin);

/// <summary>
/// The selected final artifact and native-library input inventory.
/// This transitional input plan is also used by the strict link
/// verifier; it does not certify the legacy executable preparation.
/// Native system-library availability remains a linker responsibility.
/// </summary>
internal sealed class PreparedLinkInputs
{
	private readonly PreparedExecutableCompilation _preparation;
	private readonly ImmutableArray<ResolvedPackageArtifacts> _artifacts;
	private readonly ImmutableArray<string> _bitcodePaths;

	private PreparedLinkInputs(PreparedExecutableCompilation preparation, ImmutableArray<ResolvedPackageArtifacts> artifacts,
		ImmutableArray<NativeLinkInput> nativeBindings, ImmutableArray<string> bitcodePaths)
	{
		_preparation = preparation;
		_artifacts = artifacts;
		NativeBindings = nativeBindings;
		_bitcodePaths = bitcodePaths;
	}

	internal TargetContext Target => _preparation.Target;
	internal ImmutableArray<NativeLinkInput> NativeBindings { get; }

	/// <summary>
	/// Preserve the existing package-first origin selection and the
	/// package-name import rule without looking at the source AST.
	/// </summary>
	internal static IReadOnlyList<NativeRequirement> CollectRequirements(PreparedExecutableCompilation preparation,
		IReadOnlyList<ResolvedPackageArtifacts> artifacts)
	{
		var packageIds = artifacts.Select(artifact => artifact.PackageId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		return artifacts.SelectMany(artifact => artifact.NativeLibraries.Select(library => new NativeRequirement(library, artifact.PackageId)))
			.Concat(preparation.NativeLibraries.Select(library => new NativeRequirement(library, NativeLinkInput.ApplicationOrigin)))
			.Where(requirement => !packageIds.Contains(requirement.Library.LibraryName))
			.GroupBy(requirement => requirement.Library.LibraryName, StringComparer.Ordinal)
			.Select(group => group.First()).ToArray();
	}

	/// <summary>
	/// Captures exact package selection and one binding per logical
	/// native requirement. A native path need not exist on the host:
	/// this is configuration validation, not a successful native link.
	/// </summary>
	internal static PreparedLinkInputs Create(PreparedExecutableCompilation preparation,
		IEnumerable<ResolvedPackageArtifacts> artifacts, IEnumerable<NativeLinkInput> nativeBindings)
	{
		preparation.ValidateForEmission();
		var selected = artifacts.ToImmutableArray();
		var bindings = nativeBindings.ToImmutableArray();
		ValidateArtifacts(preparation, selected);
		ValidateNativeBindings(preparation, selected, bindings);
		var paths = selected.Select(artifact => artifact.GetVerifiedBitcodePath()).OfType<string>().ToImmutableArray();
		return new PreparedLinkInputs(preparation, selected, bindings, paths);
	}

	/// <summary>
	/// Verify the same archive-issued metadata and implementation identity
	/// that entered binding; a matching bitcode digest alone is insufficient.
	/// </summary>
	private static void ValidateArtifacts(PreparedExecutableCompilation preparation, ImmutableArray<ResolvedPackageArtifacts> artifacts)
	{
		var implementations = new List<PackageImplementationInput>();
		foreach (var artifact in artifacts)
		{
			if (artifact.GetImplementationInput() is not { } input)
				continue;

			artifact.ValidateArchiveInterface(input);
			implementations.Add(input);
		}

		preparation.ValidatePackageImplementations(implementations);
	}

	private static void ValidateNativeBindings(PreparedExecutableCompilation preparation, ImmutableArray<ResolvedPackageArtifacts> selected,
		ImmutableArray<NativeLinkInput> bindings)
	{
		var expected = CollectRequirements(preparation, selected).ToDictionary(requirement => requirement.Library.LibraryName, StringComparer.Ordinal);
		foreach (var binding in bindings)
		{
			if (!expected.Remove(binding.LibraryName, out var requirement) || binding.Origin != requirement.Origin
				|| string.IsNullOrWhiteSpace(binding.FullPath) == string.IsNullOrWhiteSpace(binding.SystemName))
				throw new InvalidOperationException("Native link binding differs from the selected library requirements.");
		}

		if (expected.Count != 0)
			throw new InvalidOperationException("Final link configuration has missing native library bindings.");

	}

	/// <summary>
	/// Rechecks the same selected artifact identities and bytes before
	/// handing the frozen paths to the linker adapter.
	/// </summary>
	internal string[] GetVerifiedBitcodePaths()
	{
		_preparation.ValidateForEmission();
		ValidateArtifacts(_preparation, _artifacts);
		ValidateNativeBindings(_preparation, _artifacts, NativeBindings);
		var actual = _artifacts.Select(artifact => artifact.GetVerifiedBitcodePath()).OfType<string>().ToArray();
		if (!Enumerable.SequenceEqual<string>(_bitcodePaths, actual, StringComparer.Ordinal))
			throw new InvalidOperationException("Final link paths differ from the captured artifact selection.");

		return actual;
	}
}

/// <summary>
/// Managed final-link capability for the current package and native
/// input contracts. Runtime hook provider selection will extend this
/// boundary when the INC09 versioned hook ABI exists. It does not
/// prove availability or behavior of a foreign system implementation.
/// </summary>
internal sealed class VerifiedLinkPlan
{
	private readonly VerifiedModule _module;
	private readonly PreparedLinkInputs _inputs;
	private readonly ImmutableArray<PackageArtifactAuthorization> _authorizations;
	private readonly ImmutableDictionary<string, string> _sdkRequirements;

	private VerifiedLinkPlan(VerifiedModule module, PreparedLinkInputs inputs, ImmutableArray<PackageArtifactAuthorization> authorizations,
		ImmutableDictionary<string, string> sdkRequirements)
	{
		_module = module;
		_inputs = inputs;
		_authorizations = authorizations;
		_sdkRequirements = sdkRequirements;
	}

	internal TargetContext Target => _inputs.Target;
	internal ImmutableArray<NativeLinkInput> NativeBindings => _inputs.NativeBindings;

	/// <summary>
	/// A final link cannot be authorized by a transitional preparation
	/// alone. The selected inputs must belong to the exact verified module.
	/// </summary>
	internal static VerifiedLinkPlan Create(VerifiedModule module, IEnumerable<ResolvedPackageArtifacts> artifacts,
		IEnumerable<NativeLinkInput> nativeBindings)
	{
		var preparation = module.ValidateForLink();
		var selected = artifacts.ToImmutableArray();
		var inputs = PreparedLinkInputs.Create(preparation, selected, nativeBindings);
		var authorizations = selected.Where(artifact => artifact.GetImplementationInput() is not null)
			.Select(artifact => artifact.Authorization ?? throw new InvalidOperationException("Final link artifact has no archive authorization."))
			.ToImmutableArray();
		preparation.ValidatePackageAuthorizations(authorizations);
		var requirements = CaptureSdkRequirements(authorizations);
		var result = new VerifiedLinkPlan(module, inputs, authorizations, requirements);
		result.ValidateSdkClosure();
		return result;
	}

	/// <summary>
	/// Resolve producer SDK requirements against actual local providers.
	/// Legacy artifacts without an inventory retain only their existing
	/// conservative external-interface contract, not SDK proof authority.
	/// </summary>
	private void ValidateSdkClosure()
	{
		if (_module.DeferredSdkContracts.Count != 0)
			throw new InvalidOperationException("Final executable has unresolved deferred SDK requirements.");

		_module.ValidateSdkContracts(_sdkRequirements);
	}

	/// <summary>
	/// Freeze the retained requirement set from archive-issued contracts,
	/// never from a mutable metadata DTO supplied at link time.
	/// </summary>
	private static ImmutableDictionary<string, string> CaptureSdkRequirements(ImmutableArray<PackageArtifactAuthorization> authorizations)
	{
		var retained = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
		foreach (var authorization in authorizations)
		{
			if (authorization.DeferredSdkContracts is not { } requirements)
				continue;

			foreach (var (key, contract) in requirements)
			{
				if (retained.TryGetValue(key, out var previous))
				{
					if (!string.Equals(previous, contract, StringComparison.Ordinal))
						throw new InvalidOperationException($"Selected packages have conflicting SDK requirements for '{key}'.");
				}
				else
				{
					retained.Add(key, contract);
				}
			}
		}

		return retained.ToImmutable();
	}

	internal string[] GetVerifiedBitcodePaths()
	{
		_module.ValidateForLink().ValidatePackageAuthorizations(_authorizations);
		var paths = _inputs.GetVerifiedBitcodePaths();
		ValidateSdkClosure();
		return paths;
	}
}
