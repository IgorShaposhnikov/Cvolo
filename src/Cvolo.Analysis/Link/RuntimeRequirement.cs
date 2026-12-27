using System.Collections.Immutable;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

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
/// Semantic evidence resolved from linked source definitions. A provider name
/// or ABI string alone never establishes kind, conformance, defaultability or
/// signature compatibility.
/// </summary>
internal sealed record RuntimeProviderDefinition(
	string ProviderIdentity,
	RuntimeHookFamily Family,
	string TargetTriple,
	int PointerBytes,
	string AbiKey,
	int ContractRevision,
	string TargetCompatibility,
	bool IsResolved = true,
	bool IsAccessible = true,
	bool IsAmbiguous = false,
	bool IsDuplicate = false,
	bool IsConforming = true,
	bool IsDefaultable = true,
	bool IsCallable = true,
	bool HasRequiredSignature = true,
	bool HasSupportedCallingConvention = true,
	bool ReturnsNormally = false,
	bool VerifiedNonReturning = false,
	bool AllocationFree = false,
	bool HostedRuntime = false,
	bool IsRecursiveProvider = false,
	bool HasEscapingProviderState = false,
	string ToolchainAbiMode = TargetAbiMode.StandardName)
{
	/// <summary>
	/// Verifies all semantic facts that must hold for an explicit selection.
	/// </summary>
	internal bool IsUsableFor(RuntimeHookFamily family)
	{
		var compatiblePanic = family == RuntimeHookFamily.PanicHandler
			&& ReturnsNormally
			&& !IsRecursiveProvider
			&& !HasEscapingProviderState;
		var verifiedNonReturning = family == RuntimeHookFamily.PanicHandler
			&& !ReturnsNormally
			&& VerifiedNonReturning;
		if (family == RuntimeHookFamily.PanicHandler && !compatiblePanic && !verifiedNonReturning)
			return false;

		return IsResolved
			&& IsAccessible
			&& !IsAmbiguous
			&& !IsDuplicate
			&& IsConforming
			&& IsDefaultable
			&& IsCallable
			&& HasRequiredSignature
			&& HasSupportedCallingConvention
			&& !IsRecursiveProvider
			&& !HasEscapingProviderState;
	}
}

