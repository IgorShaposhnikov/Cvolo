using System.Collections.Immutable;
using Cvolo.Analysis.MIR;

namespace Cvolo.Analysis.Link;

/// <summary>
/// Independent runtime hook families. Allocation/deallocation and panic
/// resolve separately and never imply one another.
/// </summary>
internal enum RuntimeHookFamily
{
	DefaultAllocator,
	DefaultDeallocator,
	PanicHandler
}

internal enum RuntimeArtifactKind
{
	Source,
	Object,
	Bitcode,
	Package,
	Executable
}

internal enum RuntimeEnvironmentKind
{
	Hosted,
	Freestanding
}

internal enum RuntimeSelectionKind
{
	Absent,
	Explicit
}

/// <summary>
/// Versioned runtime provider candidate or binding. Signature/ABI identity,
/// target facts and explicit code-shape properties participate in validation;
/// a symbol name alone never establishes provider conformance.
/// </summary>
internal sealed record RuntimeProviderReference(
	RuntimeHookFamily Family,
	string ProviderIdentity,
	string SymbolIdentity,
	string AbiKey,
	int ContractRevision,
	string TargetTriple,
	int PointerBytes,
	bool ReturnsNormally = false,
	bool VerifiedNonReturning = true,
	bool AllocationFree = true,
	bool HostedRuntime = false)
{
	internal bool IsClosed => Enum.IsDefined(Family)
		&& !string.IsNullOrWhiteSpace(ProviderIdentity)
		&& !string.IsNullOrWhiteSpace(SymbolIdentity)
		&& !string.IsNullOrWhiteSpace(AbiKey)
		&& ContractRevision > 0
		&& !string.IsNullOrWhiteSpace(TargetTriple)
		&& PointerBytes > 0;
}

/// <summary>
/// A retained versioned runtime hook demand produced from a verified module
/// or imported package artifact. Producers record requirements without
/// selecting or baking a final application provider.
/// </summary>
internal sealed record RuntimeRequirement(
	RuntimeHookFamily Family,
	int ContractRevision,
	string SignatureAbiKey,
	string TargetCompatibility,
	string OriginBodyOrArtifact,
	string RequiredSymbolIdentity)
{
	internal bool IsClosed => Enum.IsDefined(Family)
		&& ContractRevision > 0
		&& !string.IsNullOrWhiteSpace(SignatureAbiKey)
		&& !string.IsNullOrWhiteSpace(TargetCompatibility)
		&& !string.IsNullOrWhiteSpace(OriginBodyOrArtifact)
		&& !string.IsNullOrWhiteSpace(RequiredSymbolIdentity);
}

/// <summary>
/// Final allocator selection: absence and an explicit invalid provider are
/// distinct states and are never collapsed into a hosted fallback.
/// </summary>
internal sealed record AllocatorSelection(RuntimeSelectionKind Kind, RuntimeProviderReference? Provider)
{
	internal static AllocatorSelection Absent { get; } = new(RuntimeSelectionKind.Absent, null);

	internal static AllocatorSelection Explicit(RuntimeProviderReference provider)
	{
		ArgumentNullException.ThrowIfNull(provider);
		return new AllocatorSelection(RuntimeSelectionKind.Explicit, provider);
	}
}

/// <summary>
/// Final panic handler selection, independent from allocator selection.
/// </summary>
internal sealed record PanicSelection(RuntimeSelectionKind Kind, RuntimeProviderReference? Provider)
{
	internal static PanicSelection Absent { get; } = new(RuntimeSelectionKind.Absent, null);

	internal static PanicSelection Explicit(RuntimeProviderReference provider)
	{
		ArgumentNullException.ThrowIfNull(provider);
		return new PanicSelection(RuntimeSelectionKind.Explicit, provider);
	}
}

internal sealed record RuntimeTargetFacts(
	string TargetTriple,
	int PointerBytes,
	bool SupportsAllocationFreeTrap,
	string? DataLayout = null)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(TargetTriple) && PointerBytes > 0;
}

