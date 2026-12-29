using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Packaging;

namespace Cvolo.Strategies;

/// <summary>
/// One logical native requirement and its originating module.
/// </summary>
/// <param name="Library">
/// The native library required by the originating module or package.
/// </param>
/// <param name="Origin">
/// The package id or application origin that declared the requirement.
/// </param>
internal sealed record NativeRequirement(NativeLibraryInfo Library, string Origin);

/// <summary>
/// The selected final artifact and native-library input inventory.
/// This transitional input plan is also used by the strict link
/// verifier; it does not certify the legacy executable preparation.
/// Native system-library availability remains a linker responsibility.
/// </summary>
internal sealed class PreparedLinkInputs
{
	private readonly Action _validateRevision;
	private readonly Action<IEnumerable<PackageImplementationInput>> _validateImplementations;
	private readonly ImmutableArray<ResolvedPackageArtifacts> _artifacts;
	private readonly ImmutableArray<ImmutableArray<NativeLibraryInfo>> _artifactLibraries;
	private readonly ImmutableArray<NativeLibraryInfo> _applicationLibraries;
	private readonly ImmutableArray<string> _bitcodePaths;

	/// <summary>
	/// Captures the selected artifacts, bindings, and validation callbacks for later strict rechecks.
	/// </summary>
	private PreparedLinkInputs(TargetContext target, ImmutableArray<NativeLibraryInfo> applicationLibraries,
		ImmutableArray<ResolvedPackageArtifacts> artifacts, ImmutableArray<NativeLinkInput> nativeBindings,
		ImmutableArray<string> bitcodePaths, Action validateRevision, Action<IEnumerable<PackageImplementationInput>> validateImplementations)
	{
		Target = target;
		_applicationLibraries = applicationLibraries;
		_artifacts = artifacts;
		_artifactLibraries = artifacts
			.Select(artifact => artifact.NativeLibraries.ToImmutableArray())
			.ToImmutableArray();
		NativeBindings = nativeBindings;
		_bitcodePaths = bitcodePaths;
		_validateRevision = validateRevision;
		_validateImplementations = validateImplementations;
	}

	/// <summary>
	/// The verified target context used to resolve link inputs.
	/// </summary>
	internal TargetContext Target { get; }

	/// <summary>
	/// The native link bindings selected for the final link.
	/// </summary>
	internal ImmutableArray<NativeLinkInput> NativeBindings { get; }

	/// <summary>
	/// Resolve native requirements from the verified module's published
	/// inventory rather than from a transitional semantic preparation.
	/// </summary>
	internal static IReadOnlyList<NativeRequirement> CollectRequirements(VerifiedModule module,
		IReadOnlyList<ResolvedPackageArtifacts> artifacts)
	{
		module.ValidateForLink();

		return CollectRequirements(module.NativeLibraries, artifacts);
	}

	/// <summary>
	/// Collects deduplicated native requirements from selected packages and the application inventory.
	/// </summary>
	private static IReadOnlyList<NativeRequirement> CollectRequirements(ImmutableArray<NativeLibraryInfo> applicationLibraries,
		IReadOnlyList<ResolvedPackageArtifacts> artifacts)
	{
		var packageIds = artifacts.Select(artifact => artifact.PackageId).ToHashSet(StringComparer.OrdinalIgnoreCase);

		return artifacts
			.SelectMany(artifact => artifact.NativeLibraries.Select(library => new NativeRequirement(library, artifact.PackageId)))
			.Concat(applicationLibraries.Select(library => new NativeRequirement(library, NativeLinkInput.ApplicationOrigin)))
			.Where(requirement => !packageIds.Contains(requirement.Library.LibraryName))
			.GroupBy(requirement => requirement.Library.LibraryName, StringComparer.Ordinal)
			.Select(group => group.First())
			.ToArray();
	}

	/// <summary>
	/// The strict linker consumes only the verified module's published
	/// target and input validation contract.
	/// </summary>
	internal static PreparedLinkInputs Create(VerifiedModule module,
		IEnumerable<ResolvedPackageArtifacts> artifacts, IEnumerable<NativeLinkInput> nativeBindings)
	{
		return CreateCore(
			module.Target,
			module.NativeLibraries,
			artifacts,
			nativeBindings,
			module.ValidateForLink,
			module.ValidatePackageImplementations);
	}

