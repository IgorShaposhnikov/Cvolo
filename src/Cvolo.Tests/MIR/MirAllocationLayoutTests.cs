using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Tests.Core;
using TestCases = Cvolo.Tests.Shared.TestCases;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Authoritative allocation descriptor, stride, zero-sized representation and
/// checked size arithmetic fixtures. These tests exercise the I3 boundary only.
/// </summary>
public sealed class MirAllocationLayoutTests : CompilerTestBase
{
	private static readonly TargetContext HostTarget = CompilationTargetProfile.Resolve("x86_64-pc-linux-gnu", 8);

	private static TypeLayoutService Service(TargetContext? target = null)
	{
		return new TypeLayoutService(target ?? HostTarget);
	}

	private static StructTypeSymbol Struct(string name, params (string Name, TypeSymbol Type)[] fields)
	{
		return new StructTypeSymbol(name, [.. fields.Select(field => new StructFieldSymbol(field.Name, field.Type))])
		{
			IsSequentialLayout = true
		};
	}

	private static StructTypeSymbol EmptyStruct(string name = "Empty")
	{
		return new StructTypeSymbol(name, []);
	}

	private MirAllocationDescriptor HostedDescriptor(TypeSymbol type, long count, TypeLayoutService service,
		string providerIdentity = "hosted.default")
	{
		var layout = service.GetLayout(type);
		Assert.True(service.TryComputeAllocationLayout(layout, count, out var facts, out var status));
		Assert.Equal(AllocationLayoutStatus.Valid, status);
		return new MirAllocationDescriptor(type.Identity, type.Identity, MirAllocationProvider.Hosted,
			providerIdentity, count, facts.ElementSize, facts.AllocationStride, facts.Alignment,
			service.Target.LayoutProvenance);
	}

	[Fact]
	public void LayoutDescriptorUsesAuthoritativeStride()
	{
		var service = Service();
		var type = Struct("Padded", ("Kind", TypeSymbol.Byte), ("Value", TypeSymbol.Long));
		var layout = service.GetLayout(type);
		Assert.True(service.TryComputeAllocationLayout(type, 3, out var facts, out var status));
		Assert.Equal(AllocationLayoutStatus.Valid, status);
		Assert.Equal(layout.Size, facts.ElementSize);
		Assert.Equal(layout.AuthoritativeAllocationStride, facts.AllocationStride);
		Assert.Equal(layout.Alignment, facts.Alignment);
		Assert.Equal(facts.AllocationStride * 3, facts.ByteLength);

		var descriptor = HostedDescriptor(type, 3, service);
		Assert.True(descriptor.IsValid());
		Assert.Equal(facts.ByteLength, descriptor.ByteLength);
		Assert.True(descriptor.MatchesLayout(layout, service.Target.LayoutProvenance));
	}

	[Fact]
	public void AllocationStrideDiffersFromStoreSizeUsesAuthoritativeStride()
	{
		var service = Service();
		var layout = new TypeLayout(12, 4, StoreSize: 10, AllocationStride: 16);
		Assert.True(service.TryComputeAllocationLayout(layout, 4, out var facts, out var status));
		Assert.Equal(AllocationLayoutStatus.Valid, status);
		Assert.Equal(12, facts.ElementSize);
		Assert.Equal(10, facts.StoreSize);
		Assert.Equal(16, facts.AllocationStride);
		Assert.Equal(64, facts.ByteLength);
		Assert.NotEqual(4 * 10, facts.ByteLength);
		Assert.NotEqual(4 * 12, facts.ByteLength);

		var descriptor = new MirAllocationDescriptor(TypeSymbol.Byte.Identity, TypeSymbol.Byte.Identity,
			MirAllocationProvider.Hosted, "hosted.default", 4, facts.ElementSize, facts.AllocationStride,
			facts.Alignment, service.Target.LayoutProvenance);
		Assert.True(descriptor.IsValid());
		Assert.Equal(64, descriptor.ByteLength);
		Assert.True(descriptor.MatchesLayout(layout, service.Target.LayoutProvenance));
	}

