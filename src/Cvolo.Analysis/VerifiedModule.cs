using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis;

/// <summary>
/// Opaque executable capability for an exact managed preparation.
/// During migration only modules whose complete represented demand and
/// physical operation inventory are admitted can obtain this product.
/// Imported artifacts and external dispatch boundaries are not treated
/// as verified local bodies. The issued capability owns frozen proof,
/// boundary, physical contract and revision facts; no live preparation
/// or binding context crosses its consumption boundary.
/// </summary>
public sealed class VerifiedModule
{
	private readonly MirScalarModulePlan _plan;
	private readonly VerifiedPackageInputs _packageInputs;
	private readonly VerifiedPublicationContracts _publication;
	private readonly ImmutableDictionary<string, string> _sdkProviders;
	private readonly ImmutableArray<PreparedGlobalStorage> _globals;
	private readonly ImmutableArray<FrozenCallableRevision> _callables;
	private readonly ImmutableHashSet<string>? _definedGlobalNames;
	private readonly ImmutableArray<EffectGuaranteeAssumption> _effectAssumptions;
	private readonly ImmutableArray<RuntimeRequirement> _runtimeRequirements;

	private VerifiedModule(MirScalarModulePlan plan, PreparedPhysicalContracts physicalContracts,
		PreparedEmissionDemand demand, VerifiedModuleBoundaries boundaries,
		ImmutableDictionary<string, string> sdkProviders, bool checkedFfiBounds,
		ImmutableDictionary<MirBody, ImmutableArray<int>> checkedEntries,
		VerifiedPackageInputs packageInputs, VerifiedPublicationContracts publication,
		ImmutableArray<NativeLibraryInfo> nativeLibraries, ImmutableArray<PreparedGlobalStorage> globals,
		ImmutableArray<FrozenCallableRevision> callables, ImmutableHashSet<string>? definedGlobalNames,
		ImmutableArray<EffectGuaranteeAssumption> effectAssumptions, ImmutableArray<RuntimeRequirement> runtimeRequirements)
	{
		_plan = plan;
		Boundaries = boundaries;
		PhysicalContracts = physicalContracts;
		Demand = demand;
		_sdkProviders = sdkProviders;
		CheckedFfiBounds = checkedFfiBounds;
		CheckedFfiEntries = checkedEntries;
		_packageInputs = packageInputs;
		_publication = publication;
		NativeLibraries = nativeLibraries;
		_globals = globals;
		_callables = callables;
		_definedGlobalNames = definedGlobalNames;
		_effectAssumptions = effectAssumptions;
		_runtimeRequirements = runtimeRequirements;
	}

	internal VerifiedModuleBoundaries Boundaries { get; }

	/// <summary>
	/// Published physical receipts and declaration schedule. Native consumers
	/// do not receive the transitional preparation or its semantic services.
	/// </summary>
	internal PreparedPhysicalContracts PhysicalContracts { get; }
	internal PreparedEmissionDemand Demand { get; }

	public TargetContext Target => PhysicalContracts.Target;

	/// <summary>
	/// Exact native entry policy and zero-based physical parameter slots.
	/// These checks preserve the existing fail-stop behavior; they confer
	/// no additional lifetime, extent or alias guarantees on MIR proofs.
	/// </summary>
	internal bool CheckedFfiBounds { get; }
	internal ImmutableDictionary<MirBody, ImmutableArray<int>> CheckedFfiEntries { get; }

	/// <summary>
	/// Archive publication retains the actual compiled dependency identities
	/// and the local compiler-owned runtime requirements of this module.
	/// Imported runtime requirements are checked separately at final link.
	/// </summary>
	internal ImmutableArray<PackageImplementationInput> PackageDependencies => _packageInputs.Implementations;
	internal ImmutableArray<NativeLibraryInfo> NativeLibraries { get; }
	internal bool RequiresHostedRuntime => !Boundaries.Runtime.IsEmpty || Boundaries.Console is not null;