	/// <summary>
	/// Validates the revision, frozen artifacts, and native bindings before creating the input plan.
	/// </summary>
	private static PreparedLinkInputs CreateCore(TargetContext target, ImmutableArray<NativeLibraryInfo> applicationLibraries,
		IEnumerable<ResolvedPackageArtifacts> artifacts, IEnumerable<NativeLinkInput> nativeBindings,
		Action validateRevision, Action<IEnumerable<PackageImplementationInput>> validateImplementations)
	{
		validateRevision();
		var selected = artifacts.ToImmutableArray();
		var bindings = nativeBindings.ToImmutableArray();
		ValidateArtifacts(validateImplementations, selected);
		ValidateNativeBindings(applicationLibraries, selected, bindings);
		var paths = selected
			.Select(artifact => artifact.GetVerifiedBitcodePath())
			.OfType<string>()
			.ToImmutableArray();

		return new PreparedLinkInputs(
			target,
			applicationLibraries,
			selected,
			bindings,
			paths,
			validateRevision,
			validateImplementations);
	}

	/// <summary>
	/// Verify the same archive-issued metadata and implementation identity
	/// that entered binding; a matching bitcode digest alone is insufficient.
	/// </summary>
	private static void ValidateArtifacts(Action<IEnumerable<PackageImplementationInput>> validateImplementations, ImmutableArray<ResolvedPackageArtifacts> artifacts)
	{
		var implementations = new List<PackageImplementationInput>();

		foreach (var artifact in artifacts)
		{
			if (artifact.GetImplementationInput() is not { } input)
				continue;

			artifact.ValidateArchiveInterface(input);
			implementations.Add(input);
		}

		validateImplementations(implementations);
	}

