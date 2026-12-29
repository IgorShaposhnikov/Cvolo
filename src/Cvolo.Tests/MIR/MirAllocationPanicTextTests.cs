using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Drivers;
using Cvolo.Packaging;
using Cvolo.Tests.Core;
using TestCases = Cvolo.Tests.Shared.TestCases;
using TestFileSystem = Cvolo.Tests.Shared.TestFileSystem;

namespace Cvolo.Tests.MIR;

public sealed class MirAllocationPanicTextTests : CompilerTestBase
{
	/// <summary>
	/// A zero-byte allocation sequence is an approved sentinel with logical
	/// elements, no allocator call and no release path.
	/// </summary>
	[Fact]
	public void ZeroByteAllocationUsesApprovedSentinel()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var descriptor = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Sentinel, null, ElementCount: 8, ElementSize: 0, ElementStride: 0);
		var plan = new MirAllocationPlan(Origin(graph), descriptor, ids[0], ids[1], ids[2], null, null);
		Assert.True(descriptor.IsValid());
		Assert.True(descriptor.IsZeroByte);
		Assert.False(plan.HasAllocatorCall);
		Assert.False(plan.HasRelease);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.True(MirStructuralVerifier.IsValid(graph with { AllocationPlans = [plan] }));

		var sized = plan with { Descriptor = descriptor with { ElementSize = 4 } };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, sized));
		var initialized = plan with { InitializeInPlace = ids[3] };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, initialized));
		var hostedZero = plan with { Descriptor = descriptor with { Provider = MirAllocationProvider.Hosted, ProviderIdentity = "hosted" } };
		Assert.False(hostedZero.Descriptor.IsValid());
		Assert.False(MirAllocationPlanValidator.IsValid(graph, hostedZero));
	}

	/// <summary>
	/// Partial array cleanup retains the actual initialized prefix extent
	/// and rejects extents outside the descriptor's logical element count.
	/// </summary>
	[Fact]
	public void PartialArrayCleanupDestroysOnlyLivePrefix()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var descriptor = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, "runtime.allocator.v1", ElementCount: 4, ElementSize: 4, ElementStride: 4);
		var cleanup = new MirAllocationLivePrefixCleanup(ids[1], ids[2], ids[3], ids[4], InitializedExtent: 2);
		var plan = new MirAllocationPlan(Origin(graph), descriptor, ids[0], ids[1], ids[2], ids[5], cleanup);
		Assert.True(descriptor.IsValid());
		Assert.True(plan.MayHavePartialElements);
		Assert.Equal(2, plan.LivePrefix!.InitializedExtent);
		Assert.True(plan.LivePrefix.InitializedExtent < descriptor.ElementCount);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.True(MirStructuralVerifier.IsValid(graph with { AllocationPlans = [plan] }));

		var overrun = plan with { LivePrefix = cleanup with { InitializedExtent = 5 } };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, overrun));
		var negative = plan with { LivePrefix = cleanup with { InitializedExtent = -1 } };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, negative));
		var single = plan with { Descriptor = descriptor with { ElementCount = 1 }, LivePrefix = cleanup with { InitializedExtent = 1 } };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, single));
	}

	/// <summary>
	/// Element destruction and live-prefix advances precede allocator
	/// release in the ordered cleanup plan.
	/// </summary>
	[Fact]
	public void AllocatorRunsAfterElements()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var descriptor = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, "runtime.allocator.v1", ElementCount: 4, ElementSize: 4, ElementStride: 4);
		var cleanup = new MirAllocationLivePrefixCleanup(ids[1], ids[2], ids[3], ids[4], InitializedExtent: 2);
		var plan = new MirAllocationPlan(Origin(graph), descriptor, ids[0], ids[1], ids[2], ids[5], cleanup);
		Assert.True(cleanup.LivePrefixCheck.Ordinal < cleanup.DestroyElement.Ordinal);
		Assert.True(cleanup.DestroyElement.Ordinal < cleanup.ReleaseAllocator.Ordinal);
		Assert.True(cleanup.NextElement.Ordinal < cleanup.ReleaseAllocator.Ordinal);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));

		var releaseBeforeDestroy = plan with { LivePrefix = new MirAllocationLivePrefixCleanup(ids[1], ids[3], ids[2], ids[2], 2) };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, releaseBeforeDestroy));
		var nextAfterRelease = plan with { LivePrefix = new MirAllocationLivePrefixCleanup(ids[1], ids[2], ids[4], ids[3], 2) };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, nextAfterRelease));
	}

	/// <summary>
	/// Panic is a non-returning trap contract with an explicit handler
	/// identity and no normal cleanup or return continuation.
	/// </summary>
	[Fact]
	public void PanicAbortsWithoutFallthrough()
	{
		var graph = Lower("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", "Shift");
		var trapBlock = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirTrap);
		Assert.Empty(MirControlFlow.Successors(trapBlock.Terminator));
		var plan = new MirPanicPlan(trapBlock.Terminator.Origin, "runtime.panic.v1", trapBlock.Id);
		Assert.True(MirPanicPlanValidator.IsValid(graph, plan));
		Assert.True(MirStructuralVerifier.IsValid(graph with { PanicPlans = [plan] }));

		var missing = plan with { HandlerIdentity = " " };
		Assert.False(MirPanicPlanValidator.IsValid(graph, missing));
		var fallthrough = plan with { PanicBlock = graph.Entry };
		Assert.False(MirPanicPlanValidator.IsValid(graph, fallthrough));
		Assert.False(MirStructuralVerifier.IsValid(graph with { PanicPlans = [fallthrough] }));
	}

	/// <summary>
	/// Character iteration decodes each UTF-8 lead byte once with its actual
	/// deterministic width and stops at NUL.
	/// </summary>
	[Fact]
	public void CharsDecodesUtf8OnceWithActualWidth()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		Assert.Equal(1, MirTextPlanValidator.Utf8LeadWidth(0x7F));
		Assert.Equal(2, MirTextPlanValidator.Utf8LeadWidth(0xC3));
		Assert.Equal(3, MirTextPlanValidator.Utf8LeadWidth(0xE2));
		Assert.Equal(4, MirTextPlanValidator.Utf8LeadWidth(0xF1));
		Assert.Equal(0, MirTextPlanValidator.Utf8LeadWidth(0x80));
		var plan = new MirTextCharsPlan(Origin(graph), ids[0], ids[1], 0xE2, DecodedWidth: 3, DecodesOnce: true, TerminatesAtNul: true);
		Assert.True(MirTextPlanValidator.IsValid(graph, plan));
		Assert.True(MirStructuralVerifier.IsValid(graph with { TextPlans = [plan] }));

		Assert.False(MirTextPlanValidator.IsValid(graph, plan with { DecodedWidth = 2 }));
		Assert.False(MirTextPlanValidator.IsValid(graph, plan with { DecodesOnce = false }));
		Assert.False(MirTextPlanValidator.IsValid(graph, plan with { LeadByte = 0x80, DecodedWidth = 1 }));
		Assert.False(MirTextPlanValidator.IsValid(graph, plan with { Decode = ids[1], Continue = ids[0] }));
		Assert.False(MirTextPlanValidator.IsValid(graph, plan with { TerminatesAtNul = false }));
	}

	/// <summary>
	/// A staged text builder publishes only after staging, layout receipt
	/// and NUL termination; fallible failure cannot enter publication.
	/// </summary>
	[Fact]
	public void TextBuilderPublishesOnlyAfterLayoutReceipt()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var plan = new MirTextBuilderPlan(Origin(graph), ids[0], ids[1], ids[2], ids[3], EndsWithNul: true);
		Assert.True(MirTextPlanValidator.IsValid(graph, plan));
		Assert.True(MirStructuralVerifier.IsValid(graph with { TextPlans = [plan] }));

		Assert.False(MirTextPlanValidator.IsValid(graph, plan with { Stage = ids[0], LayoutReceipt = ids[2], Publish = ids[1] }));
		Assert.False(MirTextPlanValidator.IsValid(graph, plan with { FallibleFailure = plan.Publish }));
		Assert.False(MirTextPlanValidator.IsValid(graph, plan with { EndsWithNul = false }));
	}

	/// <summary>
	/// Borrowed and static C-string views never deallocate and name no
	/// release target; only owned C-strings declare a distinct release.
	/// </summary>
	[Fact]
	public void BorrowedCStringNeverDeallocates()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var borrowed = new MirCStringPlan(Origin(graph), MirTextOwnership.Borrowed, ids[0], null, TerminatesAtNul: true);
		var external = new MirCStringPlan(Origin(graph), MirTextOwnership.Static, ids[0], null, TerminatesAtNul: true);
		Assert.True(MirTextPlanValidator.IsValid(graph, borrowed));
		Assert.True(MirTextPlanValidator.IsValid(graph, external));
		Assert.True(MirStructuralVerifier.IsValid(graph with { TextPlans = [borrowed] }));
		Assert.False(MirTextPlanValidator.IsValid(graph, borrowed with { Release = ids[1] }));
		Assert.False(MirTextPlanValidator.IsValid(graph, external with { Release = ids[1] }));

		var owned = new MirCStringPlan(Origin(graph), MirTextOwnership.Owned, ids[0], ids[1], TerminatesAtNul: true);
		Assert.True(MirTextPlanValidator.IsValid(graph, owned));
		Assert.False(MirTextPlanValidator.IsValid(graph, owned with { Release = null }));
		Assert.False(MirTextPlanValidator.IsValid(graph, owned with { Release = owned.Source }));
		Assert.False(MirTextPlanValidator.IsValid(graph, owned with { TerminatesAtNul = false }));
	}

	/// <summary>
	/// A hosted allocation without an explicit provider identity fails
	/// admission instead of selecting an implicit allocator.
	/// </summary>
	[Fact]
	public void HostedProviderAbsentFailsAtAdmission()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var missing = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, null, ElementCount: 4, ElementSize: 4, ElementStride: 4);
		var plan = new MirAllocationPlan(Origin(graph), missing, ids[0], ids[1], ids[2], ids[3], null);
		Assert.False(missing.IsValid());
		Assert.False(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.False(MirStructuralVerifier.IsValid(graph with { AllocationPlans = [plan] }));

		var blank = missing with { ProviderIdentity = " " };
		Assert.False(blank.IsValid());
		var present = missing with { ProviderIdentity = "runtime.allocator.v1" };
		Assert.True(present.IsValid());
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan with { Descriptor = present }));
	}

	[Fact]
	public void RuntimeRequirementArchitectureSeparatesPanicAndAllocation()
	{
		var panicOnly = RuntimeRequirementCollector.FromSignals("body:panic-only",
			TargetTriple.HostTriple(), IntPtr.Size, requiresAllocator: false,
			requiresDeallocator: false, requiresPanic: true);
		var panicRequirement = Assert.Single(panicOnly);
		Assert.Equal(RuntimeHookFamily.PanicHandler, panicRequirement.Family);
		Assert.Equal(RuntimeRequirementCollector.PanicAdapterSymbol, panicRequirement.RequiredSymbolIdentity);
		var hosted = new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Absent, PanicSelection.Absent,
			new RuntimeTargetFacts(TargetTriple.HostTriple(), IntPtr.Size, true,
				CompilationTargetProfile.ResolveDataLayout(TargetTriple.HostTriple(), IntPtr.Size)));
		var resolution = RuntimePlanResolver.Resolve(panicOnly, hosted);
		Assert.True(resolution.IsValid, string.Join(Environment.NewLine, resolution.Errors));
		var binding = Assert.Single(resolution.Bindings);
		Assert.True(binding.Provider.HostedRuntime);
		Assert.False(resolution.HasHiddenHostedImports);
		var freestanding = hosted with { Environment = RuntimeEnvironmentKind.Freestanding };
		var trap = RuntimePlanResolver.Resolve(panicOnly, freestanding);
		Assert.True(trap.IsValid, string.Join(Environment.NewLine, trap.Errors));
		Assert.True(Assert.Single(trap.Bindings).IsTargetTrap);
		Assert.False(trap.HasHiddenHostedImports);
		Assert.DoesNotContain(trap.Bindings, candidate => candidate.Family == RuntimeHookFamily.DefaultAllocator);
	}

	[Fact]
	public void RealHeapProgramRoundTripsRuntimeRequirementDiagnostics()
	{
		var directory = Directory.CreateTempSubdirectory("cvolo-real-heap-runtime-");
		try
		{
			var source = Path.Combine(directory.FullName, "BoundHeapBody.cvl");
			File.Copy(TestCases.PathOf("Memory/BoundHeapBody.cvl"), source);
			var driver = new CompilerDriver(new PackageCache(Path.Combine(directory.FullName, "cache")));
			var hosted = driver.Compile(source, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0",
				checkOnly: true);
			Assert.Equal(0, hosted);
			var invalid = driver.Compile(source, llvmOnly: true, isShared: false, emitIr: false, optLevel: "O0",
				checkOnly: true, defaultAllocator: "   ");
			Assert.NotEqual(0, invalid);
		}
		finally
		{
			TestFileSystem.DeleteDirectory(directory.FullName);
		}
	}

	/// <summary>
	/// Real lowering attaches versioned payload metadata to every reachable
	/// trap plan and rejects an incompatible reason or fallthrough target.
	/// </summary>
	[Fact]
	public void RealLoweringPanicPlansCarryVersionedPayloads()
	{
		var graph = Lower("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", "Shift");
		var plan = Assert.Single(graph.PanicPlans);
		Assert.True(MirPanicPlanValidator.IsValid(graph, plan));
		Assert.Equal(MirPanicPayload.CurrentRevision, plan.Payload.Revision);
		Assert.True(plan.Payload.IsValidFor(MirTrapKind.IntegerDomain));
		Assert.False(plan.Payload.IsValidFor(MirTrapKind.Bounds));
		Assert.False(MirPanicPlanValidator.IsValid(graph, plan with { PanicBlock = graph.Entry }));
	}

	private MirBody Lower(string file, string function)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return graph;
	}

	private static MirBlockId[] Blocks(MirBody graph)
	{
		var ids = graph.Blocks.Select(block => block.Id).OrderBy(id => id.Ordinal).ToArray();
		Assert.True(ids.Length >= 6, "Synthetic extension plan fixture needs at least six blocks.");
		return ids;
	}

	private static HirOrigin Origin(MirBody graph)
	{
		return graph.Blocks[0].Terminator.Origin;
	}
}