	[Fact]
	public void LayoutFromTypeMatchesTargetDataLayoutForReorderedNestedTypes()
	{
		const string fixture = "Memory/LayoutReorderedNested.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fixture);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
		var (runCode, _) = ExecuteBinary("LayoutReorderedNested", "Memory");
		Assert.Equal(0, runCode);

		var service = Service(CompilationTargetProfile.ResolveHost());
		var inner = new StructTypeSymbol("Inner",
		[
			new StructFieldSymbol("Tag", TypeSymbol.Byte),
			new StructFieldSymbol("Value", TypeSymbol.Long),
			new StructFieldSymbol("Tail", TypeSymbol.Byte)
		]);
		var outer = new StructTypeSymbol("Outer",
		[
			new StructFieldSymbol("First", inner),
			new StructFieldSymbol("Marker", TypeSymbol.Int),
			new StructFieldSymbol("Second", inner)
		]);
		var outerLayout = service.GetLayout(outer);
		Assert.True(service.TryComputeAllocationLayout(outer, 2, out var facts, out var status));
		Assert.Equal(AllocationLayoutStatus.Valid, status);
		Assert.Equal(outerLayout.Size, facts.ElementSize);
		Assert.Equal(outerLayout.AuthoritativeAllocationStride, facts.AllocationStride);
		Assert.Equal(facts.AllocationStride * 2, facts.ByteLength);
	}

	[Fact]
	public void NegativeOrUnrepresentableCountRejectedBeforeNarrowing()
	{
		var service = Service();
		Assert.False(service.TryComputeAllocationLayout(TypeSymbol.Int, -1, out _, out var negative));
		Assert.Equal(AllocationLayoutStatus.NegativeCount, negative);
		Assert.False(service.TryComputeAllocationLayout(TypeSymbol.Int, (long)int.MaxValue + 1, out _, out var range));
		Assert.Equal(AllocationLayoutStatus.CountOutOfRange, range);

		var narrow = Service(CompilationTargetProfile.Resolve("i686-pc-linux-gnu", 4));
		var stride = new TypeLayout(8, 8, StoreSize: 8, AllocationStride: 8);
		Assert.False(narrow.TryComputeAllocationLayout(stride, 600_000_000L, out _, out var overflow));
		Assert.Equal(AllocationLayoutStatus.Overflow, overflow);
	}

	[Fact]
	public void EmptyHostedAllocationRequiresExplicitSentinelPolicy()
	{
		var service = Service();
		var empty = EmptyStruct();
		var layout = service.GetLayout(empty);
		var hostedZero = new MirAllocationDescriptor(empty.Identity, empty.Identity, MirAllocationProvider.Hosted,
			"hosted.default", 1, 0, 0, layout.Alignment, service.Target.LayoutProvenance);
		Assert.True(hostedZero.IsZeroByte);
		Assert.False(hostedZero.IsValid());

		var zeroCount = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, "hosted.default", 0, 4, 4, 4, service.Target.LayoutProvenance);
		Assert.True(zeroCount.IsZeroByte);
		Assert.False(zeroCount.IsValid());

