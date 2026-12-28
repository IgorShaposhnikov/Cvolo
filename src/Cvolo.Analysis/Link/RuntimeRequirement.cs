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
	/// <summary>
	/// The runtime allocation hook family.
	/// </summary>
	DefaultAllocator,

	/// <summary>
	/// The runtime deallocation hook family.
	/// </summary>
	DefaultDeallocator,

	/// <summary>
	/// The panic and trap hook family.
	/// </summary>
	PanicHandler
}

/// <summary>
/// The kind of final artifact that carries retained runtime requirements.
/// </summary>
internal enum RuntimeArtifactKind
{
	/// <summary>
	/// A source module final artifact.
	/// </summary>
	Source,

	/// <summary>
	/// A compiled object artifact.
	/// </summary>
	Object,

	/// <summary>
	/// An LLVM bitcode artifact.
	/// </summary>
	Bitcode,

	/// <summary>
	/// An imported package artifact.
	/// </summary>
	Package,

	/// <summary>
	/// A final executable artifact.
	/// </summary>
	Executable
}

/// <summary>
/// The runtime environment available to the final artifact.
/// </summary>
internal enum RuntimeEnvironmentKind
{
	/// <summary>
	/// The artifact runs with a hosted runtime that provides standard hooks.
	/// </summary>
	Hosted,

	/// <summary>
	/// The artifact runs without a hosted runtime and requires explicit providers.
	/// </summary>
	Freestanding
}

/// <summary>
/// Whether a runtime family has no provider or an explicit provider.
/// </summary>
internal enum RuntimeSelectionKind
{
	/// <summary>
	/// No provider was selected for the runtime family.
	/// </summary>
	Absent,

	/// <summary>
	/// An explicit provider was selected for the runtime family.
	/// </summary>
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
		if (family == RuntimeHookFamily.PanicHandler)
		{
			if (ReturnsNormally)
			{
				if (IsRecursiveProvider || HasEscapingProviderState)
					return false;
			}
			else if (!VerifiedNonReturning)
			{
				return false;
			}
		}

		if (!IsResolved)
			return false;

		if (!IsAccessible)
			return false;

		if (IsAmbiguous)
			return false;

		if (IsDuplicate)
			return false;

		if (!IsConforming)
			return false;

		if (!IsDefaultable)
			return false;

		if (!IsCallable)
			return false;

		if (!HasRequiredSignature)
			return false;

		if (!HasSupportedCallingConvention)
			return false;

		if (IsRecursiveProvider)
			return false;

		if (HasEscapingProviderState)
			return false;

		return true;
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
	/// <summary>
	/// Checks that every required provider identity and target fact is populated.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (!Enum.IsDefined(Family))
				return false;

			if (string.IsNullOrWhiteSpace(ProviderIdentity))
				return false;

			if (string.IsNullOrWhiteSpace(SymbolIdentity))
				return false;

			if (string.IsNullOrWhiteSpace(AbiKey))
				return false;

			if (ContractRevision <= 0)
				return false;

			if (string.IsNullOrWhiteSpace(TargetTriple))
				return false;

			if (PointerBytes <= 0)
				return false;

			return true;
		}
	}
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

	/// <summary>
	/// Checks that every required demand identity, compatibility value, and canonical hook list is populated.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (!Enum.IsDefined(Family))
				return false;

			if (ContractRevision <= 0)
				return false;

			if (string.IsNullOrWhiteSpace(SignatureAbiKey))
				return false;

			if (string.IsNullOrWhiteSpace(TargetCompatibility))
				return false;

			if (string.IsNullOrWhiteSpace(OriginBodyOrArtifact))
				return false;

			if (string.IsNullOrWhiteSpace(RequiredSymbolIdentity))
				return false;

			if (RequiredHookImports is not { IsDefault: false, Length: > 0 })
				return false;

			if (RequiredTypeIdentities is not { IsDefault: false, Length: > 0 })
				return false;

			return true;
		}
	}
}

/// <summary>
/// Final allocator selection: absence and an explicit invalid provider are
/// distinct states and are never collapsed into a hosted fallback.
/// </summary>
internal sealed record AllocatorSelection(RuntimeSelectionKind Kind, RuntimeProviderReference? Provider)
{
	internal static AllocatorSelection Absent { get; } = new(RuntimeSelectionKind.Absent, null);

	/// <summary>
	/// Creates an explicit allocator selection for a resolved provider reference.
	/// </summary>
	/// <param name="provider">
	/// The provider reference selected explicitly by the caller.
	/// </param>
	/// <returns>
	/// An explicit allocator selection bound to the provider.
	/// </returns>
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

	/// <summary>
	/// Creates an explicit panic handler selection for a resolved provider reference.
	/// </summary>
	/// <param name="provider">
	/// The provider reference selected explicitly by the caller.
	/// </param>
	/// <returns>
	/// An explicit panic selection bound to the provider.
	/// </returns>
	internal static PanicSelection Explicit(RuntimeProviderReference provider)
	{
		ArgumentNullException.ThrowIfNull(provider);

		return new PanicSelection(RuntimeSelectionKind.Explicit, provider);
	}
}

