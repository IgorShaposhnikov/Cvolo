using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Emitter.LLVM;
using Cvolo.Strategies;
using Xunit;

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
			RuntimeRequirementCollector.AllocatorSignature, Target + "/" + PointerBytes, origin, "runtime.allocator.v1");
	}

	private static RuntimeRequirement DeallocatorRequirement()
	{
		return new RuntimeRequirement(RuntimeHookFamily.DefaultDeallocator, RuntimeRequirementCollector.CurrentContractRevision,
			RuntimeRequirementCollector.DeallocatorSignature, Target + "/" + PointerBytes, "body:test", "runtime.deallocator.v1");
	}

	private static RuntimeRequirement PanicRequirement(string origin = "body:test")
	{
		return new RuntimeRequirement(RuntimeHookFamily.PanicHandler, RuntimeRequirementCollector.CurrentContractRevision,
			RuntimeRequirementCollector.PanicSignature, Target + "/" + PointerBytes, origin, "runtime.panic.v1");
	}

	private static RuntimeProviderReference AllocatorProvider(string identity = "custom.allocator",
		string? abi = null, int contractRevision = 1, bool hosted = false, string? target = null)
	{
		return new RuntimeProviderReference(RuntimeHookFamily.DefaultAllocator, identity, identity + ".symbol",
			abi ?? RuntimeRequirementCollector.AllocatorSignature, contractRevision, target ?? Target, PointerBytes,
			ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: hosted);
	}

	private static RuntimeProviderReference PanicProvider(string identity = "custom.panic", bool returnsNormally = false,
		bool verifiedNonReturning = true, bool hosted = false, string? abi = null, int contractRevision = 1,
		RuntimeHookFamily family = RuntimeHookFamily.PanicHandler)
	{
		return new RuntimeProviderReference(family, identity, identity + ".symbol",
			abi ?? RuntimeRequirementCollector.PanicSignature, contractRevision, Target, PointerBytes,
			ReturnsNormally: returnsNormally, VerifiedNonReturning: verifiedNonReturning,
			AllocationFree: !hosted, HostedRuntime: hosted);
	}

	private static FinalRuntimeInputs Inputs(RuntimeEnvironmentKind environment, AllocatorSelection allocator,
		PanicSelection panic, bool supportsTrap = true)
	{
		return new FinalRuntimeInputs(RuntimeArtifactKind.Executable, environment, allocator, panic,
			new RuntimeTargetFacts(Target, PointerBytes, supportsTrap));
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
		Assert.Empty(module.RuntimeRequirements);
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
		var custom = new RuntimeProviderReference(RuntimeHookFamily.DefaultAllocator, "changed.allocator", "changed.allocator.symbol",
			RuntimeRequirementCollector.AllocatorSignature, RuntimeRequirementCollector.CurrentContractRevision,
			moduleTriple, pointerBytes, ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: false);
		var changed = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Explicit(custom), PanicSelection.Absent,
			new RuntimeTargetFacts(moduleTriple, pointerBytes, pointerBytes is 4 or 8));
		var error = Assert.Throws<InvalidOperationException>(() => plan.ValidateRuntimeInputs(changed));
		Assert.Contains("provider binding", error.Message, StringComparison.OrdinalIgnoreCase);
	}
}