/// <summary>
/// Final-link runtime configuration. The same structure is consumed for
/// source, object, bitcode, package and executable final artifacts.
/// </summary>
internal sealed record FinalRuntimeInputs(
	RuntimeArtifactKind ArtifactKind,
	RuntimeEnvironmentKind Environment,
	AllocatorSelection Allocator,
	PanicSelection Panic,
	RuntimeTargetFacts TargetFacts)
{
	internal bool IsClosed => Enum.IsDefined(ArtifactKind) && Enum.IsDefined(Environment)
		&& Allocator is not null && Panic is not null && TargetFacts is { IsClosed: true };
}

internal sealed record RuntimeProviderBinding(
	RuntimeHookFamily Family,
	RuntimeProviderReference Provider,
	bool IsDefault,
	bool IsTargetTrap);

internal sealed record RuntimeAdapterPlan(
	RuntimeHookFamily Family,
	string AdapterIdentity,
	string ProviderIdentity,
	bool EnforcesNoNormalSuccessor,
	bool EnforcesOrdinaryFailureNoRetry,
	bool ForcesFailStopTrap);

/// <summary>
/// Resolution of retained runtime requirements against one final input set.
/// </summary>
internal sealed record RuntimePlanResolution(
	bool IsValid,
	ImmutableArray<string> Errors,
	ImmutableArray<RuntimeRequirement> RetainedRequirements,
	ImmutableArray<RuntimeProviderBinding> Bindings,
	ImmutableArray<RuntimeAdapterPlan> Adapters,
	bool HasHiddenHostedImports)
{
	internal void RequireValid()
	{
		if (!IsValid)
			throw new InvalidOperationException(string.Join(Environment.NewLine, Errors));
	}
}

internal sealed record RuntimeRequirementSnapshot(
	string ProducerIdentity,
	string TargetTriple,
	int PointerBytes,
	ImmutableArray<RuntimeRequirement> Requirements)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(ProducerIdentity)
		&& !string.IsNullOrWhiteSpace(TargetTriple) && PointerBytes > 0
		&& !Requirements.IsDefault
		&& Requirements.All(requirement => requirement is { IsClosed: true });
}

/// <summary>
/// Collects runtime hook requirements from a verified module's actual body
/// inventory. Panic-only operations never create an allocation requirement.
/// </summary>
internal static class RuntimeRequirementCollector
{
	internal const int CurrentContractRevision = 1;
	internal const string AllocatorSignature = "fn(runtime.allocator.v1,usize)->ptr";
	internal const string DeallocatorSignature = "fn(runtime.deallocator.v1,ptr,usize)->void";
	internal const string PanicSignature = "fn(runtime.panic.v1,i32)->noreturn";

	internal static ImmutableArray<RuntimeRequirement> Collect(VerifiedModule module)
	{
		ArgumentNullException.ThrowIfNull(module);
		var target = module.Target.Triple + "/" + module.Target.PointerBytes;
		_ = target;
		var requiresDeallocation = false;
		var requiresAllocation = false;
		var requiresPanic = false;
		foreach (var body in module.Plan.Bodies)
		{
			foreach (var allocation in body.Graph.AllocationPlans)
			{
				requiresAllocation |= allocation.HasAllocatorCall;
				requiresDeallocation |= allocation.HasRelease;
			}

			requiresAllocation |= body.Graph.Blocks.Any(block => block.Instructions.Any(instruction => instruction is MirHeapReserve))
				|| body.Graph.CleanupActions.Any(action => action.IsStacked);
			requiresPanic |= body.Graph.PanicPlans.Length > 0;
			requiresPanic |= body.Graph.Blocks.Any(block => block.Terminator is MirTrap trap && RequiresRuntimeTrap(trap));
		}

		return FromSignals("module:" + module.Target.Triple, module.Target.Triple, module.Target.PointerBytes,
			requiresAllocation, requiresDeallocation, requiresPanic);
	}