/// <summary>
/// Versioned runtime provider candidate or binding. Signature/ABI identity,
/// target facts, linked definition evidence and explicit code-shape properties
/// participate in validation; a symbol name alone never establishes provider
/// conformance.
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
	bool HostedRuntime = false,
	RuntimeProviderDefinition? Definition = null,
	string ToolchainAbiMode = TargetAbiMode.StandardName)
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
	/// <summary>
	/// Canonical runtime hook symbols that a final artifact must resolve for
	/// this retained requirement. Producers persist the demand only.
	/// </summary>
	internal ImmutableArray<string> RequiredHookImports { get; init; } = RuntimeRequirementCollector.RequiredHookImportsFor(Family);

	/// <summary>
	/// Canonical parameter and return type identities of the versioned hook
	/// contract. They separate target ABI shape from any selected provider.
	/// </summary>
	internal ImmutableArray<string> RequiredTypeIdentities { get; init; } = RuntimeRequirementCollector.RequiredTypeIdentitiesFor(Family);

	internal bool IsClosed => Enum.IsDefined(Family)
		&& ContractRevision > 0
		&& !string.IsNullOrWhiteSpace(SignatureAbiKey)
		&& !string.IsNullOrWhiteSpace(TargetCompatibility)
		&& !string.IsNullOrWhiteSpace(OriginBodyOrArtifact)
		&& !string.IsNullOrWhiteSpace(RequiredSymbolIdentity)
		&& RequiredHookImports is { IsDefault: false, Length: > 0 }
		&& RequiredTypeIdentities is { IsDefault: false, Length: > 0 };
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
	string? DataLayout = null,
	int NativeIntegerBytes = 0,
	int PointerAlignmentBytes = 0,
	int FunctionPointerBytes = 0,
	int FunctionPointerAlignmentBytes = 0,
	int PointerAddressSpace = 0,
	int FunctionPointerAddressSpace = 0,
	TargetEndianness Endianness = TargetEndianness.Unknown,
	TargetCharSignedness PlainCharSignedness = TargetCharSignedness.Unspecified,
	string ToolchainAbiMode = TargetAbiMode.StandardName,
	bool ExtendsSubWordIntegerArguments = false,
	bool BooleanArgumentsZeroExtended = false,
	ImmutableArray<string>? SupportedCallingConventions = null)
{
	internal int EffectiveNativeIntegerBytes => NativeIntegerBytes > 0 ? NativeIntegerBytes : PointerBytes;
	internal int EffectiveNativeIntegerBitWidth => EffectiveNativeIntegerBytes * 8;
	internal int EffectivePointerAlignmentBytes => PointerAlignmentBytes > 0 ? PointerAlignmentBytes : ResolvePointerAlignment();
	internal int EffectiveFunctionPointerBytes => FunctionPointerBytes > 0 ? FunctionPointerBytes : PointerBytes;
	internal int EffectiveFunctionPointerAlignmentBytes => FunctionPointerAlignmentBytes > 0
		? FunctionPointerAlignmentBytes : EffectivePointerAlignmentBytes;
	internal TargetEndianness EffectiveEndianness => Endianness != TargetEndianness.Unknown
		? Endianness : InferEndianness();
	internal ImmutableArray<string> EffectiveCallingConventions => SupportedCallingConventions is { IsDefault: false } conventions
		&& conventions.Length > 0 ? conventions : ImmutableArray.Create("C", "system");
	internal string TargetIdentityKey => $"{TargetTriple}/{PointerBytes}/{DataLayout}/{ToolchainAbiMode}/{PlainCharSignedness}/{EffectiveEndianness}";

	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(TargetTriple) || PointerBytes is not (4 or 8)
				|| string.IsNullOrWhiteSpace(DataLayout)
				|| string.IsNullOrWhiteSpace(ToolchainAbiMode))
				return false;

			var target = TargetContext.Create(TargetTriple, PointerBytes, DataLayout);
			if (!target.IsLayoutSupported || EffectiveEndianness != TargetEndianness.Little)
				return false;

			var canonical = CompilationTargetProfile.ResolveDataLayout(TargetTriple, PointerBytes);
			if (canonical is not null && !string.Equals(canonical, DataLayout, StringComparison.Ordinal))
				return false;

			return EffectiveNativeIntegerBytes > 0
				&& IsPowerOfTwo(EffectivePointerAlignmentBytes)
				&& IsPowerOfTwo(EffectiveFunctionPointerAlignmentBytes)
				&& EffectiveFunctionPointerBytes > 0
				&& EffectiveCallingConventions.Contains("C", StringComparer.Ordinal);
		}
	}

	/// <summary>
	/// Captures complete verified target facts from the shared target context
	/// without consulting LLVM or the host runtime from managed tooling.
	/// </summary>
	internal static bool TryCreate(TargetContext target, bool supportsAllocationFreeTrap,
		out RuntimeTargetFacts facts)
	{
		ArgumentNullException.ThrowIfNull(target);
		facts = default!;
		if (!target.IsLayoutSupported || target.Endianness != TargetEndianness.Little
			|| string.IsNullOrWhiteSpace(target.DataLayout))
			return false;

		facts = new RuntimeTargetFacts(target.Triple, target.PointerBytes, supportsAllocationFreeTrap,
			target.DataLayout, target.NativeIntegerBytes, target.PointerAlignment,
			target.FunctionPointerBytes, target.FunctionPointerAlignment,
			target.PointerAddressSpace, target.FunctionPointerAddressSpace, target.Endianness,
			target.PlainCharSignedness, target.ToolchainAbiMode,
			target.ExtendsSubWordIntegerArguments, target.BooleanArgumentsZeroExtended,
			target.SupportedCallingConventions);
		return facts.IsClosed;
	}

	/// <summary>
	/// Queries primitive storage/value width and alignment from the same
	/// verified target facts used by layout and ABI validation.
	/// </summary>
	internal bool TryGetPrimitiveFacts(TypeSymbol type, out TargetPrimitiveFacts facts)
	{
		var abiMode = new TargetAbiMode(ToolchainAbiMode, PlainCharSignedness,
			ExtendsSubWordIntegerArguments, BooleanArgumentsZeroExtended, EffectiveCallingConventions);
		var target = TargetContext.Create(TargetTriple, PointerBytes, DataLayout, abiMode: abiMode);
		return target.TryGetPrimitiveFacts(type, out facts);
	}

	private TargetEndianness InferEndianness()
	{
		if (string.IsNullOrWhiteSpace(DataLayout))
			return TargetEndianness.Unknown;
		if (DataLayout.StartsWith("E", StringComparison.Ordinal))
			return TargetEndianness.Big;
		if (DataLayout.StartsWith("e", StringComparison.Ordinal))
			return TargetEndianness.Little;
		return TargetEndianness.Unknown;
	}

	private int ResolvePointerAlignment()
	{
		if (!string.IsNullOrWhiteSpace(DataLayout))
		{
			foreach (var component in DataLayout.Split('-'))
			{
				var parts = component.Split(':');
				if (parts.Length < 3 || parts[0] is not ("p" or "p0"))
					continue;
				if (int.TryParse(parts[1], out var bits) && bits == PointerBytes * 8
					&& int.TryParse(parts[2], out var alignmentBits) && alignmentBits > 0 && alignmentBits % 8 == 0)
					return alignmentBits / 8;
			}
		}

		return PointerBytes;
	}

	private static bool IsPowerOfTwo(int value)
	{
		return value > 0 && (value & (value - 1)) == 0;
	}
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

	/// <summary>
	/// Exact deterministic revision of the selected runtime artifact,
	/// environment, allocator/panic providers and target facts. Changing any
	/// provider selection or target input changes this revision and
	/// invalidates dependent adapter receipts.
	/// </summary>
	internal string Revision => $"{ArtifactKind}|{Environment}|{Describe(Allocator)}|{Describe(Panic)}|{TargetFacts.TargetIdentityKey}|{TargetFacts.SupportsAllocationFreeTrap}|{TargetFacts.EffectiveNativeIntegerBitWidth}";

	private static string Describe(AllocatorSelection selection)
	{
		return $"{selection.Kind}:{DescribeProvider(selection.Provider)}";
	}

	private static string Describe(PanicSelection selection)
	{
		return $"{selection.Kind}:{DescribeProvider(selection.Provider)}";
	}

	private static string DescribeProvider(RuntimeProviderReference? provider)
	{
		if (provider is null)
			return "none";

		return $"{provider.ProviderIdentity}:{provider.SymbolIdentity}:{provider.AbiKey}:{provider.ContractRevision}:{provider.TargetTriple}:{provider.PointerBytes}";
	}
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
	bool HasHiddenHostedImports,
	bool HasDeferredFinalLinkDemands = false)
{
	/// <summary>
	/// Exact identity of the selected provider bindings and generated adapter
	/// plans. Reusing an adapter receipt after any binding change is rejected.
	/// </summary>
	internal string Revision
	{
		get
		{
			var bindings = string.Join(";", Bindings.Select(binding =>
				$"{binding.Family}:{binding.Provider.ProviderIdentity}:{binding.Provider.SymbolIdentity}:{binding.Provider.AbiKey}:{binding.Provider.ContractRevision}:{binding.IsDefault}:{binding.IsTargetTrap}"));
			var adapters = string.Join(";", Adapters.Select(adapter =>
				$"{adapter.Family}:{adapter.AdapterIdentity}:{adapter.ProviderIdentity}:{adapter.EnforcesNoNormalSuccessor}:{adapter.EnforcesOrdinaryFailureNoRetry}:{adapter.ForcesFailStopTrap}"));
			return $"{bindings}|{adapters}|{HasHiddenHostedImports}|{HasDeferredFinalLinkDemands}";
		}
	}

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
	ImmutableArray<RuntimeRequirement> Requirements,
	bool HasUnprovableAbsence = false)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(ProducerIdentity)
		&& !string.IsNullOrWhiteSpace(TargetTriple) && PointerBytes is 4 or 8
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
	internal const string AllocatorSignature = "fn(runtime.allocator.v1,usize,usize)->ptr";
	internal const string DeallocatorSignature = "fn(runtime.deallocator.v1,ptr,usize,usize)->void";
	internal const string PanicSignature = "fn(runtime.panic.v1,i32,ptr,usize,ptr,usize)->noreturn";
	internal const string AllocatorAdapterSymbol = "cvolo_rt_alloc_v1";
	internal const string DeallocatorAdapterSymbol = "cvolo_rt_dealloc_v1";
	internal const string PanicAdapterSymbol = "cvolo_rt_panic_v1";

	/// <summary>
	/// Returns the canonical hook symbol imports retained for a family.
	/// </summary>
	internal static ImmutableArray<string> RequiredHookImportsFor(RuntimeHookFamily family)
	{
		return family switch
		{
			RuntimeHookFamily.DefaultAllocator => [AllocatorAdapterSymbol],
			RuntimeHookFamily.DefaultDeallocator => [DeallocatorAdapterSymbol],
			RuntimeHookFamily.PanicHandler => [PanicAdapterSymbol],
			_ => []
		};
	}

	/// <summary>
	/// Returns the canonical parameter and return type identities for a hook
	/// contract revision.
	/// </summary>
	internal static ImmutableArray<string> RequiredTypeIdentitiesFor(RuntimeHookFamily family)
	{
		return family switch
		{
			RuntimeHookFamily.DefaultAllocator => ["runtime.allocator.v1", "usize", "usize", "ptr"],
			RuntimeHookFamily.DefaultDeallocator => ["runtime.deallocator.v1", "ptr", "usize", "usize", "void"],
			RuntimeHookFamily.PanicHandler => ["runtime.panic.v1", "i32", "ptr", "usize", "ptr", "usize", "noreturn"],
			_ => []
		};
	}

	internal static ImmutableArray<RuntimeRequirement> Collect(VerifiedModule module)
	{
		return Collect(module, RuntimeArtifactKind.Source, out _);
	}

	internal static ImmutableArray<RuntimeRequirement> Collect(VerifiedModule module, RuntimeArtifactKind artifactKind)
	{
		return Collect(module, artifactKind, out _);
	}

	internal static ImmutableArray<RuntimeRequirement> Collect(VerifiedModule module, RuntimeArtifactKind artifactKind,
		out bool hasUnprovableAbsence)
	{
		ArgumentNullException.ThrowIfNull(module);
		return CollectBodies(module.Plan.Bodies.Select(body => (body.Name, body.Graph)),
			module.Target.Triple, module.Target.PointerBytes, artifactKind, out hasUnprovableAbsence);
	}

	internal static ImmutableArray<RuntimeRequirement> CollectBodies(
		IEnumerable<(string Name, MirBody Graph)> bodies, string targetTriple, int pointerBytes,
		RuntimeArtifactKind artifactKind, out bool hasUnprovableAbsence)
	{
		var allocatorBodies = new SortedSet<string>(StringComparer.Ordinal);
		var deallocatorBodies = new SortedSet<string>(StringComparer.Ordinal);
		var panicBodies = new SortedSet<string>(StringComparer.Ordinal);
		hasUnprovableAbsence = false;
		foreach (var (bodyName, graph) in bodies)
		{
			var flow = MirControlFlow.Create(graph);
			if (flow is null)
			{
				hasUnprovableAbsence = true;
				allocatorBodies.Add(bodyName);
				deallocatorBodies.Add(bodyName);
				panicBodies.Add(bodyName);
				continue;
			}

			foreach (var block in graph.Blocks)
			{
				if (!flow.IsReachable(block.Id))
					continue;

				foreach (var instruction in block.Instructions)
				{
					if (instruction is MirHeapReserve or MirStringConcatenation or MirStringClone)
					{
						allocatorBodies.Add(bodyName);
						panicBodies.Add(bodyName);
					}
					if (instruction is MirFormatStringFinish)
					{
						allocatorBodies.Add(bodyName);
						deallocatorBodies.Add(bodyName);
						panicBodies.Add(bodyName);
					}
					if (instruction is MirStringAsCString)
					{
						panicBodies.Add(bodyName);
					}
					if (instruction is MirDestroyOld destroy && HasRelease(destroy.Operations))
						deallocatorBodies.Add(bodyName);
					if (instruction is MirDiscardOwner discard && HasRelease(discard.Operations))
						deallocatorBodies.Add(bodyName);
				}

				if (block.Terminator is MirTrap)
					panicBodies.Add(bodyName);
				if (block.Terminator is MirReturn ret && HasRelease(ret.CleanupOperations))
					deallocatorBodies.Add(bodyName);
				foreach (var edge in MirControlFlow.Successors(block.Terminator))
				{
					if (HasRelease(edge.CleanupOperations))
						deallocatorBodies.Add(bodyName);
				}
			}
		}

		var targetCompatibility = targetTriple + "/" + pointerBytes;
		return FromSignals(OriginFor(artifactKind, allocatorBodies, targetCompatibility), targetCompatibility,
			pointerBytes, allocatorBodies.Count > 0, allocatorBodies.Count > 0 && deallocatorBodies.Count > 0,
			panicBodies.Count > 0, hasUnprovableAbsence,
			OriginFor(artifactKind, deallocatorBodies, targetCompatibility),
			OriginFor(artifactKind, panicBodies, targetCompatibility));
	}

	internal static ImmutableArray<RuntimeRequirement> FromSignals(string origin, string targetCompatibility, int pointerBytes,
		bool requiresAllocator, bool requiresDeallocator, bool requiresPanic, bool unprovableAbsence = false,
		string? deallocatorOrigin = null, string? panicOrigin = null)
	{
		var suffix = "/" + pointerBytes;
		var target = targetCompatibility.EndsWith(suffix, StringComparison.Ordinal)
			? targetCompatibility
			: targetCompatibility + suffix;
		if (unprovableAbsence)
		{
			requiresAllocator = true;
			requiresDeallocator = true;
			requiresPanic = true;
		}

		var builder = ImmutableArray.CreateBuilder<RuntimeRequirement>();
		if (requiresAllocator)
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.DefaultAllocator, CurrentContractRevision,
				AllocatorSignature, target, origin, AllocatorAdapterSymbol));
		if (requiresDeallocator)
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.DefaultDeallocator, CurrentContractRevision,
				DeallocatorSignature, target, deallocatorOrigin ?? origin, DeallocatorAdapterSymbol));
		if (requiresPanic)
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.PanicHandler, CurrentContractRevision,
				PanicSignature, target, panicOrigin ?? origin, PanicAdapterSymbol));
		return builder.ToImmutable();
	}

	internal static RuntimeRequirementSnapshot Snapshot(VerifiedModule module, RuntimeArtifactKind artifactKind)
	{
		ArgumentNullException.ThrowIfNull(module);
		var requirements = Collect(module, artifactKind, out var unprovable);
		return new RuntimeRequirementSnapshot("module:" + module.Target.Triple, module.Target.Triple,
			module.Target.PointerBytes, requirements, unprovable);
	}

	private static string OriginFor(RuntimeArtifactKind artifactKind, SortedSet<string> bodies, string targetCompatibility)
	{
		if (bodies.Count == 0)
			return $"{artifactKind}:none:{targetCompatibility}";

		return $"{artifactKind}:{string.Join('|', bodies)}:{targetCompatibility}";
	}

	private static bool HasRelease(ImmutableArray<MirBoundCleanupStep> operations)
	{
		return operations.Any(operation => operation.Step.Kind is MirDropStepKind.ReleaseBacking or MirDropStepKind.ReleaseStringPayload);
	}
}