/// <summary>
/// Verified target layout, ABI, and feature facts used by runtime provider validation.
/// </summary>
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

	internal int EffectivePointerAlignmentBytes
	{
		get => PointerAlignmentBytes > 0 ? PointerAlignmentBytes : ResolvePointerAlignment();
	}

	internal int EffectiveFunctionPointerBytes => FunctionPointerBytes > 0 ? FunctionPointerBytes : PointerBytes;
	internal int EffectiveFunctionPointerAlignmentBytes => FunctionPointerAlignmentBytes > 0
		? FunctionPointerAlignmentBytes
		: EffectivePointerAlignmentBytes;

	internal TargetEndianness EffectiveEndianness
	{
		get => Endianness != TargetEndianness.Unknown ? Endianness : InferEndianness();
	}

	internal ImmutableArray<string> EffectiveCallingConventions
	{
		get
		{
			if (SupportedCallingConventions is { IsDefault: false } conventions && conventions.Length > 0)
			{
				return conventions;
			}

			return ImmutableArray.Create("C", "system");
		}
	}

	internal string TargetIdentityKey => $"{TargetTriple}/{PointerBytes}/{DataLayout}/{ToolchainAbiMode}/{PlainCharSignedness}/{EffectiveEndianness}";

	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(TargetTriple))
				return false;

			if (PointerBytes is not (4 or 8))
				return false;

			if (string.IsNullOrWhiteSpace(DataLayout))
				return false;

			if (string.IsNullOrWhiteSpace(ToolchainAbiMode))
				return false;

			var target = TargetContext.Create(TargetTriple, PointerBytes, DataLayout);
			if (!target.IsLayoutSupported)
				return false;

			if (EffectiveEndianness != TargetEndianness.Little)
				return false;

			var canonical = CompilationTargetProfile.ResolveDataLayout(TargetTriple, PointerBytes);
			if (canonical is not null && !string.Equals(canonical, DataLayout, StringComparison.Ordinal))
				return false;

			if (EffectiveNativeIntegerBytes <= 0)
				return false;

			if (!IsPowerOfTwo(EffectivePointerAlignmentBytes))
				return false;

			if (!IsPowerOfTwo(EffectiveFunctionPointerAlignmentBytes))
				return false;

			if (EffectiveFunctionPointerBytes <= 0)
				return false;

			return EffectiveCallingConventions.Contains("C", StringComparer.Ordinal);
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

		if (!target.IsLayoutSupported)
			return false;

		if (target.Endianness != TargetEndianness.Little)
			return false;

		if (string.IsNullOrWhiteSpace(target.DataLayout))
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

	/// <summary>
	/// Infers the target endianness from the data-layout prefix when no explicit value is recorded.
	/// </summary>
	/// <returns>
	/// The endianness encoded by the data layout, or <see cref="TargetEndianness.Unknown"/> when absent.
	/// </returns>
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

	/// <summary>
	/// Resolves the pointer alignment from the data layout, falling back to the pointer width.
	/// </summary>
	/// <returns>
	/// The pointer alignment in bytes.
	/// </returns>
	private int ResolvePointerAlignment()
	{
		if (!string.IsNullOrWhiteSpace(DataLayout))
		{
			foreach (var component in DataLayout.Split('-'))
			{
				var parts = component.Split(':');
				if (parts.Length < 3 || parts[0] is not ("p" or "p0"))
					continue;

				if (!int.TryParse(parts[1], out var bits))
					continue;

				if (bits != PointerBytes * 8)
					continue;

				if (!int.TryParse(parts[2], out var alignmentBits))
					continue;

				if (alignmentBits <= 0 || alignmentBits % 8 != 0)
					continue;

				return alignmentBits / 8;
			}
		}

		return PointerBytes;
	}

	/// <summary>
	/// Reports whether a positive integer is an exact power of two.
	/// </summary>
	/// <param name="value">
	/// The integer to test.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the value is positive and a power of two; otherwise <see langword="false"/>.
	/// </returns>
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
	/// <summary>
	/// Checks that every runtime input record and the nested target facts are complete.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (!Enum.IsDefined(ArtifactKind))
				return false;

			if (!Enum.IsDefined(Environment))
				return false;

			if (Allocator is null)
				return false;

			if (Panic is null)
				return false;

			return TargetFacts is { IsClosed: true };
		}
	}

	/// <summary>
	/// Exact deterministic revision of the selected runtime artifact,
	/// environment, allocator/panic providers and target facts. Changing any
	/// provider selection or target input changes this revision and
	/// invalidates dependent adapter receipts.
	/// </summary>
	internal string Revision
	{
		get => $"{ArtifactKind}|{Environment}|{Describe(Allocator)}|{Describe(Panic)}|{TargetFacts.TargetIdentityKey}|{TargetFacts.SupportsAllocationFreeTrap}|{TargetFacts.EffectiveNativeIntegerBitWidth}";
	}

	/// <summary>
	/// Serializes an allocator selection kind and provider into the revision key.
	/// </summary>
	/// <param name="selection">
	/// The allocator selection to describe.
	/// </param>
	/// <returns>
	/// The textual selection key.
	/// </returns>
	private static string Describe(AllocatorSelection selection)
	{
		return $"{selection.Kind}:{DescribeProvider(selection.Provider)}";
	}

	/// <summary>
	/// Serializes a panic selection kind and provider into the revision key.
	/// </summary>
	/// <param name="selection">
	/// The panic selection to describe.
	/// </param>
	/// <returns>
	/// The textual selection key.
	/// </returns>
	private static string Describe(PanicSelection selection)
	{
		return $"{selection.Kind}:{DescribeProvider(selection.Provider)}";
	}

	/// <summary>
	/// Serializes the resolved provider identity fields into the revision key.
	/// </summary>
	/// <param name="provider">
	/// The selected provider reference, or <see langword="null"/> when absent.
	/// </param>
	/// <returns>
	/// The textual provider key or the absent sentinel.
	/// </returns>
	private static string DescribeProvider(RuntimeProviderReference? provider)
	{
		if (provider is null)
			return "none";

		return $"{provider.ProviderIdentity}:{provider.SymbolIdentity}:{provider.AbiKey}:{provider.ContractRevision}:{provider.TargetTriple}:{provider.PointerBytes}";
	}
}

/// <summary>
/// A resolved provider bound to one runtime hook family for a final artifact.
/// </summary>
internal sealed record RuntimeProviderBinding(
	RuntimeHookFamily Family,
	RuntimeProviderReference Provider,
	bool IsDefault,
	bool IsTargetTrap);

