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

	/// <summary>
	/// Captures the frozen verification products and link-boundary facts for
	/// one verified module.
	/// </summary>
	private VerifiedModule(
		MirScalarModulePlan plan,
		PreparedPhysicalContracts physicalContracts,
		PreparedEmissionDemand demand,
		VerifiedModuleBoundaries boundaries,
		ImmutableDictionary<string, string> sdkProviders,
		bool checkedFfiBounds,
		ImmutableDictionary<MirBody, ImmutableArray<int>> checkedEntries,
		VerifiedPackageInputs packageInputs,
		VerifiedPublicationContracts publication,
		ImmutableArray<NativeLibraryInfo> nativeLibraries,
		ImmutableArray<PreparedGlobalStorage> globals,
		ImmutableArray<FrozenCallableRevision> callables,
		ImmutableHashSet<string>? definedGlobalNames,
		ImmutableArray<EffectGuaranteeAssumption> effectAssumptions,
		ImmutableArray<RuntimeRequirement> runtimeRequirements)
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

	/// <summary>
	/// Verified boundary, packaging, and runtime facts fixed at publication.
	/// </summary>
	internal VerifiedModuleBoundaries Boundaries { get; }

	/// <summary>
	/// Published physical receipts and declaration schedule. Native consumers
	/// do not receive the transitional preparation or its semantic services.
	/// </summary>
	internal PreparedPhysicalContracts PhysicalContracts { get; }

	/// <summary>
	/// Verified executable demand selected for this module.
	/// </summary>
	internal PreparedEmissionDemand Demand { get; }

	/// <summary>
	/// Target context of the frozen physical contracts.
	/// </summary>
	public TargetContext Target
	{
		get => PhysicalContracts.Target;
	}

	/// <summary>
	/// Exact native entry policy and zero-based physical parameter slots.
	/// These checks preserve the existing fail-stop behavior; they confer
	/// no additional lifetime, extent or alias guarantees on MIR proofs.
	/// </summary>
	internal bool CheckedFfiBounds { get; }

	/// <summary>
	/// Verified checked FFI entry slots keyed by graph body.
	/// </summary>
	internal ImmutableDictionary<MirBody, ImmutableArray<int>> CheckedFfiEntries { get; }

	/// <summary>
	/// Archive publication retains the actual compiled dependency identities
	/// and the local compiler-owned runtime requirements of this module.
	/// Imported runtime requirements are checked separately at final link.
	/// </summary>
	internal ImmutableArray<PackageImplementationInput> PackageDependencies
	{
		get => _packageInputs.Implementations;
	}

	/// <summary>
	/// Native libraries referenced by the verified executable.
	/// </summary>
	internal ImmutableArray<NativeLibraryInfo> NativeLibraries { get; }

	/// <summary>
	/// Whether the module requires a hosted allocation or console runtime provider.
	/// </summary>
	internal bool RequiresHostedRuntime
	{
		get
		{
			if (!Boundaries.Runtime.IsEmpty)
				return true;

			return Boundaries.Console is not null;
		}
	}

	/// <summary>
	/// Implementation-specific guarantee assumptions recorded by verified
	/// bodies. Final link reconciles these against actual bindings and rejects
	/// or revalidates rather than retaining stale proofs.
	/// </summary>
	internal ImmutableArray<EffectGuaranteeAssumption> EffectAssumptions
	{
		get => _effectAssumptions;
	}

	/// <summary>
	/// Retained versioned runtime hook requirements. Producers record these
	/// demands without selecting an application provider.
	/// </summary>
	internal ImmutableArray<RuntimeRequirement> RuntimeRequirements
	{
		get => _runtimeRequirements;
	}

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

	/// <summary>
	/// Exposes declaration-bound defaultability facts from the same preparation
	/// as the verified executable.
	/// </summary>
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

		if (!_publication.TryGetIdentity(declaration, out var identity))
			return false;

		if (!_plan.ByCallable.TryGetValue(identity, out var body))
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

		if (HasInvalidImportBoundaries(preparation))
			throw new InvalidOperationException("Executable verification requires a supported target and validated import boundaries.");

		if (preparation.Coverage.Gaps.Any(gap => !MirScalarModulePlan.IsContractCheckedBoundary(gap)))
		{
			var unresolvedObligationDescriptions = preparation.Coverage.Gaps
				.Select(FormatGap)
				.Distinct();
			var message = $"Executable verification has unresolved or contract-incomplete module obligations: {string.Join(", ", unresolvedObligationDescriptions)}.";

			throw new InvalidOperationException(message);
		}

		if (HasInvalidPhysicalContracts(preparation))
		{
			var contracts = preparation.PhysicalContracts;
			var message = $"Executable verification has unavailable physical contracts (body={contracts.HasUnavailableContracts}, declarations={contracts.HasUnavailableDeclarationContracts}, runtime={contracts.HasUnavailableRuntimeContracts}): {contracts.DescribeUnavailableContracts()}.";

			throw new InvalidOperationException(message);
		}

		if (preparation.VerifiedDemand.Globals.Any(global => IsUnauthorizedExternalStorage(preparation, global)))
		{
			throw new InvalidOperationException("Executable verification cannot yet authorize external storage.");
		}

		var proofs = preparation.Coverage.Proofs.ToImmutableDictionary(
			proof => proof.Graph,
			(IEqualityComparer<MirBody>)ReferenceEqualityComparer.Instance);
		if (proofs.Count != preparation.Dependencies.Nodes.Length)
			throw new InvalidOperationException("Executable verification has an incomplete proof inventory.");

		foreach (var node in preparation.Dependencies.Nodes)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (!HasExactProofReceipt(proofs, preparation, node.Graph))
				throw new InvalidOperationException("Executable verification requires the exact final graph and target receipt.");
		}

		foreach (var global in preparation.VerifiedDemand.Globals)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (IsAuthorizedExternalGlobal(preparation, global))
				continue;

			if (!HasExactStaticInitializer(global, preparation))
				throw new InvalidOperationException("Executable verification requires the exact static initializer contract.");
		}

		var plan = MirScalarModulePlan.Create(preparation);
		if (HasInvalidPlanTransport(plan, proofs, preparation.Target))
			throw new InvalidOperationException("Executable verification transport differs from the proof inventory.");

		// Stronger-than-baseline evidence must still identify the local
		// implementation subjects selected by this executable module.
		// A deferred or imported body cannot be substituted by ABI alone.
		var definitions = plan.ByCallable.ToDictionary(pair => pair.Key, pair => pair.Value.Graph);
		var effectDemand = preparation.Dependencies.Nodes
			.SelectMany(node => node.Dependencies)
			.Where(edge => edge.Kind != PreparedDependencyKind.GlobalStorage)
			.Select(edge => edge.Target)
			.Concat(definitions.Keys)
			.Distinct()
			.ToArray();

		var callEffects = proofs.Values
			.Select(proof => proof.Effects)
			.OfType<MirCallEffects>()
			.Distinct();

		foreach (var effects in callEffects)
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
			.Select(CreateFrozenCallableRevision)
			.ToImmutableArray();
		var definedGlobalNames = preparation.DefinedGlobalNames;

		// Guard the transitional live inputs again before publication.
		preparation.ValidateForEmission();
		cancellationToken.ThrowIfCancellationRequested();
		BodyGraphBoundary.PublishVerifiedBodies(preparation, plan, proofs.Values);
		var module = new VerifiedModule(
			plan,
			preparation.PhysicalContracts,
			preparation.VerifiedDemand,
			boundaries,
			sdkProviders,
			checkedFfiBounds,
			checkedEntries,
			packageInputs,
			publication,
			preparation.NativeLibraries,
			globals,
			callables,
			definedGlobalNames,
			effectAssumptions,
			[]);
		var runtimeRequirements = RuntimeRequirementCollector.Collect(module);

		return new VerifiedModule(
			plan,
			preparation.PhysicalContracts,
			preparation.VerifiedDemand,
			boundaries,
			sdkProviders,
			checkedFfiBounds,
			checkedEntries,
			packageInputs,
			publication,
			preparation.NativeLibraries,
			globals,
			callables,
			definedGlobalNames,
			effectAssumptions,
			runtimeRequirements);
	}

	/// <summary>
	/// Checks whether the preparation has a supported target and valid import
	/// and local-definition boundaries for executable verification.
	/// </summary>
	private static bool HasInvalidImportBoundaries(PreparedExecutableCompilation preparation)
	{
		if (!preparation.Target.IsLayoutSupported)
			return true;

		if (preparation.HasUnauthorizedExternalUnits)
			return true;

		return preparation.HasDeferredLocalDefinitions;
	}

	/// <summary>
	/// Formats one module coverage gap as the stable colon-separated diagnostic text.
	/// </summary>
	private static string FormatGap(PreparedModuleGap gap)
	{
		return $"{gap.Kind}:{gap.Definition?.EmissionName}:{gap.Target}:{gap.Dependency?.Kind}:{gap.Dependency?.Resolution}:{gap.Dependency?.Body?.Signature.Callable}:{gap.Owner?.Signature.Callable}";
	}

	/// <summary>
	/// Checks whether the preparation physical contracts belong to the same target
	/// or contain unavailable contract categories.
	/// </summary>
	private static bool HasInvalidPhysicalContracts(PreparedExecutableCompilation preparation)
	{
		var contracts = preparation.PhysicalContracts;
		if (!ReferenceEquals(contracts.Target, preparation.Target))
			return true;

		if (contracts.HasUnavailableContracts)
			return true;

		if (contracts.HasUnavailableDeclarationContracts)
			return true;

		return contracts.HasUnavailableRuntimeContracts;
	}

	/// <summary>
	/// Checks whether an external global is already authorized through foreign
	/// transport, an SDK receipt, or imported package storage.
	/// </summary>
	private static bool IsAuthorizedExternalGlobal(PreparedExecutableCompilation preparation, PreparedGlobalStorage global)
	{
		if (global.SupportsForeignTransport)
			return true;

		if (SdkInterfaceReceipt.TryCaptureStorage(preparation, global, true, out _))
			return true;

		return global.SupportsImportedPackageStorage(preparation);
	}

	/// <summary>
	/// Checks whether an external global defines no local storage and lacks all
	/// supported external storage authorizations.
	/// </summary>
	private static bool IsUnauthorizedExternalStorage(PreparedExecutableCompilation preparation, PreparedGlobalStorage global)
	{
		if (global.DefinesStorage)
			return false;

		return !IsAuthorizedExternalGlobal(preparation, global);
	}

	/// <summary>
	/// Checks that a dependency graph has an exact proof receipt for the final
	/// target and graph inventory.
	/// </summary>
	private static bool HasExactProofReceipt(IReadOnlyDictionary<MirBody, PreparedMirProof> proofs, PreparedExecutableCompilation preparation, MirBody graph)
	{
		if (!proofs.TryGetValue(graph, out var proof))
			return false;

		if (!ReferenceEquals(proof.Target, preparation.Target))
			return false;

		return proof.MatchesGraph();
	}

	/// <summary>
	/// Checks that a global bound initializer matches its semantic storage and
	/// target pointer width.
	/// </summary>
	private static bool HasExactStaticInitializer(PreparedGlobalStorage global, PreparedExecutableCompilation preparation)
	{
		if (global.BoundInitializer is not { } initializer)
			return false;

		if (initializer.Storage != global.Storage)
			return false;

		return initializer.MatchesStorage(global.Type, preparation.Target.PointerBytes * 8);
	}

	/// <summary>
	/// Checks that the created module plan has one proof per body and each body
	/// carries the exact target and control receipt.
	/// </summary>
	private static bool HasInvalidPlanTransport(MirScalarModulePlan plan, IReadOnlyDictionary<MirBody, PreparedMirProof> proofs, TargetContext target)
	{
		if (plan.Bodies.Length != proofs.Count)
			return true;

		return plan.Bodies.Any(body => IsInvalidPlanBody(body, proofs, target));
	}

	/// <summary>
	/// Checks whether one planned body lacks a matching proof, target, or control receipt.
	/// </summary>
	private static bool IsInvalidPlanBody(MirScalarModulePlan.Body body, IReadOnlyDictionary<MirBody, PreparedMirProof> proofs, TargetContext target)
	{
		if (!proofs.ContainsKey(body.Graph))
			return true;

		if (!ReferenceEquals(body.Abi.Target, target))
			return true;

		return !body.Control.MatchesGraph(body.Graph);
	}

	/// <summary>
	/// Freezes a callable's header and parameter types for later revision checks.
	/// </summary>
	private static FrozenCallableRevision CreateFrozenCallableRevision(FunctionSymbol symbol)
	{
		var returnType = symbol.ReturnType;
		var parameters = symbol.Parameters
			.Select(parameter => (parameter, parameter.Type))
			.ToImmutableArray();

		return new FrozenCallableRevision(symbol, returnType, parameters);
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
			.Select(CreateEffectDependencyRecord)
			.ToImmutableArray();

		var builder = ImmutableArray.CreateBuilder<EffectGuaranteeAssumption>();

		foreach (var body in plan.Bodies)
		{
			if (body.EffectRevision is not { } receipt || body.Effects is null)
				continue;

			var digest = receipt.FinalFacts?.ClosureDigest ?? receipt.Binding.FactDigest;
			var edges = dependencies
				.Select(dependency => new EffectDependencyEdge(
					$"{body.Name}:{digest}",
					dependency.SubjectKey,
					dependency.ClosureKey,
					"transitive-effects"))
				.ToImmutableArray();
			var assumption = new EffectGuaranteeAssumption(
				$"{body.Name}:{digest}",
				body.Graph.Signature.Callable.ToDebugString(),
				edges,
				dependencies,
				[]);
			builder.Add(assumption);
		}

		return builder.ToImmutable();
	}

	/// <summary>
	/// Creates the immutable dependency record used in effect guarantee evidence
	/// for one selected package implementation.
	/// </summary>
	private static EffectDependencyRecord CreateEffectDependencyRecord(PackageImplementationInput implementation)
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
				if (!HasExactDirectParameterTransport(abi, parameter, slot))
					throw new InvalidOperationException("Checked FFI pointer has no exact direct parameter transport.");

				slots.Add(slot);
			}

			if (slots.Count > 0)
			{
				result.Add(local.Body.Graph, slots.ToImmutable());
			}
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Checks whether an FFI pointer parameter has an exact direct transport slot
	/// for the verified native signature.
	/// </summary>
	private static bool HasExactDirectParameterTransport(AbiSignaturePlan abi, AbiValuePlan parameter, int slot)
	{
		if (parameter.PassingMode != AbiPassingMode.Direct)
			return false;

		if (parameter.OwnershipState is not null)
			return false;

		if (slot < 0)
			return false;

		if (slot >= abi.PhysicalParameterCount)
			return false;

		if (abi.HasSRet && slot == 0)
			return false;

		return true;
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
		var message = "Verified freestanding emission requires an allocation-free and console-free compiler runtime contract.";

		if (RequiresHostedRuntime)
			throw new InvalidOperationException(message);

		_packageInputs.ValidateFreestanding();
	}

	/// <summary>
	/// Deferred SDK requirements carry only interface compatibility.
	/// They do not confer implementation-specific effects on a producer.
	/// </summary>
	internal IReadOnlyDictionary<string, string> DeferredSdkContracts
	{
		get => Boundaries.DeferredSdkContracts;
	}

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

			if (!local.ExternalLinkage)
				continue;

			if (!SdkInterfaceReceipt.TryCaptureCallable(preparation, local.Declaration, local.Body.Abi, false, out var receipt))
				continue;

			providers.Add(receipt.Key, receipt.Contract);
		}

		foreach (var global in preparation.VerifiedDemand.Globals)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (SdkInterfaceReceipt.TryCaptureStorage(preparation, global, false, out var receipt))
			{
				providers.Add(receipt.Key, receipt.Contract);
			}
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
		if (HasUnavailablePhysicalContracts())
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
	/// Checks whether the frozen module target or physical contracts are unavailable.
	/// </summary>
	private bool HasUnavailablePhysicalContracts()
	{
		if (!Target.IsLayoutSupported)
			return true;

		if (PhysicalContracts.HasUnavailableContracts)
			return true;

		if (PhysicalContracts.HasUnavailableDeclarationContracts)
			return true;

		return PhysicalContracts.HasUnavailableRuntimeContracts;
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

		if (HasMismatchedNativeTarget(triple, pointerBytes, dataLayout))
			throw new InvalidOperationException("Verified module target differs from the native consumer target.");

		if (HasMismatchedGlobalDefinitionDemand(definedGlobalNames))
			throw new InvalidOperationException("Verified global definition demand differs from emission demand.");

		ValidateForLink();
		cancellationToken.ThrowIfCancellationRequested();
	}

	/// <summary>
	/// Checks whether the frozen target differs from the native consumer target
	/// triple, pointer width, or data layout.
	/// </summary>
	private bool HasMismatchedNativeTarget(string triple, int pointerBytes, string dataLayout)
	{
		if (!string.Equals(Target.Triple, triple, StringComparison.Ordinal))
			return true;

		if (Target.PointerBytes != pointerBytes)
			return true;

		if (string.IsNullOrEmpty(Target.DataLayout))
			return true;

		return !string.Equals(Target.DataLayout, dataLayout, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether the frozen global definition demand differs from the
	/// emission request, including null-versus-present inventory changes.
	/// </summary>
	private bool HasMismatchedGlobalDefinitionDemand(IReadOnlySet<string>? definedGlobalNames)
	{
		if (_definedGlobalNames is null)
			return definedGlobalNames is not null;

		if (definedGlobalNames is null)
			return true;

		return !_definedGlobalNames.SetEquals(definedGlobalNames);
	}

	/// <summary>
	/// The exact immutable graph and transport schedule published by
	/// verification. Consumers must first validate the capability.
	/// </summary>
	internal MirScalarModulePlan Plan
	{
		get => _plan;
	}

	/// <summary>
	/// Captured callable header and parameter types used to detect a later
	/// semantic revision without retaining the mutable preparation.
	/// </summary>
	private sealed record FrozenCallableRevision(
		FunctionSymbol Symbol,
		TypeSymbol ReturnType,
		ImmutableArray<(ParameterSymbol Parameter, TypeSymbol Type)> Parameters)
	{
		/// <summary>
		/// Checks whether the current symbol header and parameter identities still
		/// match the frozen revision.
		/// </summary>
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