/// <summary>
/// Resolves explicit provider names against linked semantic definitions.
/// Names are never interpreted from runtime strings or reflection.
/// </summary>
internal static class RuntimeProviderResolver
{
	internal static RuntimeProviderReference ResolveAllocator(BindingContext context, string requested,
		RuntimeTargetFacts facts, out string? error)
	{
		ArgumentNullException.ThrowIfNull(context);
		var targetCompatibility = facts.TargetTriple + "/" + facts.PointerBytes;
		var matches = new List<StructTypeSymbol>();
		foreach (var (key, type) in context.StructTypes)
		{
			var simpleName = type.Name.Contains('.') ? type.Name[(type.Name.LastIndexOf('.') + 1)..] : type.Name;
			if (string.Equals(key, requested, StringComparison.Ordinal)
				|| string.Equals(type.Name, requested, StringComparison.Ordinal)
				|| string.Equals(simpleName, requested, StringComparison.Ordinal))
				matches.Add(type);
		}

		error = null;
		var hasDefinition = matches.Count == 1;
		var isDuplicate = matches.Count > 1 && matches.Select(type => type.Identity).Distinct().Count() > 1;
		var structType = hasDefinition ? matches[0] : null;
		var conforming = false;
		var defaultable = true;
		if (structType is not null)
		{
			var allocatorContract = context.ProtocolTypes.Values.FirstOrDefault(protocol =>
				string.Equals(protocol.Name, "Allocator", StringComparison.Ordinal)
				|| protocol.Name.EndsWith(".Allocator", StringComparison.Ordinal));
			conforming = allocatorContract is not null && context.TypeSatisfiesContract(structType, allocatorContract);
			var defaultPlan = new DefaultabilityAnalyzer().GetDefaultPlan(structType, GeneralFormationContext.Instance, SafetyTier.Safe);
			defaultable = defaultPlan.IsEligible;
		}

		if (matches.Count == 0)
			error = $"DefaultAllocator provider '{requested}' has no linked type definition.";
		else if (matches.Count > 1)
			error = $"DefaultAllocator provider '{requested}' is ambiguous or has duplicate definitions.";
		else if (structType is not null && structType.Visibility is not (Visibility.Public or Visibility.Internal))
			error = $"DefaultAllocator provider '{requested}' is not accessible.";
		else if (!conforming)
			error = $"DefaultAllocator provider '{requested}' does not conform to the allocator contract.";
		else if (!defaultable)
			error = $"DefaultAllocator provider '{requested}' is not defaultable.";

		var definition = new RuntimeProviderDefinition(requested, RuntimeHookFamily.DefaultAllocator,
			facts.TargetTriple, facts.PointerBytes, RuntimeRequirementCollector.AllocatorSignature,
			RuntimeRequirementCollector.CurrentContractRevision, targetCompatibility,
			IsResolved: structType is not null, IsAccessible: structType is null
				|| structType.Visibility is Visibility.Public or Visibility.Internal,
			IsAmbiguous: matches.Count > 1, IsDuplicate: isDuplicate, IsConforming: conforming,
			IsDefaultable: defaultable, IsCallable: true, HasRequiredSignature: conforming,
			HasSupportedCallingConvention: true, ReturnsNormally: true, VerifiedNonReturning: false,
			AllocationFree: false, HostedRuntime: false, ToolchainAbiMode: facts.ToolchainAbiMode);
		return new RuntimeProviderReference(RuntimeHookFamily.DefaultAllocator, requested,
			RuntimeRequirementCollector.AllocatorAdapterSymbol, RuntimeRequirementCollector.AllocatorSignature,
			RuntimeRequirementCollector.CurrentContractRevision, facts.TargetTriple, facts.PointerBytes,
			ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: false, HostedRuntime: false,
			Definition: definition, ToolchainAbiMode: facts.ToolchainAbiMode);
	}