	/// <summary>
	/// Implementation-specific guarantee assumptions recorded by verified
	/// bodies. Final link reconciles these against actual bindings and rejects
	/// or revalidates rather than retaining stale proofs.
	/// </summary>
	internal ImmutableArray<EffectGuaranteeAssumption> EffectAssumptions => _effectAssumptions;

	/// <summary>
	/// Retained versioned runtime hook requirements. Producers record these
	/// demands without selecting an application provider.
	/// </summary>
	internal ImmutableArray<RuntimeRequirement> RuntimeRequirements => _runtimeRequirements;

	/// <summary>
	/// Reconciles recorded guarantee assumptions with actual final-link
	/// dependency bindings and runtime providers.
	/// </summary>
	internal EffectLinkReconciliation ValidateLinkGuarantees(IEnumerable<EffectDependencyRecord> actualDependencies,
		IEnumerable<EffectRuntimeProviderExpectation>? actualRuntimeProviders = null)
	{
		return EffectLinkReconciler.Reconcile(_effectAssumptions, actualDependencies, actualRuntimeProviders ?? []);
	}

	/// <summary>
	/// Resolves retained runtime requirements against final inputs without
	/// changing any verified source facts.
	/// </summary>
	internal RuntimePlanResolution ValidateRuntimeRequirements(FinalRuntimeInputs inputs)
	{
		return RuntimePlanResolver.Resolve(_runtimeRequirements, inputs);
	}

	/// <summary>
	/// Resolves retained runtime requirements for a freestanding final artifact.
	/// A missing required default provider is a configuration error, not an
	/// allocation fallback.
	/// </summary>
	internal RuntimePlanResolution ValidateFreestandingRuntime(FinalRuntimeInputs inputs)
	{
		ArgumentNullException.ThrowIfNull(inputs);
		if (inputs.Environment != RuntimeEnvironmentKind.Freestanding)
			throw new InvalidOperationException("Freestanding runtime validation requires freestanding final inputs.");

		return ValidateRuntimeRequirements(inputs);
	}

	/// <summary>
	/// Retains the exact package implementation selection for final link validation.
	/// The linker adapter must additionally validate the bytes it consumes.
	/// </summary>
	public void ValidatePackageImplementations(IEnumerable<PackageImplementationInput> implementations)
	{
		_packageInputs.ValidateImplementations(implementations);
	}

	/// <summary>
	/// The linker must retain the exact archive-issued authorizations.
	/// The transitional source preparation never crosses this boundary.
	/// </summary>
	internal void ValidatePackageAuthorizations(IEnumerable<PackageArtifactAuthorization> authorizations)
	{
		_packageInputs.ValidateAuthorizations(authorizations);
	}

	/// <summary>
	/// Package publication consumes the same concrete local transport
	/// that will be realized by LLVM. A public source declaration alone,
	/// an imported callable or an equal signature is not sufficient.
	/// The caller must validate the module revision before publication.
	/// </summary>
	internal bool TryGetPublicationAbi(FunctionSymbol declaration, out AbiSignaturePlan abi)
	{
		return _publication.TryGetAbi(declaration, out abi);
	}

	/// <summary>
	/// Exposes declaration-bound metadata from the same preparation as
	/// the verified executable. Generic declarations need not have an
	/// executable body to publish their canonical ordinary defaults.
	/// </summary>
	internal bool TryGetPublicationDefaultArgument(FunctionSymbol declaration, int index, out BoundDefaultArgument? argument)
	{
		return _publication.TryGetDefaultArgument(declaration, index, out argument);
	}

	internal bool TryGetPublicationDefaultability(TypeSymbol type, out (DefaultabilityState State, string? Reason) fact)
	{
		return _publication.TryGetDefaultability(type, out fact);
	}