/// <summary>
/// Enforcement behavior generated for one runtime provider adapter.
/// </summary>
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

	/// <summary>
	/// Throws an invalid-operation exception carrying all recorded resolution errors.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// The plan is not valid.
	/// </exception>
	internal void RequireValid()
	{
		if (!IsValid)
			throw new InvalidOperationException(string.Join(Environment.NewLine, Errors));
	}
}

/// <summary>
/// An immutable snapshot of runtime requirements retained by one producer for one target.
/// </summary>
internal sealed record RuntimeRequirementSnapshot(
	string ProducerIdentity,
	string TargetTriple,
	int PointerBytes,
	ImmutableArray<RuntimeRequirement> Requirements,
	bool HasUnprovableAbsence = false)
{
	/// <summary>
	/// Checks that the snapshot producer, target facts, and retained requirements are complete.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(ProducerIdentity))
				return false;

			if (string.IsNullOrWhiteSpace(TargetTriple))
				return false;

			if (PointerBytes is not (4 or 8))
				return false;

			if (Requirements.IsDefault)
				return false;

			return Requirements.All(requirement => requirement is { IsClosed: true });
		}
	}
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

	/// <summary>
	/// Collects the runtime hook requirements of a verified module's source artifact.
	/// </summary>
	/// <param name="module">
	/// The verified module whose reachable bodies are inspected.
	/// </param>
	/// <returns>
	/// The retained runtime requirements in canonical family order.
	/// </returns>
	internal static ImmutableArray<RuntimeRequirement> Collect(VerifiedModule module)
	{
		return Collect(module, RuntimeArtifactKind.Source, out _);
	}

	/// <summary>
	/// Collects the runtime hook requirements of a verified module for one artifact kind.
	/// </summary>
	/// <param name="module">
	/// The verified module whose reachable bodies are inspected.
	/// </param>
	/// <param name="artifactKind">
	/// The final artifact kind recorded in the requirement origin.
	/// </param>
	/// <returns>
	/// The retained runtime requirements in canonical family order.
	/// </returns>
	internal static ImmutableArray<RuntimeRequirement> Collect(VerifiedModule module, RuntimeArtifactKind artifactKind)
	{
		return Collect(module, artifactKind, out _);
	}

	/// <summary>
	/// Collects the runtime hook requirements of a verified module and reports unprovable flow evidence.
	/// </summary>
	/// <param name="module">
	/// The verified module whose reachable bodies are inspected.
	/// </param>
	/// <param name="artifactKind">
	/// The final artifact kind recorded in the requirement origin.
	/// </param>
	/// <param name="hasUnprovableAbsence">
	/// Receives whether any body could not prove the absence of runtime hooks.
	/// </param>
	/// <returns>
	/// The retained runtime requirements in canonical family order.
	/// </returns>
	internal static ImmutableArray<RuntimeRequirement> Collect(VerifiedModule module, RuntimeArtifactKind artifactKind,
		out bool hasUnprovableAbsence)
	{
		ArgumentNullException.ThrowIfNull(module);

		return CollectBodies(module.Plan.Bodies.Select(body => (body.Name, body.Graph)),
			module.Target.Triple, module.Target.PointerBytes, artifactKind, out hasUnprovableAbsence);
	}

	/// <summary>
	/// Collects runtime hook requirements from an explicit body graph sequence without a module wrapper.
	/// </summary>
	/// <param name="bodies">
	/// The named body graphs to inspect for runtime hook operations.
	/// </param>
	/// <param name="targetTriple">
	/// The target triple recorded in each requirement's target compatibility.
	/// </param>
	/// <param name="pointerBytes">
	/// The target pointer width recorded in each requirement's target compatibility.
	/// </param>
	/// <param name="artifactKind">
	/// The final artifact kind recorded in the requirement origin.
	/// </param>
	/// <param name="hasUnprovableAbsence">
	/// Receives whether any body could not prove the absence of runtime hooks.
	/// </param>
	/// <returns>
	/// The retained runtime requirements in canonical family order.
	/// </returns>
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
					{
						deallocatorBodies.Add(bodyName);
					}

					if (instruction is MirDiscardOwner discard && HasRelease(discard.Operations))
					{
						deallocatorBodies.Add(bodyName);
					}
				}

				if (block.Terminator is MirTrap)
				{
					panicBodies.Add(bodyName);
				}

				if (block.Terminator is MirReturn ret && HasRelease(ret.CleanupOperations))
				{
					deallocatorBodies.Add(bodyName);
				}

				foreach (var edge in MirControlFlow.Successors(block.Terminator))
				{
					if (HasRelease(edge.CleanupOperations))
					{
						deallocatorBodies.Add(bodyName);
					}
				}
			}
		}

		var targetCompatibility = targetTriple + "/" + pointerBytes;

		return FromSignals(
			OriginFor(artifactKind, allocatorBodies, targetCompatibility),
			targetCompatibility,
			pointerBytes,
			allocatorBodies.Count > 0,
			allocatorBodies.Count > 0 && deallocatorBodies.Count > 0,
			panicBodies.Count > 0,
			hasUnprovableAbsence,
			OriginFor(artifactKind, deallocatorBodies, targetCompatibility),
			OriginFor(artifactKind, panicBodies, targetCompatibility));
	}

	/// <summary>
	/// Builds the canonical retained requirements from verified hook presence signals.
	/// </summary>
	/// <param name="origin">
	/// The default origin label used for any requirement without a specialized origin.
	/// </param>
	/// <param name="targetCompatibility">
	/// The target compatibility prefix to normalize with the pointer width.
	/// </param>
	/// <param name="pointerBytes">
	/// The target pointer width in bytes.
	/// </param>
	/// <param name="requiresAllocator">
	/// Whether an allocator requirement must be emitted.
	/// </param>
	/// <param name="requiresDeallocator">
	/// Whether a deallocator requirement must be emitted.
	/// </param>
	/// <param name="requiresPanic">
	/// Whether a panic handler requirement must be emitted.
	/// </param>
	/// <param name="unprovableAbsence">
	/// When <see langword="true"/>, all three hook families are required.
	/// </param>
	/// <param name="deallocatorOrigin">
	/// The specialized deallocator origin, or <see langword="null"/> to reuse the default origin.
	/// </param>
	/// <param name="panicOrigin">
	/// The specialized panic origin, or <see langword="null"/> to reuse the default origin.
	/// </param>
	/// <returns>
	/// The retained runtime requirements in canonical family order.
	/// </returns>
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
		{
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.DefaultAllocator, CurrentContractRevision,
				AllocatorSignature, target, origin, AllocatorAdapterSymbol));
		}

		if (requiresDeallocator)
		{
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.DefaultDeallocator, CurrentContractRevision,
				DeallocatorSignature, target, deallocatorOrigin ?? origin, DeallocatorAdapterSymbol));
		}

		if (requiresPanic)
		{
			builder.Add(new RuntimeRequirement(RuntimeHookFamily.PanicHandler, CurrentContractRevision,
				PanicSignature, target, panicOrigin ?? origin, PanicAdapterSymbol));
		}

		return builder.ToImmutable();
	}

	/// <summary>
	/// Collects a module's runtime requirements and wraps them in a producer snapshot.
	/// </summary>
	/// <param name="module">
	/// The verified module whose requirements are retained.
	/// </param>
	/// <param name="artifactKind">
	/// The final artifact kind recorded in the requirement origin.
	/// </param>
	/// <returns>
	/// A closed runtime requirement snapshot for the module target.
	/// </returns>
	internal static RuntimeRequirementSnapshot Snapshot(VerifiedModule module, RuntimeArtifactKind artifactKind)
	{
		ArgumentNullException.ThrowIfNull(module);
		var requirements = Collect(module, artifactKind, out var hasUnprovableAbsence);

		return new RuntimeRequirementSnapshot("module:" + module.Target.Triple, module.Target.Triple,
			module.Target.PointerBytes, requirements, hasUnprovableAbsence);
	}

	/// <summary>
	/// Builds the canonical origin label for one artifact kind and body set.
	/// </summary>
	/// <param name="artifactKind">
	/// The final artifact kind recorded in the origin.
	/// </param>
	/// <param name="bodies">
	/// The sorted body names that triggered the requirement.
	/// </param>
	/// <param name="targetCompatibility">
	/// The target compatibility suffix of the origin.
	/// </param>
	/// <returns>
	/// The stable origin label.
	/// </returns>
	private static string OriginFor(RuntimeArtifactKind artifactKind, SortedSet<string> bodies, string targetCompatibility)
	{
		if (bodies.Count == 0)
			return $"{artifactKind}:none:{targetCompatibility}";

		return $"{artifactKind}:{string.Join('|', bodies)}:{targetCompatibility}";
	}

	/// <summary>
	/// Checks whether a cleanup operation sequence contains a deallocating drop step.
	/// </summary>
	/// <param name="operations">
	/// The cleanup operations to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a release step is present; otherwise <see langword="false"/>.
	/// </returns>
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
	/// <summary>
	/// Resolves an explicit allocator provider name against the linked struct type definitions.
	/// </summary>
	/// <param name="context">
	/// The binding context whose struct types, protocol types, and contract services are consulted.
	/// </param>
	/// <param name="requested">
	/// The provider name written by the caller.
	/// </param>
	/// <param name="facts">
	/// The verified target facts that constrain the resulting provider reference.
	/// </param>
	/// <param name="error">
	/// Receives the validation error when the provider cannot be selected, or <see langword="null"/> when it can.
	/// </param>
	/// <returns>
	/// The explicit provider reference carrying the resolved definition evidence.
	/// </returns>
	internal static RuntimeProviderReference ResolveAllocator(BindingContext context, string requested,
		RuntimeTargetFacts facts, out string? error)
	{
		ArgumentNullException.ThrowIfNull(context);

		var targetCompatibility = facts.TargetTriple + "/" + facts.PointerBytes;
		var matches = new List<StructTypeSymbol>();

		foreach (var (key, type) in context.StructTypes)
		{
			var simpleName = type.Name.Contains('.') ? type.Name[(type.Name.LastIndexOf('.') + 1)..] : type.Name;
			if (MatchesRequestedProviderName(key, type.Name, simpleName, requested))
			{
				matches.Add(type);
			}
		}

		error = null;
		var hasDefinition = matches.Count == 1;
		var isDuplicate = HasDuplicateProviderDefinitions(matches);
		var structType = hasDefinition ? matches[0] : null;
		var conforming = false;
		var defaultable = true;

		if (structType is not null)
		{
			var allocatorContract = context.ProtocolTypes.Values.FirstOrDefault(IsAllocatorProtocol);
			if (allocatorContract is not null)
			{
				conforming = context.TypeSatisfiesContract(structType, allocatorContract);
			}

			var defaultPlan = new DefaultabilityAnalyzer().GetDefaultPlan(structType, GeneralFormationContext.Instance, SafetyTier.Safe);
			defaultable = defaultPlan.IsEligible;
		}

		if (matches.Count == 0)
		{
			error = $"DefaultAllocator provider '{requested}' has no linked type definition.";
		}
		else if (matches.Count > 1)
		{
			error = $"DefaultAllocator provider '{requested}' is ambiguous or has duplicate definitions.";
		}
		else if (!IsAccessibleProvider(structType))
		{
			error = $"DefaultAllocator provider '{requested}' is not accessible.";
		}
		else if (!conforming)
		{
			error = $"DefaultAllocator provider '{requested}' does not conform to the allocator contract.";
		}
		else if (!defaultable)
		{
			error = $"DefaultAllocator provider '{requested}' is not defaultable.";
		}

		var definition = new RuntimeProviderDefinition(requested, RuntimeHookFamily.DefaultAllocator,
			facts.TargetTriple, facts.PointerBytes, RuntimeRequirementCollector.AllocatorSignature,
			RuntimeRequirementCollector.CurrentContractRevision, targetCompatibility,
			IsResolved: structType is not null, IsAccessible: IsAccessibleProvider(structType),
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

	/// <summary>
	/// Checks whether a linked struct type matches the requested provider by key, full name, or simple name.
	/// </summary>
	/// <param name="key">
	/// The registration key of the linked struct type.
	/// </param>
	/// <param name="typeName">
	/// The full name of the linked struct type.
	/// </param>
	/// <param name="simpleName">
	/// The simple name of the linked struct type.
	/// </param>
	/// <param name="requested">
	/// The provider name requested by the caller.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when one of the names matches; otherwise <see langword="false"/>.
	/// </returns>
	private static bool MatchesRequestedProviderName(string key, string typeName, string simpleName, string requested)
	{
		if (string.Equals(key, requested, StringComparison.Ordinal))
			return true;

		if (string.Equals(typeName, requested, StringComparison.Ordinal))
			return true;

		return string.Equals(simpleName, requested, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a resolved struct provider is absent or has public/internal accessibility.
	/// </summary>
	/// <param name="structType">
	/// The resolved struct provider, or <see langword="null"/> when no definition was linked.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the provider is accessible or absent; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsAccessibleProvider(StructTypeSymbol? structType)
	{
		if (structType is null)
			return true;

		return structType.Visibility is Visibility.Public or Visibility.Internal;
	}

	/// <summary>
	/// Checks whether matching provider types resolve to more than one distinct definition identity.
	/// </summary>
	/// <param name="matches">
	/// The linked struct types that matched the requested provider name.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when multiple distinct identities match; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasDuplicateProviderDefinitions(IReadOnlyList<StructTypeSymbol> matches)
	{
		if (matches.Count <= 1)
			return false;

		var distinctCount = matches
			.Select(type => type.Identity)
			.Distinct()
			.Count();

		return distinctCount > 1;
	}

	/// <summary>
	/// Checks whether a protocol type represents the built-in allocator contract.
	/// </summary>
	/// <param name="protocol">
	/// The protocol type to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the protocol is the allocator contract; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsAllocatorProtocol(ProtocolTypeSymbol protocol)
	{
		if (string.Equals(protocol.Name, "Allocator", StringComparison.Ordinal))
			return true;

		return protocol.Name.EndsWith(".Allocator", StringComparison.Ordinal);
	}

	/// <summary>
	/// Resolves an explicit panic handler provider name against the linked function definitions.
	/// </summary>
	/// <param name="context">
	/// The binding context whose declared functions, symbol units, and diagnostics are consulted.
	/// </param>
	/// <param name="requested">
	/// The provider name written by the caller.
	/// </param>
	/// <param name="facts">
	/// The verified target facts that constrain the resulting provider reference.
	/// </param>
	/// <param name="error">
	/// Receives the validation error when the provider cannot be selected, or <see langword="null"/> when it can.
	/// </param>
	/// <returns>
	/// The explicit provider reference carrying the resolved definition evidence.
	/// </returns>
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
			var matchesQualified = string.Equals(qualified, requested, StringComparison.Ordinal);
			var matchesSimple = string.Equals(declaration.Name, requested, StringComparison.Ordinal);
			if (!matchesQualified && !matchesSimple)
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
		{
			error = $"PanicHandler provider '{requested}' has no linked callable definition.";
		}
		else if (matches.Count > 1)
		{
			error = $"PanicHandler provider '{requested}' is ambiguous or has duplicate definitions.";
		}
		else if (!accessible)
		{
			error = $"PanicHandler provider '{requested}' is not accessible.";
		}
		else if (!signatureMatches)
		{
			error = $"PanicHandler provider '{requested}' does not have the required panic hook signature.";
		}
		else if (!conventionSupported)
		{
			error = $"PanicHandler provider '{requested}' uses an unsupported calling convention.";
		}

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

	/// <summary>
	/// Checks whether a panic handler function has the canonical five-parameter, non-returning signature.
	/// </summary>
	/// <param name="symbol">
	/// The linked function symbol to validate.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the signature matches the panic hook contract; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasPanicSignature(FunctionSymbol symbol)
	{
		if (symbol.Parameters.Count != 5)
			return false;

		var returnName = symbol.ReturnType.Name;
		if (returnName is not ("void" or "noreturn"))
			return false;

		var parameters = symbol.Parameters;
		if (parameters[0].Type.Name is not ("int" or "i32"))
			return false;

		if (parameters[1].Type is not (RawPointerTypeSymbol or PointerTypeSymbol))
			return false;

		if (parameters[2].Type.Name is not ("usize" or "uintptr" or "nuint" or "nint"))
			return false;

		if (parameters[3].Type is not (RawPointerTypeSymbol or PointerTypeSymbol))
			return false;

		return parameters[4].Type.Name is "usize" or "uintptr" or "nuint" or "nint";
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
		var retained = (requirements ?? [])
			.Where(requirement => requirement is not null)
			.ToArray();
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

	/// <summary>
	/// Resolves retained runtime requirements against final inputs, including implicit provider selection.
	/// </summary>
	/// <param name="requirements">
	/// The retained requirements to validate and bind, or <see langword="null"/> when none are retained.
	/// </param>
	/// <param name="inputs">
	/// The final runtime inputs used for provider selection, or <see langword="null"/> when incomplete.
	/// </param>
	/// <returns>
	/// The complete resolution result with bindings and adapter plans.
	/// </returns>
	internal static RuntimePlanResolution Resolve(IEnumerable<RuntimeRequirement>? requirements, FinalRuntimeInputs? inputs)
	{
		var errors = new List<string>();
		var retained = (requirements ?? [])
			.Where(requirement => requirement is not null)
			.ToArray();
		ValidateRequirementShapes(retained, errors);

		if (inputs is null || !inputs.IsClosed)
			return Invalid(errors.Count == 0 ? ["Final runtime inputs are incomplete."] : errors, retained);

		ValidateSelection(inputs.Allocator, inputs, errors, "allocator");
		ValidateSelection(inputs.Panic, inputs, errors, "panic");
		var byFamily = retained
			.Where(requirement => requirement.IsClosed)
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

	/// <summary>
	/// Validates that retained requirements are closed and that each family uses one canonical contract.
	/// </summary>
	/// <param name="retained">
	/// The retained requirements collected from the caller.
	/// </param>
	/// <param name="errors">
	/// The diagnostic error list receiving shape and contract violations.
	/// </param>
	private static void ValidateRequirementShapes(RuntimeRequirement[] retained, List<string> errors)
	{
		foreach (var requirement in retained)
		{
			if (!requirement.IsClosed)
			{
				errors.Add("Runtime requirement is not closed.");
			}
		}

		var closedGroups = retained
			.Where(requirement => requirement.IsClosed)
			.GroupBy(requirement => requirement.Family);

		foreach (var group in closedGroups)
		{
			var first = group.First();
			var canonicalSignature = GetCanonicalSignature(first.Family);
			var canonicalSymbol = GetCanonicalSymbol(first.Family);

			if (HasConflictingContract(group, first))
			{
				errors.Add($"Runtime family '{first.Family}' has conflicting hook contract requirements.");
			}

			var canonicalHookImports = RuntimeRequirementCollector.RequiredHookImportsFor(first.Family);
			var canonicalTypeIdentities = RuntimeRequirementCollector.RequiredTypeIdentitiesFor(first.Family);
			if (HasNonCanonicalContract(group, canonicalSignature, canonicalSymbol, canonicalHookImports, canonicalTypeIdentities))
			{
				errors.Add($"Runtime family '{first.Family}' does not use the canonical ABI or contract revision.");
			}
		}
	}

	/// <summary>
	/// Returns the canonical ABI signature for one runtime hook family.
	/// </summary>
	/// <param name="family">
	/// The runtime hook family whose signature is requested.
	/// </param>
	/// <returns>
	/// The canonical signature text, or an empty string for an unknown family.
	/// </returns>
	private static string GetCanonicalSignature(RuntimeHookFamily family)
	{
		return family switch
		{
			RuntimeHookFamily.DefaultAllocator => RuntimeRequirementCollector.AllocatorSignature,
			RuntimeHookFamily.DefaultDeallocator => RuntimeRequirementCollector.DeallocatorSignature,
			RuntimeHookFamily.PanicHandler => RuntimeRequirementCollector.PanicSignature,
			_ => string.Empty
		};
	}

	/// <summary>
	/// Returns the canonical adapter symbol for one runtime hook family.
	/// </summary>
	/// <param name="family">
	/// The runtime hook family whose adapter symbol is requested.
	/// </param>
	/// <returns>
	/// The canonical adapter symbol, or an empty string for an unknown family.
	/// </returns>
	private static string GetCanonicalSymbol(RuntimeHookFamily family)
	{
		return family switch
		{
			RuntimeHookFamily.DefaultAllocator => RuntimeRequirementCollector.AllocatorAdapterSymbol,
			RuntimeHookFamily.DefaultDeallocator => RuntimeRequirementCollector.DeallocatorAdapterSymbol,
			RuntimeHookFamily.PanicHandler => RuntimeRequirementCollector.PanicAdapterSymbol,
			_ => string.Empty
		};
	}

	/// <summary>
	/// Checks whether any requirement in a family group disagrees with the first requirement's contract shape.
	/// </summary>
	/// <param name="group">
	/// The requirements belonging to one runtime hook family.
	/// </param>
	/// <param name="first">
	/// The first requirement in the family group used as the comparison baseline.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a conflicting contract requirement exists; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasConflictingContract(IEnumerable<RuntimeRequirement> group, RuntimeRequirement first)
	{
		foreach (var requirement in group)
		{
			if (requirement.ContractRevision != first.ContractRevision)
				return true;

			if (!string.Equals(requirement.SignatureAbiKey, first.SignatureAbiKey, StringComparison.Ordinal))
				return true;

			if (!string.Equals(requirement.TargetCompatibility, first.TargetCompatibility, StringComparison.Ordinal))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether any requirement in a family group deviates from the canonical ABI and contract revision.
	/// </summary>
	/// <param name="group">
	/// The requirements belonging to one runtime hook family.
	/// </param>
	/// <param name="canonicalSignature">
	/// The canonical ABI signature for the family.
	/// </param>
	/// <param name="canonicalSymbol">
	/// The canonical adapter symbol for the family.
	/// </param>
	/// <param name="canonicalHookImports">
	/// The canonical hook import list for the family.
	/// </param>
	/// <param name="canonicalTypeIdentities">
	/// The canonical type identity list for the family.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a requirement deviates from the canonical contract; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasNonCanonicalContract(
		IEnumerable<RuntimeRequirement> group,
		string canonicalSignature,
		string canonicalSymbol,
		ImmutableArray<string> canonicalHookImports,
		ImmutableArray<string> canonicalTypeIdentities)
	{
		foreach (var requirement in group)
		{
			if (!string.Equals(requirement.SignatureAbiKey, canonicalSignature, StringComparison.Ordinal))
				return true;

			if (!string.Equals(requirement.RequiredSymbolIdentity, canonicalSymbol, StringComparison.Ordinal))
				return true;

			if (requirement.ContractRevision != RuntimeRequirementCollector.CurrentContractRevision)
				return true;

			if (!requirement.RequiredHookImports.SequenceEqual(canonicalHookImports, StringComparer.Ordinal))
				return true;

			if (!requirement.RequiredTypeIdentities.SequenceEqual(canonicalTypeIdentities, StringComparer.Ordinal))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Validates one explicit allocator or panic selection against the final runtime inputs.
	/// </summary>
	/// <param name="selection">
	/// The selection record to validate.
	/// </param>
	/// <param name="inputs">
	/// The final runtime inputs whose target facts constrain the selected provider.
	/// </param>
	/// <param name="errors">
	/// The diagnostic error list receiving validation failures.
	/// </param>
	/// <param name="label">
	/// The family label used in diagnostic messages.
	/// </param>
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
			{
				errors.Add($"Explicit {label} selection is required when a provider is present.");
			}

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
		{
			errors.Add($"Explicit {label} provider does not match the final target facts or has an invalid contract.");
		}

		if (label == "allocator")
		{
			if (provider.Family is not (RuntimeHookFamily.DefaultAllocator or RuntimeHookFamily.DefaultDeallocator))
			{
				errors.Add("Explicit allocator provider has a non-allocator hook family.");
			}
		}

		if (label == "panic")
		{
			if (provider.Family != RuntimeHookFamily.PanicHandler)
			{
				errors.Add("Explicit panic provider has a non-panic hook family.");
			}
		}

		var canonicalAbi = GetCanonicalSignature(provider.Family);
		if (!string.Equals(provider.AbiKey, canonicalAbi, StringComparison.Ordinal))
		{
			errors.Add($"Explicit {label} provider ABI does not match its hook family contract.");
		}

		ValidateProviderDefinition(provider, inputs.TargetFacts, errors, label);

		if (provider is { Family: RuntimeHookFamily.PanicHandler, ReturnsNormally: false, VerifiedNonReturning: false })
		{
			errors.Add("Unchecked panic handler cannot be annotated or treated as non-returning.");
		}
	}

	/// <summary>
	/// Checks whether a provider reference matches the final target facts and has closed metadata.
	/// </summary>
	/// <param name="provider">
	/// The provider reference to compare.
	/// </param>
	/// <param name="facts">
	/// The final target facts that must match.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the provider is closed and targets the same triple and pointer width; otherwise <see langword="false"/>.
	/// </returns>
	private static bool ProviderMatchesFacts(RuntimeProviderReference provider, RuntimeTargetFacts facts)
	{
		if (!provider.IsClosed)
			return false;

		if (!string.Equals(provider.TargetTriple, facts.TargetTriple, StringComparison.Ordinal))
			return false;

		return provider.PointerBytes == facts.PointerBytes;
	}

	/// <summary>
	/// Validates the resolved linked definition evidence attached to an explicit provider reference.
	/// </summary>
	/// <param name="provider">
	/// The explicit provider reference to validate.
	/// </param>
	/// <param name="facts">
	/// The final target facts that constrain the provider definition.
	/// </param>
	/// <param name="errors">
	/// The diagnostic error list receiving validation failures.
	/// </param>
	/// <param name="label">
	/// The family label used in diagnostic messages.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the definition evidence is valid; otherwise <see langword="false"/>.
	/// </returns>
	private static bool ValidateProviderDefinition(RuntimeProviderReference provider, RuntimeTargetFacts facts,
		List<string> errors, string label)
	{
		if (provider.Definition is not { } definition)
		{
			errors.Add($"Explicit {label} provider definition was not resolved against linked definitions.");

			return false;
		}

		if (HasProviderMetadataMismatch(definition, provider, facts))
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

		if (HasInvalidProviderCapability(definition))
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

	/// <summary>
	/// Checks whether a provider definition disagrees with the referencing provider or final target metadata.
	/// </summary>
	/// <param name="definition">
	/// The resolved linked provider definition.
	/// </param>
	/// <param name="provider">
	/// The explicit provider reference that carries the definition.
	/// </param>
	/// <param name="facts">
	/// The final target facts that must match the definition.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when any identity, target, or contract field disagrees; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasProviderMetadataMismatch(RuntimeProviderDefinition definition, RuntimeProviderReference provider, RuntimeTargetFacts facts)
	{
		if (!string.Equals(definition.ProviderIdentity, provider.ProviderIdentity, StringComparison.Ordinal))
			return true;

		if (!string.Equals(definition.TargetTriple, provider.TargetTriple, StringComparison.Ordinal))
			return true;

		if (definition.PointerBytes != provider.PointerBytes)
			return true;

		if (!string.Equals(definition.TargetTriple, facts.TargetTriple, StringComparison.Ordinal))
			return true;

		if (definition.PointerBytes != facts.PointerBytes)
			return true;

		if (!string.Equals(definition.TargetCompatibility, facts.TargetTriple + "/" + facts.PointerBytes, StringComparison.Ordinal))
			return true;

		if (!string.Equals(definition.AbiKey, provider.AbiKey, StringComparison.Ordinal))
			return true;

		if (definition.ContractRevision != provider.ContractRevision)
			return true;

		if (definition.Family != provider.Family)
			return true;

		if (!string.Equals(definition.ToolchainAbiMode, provider.ToolchainAbiMode, StringComparison.Ordinal))
			return true;

		return !string.Equals(provider.ToolchainAbiMode, facts.ToolchainAbiMode, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a provider definition lacks a required conformance, defaultability, callability, signature, or convention capability.
	/// </summary>
	/// <param name="definition">
	/// The resolved linked provider definition to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when any required capability is missing; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasInvalidProviderCapability(RuntimeProviderDefinition definition)
	{
		if (!definition.IsConforming)
			return true;

		if (!definition.IsDefaultable)
			return true;

		if (!definition.IsCallable)
			return true;

		if (!definition.HasRequiredSignature)
			return true;

		return !definition.HasSupportedCallingConvention;
	}

	/// <summary>
	/// Resolves and validates the provider binding for one retained runtime hook family.
	/// </summary>
	/// <param name="family">
	/// The runtime hook family being resolved.
	/// </param>
	/// <param name="requirement">
	/// The retained requirement that constrains the selected provider.
	/// </param>
	/// <param name="inputs">
	/// The final runtime inputs supplying explicit selections and target facts.
	/// </param>
	/// <param name="errors">
	/// The diagnostic error list receiving resolution failures.
	/// </param>
	/// <returns>
	/// The validated provider binding, or <see langword="null"/> when resolution fails.
	/// </returns>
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
				{
					errors.Add("Freestanding panic handler must be allocation-free.");
				}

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
			if (UsesAllocatorAsDeallocator(family, allocatorProvider))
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

	/// <summary>
	/// Checks whether a deallocator family reuses an explicit allocator provider as its deallocator binding.
	/// </summary>
	/// <param name="family">
	/// The family currently being resolved.
	/// </param>
	/// <param name="provider">
	/// The explicit allocator provider selected by the final inputs.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the deallocator family reuses an allocator provider; otherwise <see langword="false"/>.
	/// </returns>
	private static bool UsesAllocatorAsDeallocator(RuntimeHookFamily family, RuntimeProviderReference provider)
	{
		if (family != RuntimeHookFamily.DefaultDeallocator)
			return false;

		return provider.Family == RuntimeHookFamily.DefaultAllocator;
	}

	/// <summary>
	/// Validates an explicit provider against one retained requirement and the final target facts.
	/// </summary>
	/// <param name="provider">
	/// The explicit provider reference to validate.
	/// </param>
	/// <param name="requirement">
	/// The retained requirement that the provider must satisfy.
	/// </param>
	/// <param name="inputs">
	/// The final runtime inputs whose target facts constrain the provider.
	/// </param>
	/// <param name="errors">
	/// The diagnostic error list receiving validation failures.
	/// </param>
	/// <param name="label">
	/// The family label used in diagnostic messages.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the provider satisfies the requirement; otherwise <see langword="false"/>.
	/// </returns>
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

		if (HasMismatchedContract(provider, requirement))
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

		if (IsUncheckedPanicHandler(requirement, provider))
		{
			errors.Add("Unchecked panic handler cannot be annotated or treated as non-returning.");

			return false;
		}

		return true;
	}

	/// <summary>
	/// Checks whether an explicit provider's contract revision or ABI key differs from its retained requirement.
	/// </summary>
	/// <param name="provider">
	/// The explicit provider reference to compare.
	/// </param>
	/// <param name="requirement">
	/// The retained requirement that provides the expected contract.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the contract revision or ABI key differs; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasMismatchedContract(RuntimeProviderReference provider, RuntimeRequirement requirement)
	{
		if (provider.ContractRevision != requirement.ContractRevision)
			return true;

		return !string.Equals(provider.AbiKey, requirement.SignatureAbiKey, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a panic requirement is paired with a handler whose return behavior is unverified.
	/// </summary>
	/// <param name="requirement">
	/// The retained requirement being validated.
	/// </param>
	/// <param name="provider">
	/// The explicit provider selected for the requirement.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a panic handler is neither returning nor verified non-returning; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsUncheckedPanicHandler(RuntimeRequirement requirement, RuntimeProviderReference provider)
	{
		if (requirement.Family != RuntimeHookFamily.PanicHandler)
			return false;

		if (provider.ReturnsNormally)
			return false;

		return !provider.VerifiedNonReturning;
	}

	/// <summary>
	/// Builds the adapter enforcement plan for one resolved provider binding.
	/// </summary>
	/// <param name="binding">
	/// The resolved provider binding.
	/// </param>
	/// <param name="panic">
	/// Whether the binding belongs to the panic handler family.
	/// </param>
	/// <returns>
	/// The generated adapter plan.
	/// </returns>
	private static RuntimeAdapterPlan BuildAdapter(RuntimeProviderBinding binding, bool panic)
	{
		var family = binding.Family;
		var adapterIdentity = $"adapter:{family}:{binding.Provider.ProviderIdentity}";
		var panicAdapter = panic && !binding.Provider.HostedRuntime;
		var enforcesNoNormalSuccessor = EnforcesNoNormalSuccessor(panic, binding.Provider, panicAdapter);
		var enforcesOrdinaryFailureNoRetry = !panic && !binding.IsDefault;
		var forcesFailStopTrap = panic && binding.Provider.ReturnsNormally;

		return new RuntimeAdapterPlan(
			family,
			adapterIdentity,
			binding.Provider.ProviderIdentity,
			EnforcesNoNormalSuccessor: enforcesNoNormalSuccessor,
			EnforcesOrdinaryFailureNoRetry: enforcesOrdinaryFailureNoRetry,
			ForcesFailStopTrap: forcesFailStopTrap);
	}

	/// <summary>
	/// Checks whether an adapter must enforce that a panic provider has no normal successor.
	/// </summary>
	/// <param name="panic">
	/// Whether the adapter belongs to the panic handler family.
	/// </param>
	/// <param name="provider">
	/// The selected panic provider reference.
	/// </param>
	/// <param name="panicAdapter">
	/// Whether the provider is a non-hosted panic adapter.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the adapter must reject a normal successor; otherwise <see langword="false"/>.
	/// </returns>
	private static bool EnforcesNoNormalSuccessor(bool panic, RuntimeProviderReference provider, bool panicAdapter)
	{
		if (!panic)
			return false;

		return provider.ReturnsNormally || panicAdapter;
	}

	/// <summary>
	/// Creates an invalid resolution result carrying the collected errors.
	/// </summary>
	/// <param name="errors">
	/// The validation errors to expose in the result.
	/// </param>
	/// <param name="retained">
	/// The retained requirements collected for the invalid resolution.
	/// </param>
	/// <returns>
	/// An invalid resolution result with no bindings or adapters.
	/// </returns>
	private static RuntimePlanResolution Invalid(IEnumerable<string> errors, IEnumerable<RuntimeRequirement> retained)
	{
		return new RuntimePlanResolution(false, errors.ToImmutableArray(), [], [], [], false);
	}
}