	internal static ImmutableArray<RuntimeRequirement> FromSignals(string origin, string targetCompatibility, int pointerBytes,
		bool requiresAllocator, bool requiresDeallocator, bool requiresPanic)
	{
		var target = targetCompatibility + "/" + pointerBytes;
		var builder = ImmutableArray.CreateBuilder<RuntimeRequirement>();
		if (requiresAllocator)
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.DefaultAllocator, CurrentContractRevision,
				AllocatorSignature, target, origin, "runtime.allocator.v1"));
		if (requiresDeallocator)
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.DefaultDeallocator, CurrentContractRevision,
				DeallocatorSignature, target, origin, "runtime.deallocator.v1"));
		if (requiresPanic)
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.PanicHandler, CurrentContractRevision,
				PanicSignature, target, origin, "runtime.panic.v1"));
		return builder.ToImmutable();
	}

	private static bool RequiresRuntimeTrap(MirTrap trap)
	{
		return trap.Kind is MirTrapKind.UnavailableOwner or MirTrapKind.IndexConflict or MirTrapKind.Bounds;
	}
}

/// <summary>
/// Resolves independent allocator and panic families against final inputs.
/// Explicit invalid selections never fall back to hosted defaults; freestanding
/// paths never acquire hidden hosted imports.
/// </summary>
internal static class RuntimePlanResolver
{
	internal static RuntimePlanResolution Resolve(IEnumerable<RuntimeRequirement>? requirements, FinalRuntimeInputs? inputs)
	{
		var errors = new List<string>();
		var retained = (requirements ?? []).Where(requirement => requirement is not null).ToArray();
		foreach (var requirement in retained)
		{
			if (!requirement.IsClosed)
				errors.Add("Runtime requirement is not closed.");
		}

		if (inputs is null || !inputs.IsClosed)
			return Invalid(errors.Count == 0 ? ["Final runtime inputs are incomplete."] : errors, retained);

		foreach (var group in retained.Where(requirement => requirement.IsClosed).GroupBy(requirement => requirement.Family))
		{
			var first = group.First();
			if (group.Any(requirement => requirement.ContractRevision != first.ContractRevision
				|| !string.Equals(requirement.SignatureAbiKey, first.SignatureAbiKey, StringComparison.Ordinal)
				|| !string.Equals(requirement.TargetCompatibility, first.TargetCompatibility, StringComparison.Ordinal)))
				errors.Add($"Runtime family '{first.Family}' has conflicting hook contract requirements.");
		}

		ValidateSelection(AllocatorSelectionFits(inputs), inputs, errors, "allocator");
		ValidateSelection(PanicSelectionFits(inputs), inputs, errors, "panic");
		var byFamily = retained.Where(requirement => requirement.IsClosed)
			.GroupBy(requirement => requirement.Family)
			.ToDictionary(group => group.Key, group => group.First());
		var bindings = ImmutableArray.CreateBuilder<RuntimeProviderBinding>();
		var adapters = ImmutableArray.CreateBuilder<RuntimeAdapterPlan>();
		var hiddenHosted = false;
		foreach (var family in byFamily.Keys.OrderBy(value => value))
		{
			var requirement = byFamily[family];
			var binding = ResolveFamily(family, requirement, inputs, errors);
			if (binding is null)
				continue;
			bindings.Add(binding);
			if (binding.Provider.HostedRuntime && inputs.Environment == RuntimeEnvironmentKind.Freestanding)
			{
				hiddenHosted = true;
				errors.Add($"Freestanding path has hidden hosted import for '{family}'.");
			}

			adapters.Add(BuildAdapter(binding, family == RuntimeHookFamily.PanicHandler));
		}

		var valid = errors.Count == 0;
		return new RuntimePlanResolution(valid, errors.ToImmutableArray(), valid ? retained.ToImmutableArray() : [],
			valid ? bindings.ToImmutable() : [], valid ? adapters.ToImmutable() : [], hiddenHosted);
	}

	private static AllocatorSelection? AllocatorSelectionFits(FinalRuntimeInputs inputs)
	{
		return inputs.Allocator;
	}

