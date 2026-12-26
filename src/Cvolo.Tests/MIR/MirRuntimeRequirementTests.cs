using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Drivers;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Strategies;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Internal readiness fixtures for versioned runtime requirements, allocator
/// and panic selection, provider conformance and final-link adapter planning.
/// These fixtures exercise the architecture seam only and do not activate any
/// public allocator, panic or runtime hook source feature.
/// </summary>
public sealed class MirRuntimeRequirementTests : MirScalarEmissionTestBase
{
	private const string Target = "x86_64-unknown-linux-gnu";
	private const int PointerBytes = 8;

	private static RuntimeRequirement AllocatorRequirement(string origin = "body:test")
	{
		return new RuntimeRequirement(RuntimeHookFamily.DefaultAllocator, RuntimeRequirementCollector.CurrentContractRevision,
			RuntimeRequirementCollector.AllocatorSignature, Target + "/" + PointerBytes, origin,
			RuntimeRequirementCollector.AllocatorAdapterSymbol);
	}

	private static RuntimeRequirement DeallocatorRequirement()
	{
		return new RuntimeRequirement(RuntimeHookFamily.DefaultDeallocator, RuntimeRequirementCollector.CurrentContractRevision,
			RuntimeRequirementCollector.DeallocatorSignature, Target + "/" + PointerBytes, "body:test",
			RuntimeRequirementCollector.DeallocatorAdapterSymbol);
	}

	private static RuntimeRequirement PanicRequirement(string origin = "body:test")
	{
		return new RuntimeRequirement(RuntimeHookFamily.PanicHandler, RuntimeRequirementCollector.CurrentContractRevision,
			RuntimeRequirementCollector.PanicSignature, Target + "/" + PointerBytes, origin,
			RuntimeRequirementCollector.PanicAdapterSymbol);
	}

	private static RuntimeProviderReference AllocatorProvider(string identity = "custom.allocator",
		string? abi = null, int contractRevision = 1, bool hosted = false, string? target = null)
	{
		var effectiveTarget = target ?? Target;
		var effectiveAbi = abi ?? RuntimeRequirementCollector.AllocatorSignature;
		var definition = new RuntimeProviderDefinition(identity, RuntimeHookFamily.DefaultAllocator,
			effectiveTarget, PointerBytes, effectiveAbi, contractRevision, effectiveTarget + "/" + PointerBytes,
			ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: hosted);
		return new RuntimeProviderReference(RuntimeHookFamily.DefaultAllocator, identity, identity + ".symbol",
			effectiveAbi, contractRevision, effectiveTarget, PointerBytes,
			ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: hosted,
			Definition: definition);
	}

	private static RuntimeProviderReference PanicProvider(string identity = "custom.panic", bool returnsNormally = false,
		bool verifiedNonReturning = true, bool hosted = false, string? abi = null, int contractRevision = 1,
		RuntimeHookFamily family = RuntimeHookFamily.PanicHandler)
	{
		var effectiveAbi = abi ?? RuntimeRequirementCollector.PanicSignature;
		var definition = new RuntimeProviderDefinition(identity, family, Target, PointerBytes, effectiveAbi,
			contractRevision, Target + "/" + PointerBytes, ReturnsNormally: returnsNormally,
			VerifiedNonReturning: verifiedNonReturning, AllocationFree: !hosted, HostedRuntime: hosted);
		return new RuntimeProviderReference(family, identity, identity + ".symbol",
			effectiveAbi, contractRevision, Target, PointerBytes,
			ReturnsNormally: returnsNormally, VerifiedNonReturning: verifiedNonReturning,
			AllocationFree: !hosted, HostedRuntime: hosted, Definition: definition);
	}

	private static FinalRuntimeInputs Inputs(RuntimeEnvironmentKind environment, AllocatorSelection allocator,
		PanicSelection panic, bool supportsTrap = true)
	{
		return new FinalRuntimeInputs(RuntimeArtifactKind.Executable, environment, allocator, panic,
			new RuntimeTargetFacts(Target, PointerBytes, supportsTrap,
				CompilationTargetProfile.ResolveDataLayout(Target, PointerBytes)));
	}

	private static FinalRuntimeInputs Hosted(AllocatorSelection? allocator = null, PanicSelection? panic = null)
	{
		return Inputs(RuntimeEnvironmentKind.Hosted, allocator ?? AllocatorSelection.Absent,
			panic ?? PanicSelection.Absent);
	}

	private static FinalRuntimeInputs Freestanding(AllocatorSelection? allocator = null, PanicSelection? panic = null,
		bool supportsTrap = true)
	{
		return Inputs(RuntimeEnvironmentKind.Freestanding, allocator ?? AllocatorSelection.Absent,
			panic ?? PanicSelection.Absent, supportsTrap);
	}

	[Fact]
	public void HostedOmissionUsesStandardAllocatorAndPanic()
	{
		var resolution = RuntimePlanResolver.Resolve([AllocatorRequirement(), PanicRequirement()], Hosted());
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		Assert.False(resolution.HasHiddenHostedImports);
		Assert.Equal(2, resolution.Bindings.Length);
		Assert.All(resolution.Bindings, binding => Assert.True(binding.IsDefault));
		Assert.Contains(resolution.Bindings, binding => binding.Family == RuntimeHookFamily.DefaultAllocator
			&& binding.Provider.ProviderIdentity == "standard.allocator" && binding.Provider.HostedRuntime);
		Assert.Contains(resolution.Bindings, binding => binding.Family == RuntimeHookFamily.PanicHandler
			&& binding.Provider.ProviderIdentity == "standard.panic" && binding.Provider.HostedRuntime);
	}