	/// <summary>
	/// Checks that every native binding matches one required library and selects exactly one input form.
	/// </summary>
	private static void ValidateNativeBindings(ImmutableArray<NativeLibraryInfo> applicationLibraries, ImmutableArray<ResolvedPackageArtifacts> selected,
		ImmutableArray<NativeLinkInput> bindings)
	{
		var expected = CollectRequirements(applicationLibraries, selected)
			.ToDictionary(requirement => requirement.Library.LibraryName, StringComparer.Ordinal);
		var bindingMismatchMessage = "Native link binding differs from the selected library requirements.";

		foreach (var binding in bindings)
		{
			if (!expected.Remove(binding.LibraryName, out var requirement))
				throw new InvalidOperationException(bindingMismatchMessage);

			if (binding.Origin != requirement.Origin)
				throw new InvalidOperationException(bindingMismatchMessage);

			var hasFullPath = !string.IsNullOrWhiteSpace(binding.FullPath);
			var hasSystemName = !string.IsNullOrWhiteSpace(binding.SystemName);
			if (hasFullPath == hasSystemName)
				throw new InvalidOperationException(bindingMismatchMessage);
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
		_validateRevision();
		ValidateArtifacts(_validateImplementations, _artifacts);

		for (var index = 0; index < _artifacts.Length; index++)
		{
			if (!Enumerable.SequenceEqual<NativeLibraryInfo>(
				_artifactLibraries[index],
				_artifacts[index].NativeLibraries))
			{
				throw new InvalidOperationException("Final link package native requirements differ from the captured selection.");
			}
		}

		ValidateNativeBindings(_applicationLibraries, _artifacts, NativeBindings);
		var actual = _artifacts
			.Select(artifact => artifact.GetVerifiedBitcodePath())
			.OfType<string>()
			.ToArray();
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
	private readonly FinalRuntimeInputs _runtimeInputs;
	private readonly RuntimePlanResolution _runtimePlan;
	private readonly ImmutableArray<EffectDependencyRecord> _effectDependencies;
	private readonly ImmutableArray<EffectRuntimeProviderExpectation> _runtimeProviders;

	/// <summary>
	/// Captures the verified module, prepared inputs, and frozen runtime contract snapshot.
	/// </summary>
	private VerifiedLinkPlan(VerifiedModule module, PreparedLinkInputs inputs, ImmutableArray<PackageArtifactAuthorization> authorizations,
		ImmutableDictionary<string, string> sdkRequirements, FinalRuntimeInputs runtimeInputs, RuntimePlanResolution runtimePlan,
		ImmutableArray<EffectDependencyRecord> effectDependencies, ImmutableArray<EffectRuntimeProviderExpectation> runtimeProviders)
	{
		_module = module;
		_inputs = inputs;
		_authorizations = authorizations;
		_sdkRequirements = sdkRequirements;
		_runtimeInputs = runtimeInputs;
		_runtimePlan = runtimePlan;
		_effectDependencies = effectDependencies;
		_runtimeProviders = runtimeProviders;
	}

	/// <summary>
	/// The verified target context associated with the prepared inputs.
	/// </summary>
	internal TargetContext Target
	{
		get => _inputs.Target;
	}

	/// <summary>
	/// The native link bindings selected for the final link.
	/// </summary>
	internal ImmutableArray<NativeLinkInput> NativeBindings
	{
		get => _inputs.NativeBindings;
	}

	/// <summary>
	/// The final runtime inputs captured by this link plan.
	/// </summary>
	internal FinalRuntimeInputs RuntimeInputs
	{
		get => _runtimeInputs;
	}

	/// <summary>
	/// The resolved runtime plan associated with the captured runtime inputs.
	/// </summary>
	internal RuntimePlanResolution RuntimePlan
	{
		get => _runtimePlan;
	}

	/// <summary>
	/// The combined revision identity of the runtime inputs and runtime plan.
	/// </summary>
	internal string RuntimeInputRevision => $"{_runtimeInputs.Revision}|{_runtimePlan.Revision}";

	/// <summary>
	/// A final link cannot be authorized by a transitional preparation
	/// alone. The selected inputs must belong to the exact verified module.
	/// </summary>
	internal static VerifiedLinkPlan Create(VerifiedModule module, IEnumerable<ResolvedPackageArtifacts> artifacts,
		IEnumerable<NativeLinkInput> nativeBindings)
	{
		ArgumentNullException.ThrowIfNull(module);

		var incompleteTargetFactsMessage = "Verified module has incomplete target facts for final runtime validation.";

		if (!RuntimeTargetFacts.TryCreate(module.Target, module.Target.PointerBytes is 4 or 8, out var targetFacts))
			throw new InvalidOperationException(incompleteTargetFactsMessage);

		var hosted = new FinalRuntimeInputs(
			RuntimeArtifactKind.Executable,
			RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Absent,
			PanicSelection.Absent,
			targetFacts);

		return Create(module, artifacts, nativeBindings, hosted);
	}

	/// <summary>
	/// Creates the final link plan with explicit final runtime inputs. Runtime
	/// requirements, allocator/panic selections and implementation-bound effect
	/// assumptions are resolved without mutating verified module proofs.
	/// </summary>
	internal static VerifiedLinkPlan Create(VerifiedModule module, IEnumerable<ResolvedPackageArtifacts> artifacts,
		IEnumerable<NativeLinkInput> nativeBindings, FinalRuntimeInputs runtimeInputs,
		bool deferFinalProviderResolution = false)
	{
		ArgumentNullException.ThrowIfNull(module);
		ArgumentNullException.ThrowIfNull(runtimeInputs);
		module.ValidateForLink();
		var selected = artifacts.ToImmutableArray();
		var inputs = PreparedLinkInputs.Create(module, selected, nativeBindings);
		var missingAuthorizationMessage = "Final link artifact has no archive authorization.";
		var authorizations = selected
			.Where(artifact => artifact.GetImplementationInput() is not null)
			.Select(artifact => artifact.Authorization ?? throw new InvalidOperationException(missingAuthorizationMessage))
			.ToImmutableArray();
		module.ValidatePackageAuthorizations(authorizations);
		var requirements = CaptureSdkRequirements(authorizations);
		var effectDependencies = selected
			.Select(artifact => artifact.GetImplementationInput())
			.OfType<PackageImplementationInput>()
			.Select(ToDependencyRecord)
			.ToImmutableArray();
		var runtimeRequirements = CaptureRuntimeRequirements(module, authorizations);
		RuntimePlanResolution runtimePlan;
		ImmutableArray<EffectRuntimeProviderExpectation> runtimeProviders;

		if (deferFinalProviderResolution)
		{
			runtimePlan = RuntimePlanResolver.ValidateConfiguration(runtimeRequirements, runtimeInputs);
			runtimePlan.RequireValid();
			runtimeProviders = [];
		}
		else
		{
			runtimePlan = RuntimePlanResolver.Resolve(runtimeRequirements, runtimeInputs);
			runtimePlan.RequireValid();
			runtimeProviders = CaptureRuntimeProviderExpectations(runtimePlan, runtimeInputs);
		}

		var reconciliation = module.ValidateLinkGuarantees(effectDependencies, runtimeProviders);
		reconciliation.RequireValid();
		var result = new VerifiedLinkPlan(
			module,
			inputs,
			authorizations,
			requirements,
			runtimeInputs,
			runtimePlan,
			effectDependencies,
			runtimeProviders);
		result.ValidateSdkClosure();

		return result;
	}

	/// <summary>
	/// Rejects a changed provider or selection against the captured final
	/// runtime inputs. No old adapter or guarantee receipt is reused.
	/// </summary>
	internal void ValidateRuntimeInputs(FinalRuntimeInputs runtimeInputs)
	{
		ArgumentNullException.ThrowIfNull(runtimeInputs);
		var revisionChangedMessage = "Final runtime provider binding differs from the captured link plan: runtime inputs revision changed.";

		if (!string.Equals(_runtimeInputs.Revision, runtimeInputs.Revision, StringComparison.Ordinal))
			throw new InvalidOperationException(revisionChangedMessage);

		var runtimeRequirements = CaptureRuntimeRequirements(_module, _authorizations);
		var candidate = RuntimePlanResolver.Resolve(runtimeRequirements, runtimeInputs);
		candidate.RequireValid();
		var bindingChangedMessage = "Final runtime provider binding differs from the captured link plan.";

		if (!string.Equals(_runtimePlan.Revision, candidate.Revision, StringComparison.Ordinal))
			throw new InvalidOperationException(bindingChangedMessage);

		if (!BindingsEquivalent(_runtimePlan.Bindings, candidate.Bindings))
			throw new InvalidOperationException(bindingChangedMessage);

		if (!AdaptersEquivalent(_runtimePlan.Adapters, candidate.Adapters))
			throw new InvalidOperationException(bindingChangedMessage);
	}

	/// <summary>
	/// Collects the module and package runtime requirements captured by this plan.
	/// </summary>
	private static ImmutableArray<RuntimeRequirement> CaptureRuntimeRequirements(VerifiedModule module, ImmutableArray<PackageArtifactAuthorization> authorizations)
	{
		var builder = ImmutableArray.CreateBuilder<RuntimeRequirement>();
		builder.AddRange(module.RuntimeRequirements);

		foreach (var authorization in authorizations)
		{
			if (authorization.RuntimeRequirements is { } requirements)
			{
				builder.AddRange(requirements);
			}
		}

		return builder.ToImmutable();
	}

	/// <summary>
	/// Maps package implementation inputs to their link-time effect dependency records.
	/// </summary>
	private static ImmutableArray<EffectDependencyRecord> MapDependencies(IEnumerable<PackageImplementationInput> implementations)
	{
		return implementations
			.Select(ToDependencyRecord)
			.ToImmutableArray();
	}

	/// <summary>
	/// Builds the effect dependency identity record for one package implementation.
	/// </summary>
	private static EffectDependencyRecord ToDependencyRecord(PackageImplementationInput implementation)
	{
		return new EffectDependencyRecord(
			implementation.PackageId,
			implementation.Version,
			implementation.ArchiveFingerprint,
			implementation.BitcodeFingerprint,
			implementation.TargetTriple,
			implementation.PointerBytes,
			implementation.Version + ":" + implementation.BitcodeFingerprint,
			EffectTrustEvidence.CurrentSchemaRevision);
	}

	/// <summary>
	/// Captures the resolved provider expectations for every runtime binding in the plan.
	/// </summary>
	private static ImmutableArray<EffectRuntimeProviderExpectation> CaptureRuntimeProviderExpectations(RuntimePlanResolution plan,
		FinalRuntimeInputs runtimeInputs)
	{
		var revision = $"{runtimeInputs.Revision}|{plan.Revision}";

		return plan.Bindings
			.Select(CreateExpectation)
			.ToImmutableArray();

		// <summary>
		// Builds the resolved provider expectation for one runtime binding.
		// </summary>
		EffectRuntimeProviderExpectation CreateExpectation(RuntimeProviderBinding binding)
		{
			var adapterPlan = plan.Adapters.FirstOrDefault(candidate => candidate.Family == binding.Family);
			var adapter = adapterPlan?.AdapterIdentity;
			var providerPlan = $"{binding.Family}:{binding.Provider.ProviderIdentity}:{binding.Provider.SymbolIdentity}:{binding.Provider.AbiKey}:{binding.Provider.ContractRevision}:{adapter}";

			return new EffectRuntimeProviderExpectation(
				binding.Family.ToString(),
				binding.Provider.ProviderIdentity,
				binding.Provider.SymbolIdentity,
				binding.Provider.AbiKey,
				binding.Provider.ContractRevision)
			{
				AdapterIdentity = adapter,
				ProviderPlanIdentity = providerPlan,
				RuntimeInputRevision = revision
			};
		}
	}

	/// <summary>
	/// Checks that two runtime provider binding lists have identical families, traps, and providers.
	/// </summary>
	private static bool BindingsEquivalent(ImmutableArray<RuntimeProviderBinding> left, ImmutableArray<RuntimeProviderBinding> right)
	{
		if (left.Length != right.Length)
			return false;

		for (var index = 0; index < left.Length; index++)
		{
			var leftBinding = left[index];
			var rightBinding = right[index];
			if (leftBinding.Family != rightBinding.Family)
				return false;

			if (leftBinding.IsDefault != rightBinding.IsDefault)
				return false;

			if (leftBinding.IsTargetTrap != rightBinding.IsTargetTrap)
				return false;

			if (leftBinding.Provider != rightBinding.Provider)
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks that two runtime adapter plans are sequence-equal.
	/// </summary>
	private static bool AdaptersEquivalent(ImmutableArray<RuntimeAdapterPlan> left, ImmutableArray<RuntimeAdapterPlan> right)
	{
		return left.SequenceEqual(right);
	}

	/// <summary>
	/// Resolve producer SDK requirements against actual local providers.
	/// Legacy artifacts without an inventory retain only their existing
	/// conservative external-interface contract, not SDK proof authority.
	/// </summary>
	private void ValidateSdkClosure()
	{
		var unresolvedSdkMessage = "Final executable has unresolved deferred SDK requirements.";

		if (_module.DeferredSdkContracts.Count != 0)
			throw new InvalidOperationException(unresolvedSdkMessage);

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
					var conflictingSdkMessage = $"Selected packages have conflicting SDK requirements for '{key}'.";

					if (!string.Equals(previous, contract, StringComparison.Ordinal))
						throw new InvalidOperationException(conflictingSdkMessage);

					continue;
				}

				retained.Add(key, contract);
			}
		}

		return retained.ToImmutable();
	}

	/// <summary>
	/// Revalidates the module contracts and returns the verified bitcode paths for the final link.
	/// </summary>
	internal string[] GetVerifiedBitcodePaths()
	{
		_module.ValidateForLink();
		_module.ValidatePackageAuthorizations(_authorizations);
		_module.ValidateLinkGuarantees(_effectDependencies, _runtimeProviders).RequireValid();
		ValidateRuntimeInputs(_runtimeInputs);
		var paths = _inputs.GetVerifiedBitcodePaths();
		ValidateSdkClosure();

		return paths;
	}
}