	private static PanicSelection? PanicSelectionFits(FinalRuntimeInputs inputs)
	{
		return inputs.Panic;
	}

	private static void ValidateSelection(object selection, FinalRuntimeInputs inputs, List<string> errors, string label)
	{
		var kind = selection switch
		{
			AllocatorSelection allocator => allocator.Kind,
			PanicSelection panic => panic.Kind,
			_ => RuntimeSelectionKind.Absent
		};
		var provider = selection switch
		{
			AllocatorSelection allocator => allocator.Provider,
			PanicSelection panic => panic.Provider,
			_ => null
		};
		if (kind == RuntimeSelectionKind.Absent)
		{
			if (provider is not null)
				errors.Add($"Explicit {label} selection is required when a provider is present.");
			return;
		}

		if (provider is null)
		{
			errors.Add($"Explicit {label} selection has no provider.");
			return;
		}

		if (!ProviderMatchesFacts(provider, inputs.TargetFacts))
			errors.Add($"Explicit {label} provider does not match the final target facts or has an invalid contract.");
		if (label == "allocator" && provider.Family is not (RuntimeHookFamily.DefaultAllocator or RuntimeHookFamily.DefaultDeallocator))
			errors.Add("Explicit allocator provider has a non-allocator hook family.");
		if (label == "panic" && provider.Family != RuntimeHookFamily.PanicHandler)
			errors.Add("Explicit panic provider has a non-panic hook family.");
		var canonicalAbi = provider.Family switch
		{
			RuntimeHookFamily.DefaultAllocator => RuntimeRequirementCollector.AllocatorSignature,
			RuntimeHookFamily.DefaultDeallocator => RuntimeRequirementCollector.DeallocatorSignature,
			RuntimeHookFamily.PanicHandler => RuntimeRequirementCollector.PanicSignature,
			_ => string.Empty
		};
		if (!string.Equals(provider.AbiKey, canonicalAbi, StringComparison.Ordinal))
			errors.Add($"Explicit {label} provider ABI does not match its hook family contract.");
		if (provider is { Family: RuntimeHookFamily.PanicHandler, ReturnsNormally: false, VerifiedNonReturning: false })
			errors.Add("Unchecked panic handler cannot be annotated or treated as non-returning.");
	}

	private static bool ProviderMatchesFacts(RuntimeProviderReference provider, RuntimeTargetFacts facts)
	{
		return provider.IsClosed
			&& string.Equals(provider.TargetTriple, facts.TargetTriple, StringComparison.Ordinal)
			&& provider.PointerBytes == facts.PointerBytes;
	}