	internal static RuntimeProviderReference ResolvePanic(BindingContext context, string requested,
		RuntimeTargetFacts facts, out string? error)
	{
		ArgumentNullException.ThrowIfNull(context);
		var targetCompatibility = facts.TargetTriple + "/" + facts.PointerBytes;
		var matches = new List<(FunctionSymbol Symbol, FunctionDeclarationSyntax Declaration, string QualifiedName)>();
		foreach (var (declaration, symbol) in context.DeclaredFunctionSymbols)
		{
			var unit = symbol.DeclaringUnit ?? (context.SymbolUnits.TryGetValue(symbol.Name, out var mapped) ? mapped : null);
			var namespaceName = unit?.NamespaceDeclaration?.Name;
			var qualified = string.IsNullOrWhiteSpace(namespaceName)
				? declaration.Name
				: namespaceName + "." + declaration.Name;
			if (!string.Equals(qualified, requested, StringComparison.Ordinal)
				&& !string.Equals(declaration.Name, requested, StringComparison.Ordinal))
				continue;
			matches.Add((symbol, declaration, qualified));
		}

		error = null;
		var function = matches.Count == 1 ? matches[0] : default;
		var hasDefinition = matches.Count == 1;
		var signatureMatches = hasDefinition && HasPanicSignature(function.Symbol);
		var conventionSupported = !hasDefinition || function.Symbol.CallingConvention is null or "C" or "system";
		var accessible = !hasDefinition || function.Symbol.Visibility is Visibility.Public or Visibility.Internal;
		if (matches.Count == 0)
			error = $"PanicHandler provider '{requested}' has no linked callable definition.";
		else if (matches.Count > 1)
			error = $"PanicHandler provider '{requested}' is ambiguous or has duplicate definitions.";
		else if (!accessible)
			error = $"PanicHandler provider '{requested}' is not accessible.";
		else if (!signatureMatches)
			error = $"PanicHandler provider '{requested}' does not have the required panic hook signature.";
		else if (!conventionSupported)
			error = $"PanicHandler provider '{requested}' uses an unsupported calling convention.";

		var returnsNormally = !hasDefinition || function.Symbol.ReturnType.Name != "noreturn";
		var verifiedNonReturning = hasDefinition && !returnsNormally;
		var definition = new RuntimeProviderDefinition(requested, RuntimeHookFamily.PanicHandler,
			facts.TargetTriple, facts.PointerBytes, RuntimeRequirementCollector.PanicSignature,
			RuntimeRequirementCollector.CurrentContractRevision, targetCompatibility,
			IsResolved: hasDefinition, IsAccessible: accessible, IsAmbiguous: matches.Count > 1,
			IsDuplicate: false, IsConforming: true, IsDefaultable: true, IsCallable: hasDefinition,
			HasRequiredSignature: signatureMatches, HasSupportedCallingConvention: conventionSupported,
			ReturnsNormally: returnsNormally, VerifiedNonReturning: verifiedNonReturning, AllocationFree: true,
			HostedRuntime: false, ToolchainAbiMode: facts.ToolchainAbiMode);
		return new RuntimeProviderReference(RuntimeHookFamily.PanicHandler, requested,
			RuntimeRequirementCollector.PanicAdapterSymbol, RuntimeRequirementCollector.PanicSignature,
			RuntimeRequirementCollector.CurrentContractRevision, facts.TargetTriple, facts.PointerBytes,
			ReturnsNormally: returnsNormally, VerifiedNonReturning: verifiedNonReturning, AllocationFree: true,
			HostedRuntime: false, Definition: definition, ToolchainAbiMode: facts.ToolchainAbiMode);
	}

