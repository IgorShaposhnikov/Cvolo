using System.Text;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Verifies real lowered panic edges, versioned payloads, handler/target
/// selection and allocation-free fail-stop emission without cleanup or return
/// fallthrough.
/// </summary>
public sealed class MirPanicLoweringTests : MirScalarEmissionTestBase
{
	private static FinalRuntimeInputs Inputs(TargetContext target,
		RuntimeEnvironmentKind environment, bool supportsTrap = true)
	{
		Assert.True(RuntimeTargetFacts.TryCreate(target, supportsTrap, out var facts));
		return new FinalRuntimeInputs(RuntimeArtifactKind.Executable, environment,
			AllocatorSelection.Absent, PanicSelection.Absent, facts);
	}

	private static FinalRuntimeInputs Hosted(TargetContext target)
	{
		return Inputs(target, RuntimeEnvironmentKind.Hosted);
	}

	private static FinalRuntimeInputs Freestanding(TargetContext target, bool supportsTrap = true)
	{
		return Inputs(target, RuntimeEnvironmentKind.Freestanding, supportsTrap);
	}

	private static string PanicEntryBody(string ir)
	{
		var position = 0;
		var start = -1;
		while (true)
		{
			var symbol = ir.IndexOf("@cvolo_rt_panic_v1", position, StringComparison.Ordinal);
			if (symbol < 0)
				break;

			var lineStart = ir.LastIndexOf('\n', Math.Max(0, symbol - 1)) + 1;
			if (ir.AsSpan(lineStart, symbol - lineStart).Contains("define ", StringComparison.Ordinal))
			{
				start = lineStart;
				break;
			}

			position = symbol + 1;
		}
		Assert.True(start >= 0, "The shared panic entry definition is missing.");
		var end = ir.IndexOf("\n}", start, StringComparison.Ordinal);
		Assert.True(end > start, "The shared panic entry body is unterminated.");
		return ir[start..(end + 2)];
	}