	private static RuntimeProviderBinding? ResolveFamily(RuntimeHookFamily family, RuntimeRequirement requirement,
		FinalRuntimeInputs inputs, List<string> errors)
	{
		if (family == RuntimeHookFamily.PanicHandler)
		{
			var selection = inputs.Panic;
			if (selection.Kind == RuntimeSelectionKind.Explicit && selection.Provider is { } explicitProvider)
			{
				if (!ValidateExplicitProvider(explicitProvider, requirement, inputs.TargetFacts, errors, "panic"))
					return null;
				return new RuntimeProviderBinding(family, explicitProvider, false, false);
			}

			if (inputs.Environment == RuntimeEnvironmentKind.Hosted)
			{
				var standard = new RuntimeProviderReference(RuntimeHookFamily.PanicHandler, "standard.panic",
					requirement.RequiredSymbolIdentity, requirement.SignatureAbiKey, requirement.ContractRevision,
					inputs.TargetFacts.TargetTriple, inputs.TargetFacts.PointerBytes, ReturnsNormally: false,
					VerifiedNonReturning: true, AllocationFree: false, HostedRuntime: true);
				return new RuntimeProviderBinding(family, standard, true, false);
			}

			if (inputs.TargetFacts.SupportsAllocationFreeTrap)
			{
				var trap = new RuntimeProviderReference(RuntimeHookFamily.PanicHandler, "target.trap",
					"cvolo_trap", requirement.SignatureAbiKey, requirement.ContractRevision,
					inputs.TargetFacts.TargetTriple, inputs.TargetFacts.PointerBytes, ReturnsNormally: false,
					VerifiedNonReturning: true, AllocationFree: true, HostedRuntime: false);
				return new RuntimeProviderBinding(family, trap, false, true);
			}

			errors.Add("Freestanding panic requirement has no supported allocation-free target trap and no approved explicit handler.");
			return null;
		}

		var allocatorSelection = inputs.Allocator;
		if (allocatorSelection.Kind == RuntimeSelectionKind.Explicit && allocatorSelection.Provider is { } allocatorProvider)
		{
			if (!ValidateExplicitProvider(allocatorProvider, requirement, inputs.TargetFacts, errors, "allocator"))
				return null;
			return new RuntimeProviderBinding(family, allocatorProvider, false, false);
		}

		if (inputs.Environment == RuntimeEnvironmentKind.Freestanding)
		{
			errors.Add($"Freestanding path requires a retained default provider for '{family}'.");
			return null;
		}

		var providerIdentity = family == RuntimeHookFamily.DefaultAllocator ? "standard.allocator" : "standard.deallocator";
		var standardProvider = new RuntimeProviderReference(family, providerIdentity, requirement.RequiredSymbolIdentity,
			requirement.SignatureAbiKey, requirement.ContractRevision, inputs.TargetFacts.TargetTriple,
			inputs.TargetFacts.PointerBytes, ReturnsNormally: true, VerifiedNonReturning: false,
			AllocationFree: false, HostedRuntime: true);
		return new RuntimeProviderBinding(family, standardProvider, true, false);
	}

	private static bool ValidateExplicitProvider(RuntimeProviderReference provider, RuntimeRequirement requirement,
		RuntimeTargetFacts facts, List<string> errors, string label)
	{
		if (!ProviderMatchesFacts(provider, facts))
		{
			errors.Add($"Explicit {label} provider does not match the final target facts.");
			return false;
		}

		if (provider.Family != requirement.Family)
		{
			errors.Add($"Explicit {label} provider family '{provider.Family}' differs from required '{requirement.Family}'.");
			return false;
		}

		if (provider.ContractRevision != requirement.ContractRevision
			|| !string.Equals(provider.AbiKey, requirement.SignatureAbiKey, StringComparison.Ordinal))
		{
			errors.Add($"Explicit {label} provider ABI or contract revision differs from the retained requirement.");
			return false;
		}

		var targetCompatibility = facts.TargetTriple + "/" + facts.PointerBytes;
		if (!string.Equals(requirement.TargetCompatibility, targetCompatibility, StringComparison.Ordinal))
		{
			errors.Add($"Retained {label} requirement targets a different profile.");
			return false;
		}

		if (requirement.Family == RuntimeHookFamily.PanicHandler
			&& !provider.ReturnsNormally && !provider.VerifiedNonReturning)
		{
			errors.Add("Unchecked panic handler cannot be annotated or treated as non-returning.");
			return false;
		}

		return true;
	}

	private static RuntimeAdapterPlan BuildAdapter(RuntimeProviderBinding binding, bool panic)
	{
		var family = binding.Family;
		var adapterIdentity = $"adapter:{family}:{binding.Provider.ProviderIdentity}";
		var panicAdapter = panic && !binding.Provider.HostedRuntime;
		return new RuntimeAdapterPlan(family, adapterIdentity, binding.Provider.ProviderIdentity,
			EnforcesNoNormalSuccessor: panic && (binding.Provider.ReturnsNormally || panicAdapter),
			EnforcesOrdinaryFailureNoRetry: !panic && !binding.IsDefault,
			ForcesFailStopTrap: panic && binding.Provider.ReturnsNormally);
	}

	private static RuntimePlanResolution Invalid(IEnumerable<string> errors, IEnumerable<RuntimeRequirement> retained)
	{
		return new RuntimePlanResolution(false, errors.ToImmutableArray(), [], [], [], false);
	}
}