	private static bool HasPanicSignature(FunctionSymbol symbol)
	{
		if (symbol.Parameters.Count != 5)
			return false;

		var returnName = symbol.ReturnType.Name;
		if (returnName is not ("void" or "noreturn"))
			return false;

		var parameters = symbol.Parameters;
		return parameters[0].Type.Name is "int" or "i32"
			&& parameters[1].Type is RawPointerTypeSymbol or PointerTypeSymbol
			&& parameters[2].Type.Name is "usize" or "uintptr" or "nuint" or "nint"
			&& parameters[3].Type is RawPointerTypeSymbol or PointerTypeSymbol
			&& parameters[4].Type.Name is "usize" or "uintptr" or "nuint" or "nint";
	}
}

/// <summary>
/// Resolves independent allocator and panic families against final inputs.
/// Explicit invalid selections never fall back to hosted defaults; freestanding
/// paths never acquire hidden hosted imports.
/// </summary>
internal static class RuntimePlanResolver
{
	/// <summary>
	/// Validates retained requirement shapes and explicit provider definitions
	/// without resolving implicit final-link defaults. Tooling can therefore
	/// reject invalid definitions while deferring provider selection to the
	/// final application link.
	/// </summary>
	internal static RuntimePlanResolution ValidateConfiguration(IEnumerable<RuntimeRequirement>? requirements,
		FinalRuntimeInputs? inputs)
	{
		var errors = new List<string>();
		var retained = (requirements ?? []).Where(requirement => requirement is not null).ToArray();
		ValidateRequirementShapes(retained, errors);
		if (inputs is null || !inputs.IsClosed)
		{
			errors.Add("Final runtime inputs are incomplete.");
			return Invalid(errors, retained);
		}

		ValidateSelection(inputs.Allocator, inputs, errors, "allocator");
		ValidateSelection(inputs.Panic, inputs, errors, "panic");
		var valid = errors.Count == 0;
		return new RuntimePlanResolution(valid, errors.ToImmutableArray(), valid ? retained.ToImmutableArray() : [],
			[], [], false, HasDeferredFinalLinkDemands: retained.Length > 0);
	}