	[Fact]
	public void ExplicitAllocatorSelectionValidated()
	{
		var provider = AllocatorProvider();
		var resolution = RuntimePlanResolver.Resolve([AllocatorRequirement()], Hosted(AllocatorSelection.Explicit(provider)));
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		var binding = Assert.Single(resolution.Bindings);
		Assert.False(binding.IsDefault);
		Assert.Equal(provider, binding.Provider);
		var adapter = Assert.Single(resolution.Adapters);
		Assert.True(adapter.EnforcesOrdinaryFailureNoRetry);
		Assert.False(adapter.EnforcesNoNormalSuccessor);

		var nullReturningProvider = provider with { AllocationFree = false };
		var nullResolution = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Hosted(AllocatorSelection.Explicit(nullReturningProvider)));
		Assert.True(nullResolution.IsValid, string.Join(Environment.NewLine, nullResolution.Errors));
		Assert.Single(nullResolution.Bindings);
		Assert.True(nullResolution.Adapters.Single().EnforcesOrdinaryFailureNoRetry);
	}

	[Fact]
	public void FreestandingNoHooksAccepted()
	{
		var resolution = RuntimePlanResolver.Resolve([], Freestanding());
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		Assert.Empty(resolution.RetainedRequirements);
		Assert.Empty(resolution.Bindings);
		Assert.Empty(resolution.Adapters);
		Assert.False(resolution.HasHiddenHostedImports);
	}

	[Fact]
	public void ExplicitAllocatorOnlyDoesNotRequireDefaultAllocator()
	{
		var provider = AllocatorProvider();
		var resolution = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Freestanding(AllocatorSelection.Explicit(provider)));
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		var binding = Assert.Single(resolution.Bindings);
		Assert.Equal(RuntimeHookFamily.DefaultAllocator, binding.Family);
		Assert.Equal(provider, binding.Provider);
		Assert.DoesNotContain(resolution.Bindings, candidate => candidate.IsDefault);
		Assert.DoesNotContain(resolution.Bindings, candidate => candidate.Family == RuntimeHookFamily.DefaultDeallocator);
		Assert.Single(resolution.Adapters);
	}

	[Fact]
	public void MissingRequiredDefaultAllocatorFailsOnFalliblePath()
	{
		var resolution = RuntimePlanResolver.Resolve([AllocatorRequirement()], Freestanding());
		Assert.False(resolution.IsValid);
		Assert.Contains(resolution.Errors, error => error.Contains("DefaultAllocator", StringComparison.Ordinal)
			&& error.Contains("Freestanding", StringComparison.Ordinal));
		Assert.Empty(resolution.Bindings);
		var fallible = RuntimePlanResolver.Resolve([AllocatorRequirement(), DeallocatorRequirement()], Freestanding());
		Assert.False(fallible.IsValid);
		Assert.Contains(fallible.Errors, error => error.Contains("DefaultDeallocator", StringComparison.Ordinal));
	}

	[Fact]
	public void InvalidExplicitAllocatorRejectedEvenUnused()
	{
		var wrongTarget = AllocatorProvider(target: "aarch64-unknown-linux-gnu");
		var targetResolution = RuntimePlanResolver.Resolve([], Hosted(AllocatorSelection.Explicit(wrongTarget)));
		Assert.False(targetResolution.IsValid);
		Assert.Contains(targetResolution.Errors, error => error.Contains("target", StringComparison.OrdinalIgnoreCase));

		var wrongAbi = AllocatorProvider(abi: "fn(wrong)->void");
		var abiResolution = RuntimePlanResolver.Resolve([], Hosted(AllocatorSelection.Explicit(wrongAbi)));
		Assert.False(abiResolution.IsValid);
		Assert.Contains(abiResolution.Errors, error => error.Contains("ABI", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void InvalidExplicitPanicHandlerRejectedEvenUnused()
	{
		var wrongFamily = PanicProvider(family: RuntimeHookFamily.DefaultAllocator);
		var familyResolution = RuntimePlanResolver.Resolve([], Hosted(panic: PanicSelection.Explicit(wrongFamily)));
		Assert.False(familyResolution.IsValid);
		Assert.Contains(familyResolution.Errors, error => error.Contains("panic", StringComparison.OrdinalIgnoreCase));

		var uncheckedHandler = PanicProvider(returnsNormally: false, verifiedNonReturning: false);
		var uncheckedResolution = RuntimePlanResolver.Resolve([], Hosted(panic: PanicSelection.Explicit(uncheckedHandler)));
		Assert.False(uncheckedResolution.IsValid);
		Assert.Contains(uncheckedResolution.Errors, error => error.Contains("non-returning", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void PanicOnlyFreestandingUsesNonReturningTrap()
	{
		var requirements = RuntimeRequirementCollector.FromSignals("body:panic-only", Target, PointerBytes,
			requiresAllocator: false, requiresDeallocator: false, requiresPanic: true);
		var requirement = Assert.Single(requirements);
		Assert.Equal(RuntimeHookFamily.PanicHandler, requirement.Family);
		var resolution = RuntimePlanResolver.Resolve(requirements, Freestanding());
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		var binding = Assert.Single(resolution.Bindings);
		Assert.Equal(RuntimeHookFamily.PanicHandler, binding.Family);
		Assert.True(binding.IsTargetTrap);
		Assert.False(binding.Provider.HostedRuntime);
		Assert.True(binding.Provider.AllocationFree);
		Assert.True(binding.Provider.VerifiedNonReturning);
		Assert.False(binding.Provider.ReturnsNormally);
		var adapter = Assert.Single(resolution.Adapters);
		Assert.True(adapter.EnforcesNoNormalSuccessor);
		Assert.False(resolution.Bindings.Any(candidate => candidate.Family is RuntimeHookFamily.DefaultAllocator or RuntimeHookFamily.DefaultDeallocator));
	}

	[Fact]
	public void UnsupportedTargetTrapRequiresExplicitHandler()
	{
		var missing = RuntimePlanResolver.Resolve([PanicRequirement()], Freestanding(supportsTrap: false));
		Assert.False(missing.IsValid);
		Assert.Contains(missing.Errors, error => error.Contains("trap", StringComparison.OrdinalIgnoreCase));
		var explicitHandler = PanicProvider();
		var valid = RuntimePlanResolver.Resolve([PanicRequirement()],
			Freestanding(panic: PanicSelection.Explicit(explicitHandler), supportsTrap: false));
		Assert.True(valid.IsValid, string.Join(Environment.NewLine, valid.Errors));
		Assert.Equal(explicitHandler, Assert.Single(valid.Bindings).Provider);
		Assert.False(Assert.Single(valid.Bindings).IsTargetTrap);
	}

	[Fact]
	public void AllocatorAndPanicSelectionsResolveIndependently()
	{
		var allocator = AllocatorProvider();
		var panic = PanicProvider();
		RuntimeRequirement[] requirements = [AllocatorRequirement(), PanicRequirement()];
		var onlyAllocator = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Freestanding(AllocatorSelection.Explicit(allocator)));
		var onlyPanic = RuntimePlanResolver.Resolve([PanicRequirement()],
			Freestanding(panic: PanicSelection.Explicit(panic)));
		Assert.True(onlyAllocator.IsValid, string.Join(Environment.NewLine, onlyAllocator.Errors));
		Assert.True(onlyPanic.IsValid, string.Join(Environment.NewLine, onlyPanic.Errors));
		Assert.Equal(RuntimeHookFamily.DefaultAllocator, Assert.Single(onlyAllocator.Bindings).Family);
		Assert.Equal(RuntimeHookFamily.PanicHandler, Assert.Single(onlyPanic.Bindings).Family);

		var both = RuntimePlanResolver.Resolve(requirements,
			Freestanding(AllocatorSelection.Explicit(allocator), PanicSelection.Explicit(panic)));
		Assert.True(both.IsValid, string.Join(Environment.NewLine, both.Errors));
		Assert.Equal(allocator, both.Bindings.Single(binding => binding.Family == RuntimeHookFamily.DefaultAllocator).Provider);
		Assert.Equal(panic, both.Bindings.Single(binding => binding.Family == RuntimeHookFamily.PanicHandler).Provider);
	}

	[Fact]
	public void ReturningPanicHandlerForcedFailStop()
	{
		var returns = PanicProvider("returning.panic", returnsNormally: true, verifiedNonReturning: false);
		var resolution = RuntimePlanResolver.Resolve([PanicRequirement()],
			Hosted(panic: PanicSelection.Explicit(returns)));
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		var binding = Assert.Single(resolution.Bindings);
		Assert.True(binding.Provider.ReturnsNormally);
		var adapter = Assert.Single(resolution.Adapters);
		Assert.True(adapter.EnforcesNoNormalSuccessor);
		Assert.True(adapter.ForcesFailStopTrap);
	}

	[Fact]
	public void PackageWithoutProviderLinksByTwoApplications()
	{
		var requirements = RuntimeRequirementCollector.FromSignals("package:Example@1.0.0", Target, PointerBytes,
			requiresAllocator: true, requiresDeallocator: false, requiresPanic: true);
		var snapshot = new RuntimeRequirementSnapshot("Example@1.0.0", Target, PointerBytes, requirements);
		Assert.True(snapshot.IsClosed);
		Assert.Equal(2, snapshot.Requirements.Length);
		Assert.DoesNotContain(snapshot.Requirements, requirement => requirement.RequiredSymbolIdentity.Contains("standard.", StringComparison.Ordinal));

		var firstApplication = RuntimePlanResolver.Resolve(snapshot.Requirements, Hosted());
		Assert.True(firstApplication.IsValid, string.Join(Environment.NewLine, firstApplication.Errors));
		var customAllocator = AllocatorProvider("application.two.allocator");
		var secondApplication = RuntimePlanResolver.Resolve(snapshot.Requirements,
			Freestanding(AllocatorSelection.Explicit(customAllocator)));
		Assert.True(secondApplication.IsValid, string.Join(Environment.NewLine, secondApplication.Errors));
		Assert.False(secondApplication.HasHiddenHostedImports);
		Assert.NotEqual(firstApplication.Bindings.Single(binding => binding.Family == RuntimeHookFamily.DefaultAllocator).Provider.ProviderIdentity,
			secondApplication.Bindings.Single(binding => binding.Family == RuntimeHookFamily.DefaultAllocator).Provider.ProviderIdentity);
		Assert.Equal("target.trap", secondApplication.Bindings.Single(binding => binding.Family == RuntimeHookFamily.PanicHandler).Provider.ProviderIdentity);
	}

	[Fact]
	public void HookAbiMismatchRejected()
	{
		var provider = AllocatorProvider(abi: "fn(runtime.allocator.v0,usize)->ptr");
		var mismatch = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Hosted(AllocatorSelection.Explicit(provider)));
		Assert.False(mismatch.IsValid);
		Assert.Contains(mismatch.Errors, error => error.Contains("ABI", StringComparison.OrdinalIgnoreCase));

		var wrongRevision = AllocatorProvider(contractRevision: 2);
		var revisionMismatch = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Hosted(AllocatorSelection.Explicit(wrongRevision)));
		Assert.False(revisionMismatch.IsValid);
		Assert.Contains(revisionMismatch.Errors, error => error.Contains("revision", StringComparison.OrdinalIgnoreCase));

		var conflicting = RuntimePlanResolver.Resolve(
			[AllocatorRequirement(), AllocatorRequirement() with { ContractRevision = 2 }],
			Hosted(AllocatorSelection.Explicit(AllocatorProvider())));
		Assert.False(conflicting.IsValid);
		Assert.Contains(conflicting.Errors, error => error.Contains("conflicting", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void SingleProviderAdapterGeneratedOnce()
	{
		var repeated = RuntimePlanResolver.Resolve([AllocatorRequirement("body:first"), AllocatorRequirement("body:second")],
			Hosted());
		Assert.True(repeated.IsValid, string.Join(Environment.NewLine, repeated.Errors));
		Assert.Single(repeated.Bindings);
		Assert.Single(repeated.Adapters);
		Assert.Equal(2, repeated.RetainedRequirements.Length);
	}

	[Fact]
	public void NoHostedImportsInFreestanding()
	{
		var hostedAllocator = AllocatorProvider(hosted: true);
		var allocatorResolution = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Freestanding(AllocatorSelection.Explicit(hostedAllocator)));
		Assert.False(allocatorResolution.IsValid);
		Assert.True(allocatorResolution.HasHiddenHostedImports);
		Assert.Contains(allocatorResolution.Errors, error => error.Contains("hosted", StringComparison.OrdinalIgnoreCase));

		var hostedPanic = PanicProvider(hosted: true);
		var panicResolution = RuntimePlanResolver.Resolve([PanicRequirement()],
			Freestanding(panic: PanicSelection.Explicit(hostedPanic)));
		Assert.False(panicResolution.IsValid);
		Assert.True(panicResolution.HasHiddenHostedImports);

		var defaultHosted = RuntimePlanResolver.Resolve([AllocatorRequirement()], Freestanding());
		Assert.False(defaultHosted.IsValid);
		Assert.DoesNotContain(defaultHosted.Bindings, binding => binding.Provider.HostedRuntime);
	}

	[Fact]
	public void FreestandingFixtureHasNoHostedSymbolsAndExecutes()
	{
		using var generator = new CodeGenerator("freestanding-runtime-surface", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();
		Assert.DoesNotContain(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.DefaultAllocator);
		Assert.Empty(module.Boundaries.Runtime);
		var ir = generator.Emit(module, file);
		Assert.DoesNotContain("@malloc(", ir);
		Assert.DoesNotContain("@free(", ir);
		Assert.DoesNotContain("@puts(", ir);
		Assert.DoesNotContain("@exit(", ir);
		Assert.Contains("mir_prologue", ir);
		generator.Module.Verify(LLVMSharp.Interop.LLVMVerifierFailureAction.LLVMReturnStatusAction);
		var directory = Directory.CreateTempSubdirectory("cvolo-freestanding-fixture-");
		try
		{
			Assert.Equal(0, Execute(ir, directory.FullName, "freestanding", "-O0").ExitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	[Fact]
	public void VerifiedLinkPlanRejectsChangedProviderBinding()
	{
		using var generator = new CodeGenerator("runtime-provider-binding", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var module = executable.GetVerifiedModule();
		Assert.Contains(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.DefaultAllocator);
		var plan = VerifiedLinkPlan.Create(module, [], []);
		Assert.True(plan.RuntimePlan.IsValid, string.Join(Environment.NewLine, plan.RuntimePlan.Errors));
		var standard = Assert.Single(plan.RuntimePlan.Bindings,
			binding => binding.Family == RuntimeHookFamily.DefaultAllocator);
		Assert.True(standard.IsDefault);

		var moduleTriple = module.Target.Triple;
		var pointerBytes = module.Target.PointerBytes;
		var customDefinition = new RuntimeProviderDefinition("changed.allocator", RuntimeHookFamily.DefaultAllocator,
			moduleTriple, pointerBytes, RuntimeRequirementCollector.AllocatorSignature,
			RuntimeRequirementCollector.CurrentContractRevision, moduleTriple + "/" + pointerBytes,
			ReturnsNormally: true, AllocationFree: true);
		var custom = new RuntimeProviderReference(RuntimeHookFamily.DefaultAllocator, "changed.allocator", "changed.allocator.symbol",
			RuntimeRequirementCollector.AllocatorSignature, RuntimeRequirementCollector.CurrentContractRevision,
			moduleTriple, pointerBytes, ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: false,
			Definition: customDefinition);
		var changed = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Explicit(custom), PanicSelection.Absent,
			new RuntimeTargetFacts(moduleTriple, pointerBytes, pointerBytes is 4 or 8, module.Target.DataLayout));
		var error = Assert.Throws<InvalidOperationException>(() => plan.ValidateRuntimeInputs(changed));
		Assert.Contains("provider binding", error.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void RealHeapProgramRetainsAllocatorAndDeallocatorRequirements()
	{
		using var generator = new CodeGenerator("real-heap-requirements", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var module = executable.GetVerifiedModule();
		Assert.Contains(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.DefaultAllocator);
		Assert.Contains(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.DefaultDeallocator);
		Assert.All(module.RuntimeRequirements, requirement =>
		{
			Assert.Equal(RuntimeRequirementCollector.CurrentContractRevision, requirement.ContractRevision);
			Assert.DoesNotContain("standard.", requirement.RequiredSymbolIdentity, StringComparison.Ordinal);
		});
	}

	[Theory]
	[InlineData((int)MirTrapKind.Bounds)]
	[InlineData((int)MirTrapKind.UnavailableOwner)]
	[InlineData((int)MirTrapKind.IntegerDomain)]
	[InlineData((int)MirTrapKind.FloatingIntegerRange)]
	[InlineData((int)MirTrapKind.UnmatchedEnum)]
	[InlineData((int)MirTrapKind.IndexConflict)]
	public void EveryReachableTrapKindRetainsPanicRequirement(int trapKind)
	{
		var kind = (MirTrapKind)trapKind;
		using var generator = new CodeGenerator("trap-requirement", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var module = executable.GetVerifiedModule();
		var source = module.Plan.Bodies[0].Graph;
		var entry = source.Blocks[0];
		var trapped = source with
		{
			Blocks = [entry with { Instructions = [], Terminator = new MirTrap(entry.Terminator.Origin, kind) }]
		};
		var requirements = RuntimeRequirementCollector.CollectBodies(
			[("Trapped" + kind, trapped)], Target, PointerBytes, RuntimeArtifactKind.Source, out var unprovable);
		Assert.False(unprovable);
		Assert.Contains(requirements, requirement => requirement.Family == RuntimeHookFamily.PanicHandler);
	}

	[Fact]
	public void PanicOnlyProgramDoesNotRetainAllocatorRequirement()
	{
		using var generator = new CodeGenerator("panic-only-requirements", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();
		Assert.Contains(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.PanicHandler);
		Assert.DoesNotContain(module.RuntimeRequirements,
			requirement => requirement.Family is RuntimeHookFamily.DefaultAllocator or RuntimeHookFamily.DefaultDeallocator);
	}

	[Fact]
	public void RequirementOriginIdentifiesBodyAndArtifact()
	{
		using var generator = new CodeGenerator("requirement-origin", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var module = executable.GetVerifiedModule();
		var requirements = RuntimeRequirementCollector.Collect(module, RuntimeArtifactKind.Package);
		var allocator = Assert.Single(requirements, requirement => requirement.Family == RuntimeHookFamily.DefaultAllocator);
		Assert.StartsWith("Package:", allocator.OriginBodyOrArtifact, StringComparison.Ordinal);
		Assert.Contains("Calculate", allocator.OriginBodyOrArtifact, StringComparison.Ordinal);
		Assert.Contains(module.Target.Triple, allocator.OriginBodyOrArtifact, StringComparison.Ordinal);
	}

	[Fact]
	public void ProducerRequirementSnapshotRetainsNoProviderSelection()
	{
		using var generator = new CodeGenerator("snapshot-no-provider", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var module = executable.GetVerifiedModule();
		var snapshot = RuntimeRequirementCollector.Snapshot(module, RuntimeArtifactKind.Package);
		Assert.True(snapshot.IsClosed);
		Assert.NotEmpty(snapshot.Requirements);
		Assert.DoesNotContain(snapshot.Requirements, requirement =>
			requirement.RequiredSymbolIdentity.Contains("standard.", StringComparison.Ordinal)
			|| requirement.RequiredSymbolIdentity.Contains("custom.", StringComparison.Ordinal)
			|| requirement.OriginBodyOrArtifact.Contains("provider", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void SourceObjectBitcodePackageAndExecutableShareRequirementContract()
	{
		using var generator = new CodeGenerator("artifact-requirement-contract", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var module = executable.GetVerifiedModule();
		var artifacts = new[]
		{
			RuntimeArtifactKind.Source, RuntimeArtifactKind.Object, RuntimeArtifactKind.Bitcode,
			RuntimeArtifactKind.Package, RuntimeArtifactKind.Executable
		};
		var collected = artifacts.Select(kind => (Kind: kind, Requirements: RuntimeRequirementCollector.Collect(module, kind))).ToArray();
		var expected = RuntimeRequirementCollector.Collect(module, RuntimeArtifactKind.Source);
		foreach (var (kind, requirements) in collected)
		{
			Assert.Equal(expected.Length, requirements.Length);
			Assert.Equal(expected.Select(Key), requirements.Select(Key));
			Assert.All(requirements, requirement => Assert.StartsWith(kind + ":", requirement.OriginBodyOrArtifact, StringComparison.Ordinal));
		}

		static string Key(RuntimeRequirement requirement)
		{
			return $"{requirement.Family}|{requirement.ContractRevision}|{requirement.SignatureAbiKey}|{requirement.TargetCompatibility}|{requirement.RequiredSymbolIdentity}";
		}
	}

	[Fact]
	public void BaseInjectionAloneRetainsNoUnusedProviderRequirement()
	{
		using var generator = new CodeGenerator("base-injection-requirements", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule();
		Assert.DoesNotContain(module.RuntimeRequirements,
			requirement => requirement.Family is RuntimeHookFamily.DefaultAllocator or RuntimeHookFamily.DefaultDeallocator);
	}

	[Fact]
	public void O0AndO3RetainEquivalentRequirementSets()
	{
		using var o0 = new CodeGenerator("o0-requirements", new TargetLayout());
		using var o3 = new CodeGenerator("o3-requirements", new TargetLayout());
		var (executable0, _) = Prepare("Memory/BoundHeapBody.cvl", o0);
		var (executable3, _) = Prepare("Memory/BoundHeapBody.cvl", o3);
		var requirements0 = RuntimeRequirementCollector.Collect(executable0.GetVerifiedModule());
		var requirements3 = RuntimeRequirementCollector.Collect(executable3.GetVerifiedModule());
		Assert.Equal(requirements0.Select(requirement => requirement.Family), requirements3.Select(requirement => requirement.Family));
		Assert.Equal(requirements0.Select(requirement => requirement.RequiredSymbolIdentity),
			requirements3.Select(requirement => requirement.RequiredSymbolIdentity));
	}

	[Fact]
	public void UnprovableAbsenceIsRejectedConservatively()
	{
		var requirements = RuntimeRequirementCollector.FromSignals("body:unprovable", Target, PointerBytes,
			requiresAllocator: false, requiresDeallocator: false, requiresPanic: false, unprovableAbsence: true);
		Assert.Equal(3, requirements.Length);
		Assert.Contains(requirements, requirement => requirement.Family == RuntimeHookFamily.DefaultAllocator);
		Assert.Contains(requirements, requirement => requirement.Family == RuntimeHookFamily.DefaultDeallocator);
		Assert.Contains(requirements, requirement => requirement.Family == RuntimeHookFamily.PanicHandler);
		var missing = RuntimePlanResolver.Resolve(requirements, Freestanding());
		Assert.False(missing.IsValid);
	}

	[Fact]
	public void CheckOnlySeparatesDeferredFinalLinkFromInvalidDefinition()
	{
		var configuration = RuntimePlanResolver.ValidateConfiguration([AllocatorRequirement()], Freestanding());
		Assert.True(configuration.IsValid, string.Join(Environment.NewLine, configuration.Errors));
		Assert.True(configuration.HasDeferredFinalLinkDemands);
		Assert.Empty(configuration.Bindings);
		var directory = Directory.CreateTempSubdirectory("cvolo-check-runtime-");
		try
		{
			var source = Path.Combine(directory.FullName, "HeapProgram.cvl");
			File.Copy(TestCases.PathOf("Memory/BoundHeapBody.cvl"), source);
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			var validHosted = driver.Compile(source, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0",
				checkOnly: true);
			Assert.Equal(0, validHosted);
			var invalid = driver.Compile(source, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0",
				checkOnly: true, defaultAllocator: "Missing.RuntimeType");
			Assert.NotEqual(0, invalid);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	[Fact]
	public void ExplicitProviderSymbolKindAndSignatureMustResolve()
	{
		var noDefinition = AllocatorProvider() with { Definition = null };
		var unresolved = RuntimePlanResolver.Resolve([AllocatorRequirement()], Hosted(AllocatorSelection.Explicit(noDefinition)));
		Assert.False(unresolved.IsValid);
		Assert.Contains(unresolved.Errors, error => error.Contains("definition", StringComparison.OrdinalIgnoreCase)
			|| error.Contains("linked", StringComparison.OrdinalIgnoreCase));

		var baseProvider = AllocatorProvider();
		var wrongKind = baseProvider with
		{
			Definition = baseProvider.Definition! with { IsCallable = false, HasRequiredSignature = false }
		};
		var kindResolution = RuntimePlanResolver.Resolve([AllocatorRequirement()], Hosted(AllocatorSelection.Explicit(wrongKind)));
		Assert.False(kindResolution.IsValid);
		Assert.Contains(kindResolution.Errors, error => error.Contains("signature", StringComparison.OrdinalIgnoreCase)
			|| error.Contains("symbol kind", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void ProviderConformanceAndDefaultabilityAreVerified()
	{
		var conforming = AllocatorProvider();
		var nonConforming = conforming with { Definition = conforming.Definition! with { IsConforming = false } };
		var conformanceResolution = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Hosted(AllocatorSelection.Explicit(nonConforming)));
		Assert.False(conformanceResolution.IsValid);
		Assert.Contains(conformanceResolution.Errors, error => error.Contains("conformance", StringComparison.OrdinalIgnoreCase));

		var nonDefaultable = conforming with { Definition = conforming.Definition! with { IsDefaultable = false } };
		var defaultabilityResolution = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Hosted(AllocatorSelection.Explicit(nonDefaultable)));
		Assert.False(defaultabilityResolution.IsValid);
		Assert.Contains(defaultabilityResolution.Errors, error => error.Contains("defaultability", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void ProviderContractVersionMustMatchRetainedRequirement()
	{
		var provider = AllocatorProvider(contractRevision: 2);
		var resolution = RuntimePlanResolver.Resolve([AllocatorRequirement()], Hosted(AllocatorSelection.Explicit(provider)));
		Assert.False(resolution.IsValid);
		Assert.Contains(resolution.Errors, error => error.Contains("revision", StringComparison.OrdinalIgnoreCase));

		var versionedRequirement = AllocatorRequirement() with { ContractRevision = 2 };
		var requirementResolution = RuntimePlanResolver.Resolve([versionedRequirement], Hosted());
		Assert.False(requirementResolution.IsValid);
		Assert.Contains(requirementResolution.Errors, error => error.Contains("canonical", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void CompleteTargetFactsRequiredForFinalRuntimeValidation()
	{
		var incomplete = new RuntimeTargetFacts(Target, PointerBytes, SupportsAllocationFreeTrap: true);
		Assert.False(incomplete.IsClosed);
		var inputs = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Absent, PanicSelection.Absent, incomplete);
		var resolution = RuntimePlanResolver.Resolve([], inputs);
		Assert.False(resolution.IsValid);
		Assert.Contains(resolution.Errors, error => error.Contains("incomplete", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void ArtifactKindSharesFinalBindingValidation()
	{
		foreach (var artifact in Enum.GetValues<RuntimeArtifactKind>())
		{
			var validInputs = new FinalRuntimeInputs(artifact, RuntimeEnvironmentKind.Hosted,
				AllocatorSelection.Absent, PanicSelection.Absent,
				new RuntimeTargetFacts(Target, PointerBytes, true, CompilationTargetProfile.ResolveDataLayout(Target, PointerBytes)));
			var valid = RuntimePlanResolver.Resolve([AllocatorRequirement()], validInputs);
			Assert.True(valid.IsValid, string.Join(Environment.NewLine, valid.Errors));
			var invalidProvider = AllocatorProvider(abi: "fn(wrong)->void");
			var invalidInputs = validInputs with { Allocator = AllocatorSelection.Explicit(invalidProvider) };
			var invalid = RuntimePlanResolver.Resolve([AllocatorRequirement()], invalidInputs);
			Assert.False(invalid.IsValid);
		}
	}

	[Fact]
	public void InvalidExplicitSelectionNeverFallsBackToHosted()
	{
		var invalid = AllocatorProvider() with { Definition = null };
		var resolution = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Hosted(AllocatorSelection.Explicit(invalid)));
		Assert.False(resolution.IsValid);
		Assert.Empty(resolution.Bindings);
		Assert.DoesNotContain(resolution.Bindings, binding => binding.Provider.ProviderIdentity == "standard.allocator");
	}

	[Fact]
	public void ToolingDoesNotResolveFinalProvider()
	{
		var configuration = RuntimePlanResolver.ValidateConfiguration([AllocatorRequirement()], Freestanding());
		Assert.True(configuration.IsValid, string.Join(Environment.NewLine, configuration.Errors));
		Assert.True(configuration.HasDeferredFinalLinkDemands);
		Assert.Empty(configuration.Bindings);
		var full = RuntimePlanResolver.Resolve([AllocatorRequirement()], Freestanding());
		Assert.False(full.IsValid);
	}

	[Fact]
	public void DefaultAllocatorAndPanicHandlerPropertiesAreOptionalAndIndependent()
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-runtime-properties-");
		try
		{
			var project = Path.Combine(directory.FullName, "Example.cvlproj");
			File.WriteAllText(project, "<Project><PropertyGroup><PackageId>Example</PackageId><Version>1.0.0</Version></PropertyGroup></Project>");
			var absent = ProjectManifest.LoadRuntimeSelection(directory.FullName);
			Assert.False(absent.HasDefaultAllocator);
			Assert.False(absent.HasPanicHandler);

			File.WriteAllText(project, "<Project><PropertyGroup><DefaultAllocator>App.Alloc</DefaultAllocator></PropertyGroup></Project>");
			var allocatorOnly = ProjectManifest.LoadRuntimeSelection(directory.FullName);
			Assert.True(allocatorOnly.HasDefaultAllocator);
			Assert.Equal("App.Alloc", allocatorOnly.DefaultAllocator);
			Assert.False(allocatorOnly.HasPanicHandler);

			File.WriteAllText(project, "<Project><PropertyGroup><PanicHandler>App.Panic</PanicHandler></PropertyGroup></Project>");
			var panicOnly = ProjectManifest.LoadRuntimeSelection(directory.FullName);
			Assert.False(panicOnly.HasDefaultAllocator);
			Assert.True(panicOnly.HasPanicHandler);
			Assert.Equal("App.Panic", panicOnly.PanicHandler);

			File.WriteAllText(project, "<Project><PropertyGroup><DefaultAllocator>App.Alloc</DefaultAllocator><PanicHandler>App.Panic</PanicHandler></PropertyGroup></Project>");
			var both = ProjectManifest.LoadRuntimeSelection(directory.FullName);
			Assert.True(both.HasDefaultAllocator);
			Assert.True(both.HasPanicHandler);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	[Fact]
	public void EmptyExplicitPropertyIsConfigurationErrorNotOmission()
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-empty-property-");
		try
		{
			var project = Path.Combine(directory.FullName, "Empty.cvlproj");
			const string header = "<Project><PropertyGroup><OutputType>Exe</OutputType><PackageId>EmptyProvider</PackageId><Version>1.0.0</Version>";
			File.WriteAllText(project, header + "</PropertyGroup></Project>");
			File.Copy(TestCases.PathOf("Memory/BoundHeapBody.cvl"), Path.Combine(directory.FullName, "Heap.cvl"));
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			var baseline = driver.Compile(directory.FullName, llvmOnly: true, isShared: false, emitIr: false,
				optLevel: "O0", checkOnly: true);
			Assert.Equal(0, baseline);

			File.WriteAllText(project, header + "<DefaultAllocator>   </DefaultAllocator><PanicHandler></PanicHandler></PropertyGroup></Project>");
			var selection = ProjectManifest.LoadRuntimeSelection(directory.FullName);
			Assert.True(selection.HasDefaultAllocator);
			Assert.Equal(string.Empty, selection.DefaultAllocator);
			Assert.True(selection.HasPanicHandler);
			Assert.Equal(string.Empty, selection.PanicHandler);
			var exitCode = driver.Compile(directory.FullName, llvmOnly: true, isShared: false, emitIr: false,
				optLevel: "O0", checkOnly: true);
			Assert.NotEqual(0, exitCode);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	[Fact]
	public void UnusedInvalidExplicitSelectionIsStillRejected()
	{
		var provider = AllocatorProvider(abi: "fn(wrong)->void");
		var configuration = RuntimePlanResolver.ValidateConfiguration([],
			Hosted(AllocatorSelection.Explicit(provider)));
		Assert.False(configuration.IsValid);
		Assert.Contains(configuration.Errors, error => error.Contains("ABI", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void DefaultAllocatorProxyResolvesOnlyAtFinalApplicationLink()
	{
		using var generator = new CodeGenerator("default-proxy-link", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var snapshot = RuntimeRequirementCollector.Snapshot(executable.GetVerifiedModule(), RuntimeArtifactKind.Package);
		var module = executable.GetVerifiedModule();
		var configuration = RuntimePlanResolver.ValidateConfiguration(snapshot.Requirements,
			new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Freestanding,
				AllocatorSelection.Absent, PanicSelection.Absent,
				new RuntimeTargetFacts(module.Target.Triple, module.Target.PointerBytes, true, module.Target.DataLayout)));
		Assert.True(configuration.IsValid, string.Join(Environment.NewLine, configuration.Errors));
		Assert.True(configuration.HasDeferredFinalLinkDemands);
		Assert.Empty(configuration.Bindings);
		var explicitProvider = AllocatorProvider("final.application.allocator", target: module.Target.Triple);
		var linked = RuntimePlanResolver.Resolve(snapshot.Requirements,
			new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Freestanding,
				AllocatorSelection.Explicit(explicitProvider), PanicSelection.Absent,
				new RuntimeTargetFacts(module.Target.Triple, module.Target.PointerBytes, true, module.Target.DataLayout)));
		Assert.True(linked.IsValid, string.Join(Environment.NewLine, linked.Errors));
		Assert.DoesNotContain(linked.Bindings, binding => binding.IsDefault);
		Assert.Contains(linked.Bindings, binding => binding.Family == RuntimeHookFamily.DefaultAllocator
			&& binding.Provider.ProviderIdentity == "final.application.allocator");
	}

	[Fact]
	public void LibraryRequirementDoesNotAcquireGlobalProvider()
	{
		using var generator = new CodeGenerator("library-requirement", new TargetLayout());
		var (executable, _) = Prepare("Memory/BoundHeapBody.cvl", generator);
		var snapshot = RuntimeRequirementCollector.Snapshot(executable.GetVerifiedModule(), RuntimeArtifactKind.Package);
		var hosted = RuntimePlanResolver.Resolve(snapshot.Requirements, Hosted());
		Assert.True(hosted.IsValid, string.Join(Environment.NewLine, hosted.Errors));
		Assert.DoesNotContain(snapshot.Requirements, requirement =>
			requirement.RequiredSymbolIdentity.Contains("standard.", StringComparison.Ordinal));
	}

	[Fact]
	public void ProviderStateRemainsValidUntilDependentsAreDestroyed()
	{
		var provider = AllocatorProvider("stateful.allocator");
		var resolution = RuntimePlanResolver.Resolve(
			[AllocatorRequirement("body:first"), AllocatorRequirement("body:second")],
			Hosted(AllocatorSelection.Explicit(provider)));
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		var binding = Assert.Single(resolution.Bindings);
		Assert.Equal(provider.ProviderIdentity, binding.Provider.ProviderIdentity);
		Assert.Equal(2, resolution.RetainedRequirements.Length);
		Assert.False(binding.Provider.Definition!.HasEscapingProviderState);

		var escaping = provider with
		{
			Definition = provider.Definition! with { HasEscapingProviderState = true }
		};
		var rejected = RuntimePlanResolver.Resolve([AllocatorRequirement()],
			Hosted(AllocatorSelection.Explicit(escaping)));
		Assert.False(rejected.IsValid);
	}

	[Fact]
	public void PanicFallbackOnlyWhenRequiredAndSupported()
	{
		var noDemand = RuntimePlanResolver.Resolve([], Freestanding(supportsTrap: false));
		Assert.True(noDemand.IsValid, string.Join(Environment.NewLine, noDemand.Errors));
		Assert.Empty(noDemand.Bindings);
		var noTrap = RuntimePlanResolver.Resolve([PanicRequirement()], Freestanding(supportsTrap: false));
		Assert.False(noTrap.IsValid);
		Assert.Contains(noTrap.Errors, error => error.Contains("trap", StringComparison.OrdinalIgnoreCase));
		var trap = RuntimePlanResolver.Resolve([PanicRequirement()], Freestanding(supportsTrap: true));
		Assert.True(trap.IsValid, string.Join(Environment.NewLine, trap.Errors));
		Assert.True(Assert.Single(trap.Bindings).IsTargetTrap);
	}

	[Fact]
	public void TargetFactsExposeNativeAndPrimitiveWidths()
	{
		var target32 = CompilationTargetProfile.Resolve("i686-pc-linux-gnu", 4);
		Assert.True(RuntimeTargetFacts.TryCreate(target32, supportsAllocationFreeTrap: true, out var facts32));
		Assert.Equal(32, facts32.EffectiveNativeIntegerBitWidth);
		Assert.Equal(4, facts32.EffectiveNativeIntegerBytes);
		Assert.Equal(4, facts32.EffectivePointerAlignmentBytes);
		Assert.Equal(4, facts32.EffectiveFunctionPointerBytes);
		Assert.Equal(4, facts32.EffectiveFunctionPointerAlignmentBytes);
		Assert.Equal(0, facts32.PointerAddressSpace);
		Assert.Equal(0, facts32.FunctionPointerAddressSpace);
		Assert.Equal(TargetEndianness.Little, facts32.EffectiveEndianness);
		Assert.Contains("C", facts32.EffectiveCallingConventions);
		Assert.True(facts32.TryGetPrimitiveFacts(TypeSymbol.Int, out var intFacts));
		Assert.Equal((4, 4, 32), (intFacts.StorageBytes, intFacts.Alignment, intFacts.ValueBits));
		Assert.True(facts32.TryGetPrimitiveFacts(TypeSymbol.Long, out var longFacts));
		Assert.Equal((8, 4, 64), (longFacts.StorageBytes, longFacts.Alignment, longFacts.ValueBits));
		Assert.True(facts32.TryGetPrimitiveFacts(TypeSymbol.Bool, out var boolFacts));
		Assert.Equal((1, 1, 1), (boolFacts.StorageBytes, boolFacts.Alignment, boolFacts.ValueBits));
		Assert.True(facts32.TryGetPrimitiveFacts(TypeSymbol.NUInt, out var nativeFacts));
		Assert.Equal((4, 4, 32), (nativeFacts.StorageBytes, nativeFacts.Alignment, nativeFacts.ValueBits));

		var target64 = CompilationTargetProfile.Resolve("x86_64-pc-windows-msvc", 8);
		Assert.True(RuntimeTargetFacts.TryCreate(target64, supportsAllocationFreeTrap: true, out var facts64));
		Assert.Equal(64, facts64.EffectiveNativeIntegerBitWidth);
		Assert.Equal(8, facts64.EffectivePointerAlignmentBytes);
		Assert.True(facts64.TryGetPrimitiveFacts(TypeSymbol.Double, out var doubleFacts));
		Assert.Equal((8, 8, 64), (doubleFacts.StorageBytes, doubleFacts.Alignment, doubleFacts.ValueBits));
	}

	[Fact]
	public void UnsupportedTargetNeverFallsBackToHost()
	{
		var target = CompilationTargetProfile.Resolve("riscv64-unknown-linux-gnu", 8);
		Assert.Equal("riscv64-unknown-linux-gnu", target.Triple);
		Assert.Null(target.DataLayout);
		Assert.False(target.IsLayoutSupported);
		Assert.False(RuntimeTargetFacts.TryCreate(target, supportsAllocationFreeTrap: true, out _));
		var layout = new TypeLayoutService(target);
		Assert.Equal(TypeLayoutStatus.Unsupported, layout.QueryLayout(TypeSymbol.Int).Status);
		Assert.NotEqual(CompilationTargetProfile.HostTriple(), target.Triple);
	}

	[Fact]
	public void ToolchainAbiModeParticipatesInTargetKey()
	{
		var standardTarget = CompilationTargetProfile.Resolve(Target, PointerBytes);
		var mode = new TargetAbiMode("signed-char-abi", TargetCharSignedness.Signed, true, true, ["C"]);
		var alternateTarget = CompilationTargetProfile.Resolve(Target, PointerBytes, mode);
		Assert.True(RuntimeTargetFacts.TryCreate(standardTarget, supportsAllocationFreeTrap: true, out var standardFacts));
		Assert.True(RuntimeTargetFacts.TryCreate(alternateTarget, supportsAllocationFreeTrap: true, out var alternateFacts));
		Assert.NotEqual(standardFacts.TargetIdentityKey, alternateFacts.TargetIdentityKey);
		Assert.NotEqual(standardTarget, alternateTarget);

		var mismatchedProvider = AllocatorProvider();
		var mismatchedInputs = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Explicit(mismatchedProvider), PanicSelection.Absent, alternateFacts);
		var rejected = RuntimePlanResolver.Resolve([AllocatorRequirement()], mismatchedInputs);
		Assert.False(rejected.IsValid);
		Assert.Contains(rejected.Errors, error => error.Contains("ABI mode", StringComparison.OrdinalIgnoreCase)
			|| error.Contains("metadata disagrees", StringComparison.OrdinalIgnoreCase));

		var matchingProvider = mismatchedProvider with
		{
			ToolchainAbiMode = mode.Name,
			Definition = mismatchedProvider.Definition! with { ToolchainAbiMode = mode.Name }
		};
		var matchingInputs = mismatchedInputs with { Allocator = AllocatorSelection.Explicit(matchingProvider) };
		var accepted = RuntimePlanResolver.Resolve([AllocatorRequirement()], matchingInputs);
		Assert.True(accepted.IsValid, string.Join(Environment.NewLine, accepted.Errors));
	}

	[Fact]
	public void BigEndianTargetIsNotClaimed()
	{
		const string bigEndianLayout = "E-m:e-p:64:64-i64:64";
		var target = TargetContext.Create(Target, PointerBytes, bigEndianLayout);
		Assert.Equal(TargetEndianness.Big, target.Endianness);
		Assert.False(target.IsLittleEndian);
		Assert.False(target.IsLayoutSupported);
		Assert.False(RuntimeTargetFacts.TryCreate(target, supportsAllocationFreeTrap: true, out _));
		var direct = new RuntimeTargetFacts(Target, PointerBytes, true, bigEndianLayout);
		Assert.False(direct.IsClosed);
	}

	[Fact]
	public void CharSignednessIsNotInferredFromHost()
	{
		var host = CompilationTargetProfile.ResolveHost();
		Assert.Equal(TargetCharSignedness.Unspecified, host.PlainCharSignedness);
		Assert.True(host.TryGetPrimitiveFacts(TypeSymbol.Char, out var hostChar));
		Assert.Null(hostChar.IsSigned);
		Assert.True(RuntimeTargetFacts.TryCreate(host, supportsAllocationFreeTrap: true, out var hostFacts));
		Assert.Equal(TargetCharSignedness.Unspecified, hostFacts.PlainCharSignedness);

		var signed = CompilationTargetProfile.Resolve(Target, PointerBytes,
			new TargetAbiMode("signed-char", TargetCharSignedness.Signed));
		var unsigned = CompilationTargetProfile.Resolve(Target, PointerBytes,
			new TargetAbiMode("unsigned-char", TargetCharSignedness.Unsigned));
		Assert.True(signed.TryGetPrimitiveFacts(TypeSymbol.Char, out var signedChar));
		Assert.True(unsigned.TryGetPrimitiveFacts(TypeSymbol.Char, out var unsignedChar));
		Assert.True(signedChar.IsSigned);
		Assert.False(unsignedChar.IsSigned);
	}

	[Fact]
	public void ExplicitPanicFlagsDetermineFailStopGuards()
	{
		var requirement = PanicRequirement();
		var returning = PanicProvider("custom.returning", returnsNormally: true, verifiedNonReturning: false);
		var returningPlan = RuntimePlanResolver.Resolve([requirement],
			Hosted(panic: PanicSelection.Explicit(returning)));
		Assert.True(returningPlan.IsValid, string.Join(Environment.NewLine, returningPlan.Errors));
		var guarded = Assert.Single(returningPlan.Adapters);
		Assert.True(guarded.EnforcesNoNormalSuccessor);
		Assert.True(guarded.ForcesFailStopTrap);

		var nonReturning = PanicProvider("custom.stop", returnsNormally: false, verifiedNonReturning: true);
		var stopPlan = RuntimePlanResolver.Resolve([requirement],
			Hosted(panic: PanicSelection.Explicit(nonReturning)));
		Assert.True(stopPlan.IsValid, string.Join(Environment.NewLine, stopPlan.Errors));
		var verified = Assert.Single(stopPlan.Adapters);
		Assert.True(verified.EnforcesNoNormalSuccessor);
		Assert.False(verified.ForcesFailStopTrap);

		var uncheckedProvider = PanicProvider("custom.unchecked", returnsNormally: false, verifiedNonReturning: false);
		var invalid = RuntimePlanResolver.Resolve([requirement],
			Hosted(panic: PanicSelection.Explicit(uncheckedProvider)));
		Assert.False(invalid.IsValid);
		Assert.Contains(invalid.Errors, error => error.Contains("non-returning", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void ManagedToolingReadsVerifiedFactsWithoutLlm()
	{
		var target = CompilationTargetProfile.Resolve("x86_64-pc-linux-gnu", 8);
		Assert.True(RuntimeTargetFacts.TryCreate(target, supportsAllocationFreeTrap: true, out var facts));
		Assert.True(facts.IsClosed);
		Assert.Equal(TargetEndianness.Little, facts.EffectiveEndianness);
		Assert.True(facts.TryGetPrimitiveFacts(TypeSymbol.Int, out var intFacts));
		Assert.Equal(32, intFacts.ValueBits);
		var layout = new TypeLayoutService(target);
		Assert.Equal(TypeLayoutStatus.Concrete, layout.QueryLayout(TypeSymbol.Long).Status);
		Assert.True(layout.TryComputeAllocationLayout(TypeSymbol.Int, 4, out var allocation, out _));
		Assert.Equal(16, allocation.ByteLength);
	}
}