	/// <summary>
	/// Returns the deterministic content revision of the exact verified body
	/// that publishes this callable's implementation identity. A matching
	/// signature or declaration alone is not enough to mint effect metadata.
	/// </summary>
	internal bool TryGetPublicationBodyRevision(FunctionSymbol declaration, out string revision)
	{
		revision = string.Empty;
		if (!_publication.TryGetIdentity(declaration, out var identity)
			|| !_plan.ByCallable.TryGetValue(identity, out var body))
			return false;

		revision = "mir-body:" + MirDump.ComputeGraphDigest(body.Graph);
		return true;
	}

	/// <summary>
	/// Final managed admission for the currently supported closed domain.
	/// The existing strict producer receipts, not newly lowered or copied
	/// graphs, establish the identity of each executable member.
	/// </summary>
	internal static VerifiedModule Verify(PreparedExecutableCompilation preparation, bool checkedFfiBounds, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(preparation);
		cancellationToken.ThrowIfCancellationRequested();
		preparation.ValidateForEmission();

		if (!preparation.Target.IsLayoutSupported || preparation.HasUnauthorizedExternalUnits || preparation.HasDeferredLocalDefinitions)
			throw new InvalidOperationException("Executable verification requires a supported target and validated import boundaries.");

		if (preparation.Coverage.Gaps.Any(gap => !MirScalarModulePlan.IsContractCheckedBoundary(gap)))
			throw new InvalidOperationException($"Executable verification has unresolved or contract-incomplete module obligations: {string.Join(", ", preparation.Coverage.Gaps.Select(gap => $"{gap.Kind}:{gap.Definition?.EmissionName}:{gap.Target}:{gap.Dependency?.Kind}:{gap.Dependency?.Resolution}:{gap.Dependency?.Body?.Signature.Callable}:{gap.Owner?.Signature.Callable}").Distinct())}.");

		if (!ReferenceEquals(preparation.PhysicalContracts.Target, preparation.Target) || preparation.PhysicalContracts.HasUnavailableContracts
			|| preparation.PhysicalContracts.HasUnavailableDeclarationContracts || preparation.PhysicalContracts.HasUnavailableRuntimeContracts)
			throw new InvalidOperationException($"Executable verification has unavailable physical contracts (body={preparation.PhysicalContracts.HasUnavailableContracts}, declarations={preparation.PhysicalContracts.HasUnavailableDeclarationContracts}, runtime={preparation.PhysicalContracts.HasUnavailableRuntimeContracts}): {preparation.PhysicalContracts.DescribeUnavailableContracts()}.");

		if (preparation.VerifiedDemand.Globals.Any(global => !global.DefinesStorage && !global.SupportsForeignTransport && !SdkInterfaceReceipt.TryCaptureStorage(preparation, global, true, out _) && !global.SupportsImportedPackageStorage(preparation)))
			throw new InvalidOperationException("Executable verification cannot yet authorize external storage.");

		var proofs = preparation.Coverage.Proofs.ToImmutableDictionary(proof => proof.Graph,
			(IEqualityComparer<MirBody>)ReferenceEqualityComparer.Instance);
		if (proofs.Count != preparation.Dependencies.Nodes.Length)
			throw new InvalidOperationException("Executable verification has an incomplete proof inventory.");

		foreach (var node in preparation.Dependencies.Nodes)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!proofs.TryGetValue(node.Graph, out var proof) || !ReferenceEquals(proof.Target, preparation.Target) || !proof.MatchesGraph())
				throw new InvalidOperationException("Executable verification requires the exact final graph and target receipt.");

		}

		foreach (var global in preparation.VerifiedDemand.Globals)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (global.SupportsForeignTransport || SdkInterfaceReceipt.TryCaptureStorage(preparation, global, true, out _)
				|| global.SupportsImportedPackageStorage(preparation))
				continue;

			if (global.BoundInitializer is not { } initializer || initializer.Storage != global.Storage
				|| !initializer.MatchesStorage(global.Type, preparation.Target.PointerBytes * 8))
				throw new InvalidOperationException("Executable verification requires the exact static initializer contract.");
		}

		var plan = MirScalarModulePlan.Create(preparation);
		if (plan.Bodies.Length != proofs.Count || plan.Bodies.Any(body => !proofs.ContainsKey(body.Graph)
			|| !ReferenceEquals(body.Abi.Target, preparation.Target) || !body.Control.MatchesGraph(body.Graph)))
			throw new InvalidOperationException("Executable verification transport differs from the proof inventory.");

		// Stronger-than-baseline evidence must still identify the local
		// implementation subjects selected by this executable module.
		// A deferred or imported body cannot be substituted by ABI alone.
		var definitions = plan.ByCallable.ToDictionary(pair => pair.Key, pair => pair.Value.Graph);
		var effectDemand = preparation.Dependencies.Nodes.SelectMany(node => node.Dependencies)
			.Where(edge => edge.Kind != PreparedDependencyKind.GlobalStorage).Select(edge => edge.Target)
			.Concat(definitions.Keys).Distinct().ToArray();
		foreach (var effects in proofs.Values.Select(proof => proof.Effects).OfType<MirCallEffects>().Distinct())
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!effects.MatchesImplementationClosure(effectDemand, definitions))
				throw new InvalidOperationException("Executable verification has effect evidence for a different implementation closure.");
		}

		var packageInputs = preparation.CaptureVerifiedPackageInputs();
		var boundaries = VerifiedModuleBoundaries.Verify(preparation, plan, cancellationToken);
		var sdkProviders = CaptureSdkProviders(preparation, boundaries, cancellationToken);
		var checkedEntries = CaptureCheckedFfiEntries(boundaries, checkedFfiBounds, cancellationToken);
		var publication = preparation.CaptureVerifiedPublication(boundaries);
		var effectAssumptions = CaptureEffectAssumptions(plan, packageInputs);

		var globals = preparation.Globals;
		var callables = preparation.Context.DeclaredFunctionSymbols.Values
			.Distinct<FunctionSymbol>(ReferenceEqualityComparer.Instance)
			.Select(symbol => new FrozenCallableRevision(symbol, symbol.ReturnType,
				symbol.Parameters.Select(parameter => (parameter, parameter.Type)).ToImmutableArray()))
			.ToImmutableArray();
		var definedGlobalNames = preparation.DefinedGlobalNames;

		// Guard the transitional live inputs again before publication.
		preparation.ValidateForEmission();
		cancellationToken.ThrowIfCancellationRequested();
		BodyGraphBoundary.PublishVerifiedBodies(preparation, plan, proofs.Values);
		var module = new VerifiedModule(plan, preparation.PhysicalContracts, preparation.VerifiedDemand, boundaries,
			sdkProviders, checkedFfiBounds, checkedEntries, packageInputs, publication, preparation.NativeLibraries,
			globals, callables, definedGlobalNames, effectAssumptions, []);
		var runtimeRequirements = RuntimeRequirementCollector.Collect(module);
		return new VerifiedModule(plan, preparation.PhysicalContracts, preparation.VerifiedDemand, boundaries,
			sdkProviders, checkedFfiBounds, checkedEntries, packageInputs, publication, preparation.NativeLibraries,
			globals, callables, definedGlobalNames, effectAssumptions, runtimeRequirements);
	}

	/// <summary>
	/// Captures per-body implementation-specific guarantee assumptions with
	/// exact package dependency bindings. Unrelated later dependency changes
	/// are filtered per assumption by the final-link reconciler.
	/// </summary>
	private static ImmutableArray<EffectGuaranteeAssumption> CaptureEffectAssumptions(MirScalarModulePlan plan,
		VerifiedPackageInputs packageInputs)
	{
		var dependencies = packageInputs.Implementations
			.Select(implementation => new EffectDependencyRecord(implementation.PackageId, implementation.Version,
				implementation.ArchiveFingerprint, implementation.BitcodeFingerprint, implementation.TargetTriple,
				implementation.PointerBytes, implementation.Version + ":" + implementation.BitcodeFingerprint,
				EffectTrustEvidence.CurrentSchemaRevision))
			.ToImmutableArray();
		var builder = ImmutableArray.CreateBuilder<EffectGuaranteeAssumption>();
		foreach (var body in plan.Bodies)
		{
			if (body.EffectRevision is not { } receipt || body.Effects is null)
				continue;

			var digest = receipt.FinalFacts?.ClosureDigest ?? receipt.Binding.FactDigest;
			var edges = dependencies.Select(dependency => new EffectDependencyEdge($"{body.Name}:{digest}",
				dependency.SubjectKey, dependency.ClosureKey, "transitive-effects")).ToImmutableArray();
			builder.Add(new EffectGuaranteeAssumption($"{body.Name}:{digest}",
				body.Graph.Signature.Callable.ToDebugString(), edges, dependencies, []));
		}

		return builder.ToImmutable();
	}

	/// <summary>
	/// Select the same exported pointer parameters as the existing policy,
	/// using the exact verified body and ABI rather than source lookup.
	/// Hidden sret storage is not a user argument and is never selected.
	/// </summary>
	private static ImmutableDictionary<MirBody, ImmutableArray<int>> CaptureCheckedFfiEntries(VerifiedModuleBoundaries boundaries,
		bool enabled, CancellationToken cancellationToken)
	{
		var result = ImmutableDictionary.CreateBuilder<MirBody, ImmutableArray<int>>(ReferenceEqualityComparer.Instance);
		if (!enabled)
			return result.ToImmutable();

		foreach (var local in boundaries.LocalDefinitions.Values)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!local.Policy.Exported)
				continue;

			var abi = local.Body.Abi;
			if (abi.Kind != AbiSignatureKind.Native || abi.HasHiddenContext || local.Body.Graph.NativeExport is null)
				throw new InvalidOperationException("Checked FFI entry has no verified native export contract.");

			var slots = ImmutableArray.CreateBuilder<int>();
			for (var index = 0; index < abi.Parameters.Count; index++)
			{
				var parameter = abi.Parameters[index];
				if (parameter.SemanticType is not (PointerTypeSymbol or RawPointerTypeSymbol))
					continue;

				var slot = abi.GetParameterAttributeIndex(index) - 1;
				if (parameter.PassingMode != AbiPassingMode.Direct || parameter.OwnershipState is not null
					|| slot < 0 || slot >= abi.PhysicalParameterCount || abi.HasSRet && slot == 0)
					throw new InvalidOperationException("Checked FFI pointer has no exact direct parameter transport.");

				slots.Add(slot);
			}

			if (slots.Count > 0)
				result.Add(local.Body.Graph, slots.ToImmutable());
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// The current freestanding subset cannot acquire hidden hosted
	/// allocation or console providers. Explicit native interfaces remain
	/// separate from compiler-owned runtime demand. Future provider
	/// selection belongs to the versioned runtime contract.
	/// </summary>
	internal void ValidateFreestanding()
	{
		ValidateForLink();
		if (RequiresHostedRuntime)
			throw new InvalidOperationException("Verified freestanding emission requires an allocation-free and console-free compiler runtime contract.");

		_packageInputs.ValidateFreestanding();
	}

	/// <summary>
	/// Deferred SDK requirements carry only interface compatibility.
	/// They do not confer implementation-specific effects on a producer.
	/// </summary>
	internal IReadOnlyDictionary<string, string> DeferredSdkContracts => Boundaries.DeferredSdkContracts;

	/// <summary>
	/// A final application must supply each retained SDK interface from
	/// its actual verified, externally linked local definition.
	/// </summary>
	internal void ValidateSdkContracts(IReadOnlyDictionary<string, string> requirements)
	{
		ValidateForLink();
		foreach (var (key, contract) in requirements)
		{
			if (!_sdkProviders.TryGetValue(key, out var actual) || !string.Equals(contract, actual, StringComparison.Ordinal))
				throw new InvalidOperationException($"Final SDK implementation does not satisfy '{key}'.");
		}
	}

	/// <summary>
	/// Publish actual provider contracts with the module, before the
	/// linker receives it. Link validation cannot acquire new providers
	/// from later changes to the binding context.
	/// </summary>
	private static ImmutableDictionary<string, string> CaptureSdkProviders(PreparedExecutableCompilation preparation,
		VerifiedModuleBoundaries boundaries, CancellationToken cancellationToken)
	{
		var providers = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
		foreach (var local in boundaries.LocalDefinitions.Values)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (local.ExternalLinkage && SdkInterfaceReceipt.TryCaptureCallable(preparation, local.Declaration, local.Body.Abi, false, out var receipt))
				providers.Add(receipt.Key, receipt.Contract);
		}

		foreach (var global in preparation.VerifiedDemand.Globals)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (SdkInterfaceReceipt.TryCaptureStorage(preparation, global, false, out var receipt))
				providers.Add(receipt.Key, receipt.Contract);
		}

		return providers.ToImmutable();
	}

	/// <summary>
	/// Final-link validation consumes only frozen module facts. A changed
	/// callable transport or foreign storage revision is rejected without
	/// consulting the binder, while unrelated context mutation remains
	/// unable to invalidate the issued capability.
	/// </summary>
	internal void ValidateForLink()
	{
		if (!Target.IsLayoutSupported || PhysicalContracts.HasUnavailableContracts
			|| PhysicalContracts.HasUnavailableDeclarationContracts || PhysicalContracts.HasUnavailableRuntimeContracts)
			throw new InvalidOperationException("Verified module has unavailable physical contracts.");

		PhysicalContracts.ValidateFrozenRevisions();
		foreach (var global in _globals)
		{
			if (!global.MatchesCapturedCurrent())
				throw new InvalidOperationException("Verified module has a changed global storage revision.");
		}

		foreach (var callable in _callables)
		{
			if (!callable.MatchesCurrent())
				throw new InvalidOperationException("Verified module has a changed callable revision.");
		}
	}

	/// <summary>
	/// Rejects different target facts, definition demand or cancellation
	/// before the native consumer changes its module. Exact native target
	/// data is required at this boundary.
	/// </summary>
	internal void ValidateForEmission(string triple, int pointerBytes, string dataLayout,
		IReadOnlySet<string>? definedGlobalNames, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (!string.Equals(Target.Triple, triple, StringComparison.Ordinal)
			|| Target.PointerBytes != pointerBytes || string.IsNullOrEmpty(Target.DataLayout)
			|| !string.Equals(Target.DataLayout, dataLayout, StringComparison.Ordinal))
			throw new InvalidOperationException("Verified module target differs from the native consumer target.");

		if (_definedGlobalNames is null ? definedGlobalNames is not null
			: definedGlobalNames is null || !_definedGlobalNames.SetEquals(definedGlobalNames))
			throw new InvalidOperationException("Verified global definition demand differs from emission demand.");

		ValidateForLink();
		cancellationToken.ThrowIfCancellationRequested();
	}

	/// <summary>
	/// The exact immutable graph and transport schedule published by
	/// verification. Consumers must first validate the capability.
	/// </summary>
	internal MirScalarModulePlan Plan => _plan;

	/// <summary>
	/// Captured callable header and parameter types used to detect a later
	/// semantic revision without retaining the mutable preparation.
	/// </summary>
	private sealed record FrozenCallableRevision(FunctionSymbol Symbol, TypeSymbol ReturnType,
		ImmutableArray<(ParameterSymbol Parameter, TypeSymbol Type)> Parameters)
	{
		internal bool MatchesCurrent()
		{
			if (!ReferenceEquals(Symbol.ReturnType, ReturnType))
				return false;

			var current = Symbol.Parameters;
			if (current.Count != Parameters.Length)
				return false;

			for (var index = 0; index < current.Count; index++)
			{
				var (parameter, type) = Parameters[index];
				if (!ReferenceEquals(current[index], parameter) || !ReferenceEquals(current[index].Type, type))
					return false;
			}

			return true;
		}
	}
}