	internal static RuntimePlanResolution Resolve(IEnumerable<RuntimeRequirement>? requirements, FinalRuntimeInputs? inputs)
	{
		var errors = new List<string>();
		var retained = (requirements ?? []).Where(requirement => requirement is not null).ToArray();
		ValidateRequirementShapes(retained, errors);
		if (inputs is null || !inputs.IsClosed)
			return Invalid(errors.Count == 0 ? ["Final runtime inputs are incomplete."] : errors, retained);

		ValidateSelection(inputs.Allocator, inputs, errors, "allocator");
		ValidateSelection(inputs.Panic, inputs, errors, "panic");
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

	private static void ValidateRequirementShapes(RuntimeRequirement[] retained, List<string> errors)
	{
		foreach (var requirement in retained)
		{
			if (!requirement.IsClosed)
				errors.Add("Runtime requirement is not closed.");
		}

		foreach (var group in retained.Where(requirement => requirement.IsClosed).GroupBy(requirement => requirement.Family))
		{
			var first = group.First();
			var canonicalSignature = first.Family switch
			{
				RuntimeHookFamily.DefaultAllocator => RuntimeRequirementCollector.AllocatorSignature,
				RuntimeHookFamily.DefaultDeallocator => RuntimeRequirementCollector.DeallocatorSignature,
				RuntimeHookFamily.PanicHandler => RuntimeRequirementCollector.PanicSignature,
				_ => string.Empty
			};
			var canonicalSymbol = first.Family switch
			{
				RuntimeHookFamily.DefaultAllocator => RuntimeRequirementCollector.AllocatorAdapterSymbol,
				RuntimeHookFamily.DefaultDeallocator => RuntimeRequirementCollector.DeallocatorAdapterSymbol,
				RuntimeHookFamily.PanicHandler => RuntimeRequirementCollector.PanicAdapterSymbol,
				_ => string.Empty
			};
			if (group.Any(requirement => requirement.ContractRevision != first.ContractRevision
				|| !string.Equals(requirement.SignatureAbiKey, first.SignatureAbiKey, StringComparison.Ordinal)
				|| !string.Equals(requirement.TargetCompatibility, first.TargetCompatibility, StringComparison.Ordinal)))
				errors.Add($"Runtime family '{first.Family}' has conflicting hook contract requirements.");
			var canonicalHookImports = RuntimeRequirementCollector.RequiredHookImportsFor(first.Family);
			var canonicalTypeIdentities = RuntimeRequirementCollector.RequiredTypeIdentitiesFor(first.Family);
			if (group.Any(requirement => !string.Equals(requirement.SignatureAbiKey, canonicalSignature, StringComparison.Ordinal)
				|| !string.Equals(requirement.RequiredSymbolIdentity, canonicalSymbol, StringComparison.Ordinal)
				|| requirement.ContractRevision != RuntimeRequirementCollector.CurrentContractRevision
				|| !requirement.RequiredHookImports.SequenceEqual(canonicalHookImports, StringComparer.Ordinal)
				|| !requirement.RequiredTypeIdentities.SequenceEqual(canonicalTypeIdentities, StringComparer.Ordinal)))
				errors.Add($"Runtime family '{first.Family}' does not use the canonical ABI or contract revision.");
		}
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

		if (!provider.IsClosed)
		{
			errors.Add($"Explicit {label} provider is not closed.");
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
		ValidateProviderDefinition(provider, inputs.TargetFacts, errors, label);
		if (provider is { Family: RuntimeHookFamily.PanicHandler, ReturnsNormally: false, VerifiedNonReturning: false })
			errors.Add("Unchecked panic handler cannot be annotated or treated as non-returning.");
	}

	private static bool ProviderMatchesFacts(RuntimeProviderReference provider, RuntimeTargetFacts facts)
	{
		return provider.IsClosed
			&& string.Equals(provider.TargetTriple, facts.TargetTriple, StringComparison.Ordinal)
			&& provider.PointerBytes == facts.PointerBytes;
	}

	private static bool ValidateProviderDefinition(RuntimeProviderReference provider, RuntimeTargetFacts facts,
		List<string> errors, string label)
	{
		if (provider.Definition is not { } definition)
		{
			errors.Add($"Explicit {label} provider definition was not resolved against linked definitions.");
			return false;
		}

		var identityMatches = string.Equals(definition.ProviderIdentity, provider.ProviderIdentity, StringComparison.Ordinal);
		var targetMatches = string.Equals(definition.TargetTriple, provider.TargetTriple, StringComparison.Ordinal)
			&& definition.PointerBytes == provider.PointerBytes
			&& string.Equals(definition.TargetTriple, facts.TargetTriple, StringComparison.Ordinal)
			&& definition.PointerBytes == facts.PointerBytes
			&& string.Equals(definition.TargetCompatibility, facts.TargetTriple + "/" + facts.PointerBytes, StringComparison.Ordinal);
		var contractMatches = string.Equals(definition.AbiKey, provider.AbiKey, StringComparison.Ordinal)
			&& definition.ContractRevision == provider.ContractRevision
			&& definition.Family == provider.Family
			&& string.Equals(definition.ToolchainAbiMode, provider.ToolchainAbiMode, StringComparison.Ordinal)
			&& string.Equals(provider.ToolchainAbiMode, facts.ToolchainAbiMode, StringComparison.Ordinal);
		if (!identityMatches || !targetMatches || !contractMatches)
		{
			errors.Add($"Explicit {label} provider metadata disagrees with its resolved linked definition.");
			return false;
		}

		if (!definition.IsResolved)
		{
			errors.Add($"Explicit {label} provider symbol '{provider.ProviderIdentity}' has no linked definition.");
			return false;
		}

		if (!definition.IsAccessible)
		{
			errors.Add($"Explicit {label} provider '{provider.ProviderIdentity}' is not accessible at the final link.");
			return false;
		}

		if (definition.IsAmbiguous)
		{
			errors.Add($"Explicit {label} provider '{provider.ProviderIdentity}' is ambiguous.");
			return false;
		}

		if (definition.IsDuplicate)
		{
			errors.Add($"Explicit {label} provider '{provider.ProviderIdentity}' has duplicate linked definitions.");
			return false;
		}

		if (definition.IsRecursiveProvider)
		{
			errors.Add($"Explicit {label} provider '{provider.ProviderIdentity}' recursively depends on its own runtime family.");
			return false;
		}

		if (!definition.IsConforming || !definition.IsDefaultable || !definition.IsCallable
			|| !definition.HasRequiredSignature || !definition.HasSupportedCallingConvention)
		{
			errors.Add($"Explicit {label} provider '{provider.ProviderIdentity}' has the wrong symbol kind, signature, calling convention, conformance, or defaultability.");
			return false;
		}

		if (!definition.IsUsableFor(provider.Family))
		{
			errors.Add($"Explicit {label} provider '{provider.ProviderIdentity}' violates the panic failure contract.");
			return false;
		}

		return true;
	}

	private static RuntimeProviderBinding? ResolveFamily(RuntimeHookFamily family, RuntimeRequirement requirement,
		FinalRuntimeInputs inputs, List<string> errors)
	{
		if (family == RuntimeHookFamily.PanicHandler)
		{
			var selection = inputs.Panic;
			if (selection.Kind == RuntimeSelectionKind.Explicit && selection.Provider is { } explicitProvider)
			{
				if (!ValidateExplicitProvider(explicitProvider, requirement, inputs, errors, "panic"))
					return null;
				if (inputs.Environment == RuntimeEnvironmentKind.Freestanding && !explicitProvider.AllocationFree)
					errors.Add("Freestanding panic handler must be allocation-free.");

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
			if (family == RuntimeHookFamily.DefaultDeallocator
				&& allocatorProvider.Family == RuntimeHookFamily.DefaultAllocator)
			{
				if (allocatorProvider.Definition is not { } allocatorDefinition)
				{
					errors.Add("Explicit allocator provider definition was not resolved against linked definitions.");
					return null;
				}

				var deallocatorDefinition = allocatorDefinition with
				{
					Family = RuntimeHookFamily.DefaultDeallocator,
					AbiKey = requirement.SignatureAbiKey
				};
				allocatorProvider = allocatorProvider with
				{
					Family = RuntimeHookFamily.DefaultDeallocator,
					AbiKey = requirement.SignatureAbiKey,
					SymbolIdentity = requirement.RequiredSymbolIdentity,
					Definition = deallocatorDefinition
				};
			}

			if (!ValidateExplicitProvider(allocatorProvider, requirement, inputs, errors, "allocator"))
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
		FinalRuntimeInputs inputs, List<string> errors, string label)
	{
		var facts = inputs.TargetFacts;
		if (!ProviderMatchesFacts(provider, facts))
		{
			errors.Add($"Explicit {label} provider does not match the final target facts.");
			return false;
		}

		if (!ValidateProviderDefinition(provider, facts, errors, label))
			return false;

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