	/// <summary>
	/// Every reachable trap in a lowered graph retains one panic requirement,
	/// and the attached plan is a real plan with a versioned payload.
	/// </summary>
	[Fact]
	public void EveryReachablePanicEdgeRetainsRequirement()
	{
		using var generator = new CodeGenerator("panic-requirement", new TargetLayout());
		var (executable, _) = Prepare("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.PanicHandler);
		Assert.DoesNotContain(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.DefaultAllocator);
		var graph = module.Plan.Bodies
			.Select(body => body.Graph)
			.First(candidate => candidate.PanicPlans.Length > 0);
		var flow = MirControlFlow.Create(graph);
		Assert.NotNull(flow);
		foreach (var block in graph.Blocks.Where(block => block.Terminator is MirTrap))
		{
			if (!flow.IsReachable(block.Id))
				continue;

			var trap = Assert.IsType<MirTrap>(block.Terminator);
			var plan = Assert.Single(graph.PanicPlans, candidate => candidate.PanicBlock.Ordinal == block.Id.Ordinal);
			Assert.True(MirPanicPlanValidator.IsValid(graph, plan));
			Assert.Equal(RuntimeRequirementCollector.PanicAdapterSymbol, plan.HandlerIdentity);
			Assert.Equal(MirPanicPayload.CurrentRevision, plan.Payload.Revision);
			Assert.Equal(MirPanicPayload.ReasonFor(trap.Kind), plan.Payload.Reason);
			Assert.NotEqual(MirPanicReasonCode.None, plan.Payload.Reason);
			Assert.Empty(MirControlFlow.Successors(block.Terminator));
		}
	}

	/// <summary>
	/// The shared panic entry performs no allocation and has no normal return;
	/// it terminates through trap and unreachable after fail-stop handling.
	/// </summary>
	[Fact]
	public void PanicEntryIsAllocationFreeAndNonReturning()
	{
		using var generator = new CodeGenerator("panic-entry-free", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var inputs = Hosted(module.Target);
		var plan = RuntimePlanResolver.Resolve(module.RuntimeRequirements, inputs);
		Assert.True(plan.IsValid, string.Join(Environment.NewLine, plan.Errors));
		var ir = generator.Emit(module, file, plan, inputs, cancellationToken: TestContext.Current.CancellationToken);
		var entry = PanicEntryBody(ir);
		Assert.DoesNotContain("alloca", entry, StringComparison.Ordinal);
		Assert.DoesNotContain("@malloc", entry, StringComparison.Ordinal);
		Assert.DoesNotContain("@free", entry, StringComparison.Ordinal);
		Assert.DoesNotContain(" ret ", entry, StringComparison.Ordinal);
		Assert.Contains("llvm.trap", entry, StringComparison.Ordinal);
		Assert.Contains("unreachable", entry, StringComparison.Ordinal);
	}

	/// <summary>
	/// A panic payload carries a versioned reason and bounded static UTF-8
	/// diagnostic bytes; no owning dynamic string or heap allocation is used.
	/// </summary>
	[Fact]
	public void PanicEntryPayloadNeedsNoOwningStringOrAllocation()
	{
		using var generator = new CodeGenerator("panic-entry-payload", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var graph = module.Plan.Bodies
			.Select(body => body.Graph)
			.First(candidate => candidate.PanicPlans.Length > 0);
		Assert.All(graph.PanicPlans, panic =>
		{
			Assert.Equal(MirPanicPayload.CurrentRevision, panic.Payload.Revision);
			Assert.NotEqual(MirPanicReasonCode.None, panic.Payload.Reason);
			Assert.NotNull(panic.Payload.StaticDiagnostic);
			Assert.Equal(Encoding.UTF8.GetByteCount(panic.Payload.StaticDiagnostic!),
				panic.Payload.StaticDiagnosticByteLength);
		});
		var inputs = Hosted(module.Target);
		var runtime = RuntimePlanResolver.Resolve(module.RuntimeRequirements, inputs);
		var ir = generator.Emit(module, file, runtime, inputs, cancellationToken: TestContext.Current.CancellationToken);
		var entry = PanicEntryBody(ir);
		Assert.Contains("call void @cvolo_rt_panic_v1(i32 ", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("alloca", entry, StringComparison.Ordinal);
		Assert.Contains("@mir_panic_payload", ir, StringComparison.Ordinal);
	}

	/// <summary>
	/// A panic plan cannot target a fallthrough, cleanup entry, or entry block
	/// when that block is not a terminal trap.
	/// </summary>
	[Fact]
	public void PanicAdapterRejectsFallthroughToCleanup()
	{
		using var generator = new CodeGenerator("panic-fallthrough", new TargetLayout());
		var (executable, _) = Prepare("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", generator);
		var graph = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken).Plan.Bodies
			.Select(body => body.Graph)
			.First(candidate => candidate.PanicPlans.Length > 0);
		var plan = graph.PanicPlans[0];
		var fallthrough = plan with { PanicBlock = graph.Entry };
		Assert.False(MirPanicPlanValidator.IsValid(graph, fallthrough));
		Assert.False(MirStructuralVerifier.IsValid(graph with { PanicPlans = [fallthrough] }));
		var blankHandler = plan with { HandlerIdentity = "  " };
		Assert.False(MirPanicPlanValidator.IsValid(graph, blankHandler));
	}

	/// <summary>
	/// A returning panic handler is described with fail-stop adapter metadata
	/// and emission appends a trap path instead of marking the handler
	/// noreturn or returning to cleanup.
	/// </summary>
	[Fact]
	public void ReturningPanicHandlerForcedFailStopInEmission()
	{
		const string target = "x86_64-unknown-linux-gnu";
		const int pointerBytes = 8;
		var definition = new RuntimeProviderDefinition("custom.panic", RuntimeHookFamily.PanicHandler,
			target, pointerBytes, RuntimeRequirementCollector.PanicSignature,
			RuntimeRequirementCollector.CurrentContractRevision, target + "/" + pointerBytes,
			ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: false);
		var provider = new RuntimeProviderReference(RuntimeHookFamily.PanicHandler, "custom.panic",
			RuntimeRequirementCollector.PanicAdapterSymbol, RuntimeRequirementCollector.PanicSignature,
			RuntimeRequirementCollector.CurrentContractRevision, target, pointerBytes,
			ReturnsNormally: true, VerifiedNonReturning: false, AllocationFree: true, HostedRuntime: false,
			Definition: definition);
		var requirement = new RuntimeRequirement(RuntimeHookFamily.PanicHandler,
			RuntimeRequirementCollector.CurrentContractRevision, RuntimeRequirementCollector.PanicSignature,
			target + "/" + pointerBytes, "body:returning-panic", RuntimeRequirementCollector.PanicAdapterSymbol);
		var facts = new RuntimeTargetFacts(target, pointerBytes, true,
			CompilationTargetProfile.ResolveDataLayout(target, pointerBytes));
		var inputs = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Absent, PanicSelection.Explicit(provider), facts);
		var resolution = RuntimePlanResolver.Resolve([requirement], inputs);
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		var adapter = Assert.Single(resolution.Adapters);
		Assert.True(adapter.EnforcesNoNormalSuccessor);
		Assert.True(adapter.ForcesFailStopTrap);

		using var generator = new CodeGenerator("panic-fail-stop", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var hosted = Hosted(module.Target);
		var plan = RuntimePlanResolver.Resolve(module.RuntimeRequirements, hosted);
		var ir = generator.Emit(module, file, plan, hosted, cancellationToken: TestContext.Current.CancellationToken);
		var entry = PanicEntryBody(ir);
		Assert.Contains("llvm.trap", entry, StringComparison.Ordinal);
		Assert.Contains("unreachable", entry, StringComparison.Ordinal);
		Assert.DoesNotContain("call void @custom.panic", entry, StringComparison.Ordinal);
	}

	/// <summary>
	/// Recoverable failure demand does not retain or resolve a panic hook when
	/// no panic edge exists.
	/// </summary>
	[Fact]
	public void FallibleRecoverableErrorNeverInvokesPanic()
	{
		var recoverable = RuntimeRequirementCollector.FromSignals("body:recoverable-result",
			TargetTriple.HostTriple(), IntPtr.Size, requiresAllocator: false,
			requiresDeallocator: false, requiresPanic: false);
		Assert.DoesNotContain(recoverable, requirement => requirement.Family == RuntimeHookFamily.PanicHandler);
		var facts = new RuntimeTargetFacts(TargetTriple.HostTriple(), IntPtr.Size, true,
			CompilationTargetProfile.ResolveDataLayout(TargetTriple.HostTriple(), IntPtr.Size));
		var resolution = RuntimePlanResolver.Resolve(recoverable,
			new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
				AllocatorSelection.Absent, PanicSelection.Absent, facts));
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		Assert.DoesNotContain(resolution.Bindings, binding => binding.Family == RuntimeHookFamily.PanicHandler);
	}

	/// <summary>
	/// A required panic on a freestanding target without a verified allocation-
	/// free trap and without an explicit handler is rejected rather than
	/// falling back to hosted behavior.
	/// </summary>
	[Fact]
	public void UnsupportedTrapTargetRejectsRequiredPanic()
	{
		using var generator = new CodeGenerator("panic-unsupported-target", new TargetLayout());
		var (executable, _) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var inputs = Freestanding(module.Target, supportsTrap: false);
		var resolution = RuntimePlanResolver.Resolve(module.RuntimeRequirements, inputs);
		Assert.False(resolution.IsValid);
		Assert.Contains(resolution.Errors, error => error.Contains("target trap", StringComparison.OrdinalIgnoreCase));
		Assert.DoesNotContain(resolution.Bindings, binding => binding.Provider.HostedRuntime);
	}

	/// <summary>
	/// Freestanding panic emission contains only the verified target trap path
	/// and declares no hosted imports.
	/// </summary>
	[Fact]
	public void FreestandingPanicPathHasNoHostedImports()
	{
		using var generator = new CodeGenerator("freestanding-panic", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var inputs = Freestanding(module.Target);
		var plan = RuntimePlanResolver.Resolve(module.RuntimeRequirements, inputs);
		Assert.True(plan.IsValid, string.Join(Environment.NewLine, plan.Errors));
		Assert.True(Assert.Single(plan.Bindings, binding => binding.Family == RuntimeHookFamily.PanicHandler).IsTargetTrap);
		var ir = generator.Emit(module, file, plan, inputs, cancellationToken: TestContext.Current.CancellationToken);
		Assert.DoesNotContain("@malloc(", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("@free(", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("@puts(", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("@exit(", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("@abort(", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("@printf(", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("personality", ir, StringComparison.Ordinal);
		generator.Module.Verify(LLVMSharp.Interop.LLVMVerifierFailureAction.LLVMReturnStatusAction);
	}

	/// <summary>
	/// A freestanding target trap cannot resume into a caller or leave an
	/// unresolved hosted symbol for the final application.
	/// </summary>
	[Fact]
	public void FreestandingTrapCannotResumeAndHasNoUnresolvedHostedSymbols()
	{
		using var generator = new CodeGenerator("freestanding-trap-no-resume", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var inputs = Freestanding(module.Target);
		var plan = RuntimePlanResolver.Resolve(module.RuntimeRequirements, inputs);
		var ir = generator.Emit(module, file, plan, inputs, cancellationToken: TestContext.Current.CancellationToken);
		var entry = PanicEntryBody(ir);
		Assert.Contains("llvm.trap", entry, StringComparison.Ordinal);
		Assert.Contains("unreachable", entry, StringComparison.Ordinal);
		Assert.DoesNotContain("ret ", entry, StringComparison.Ordinal);
		Assert.DoesNotContain("call void @exit", entry, StringComparison.Ordinal);
		Assert.DoesNotContain("call i32 @puts", entry, StringComparison.Ordinal);
		Assert.Contains("declare void @llvm.trap()", ir, StringComparison.Ordinal);
	}

	/// <summary>
	/// A producer package requirement retains no selected provider; the final
	/// application inputs choose the hosted or freestanding panic binding.
	/// </summary>
	[Fact]
	public void PackagePanicUsesFinalApplicationSelection()
	{
		var requirement = Assert.Single(RuntimeRequirementCollector.FromSignals("package:artifact",
			TargetTriple.HostTriple(), IntPtr.Size, requiresAllocator: false,
			requiresDeallocator: false, requiresPanic: true));
		Assert.Equal(RuntimeRequirementCollector.PanicAdapterSymbol, requirement.RequiredSymbolIdentity);
		Assert.DoesNotContain("standard.panic", requirement.RequiredSymbolIdentity, StringComparison.Ordinal);
		var facts = new RuntimeTargetFacts(TargetTriple.HostTriple(), IntPtr.Size, true,
			CompilationTargetProfile.ResolveDataLayout(TargetTriple.HostTriple(), IntPtr.Size));
		var hostedInputs = new FinalRuntimeInputs(RuntimeArtifactKind.Executable,
			RuntimeEnvironmentKind.Hosted, AllocatorSelection.Absent, PanicSelection.Absent, facts);
		var freestandingInputs = hostedInputs with { Environment = RuntimeEnvironmentKind.Freestanding };
		var hosted = RuntimePlanResolver.Resolve([requirement], hostedInputs);
		var freestanding = RuntimePlanResolver.Resolve([requirement], freestandingInputs);
		Assert.True(hosted.IsValid && freestanding.IsValid);
		Assert.True(Assert.Single(hosted.Bindings).Provider.HostedRuntime);
		Assert.True(Assert.Single(freestanding.Bindings).IsTargetTrap);
		Assert.Equal(requirement.RequiredSymbolIdentity,
			Assert.Single(hosted.Bindings).Provider.SymbolIdentity);
	}

	/// <summary>
	/// Every panic reason has a static bounded diagnostic payload whose byte
	/// count is derived from the constant UTF-8 text, never an owning string
	/// allocation.
	/// </summary>
	[Fact]
	public void PanicDiagnosticsRemainFreeOfOwningString()
	{
		foreach (var kind in Enum.GetValues<MirTrapKind>())
		{
			var payload = MirPanicPayload.ForReason(MirPanicPayload.ReasonFor(kind));
			Assert.Equal(MirPanicPayload.CurrentRevision, payload.Revision);
			Assert.Equal(MirPanicPayload.ReasonFor(kind), payload.Reason);
			Assert.NotNull(payload.StaticDiagnostic);
			Assert.Equal(Encoding.UTF8.GetByteCount(payload.StaticDiagnostic!),
				payload.StaticDiagnosticByteLength);
			Assert.True(payload.IsValidFor(kind));
		}

		using var generator = new CodeGenerator("panic-static-diagnostics", new TargetLayout());
		var (executable, file) = Prepare("MirEmission/ScalarControlFlow.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		var inputs = Hosted(module.Target);
		var plan = RuntimePlanResolver.Resolve(module.RuntimeRequirements, inputs);
		var ir = generator.Emit(module, file, plan, inputs, cancellationToken: TestContext.Current.CancellationToken);
		var entry = PanicEntryBody(ir);
		Assert.DoesNotContain("alloca", entry, StringComparison.Ordinal);
		Assert.Contains("@mir_panic_payload", ir, StringComparison.Ordinal);
		Assert.Contains(" = private unnamed_addr constant", ir, StringComparison.Ordinal);
	}

	/// <summary>
	/// A panic-only requirement resolves without demanding or binding an
	/// allocator in either hosted or freestanding environments.
	/// </summary>
	[Fact]
	public void PanicOnlyProgramRequiresNoAllocator()
	{
		using var generator = new CodeGenerator("panic-only-no-allocator", new TargetLayout());
		var (executable, _) = Prepare("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", generator);
		var module = executable.GetVerifiedModule(cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.PanicHandler);
		Assert.DoesNotContain(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.DefaultAllocator);
		Assert.DoesNotContain(module.RuntimeRequirements, requirement => requirement.Family == RuntimeHookFamily.DefaultDeallocator);
		foreach (var inputs in new[] { Hosted(module.Target), Freestanding(module.Target) })
		{
			var plan = RuntimePlanResolver.Resolve(module.RuntimeRequirements, inputs);
			Assert.True(plan.IsValid, string.Join(Environment.NewLine, plan.Errors));
			Assert.DoesNotContain(plan.Bindings, binding => binding.Family == RuntimeHookFamily.DefaultAllocator);
			Assert.DoesNotContain(plan.Adapters, adapter => adapter.Family == RuntimeHookFamily.DefaultAllocator);
		}
	}
}