		var sentinel = new MirAllocationDescriptor(empty.Identity, empty.Identity, MirAllocationProvider.Sentinel,
			null, 1, 0, 0, layout.Alignment, service.Target.LayoutProvenance);
		Assert.True(sentinel.IsValid());
		Assert.True(sentinel.IsZeroByte);
		Assert.True(sentinel.MatchesLayout(layout, service.Target.LayoutProvenance));

		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var hostedPlan = new MirAllocationPlan(Origin(graph), hostedZero, ids[0], ids[1], ids[2], null, null);
		var sentinelPlan = new MirAllocationPlan(Origin(graph), sentinel, ids[0], ids[1], ids[2], null, null);
		Assert.False(MirAllocationPlanValidator.IsValid(graph, hostedPlan));
		Assert.True(MirAllocationPlanValidator.IsValid(graph, sentinelPlan));
		Assert.False(sentinelPlan.HasAllocatorCall);
		Assert.False(sentinelPlan.HasRelease);
	}

	[Fact]
	public void ZeroSizedElementsRetainLogicalCount()
	{
		var service = Service();
		var empty = EmptyStruct();
		Assert.True(service.TryComputeAllocationLayout(empty, 5, out var facts, out var status));
		Assert.Equal(AllocationLayoutStatus.Valid, status);
		Assert.Equal(5, facts.Count);
		Assert.Equal(0, facts.ByteLength);
		Assert.True(facts.IsZeroByte);
		var layout = service.GetLayout(empty);
		var sentinel = new MirAllocationDescriptor(empty.Identity, empty.Identity, MirAllocationProvider.Sentinel,
			null, 5, 0, 0, layout.Alignment, service.Target.LayoutProvenance);
		Assert.True(sentinel.IsValid());
		Assert.Equal(5, sentinel.ElementCount);
		Assert.Equal(0, sentinel.ByteLength);
		Assert.True(sentinel.IsZeroByte);
		Assert.True(sentinel.MatchesLayout(layout, service.Target.LayoutProvenance));
	}

	[Fact]
	public void StrideOrAlignmentMismatchRejected()
	{
		var service = Service();
		var valid = HostedDescriptor(TypeSymbol.Int, 4, service);
		Assert.True(valid.IsValid());
		Assert.False((valid with { ElementAlignment = 3 }).IsValid());
		Assert.False((valid with { ElementAlignment = 8 }).IsValid());
		Assert.False((valid with { ElementStride = 2 }).IsValid());
		var executableStride = valid with { ElementStride = 8 };
		Assert.True(executableStride.IsValid());
		Assert.False(executableStride.MatchesLayout(service.GetLayout(TypeSymbol.Int), service.Target.LayoutProvenance));
		Assert.False((valid with { ElementSize = 8 }).MatchesLayout(service.GetLayout(TypeSymbol.Int), service.Target.LayoutProvenance));
		Assert.False((valid with { LayoutProvenance = "other-target" }).MatchesLayout(service.GetLayout(TypeSymbol.Int), service.Target.LayoutProvenance));

		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var serviceForGraph = Service(CompilationTargetProfile.ResolveHost());
		var authoritative = serviceForGraph.GetLayout(TypeSymbol.Int);
		var matching = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, "hosted.default", 4, authoritative.Size,
			authoritative.AuthoritativeAllocationStride, authoritative.Alignment,
			serviceForGraph.Target.LayoutProvenance);
		var plan = new MirAllocationPlan(Origin(graph), matching, ids[0], ids[1], ids[2], ids[3], null);
		var types = new Dictionary<TypeIdentity, TypeSymbol> { [TypeSymbol.Int.Identity] = TypeSymbol.Int };
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan, serviceForGraph, types));
		Assert.False(MirAllocationPlanValidator.IsValid(graph, plan with { Descriptor = executableStride }, serviceForGraph, types));
	}

	[Fact]
	public void AllocationSizeOverflowDiagnosedBeforeEmission()
	{
		var service = Service();
		var huge = new TypeLayout(1L << 40, 8, StoreSize: 1L << 40, AllocationStride: 1L << 40);
		Assert.False(service.TryComputeAllocationLayout(huge, 1L << 30, out _, out var status));
		Assert.Equal(AllocationLayoutStatus.Overflow, status);
		var descriptor = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, "hosted.default", 1L << 30, huge.Size, huge.AuthoritativeAllocationStride,
			huge.Alignment, service.Target.LayoutProvenance);
		Assert.False(descriptor.IsValid());

		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var invalidPlan = new MirAllocationPlan(Origin(graph), descriptor, ids[0], ids[1], ids[2], ids[3], null);
		Assert.False(MirAllocationPlanValidator.IsValid(graph, invalidPlan));
	}

	[Fact]
	public void ZeroSizedLayoutIsNotUnknownLayout()
	{
		var service = Service();
		var empty = EmptyStruct();
		Assert.True(service.TryGetLayout(empty, out var layout));
		Assert.Equal(0, layout.Size);
		Assert.Equal(1, layout.Alignment);
		Assert.Equal(0, layout.AuthoritativeAllocationStride);
		Assert.Equal(TypeLayoutStatus.Concrete, service.QueryLayout(empty).Status);
		Assert.NotEqual(TypeLayoutStatus.Invalid, service.QueryLayout(empty).Status);
		Assert.NotEqual(TypeLayoutStatus.Unsupported, service.QueryLayout(empty).Status);
		Assert.True(service.TryInspect(empty, out var inspection));
		Assert.Equal(0, inspection.Size);
		Assert.Equal(1, inspection.Alignment);
		Assert.True(service.TryComputeAllocationLayout(empty, 2, out var facts, out var status));
		Assert.Equal(AllocationLayoutStatus.Valid, status);
		Assert.Equal(0, facts.ByteLength);
		Assert.True(facts.IsZeroByte);
	}

	[Fact]
	public void ZstFieldDeclarationOrderAndCleanupRemainLogical()
	{
		var service = Service();
		var first = EmptyStruct("First");
		var second = EmptyStruct("Second");
		var holder = Struct("Holder", ("A", first), ("B", second));
		var plan = service.GetStructPlan(holder);
		Assert.Equal(0, plan.Size);
		Assert.Equal(1, plan.Alignment);
		Assert.Equal(["A", "B"], plan.Fields.Select(field => field.Name));
		Assert.Equal([0, 1], plan.Fields.Select(field => field.DeclarationIndex));
		Assert.All(plan.Fields, field =>
		{
			Assert.Equal(0, field.Offset);
			Assert.Equal(0, field.Size);
		});

		const string fixture = "Memory/ZstLogicalFields.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fixture);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
		var (runCode, _) = ExecuteBinary("ZstLogicalFields", "Memory");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void ZstArrayBoundsAreLogicalAndDoNotAllocate()
	{
		var service = Service();
		var empty = EmptyStruct("Marker");
		Assert.True(service.TryComputeAllocationLayout(empty, 3, out var facts, out var status));
		Assert.Equal(AllocationLayoutStatus.Valid, status);
		Assert.Equal(3, facts.Count);
		Assert.Equal(0, facts.ByteLength);
		Assert.True(facts.IsZeroByte);
		var layout = service.GetLayout(empty);
		var dynamicSentinel = new MirAllocationDescriptor(empty.Identity, empty.Identity,
			MirAllocationProvider.Sentinel, null, 0, 0, 0, layout.Alignment,
			service.Target.LayoutProvenance, DynamicElementCount: true);
		Assert.True(dynamicSentinel.IsValid());
		Assert.True(dynamicSentinel.IsZeroByte);

		const string fixture = "Memory/ZstHeapArray.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fixture);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
		var (runCode, _) = ExecuteBinary("ZstHeapArray", "Memory");
		Assert.Equal(0, runCode);
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var sentinelPlan = new MirAllocationPlan(Origin(graph), dynamicSentinel, ids[0], ids[1], ids[2], null, null);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, sentinelPlan));
	}

	[Fact]
	public void ZstSentinelIsAlignedNonNullAndNeverFreed()
	{
		var service = Service();
		var empty = EmptyStruct();
		var layout = service.GetLayout(empty);
		var sentinel = new MirAllocationDescriptor(empty.Identity, empty.Identity, MirAllocationProvider.Sentinel,
			null, 4, 0, 0, layout.Alignment, service.Target.LayoutProvenance);
		Assert.True(sentinel.IsValid());
		Assert.True(sentinel.ElementAlignment > 0);
		Assert.Equal(0, sentinel.ByteLength);
		Assert.Null(sentinel.ProviderIdentity);
		Assert.True(sentinel.MatchesLayout(layout, service.Target.LayoutProvenance));

		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var ids = Blocks(graph);
		var plan = new MirAllocationPlan(Origin(graph), sentinel, ids[0], ids[1], ids[2], null, null);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.False(plan.HasAllocatorCall);
		Assert.False(plan.HasRelease);
		Assert.True(plan.ProviderIsSentinel());
	}

	[Fact]
	public void ZstDoesNotAcquireFalseNullNiche()
	{
		var service = Service();
		var empty = EmptyStruct();
		var union = new UnionTypeSymbol("MaybeEmpty",
			[new UnionFieldSymbol("Empty", empty, false)]);
		Assert.False(union.IsNpoEligible);
		var plan = service.GetUnionPlan(union);
		Assert.NotEqual(UnionRepresentation.NullPointer, plan.Representation);
		Assert.Equal(UnionRepresentation.Tagged, plan.Representation);
		Assert.True(plan.Size > 0);
	}

	[Fact]
	public void ZstNativeByValuePassingRejected()
	{
		var empty = new StructTypeSymbol("EmptyNative", []) { IsSequentialLayout = true };
		Assert.False(NativeAbiRepresentability.IsNativeAbiRepresentable(empty, NativeAbiPosition.Parameter));
		Assert.False(NativeAbiRepresentability.IsNativeAbiRepresentable(empty, NativeAbiPosition.Return));
		Assert.False(NativeAbiRepresentability.IsNativeAbiRepresentable(empty, NativeAbiPosition.ImportedExternParameter));

		var nested = new StructTypeSymbol("NestedEmpty", [new StructFieldSymbol("Value", empty)])
		{
			IsSequentialLayout = true
		};
		Assert.False(NativeAbiRepresentability.IsNativeAbiRepresentable(nested, NativeAbiPosition.Parameter));
		var nonEmpty = new StructTypeSymbol("NonEmpty", [new StructFieldSymbol("Value", TypeSymbol.Int)])
		{
			IsSequentialLayout = true
		};
		Assert.True(NativeAbiRepresentability.IsNativeAbiRepresentable(nonEmpty, NativeAbiPosition.Parameter));
	}

	[Fact]
	public void ZeroSizedAggregateNoAliasIsNotClaimed()
	{
		var service = Service();
		var empty = EmptyStruct();
		var array = new ArrayTypeSymbol(empty, 4);
		Assert.False(service.ImpliesDisjointAddresses(empty));
		Assert.False(service.ImpliesDisjointAddresses(array));
		Assert.True(service.ImpliesDisjointAddresses(TypeSymbol.Int));
		Assert.True(service.TryComputeAllocationLayout(empty, 4, out var facts, out var status));
		Assert.Equal(AllocationLayoutStatus.Valid, status);
		Assert.True(facts.IsZeroByte);
		Assert.Equal(0, facts.ByteLength);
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
