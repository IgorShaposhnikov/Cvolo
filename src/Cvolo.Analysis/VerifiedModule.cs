using System.Collections.Immutable;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;

namespace Cvolo.Analysis;

/// <summary>
/// Opaque executable capability for an exact managed preparation.
/// During migration only modules whose complete represented demand and
/// physical operation inventory are admitted can obtain this product.
/// Imported artifacts and external dispatch boundaries are not treated
/// as verified local bodies. The mutable legacy preparation remains
/// guarded on consumption until its physical adapters are retired.
/// </summary>
public sealed class VerifiedModule
{
	private readonly PreparedExecutableCompilation _preparation;
	private readonly MirScalarModulePlan _plan;
	private readonly ImmutableDictionary<string, string> _sdkProviders;

	private VerifiedModule(PreparedExecutableCompilation preparation, MirScalarModulePlan plan, VerifiedModuleBoundaries boundaries,
		ImmutableDictionary<string, string> sdkProviders)
	{
		_preparation = preparation;
		_plan = plan;
		Boundaries = boundaries;
		PhysicalContracts = preparation.PhysicalContracts;
		Demand = preparation.VerifiedDemand;
		_sdkProviders = sdkProviders;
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
	/// Retains the exact package implementation selection for final link validation.
	/// The linker adapter must additionally validate the bytes it consumes.
	/// </summary>
	public void ValidatePackageImplementations(IEnumerable<PackageImplementationInput> implementations)
	{
		_preparation.ValidatePackageImplementations(implementations);
	}

	/// <summary>
	/// Final managed admission for the currently supported closed domain.
	/// The existing strict producer receipts, not newly lowered or copied
	/// graphs, establish the identity of each executable member.
	/// </summary>
	internal static VerifiedModule Verify(PreparedExecutableCompilation preparation, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(preparation);
		cancellationToken.ThrowIfCancellationRequested();
		preparation.ValidateForEmission();

		if (!preparation.Target.IsLayoutSupported || preparation.HasUnauthorizedExternalUnits || preparation.HasDeferredLocalDefinitions)
			throw new InvalidOperationException("Executable verification requires a supported target and validated import boundaries.");

		if (preparation.Coverage.Gaps.Any(gap => gap.Kind is not (PreparedModuleGapKind.ExternalBoundary or PreparedModuleGapKind.IndirectBoundary or PreparedModuleGapKind.ExternalStorage)))
			throw new InvalidOperationException("Executable verification has unresolved local module obligations.");

		if (!ReferenceEquals(preparation.PhysicalContracts.Target, preparation.Target) || preparation.PhysicalContracts.HasUnavailableContracts
			|| preparation.PhysicalContracts.HasUnavailableDeclarationContracts)
			throw new InvalidOperationException("Executable verification has unavailable physical contracts.");

		if (preparation.VerifiedDemand.Globals.Any(global => !global.DefinesStorage && !global.SupportsForeignTransport && !SdkInterfaceReceipt.TryCaptureStorage(preparation, global, true, out _)))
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
			if (global.SupportsForeignTransport || SdkInterfaceReceipt.TryCaptureStorage(preparation, global, true, out _))
				continue;

			if (global.BoundInitializer is not { } initializer || initializer.Storage != global.Storage
				|| !initializer.MatchesStorage(global.Type, preparation.Target.PointerBytes * 8))
				throw new InvalidOperationException("Executable verification requires the exact static initializer contract.");
		}

		var plan = MirScalarModulePlan.Create(preparation);
		if (plan.Bodies.Length != proofs.Count || plan.Bodies.Any(body => !proofs.ContainsKey(body.Graph)
			|| !ReferenceEquals(body.Abi.Target, preparation.Target)))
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

		var boundaries = VerifiedModuleBoundaries.Verify(preparation, plan, cancellationToken);
		var sdkProviders = CaptureSdkProviders(preparation, boundaries, cancellationToken);

		// Guard the transitional live inputs again before publication.
		preparation.ValidateForEmission();
		cancellationToken.ThrowIfCancellationRequested();
		return new VerifiedModule(preparation, plan, boundaries, sdkProviders);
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
		if (!Boundaries.Runtime.IsEmpty || Boundaries.Console is not null)
			throw new InvalidOperationException("Verified freestanding emission requires an allocation-free and console-free compiler runtime contract.");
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
	/// Final-link configuration consumes the same verified preparation,
	/// without creating a second semantic snapshot or requiring LLVM.
	/// </summary>
	internal PreparedExecutableCompilation ValidateForLink()
	{
		_preparation.ValidateForEmission();
		if (_preparation.HasUnauthorizedExternalUnits)
			throw new InvalidOperationException("Verified module has a changed imported interface.");

		return _preparation;
	}

	/// <summary>
	/// Rejects stale inputs, different definition demand or a different
	/// physical target before the native consumer changes its module.
	/// Exact native target data is required at this transitional entry.
	/// </summary>
	internal void ValidateForEmission(string triple, int pointerBytes, string dataLayout,
		IReadOnlySet<string>? definedGlobalNames, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (!string.Equals(Target.Triple, triple, StringComparison.Ordinal)
			|| Target.PointerBytes != pointerBytes || string.IsNullOrEmpty(Target.DataLayout)
			|| !string.Equals(Target.DataLayout, dataLayout, StringComparison.Ordinal))
			throw new InvalidOperationException("Verified module target differs from the native consumer target.");

		_preparation.ValidateDefinitionFilter(definedGlobalNames);
		ValidateForLink();

		cancellationToken.ThrowIfCancellationRequested();
	}

	/// <summary>
	/// The exact immutable graph and transport schedule published by
	/// verification. Consumers must first validate the capability.
	/// </summary>
	internal MirScalarModulePlan Plan => _plan;
}
