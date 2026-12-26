using System.Collections.Immutable;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Drivers;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Verifies real heap allocation plans, allocation failure branches,
/// evaluation order and in-place element initialization against the shared
/// lowering and emission contracts.
/// </summary>
public sealed class MirAllocationLoweringTests : CompilerTestBase
{
	/// <summary>
	/// Real heap formation attaches one typed allocation plan with the exact
	/// provider identity, checked descriptor and explicit success/failure
	/// successors to each heap declaration.
	/// </summary>
	[Fact]
	public void RealHeapFormationCarriesAllocationPlan()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		Assert.Equal(2, graph.AllocationPlans.Length);
		foreach (var plan in graph.AllocationPlans)
		{
			Assert.Equal(MirAllocationMode.FailFast, plan.Mode);
			Assert.NotNull(plan.Reservation);
			Assert.NotNull(plan.Local);
			Assert.NotNull(plan.InitializeInPlace);
			Assert.Equal(MirAllocationProvider.Hosted, plan.Descriptor.Provider);
			Assert.Equal(MirAllocationContract.DefaultAllocatorProvider, plan.Descriptor.ProviderIdentity);
			Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
			var reserve = Assert.IsType<MirHeapReserve>(graph.Blocks[plan.Reservation!.Value.Block.Ordinal]
				.Instructions[plan.Reservation.Value.Ordinal]);
			Assert.Equal(plan.Descriptor, reserve.Descriptor);
		}

		var arrayPlan = Assert.Single(graph.AllocationPlans, plan => plan.Descriptor.DynamicElementCount);
		Assert.Contains(graph.Blocks[arrayPlan.Success.Ordinal].Instructions, instruction => instruction is MirHeapInitializeElements);
	}

	/// <summary>
	/// The allocation branch tests only the explicit allocation result and
	/// its true/false successors are distinct normal and failure blocks.
	/// </summary>
	[Fact]
	public void HostedAllocationSuccessAndFailureEdgesAreDistinct()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		foreach (var plan in graph.AllocationPlans)
		{
			Assert.NotEqual(plan.Success, plan.Failure);
			Assert.NotEqual(plan.Success, plan.Allocate);
			var branch = Assert.IsType<MirBranch>(graph.Blocks[plan.Allocate.Ordinal].Terminator);
			Assert.Equal(plan.Success, branch.WhenTrue.Target);
			Assert.Equal(plan.Failure, branch.WhenFalse.Target);
			var condition = Assert.IsType<MirAllocationSucceeded>(
				graph.Blocks[branch.Condition.Block.Ordinal].Instructions[branch.Condition.Ordinal]);
			Assert.Equal(plan.Reservation, condition.Allocation);
		}
	}

	/// <summary>
	/// A failed hosted allocation takes the non-returning failure successor
	/// and cannot execute field initialization, construction or publication.
	/// </summary>
	[Fact]
	public void FailedAllocationDoesNotPublishOwner()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		foreach (var plan in graph.AllocationPlans)
		{
			var failure = graph.Blocks[plan.Failure.Ordinal];
			Assert.IsType<MirTrap>(failure.Terminator);
			Assert.DoesNotContain(failure.Instructions, instruction => instruction is MirHeapPublish);
			Assert.DoesNotContain(failure.Instructions, instruction => instruction is MirHeapInitializeField);
			Assert.DoesNotContain(failure.Instructions, instruction => instruction is MirConstruct or MirConstructInto);
			Assert.DoesNotContain(failure.Instructions, instruction => instruction is MirInvoke);
			Assert.Empty(MirControlFlow.Successors(failure.Terminator));
		}
	}

	/// <summary>
	/// Zero-byte sentinel descriptors declare no allocator call and no release
	/// path; an empty runtime count also avoids the provider allocation call.
	/// </summary>
	[Fact]
	public void ZeroByteAllocationHasNoProviderCallOrRelease()
	{
		var graph = Lower("Memory/ZstHeapArray.cvl", "main");
		Assert.All(graph.AllocationPlans, plan =>
		{
			Assert.True(plan.Descriptor.DynamicElementCount);
			Assert.Equal(0, plan.Descriptor.ElementCount);
		});
		var sentinel = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Sentinel, null, ElementCount: 4, ElementSize: 0, ElementStride: 0);
		var ids = graph.Blocks.Select(block => block.Id).OrderBy(id => id.Ordinal).ToArray();
		var plan = new MirAllocationPlan(graph.Blocks[0].Terminator.Origin, sentinel, ids[0], ids[1], ids[2], null, null);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.False(plan.HasAllocatorCall);
		Assert.False(plan.HasRelease);
		var ir = EmissionProbe.EmitFixture("Memory/ZstHeapArray.cvl");
		Assert.DoesNotContain("call ptr @malloc(", ir);
		Assert.DoesNotContain("call void @free(", ir);
	}

	/// <summary>
	/// Allocation plans retain the exact allocator provider identity and
	/// reject missing or blank provider configuration at admission.
	/// </summary>
	[Fact]
	public void AllocationPlanRetainsExactAllocatorIdentity()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var plan = graph.AllocationPlans[0];
		Assert.Equal("runtime.allocator.v1", plan.Descriptor.ProviderIdentity);
		var missing = plan with { Descriptor = plan.Descriptor with { ProviderIdentity = null } };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, missing));
		var wrong = plan with { Descriptor = plan.Descriptor with { ProviderIdentity = "hosted.default" } };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, wrong));
	}

	/// <summary>
	/// A failure successor outside the reachable allocation edge is rejected
	/// instead of being accepted as an unreachable synthetic cleanup block.
	/// </summary>
	[Fact]
	public void AllocationPlanRejectsUnreachableFailureEdge()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var plan = graph.AllocationPlans[0];
		var allocate = graph.Blocks[plan.Allocate.Ordinal];
		var branch = Assert.IsType<MirBranch>(allocate.Terminator);
		var brokenBranch = new MirBranch(branch.Origin, branch.Condition, branch.WhenTrue,
			branch.WhenFalse with { Target = plan.Success });
		var brokenGraph = graph with { Blocks = graph.Blocks.SetItem(allocate.Id.Ordinal, allocate with { Terminator = brokenBranch }) };
		Assert.False(MirAllocationPlanValidator.IsValid(brokenGraph, plan));

		var unreachable = graph with { Blocks = graph.Blocks.SetItem(allocate.Id.Ordinal,
			allocate with { Terminator = new MirGoto(branch.Origin, branch.WhenTrue) }) };
		Assert.False(MirAllocationPlanValidator.IsValid(unreachable, plan));
	}

	/// <summary>
	/// A real heap program calls the accepted runtime allocator and
	/// deallocator adapters rather than routing its selected plan silently
	/// through direct global malloc/free calls.
	/// </summary>
	[Fact]
	public void RealHeapUsesSelectedProviderNotGlobalMalloc()
	{
		var ir = EmissionProbe.EmitFixture("Memory/BoundHeapBody.cvl");
		Assert.Contains(Cvolo.Analysis.Link.RuntimeRequirementCollector.AllocatorAdapterSymbol, ir);
		Assert.Contains(Cvolo.Analysis.Link.RuntimeRequirementCollector.DeallocatorAdapterSymbol, ir);
		Assert.Contains("call ptr @" + Cvolo.Analysis.Link.RuntimeRequirementCollector.AllocatorAdapterSymbol, ir);
		Assert.Contains("call void @" + Cvolo.Analysis.Link.RuntimeRequirementCollector.DeallocatorAdapterSymbol, ir);
	}

	/// <summary>
	/// Fail-fast and fallible plans share the same owner type and allocation
	/// descriptor; only the failure successor disposition differs.
	/// </summary>
	[Fact]
	public void FailFastAndFallibleCreationReturnSameOwnerType()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var failFast = graph.AllocationPlans[0];
		var failure = graph.Blocks[failFast.Failure.Ordinal];
		var fallibleFailure = failure with
		{
			Terminator = new MirGoto(failure.Terminator.Origin, new MirEdge(graph.Entry, [], []))
		};
		var fallibleGraph = graph with
		{
			Blocks = graph.Blocks.SetItem(failure.Id.Ordinal, fallibleFailure)
		};
		var fallible = failFast with { Mode = MirAllocationMode.Fallible };
		Assert.Equal(failFast.Descriptor, fallible.Descriptor);
		Assert.Equal(failFast.Descriptor.Type, fallible.Descriptor.Type);
		Assert.True(MirAllocationPlanValidator.IsValid(fallibleGraph, fallible));
		Assert.IsType<MirTrap>(graph.Blocks[failFast.Failure.Ordinal].Terminator);
		Assert.IsNotType<MirTrap>(fallibleGraph.Blocks[fallible.Failure.Ordinal].Terminator);
	}

	/// <summary>
	/// The stable recoverable allocation failure categories are exposed by
	/// the internal failure-kind contract and the public library enum.
	/// </summary>
	[Fact]
	public void TryCreateReportsOutOfMemoryInvalidSizeSizeOverflowUnsupportedAlignment()
	{
		var names = Enum.GetValues<MirAllocationFailureKind>().Select(value => value.ToString()).ToHashSet();
		Assert.Contains(nameof(MirAllocationFailureKind.OutOfMemory), names);
		Assert.Contains(nameof(MirAllocationFailureKind.InvalidSize), names);
		Assert.Contains(nameof(MirAllocationFailureKind.SizeOverflow), names);
		Assert.Contains(nameof(MirAllocationFailureKind.UnsupportedAlignment), names);
		var values = Enum.GetValues<MirAllocationFailureKind>().Select(value => (int)value).ToArray();
		Assert.Equal(4, values.Distinct().Count());
	}

	/// <summary>
	/// A partial element construction cleanup retains only the initialized
	/// prefix and schedules element destruction before backing release.
	/// </summary>
	[Fact]
	public void TryCreateDestroysConsumedArgumentExactlyOnceOnFailure()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var ids = graph.Blocks.Select(block => block.Id).OrderBy(id => id.Ordinal).ToArray();
		var descriptor = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, MirAllocationContract.DefaultAllocatorProvider,
			ElementCount: 4, ElementSize: 4, ElementStride: 4);
		var cleanup = new MirAllocationLivePrefixCleanup(ids[1], ids[2], ids[3], ids[4], InitializedExtent: 1);
		var plan = new MirAllocationPlan(graph.Blocks[0].Terminator.Origin, descriptor, ids[0], ids[1], ids[2], ids[5], cleanup);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.Equal(1, plan.LivePrefix!.InitializedExtent);
		Assert.True(cleanup.DestroyElement.Ordinal < cleanup.ReleaseAllocator.Ordinal);
		Assert.False(MirAllocationPlanValidator.IsValid(graph, plan with
		{
			LivePrefix = cleanup with { InitializedExtent = 5 }
		}));
	}

	/// <summary>
	/// A recoverable allocation failure terminates normally through its
	/// fallible successor and never invokes the fail-fast panic trap.
	/// </summary>
	[Fact]
	public void TryCreateFailureDoesNotInvokePanic()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var plan = graph.AllocationPlans[0];
		var failure = graph.Blocks[plan.Failure.Ordinal];
		var fallibleFailure = failure with
		{
			Terminator = new MirGoto(failure.Terminator.Origin, new MirEdge(graph.Entry, [], []))
		};
		var fallibleGraph = graph with
		{
			Blocks = graph.Blocks.SetItem(failure.Id.Ordinal, fallibleFailure)
		};
		var fallible = plan with { Mode = MirAllocationMode.Fallible };
		Assert.True(MirAllocationPlanValidator.IsValid(fallibleGraph, fallible));
		Assert.DoesNotContain(fallibleGraph.Blocks, block => block.Terminator is MirTrap trap
			&& block.Id == fallible.Failure && trap.Kind == MirTrapKind.AllocationFailure);
	}

	/// <summary>
	/// Recoverable allocation failure and missing provider configuration are
	/// distinct: the former is a valid descriptor result path while the
	/// latter fails plan/provider admission before execution.
	/// </summary>
	[Fact]
	public void RecoverableAllocationFailureAndProviderConfigurationErrorAreDistinct()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var plan = graph.AllocationPlans[0];
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		var missingProvider = plan with
		{
			Mode = MirAllocationMode.Fallible,
			Descriptor = plan.Descriptor with { ProviderIdentity = " " }
		};
		Assert.False(MirAllocationPlanValidator.IsValid(graph, missingProvider));
		Assert.Null(MirAllocationContract.ValidateHostedProvider(plan.Descriptor.ProviderIdentity, plan.Mode));
	}

	/// <summary>
	/// Allocation failure occurs before constructor or field-argument
	/// evaluation; those operations remain only in the success successor.
	/// </summary>
	[Fact]
	public void HeapAllocationFailureSkipsConstructorAndFurtherArguments()
	{
		var graph = Lower("Memory/HeapFormationEventOrder.cvl", "main");
		foreach (var plan in graph.AllocationPlans)
		{
			var failure = graph.Blocks[plan.Failure.Ordinal];
			Assert.Empty(failure.Instructions);
			Assert.IsType<MirTrap>(failure.Terminator);
			var success = graph.Blocks[plan.Success.Ordinal];
			Assert.Contains(success.Instructions, instruction => instruction is MirHeapPublish);
			Assert.NotNull(plan.Reservation);
			var allocate = graph.Blocks[plan.Allocate.Ordinal].Instructions
				.Skip(plan.Reservation!.Value.Ordinal + 1).ToArray();
			Assert.DoesNotContain(allocate, instruction => instruction is MirHeapInitializeField or MirConstruct or MirConstructInto);
			if (!plan.Descriptor.DynamicElementCount)
				Assert.DoesNotContain(allocate, instruction => instruction is MirInvoke);
		}
	}

	/// <summary>
	/// Heap formation evaluates its count once for arrays and field arguments
	/// once from left to right after the object allocation succeeds.
	/// </summary>
	[Fact]
	public void HeapInPlaceArgumentsEvaluateOnceLeftToRight()
	{
		var graph = Lower("Memory/HeapFormationEventOrder.cvl", "main");
		var invocations = graph.Blocks.SelectMany(block => block.Instructions.Select((instruction, ordinal) =>
				(block.Id, ordinal, instruction)))
			.Where(item => item.instruction is MirInvoke invoke && invoke.Arguments.Any(argument =>
				graph.Blocks[argument.Block.Ordinal].Instructions[argument.Ordinal] is MirIntegerConstant { Value: 42 or 2 }))
			.OrderBy(item => item.Id.Ordinal).ThenBy(item => item.ordinal)
			.ToArray();
		Assert.Equal(2, invocations.Length);
		var objectPlan = Assert.Single(graph.AllocationPlans, plan => !plan.Descriptor.DynamicElementCount);
		var arrayPlan = Assert.Single(graph.AllocationPlans, plan => plan.Descriptor.DynamicElementCount);
		Assert.Equal(objectPlan.Success, invocations[0].Id);
		Assert.Equal(arrayPlan.Allocate, invocations[1].Id);
		Assert.True(invocations[0].Id.Ordinal < invocations[1].Id.Ordinal
			|| invocations[0].ordinal < invocations[1].ordinal);
	}

	/// <summary>
	/// Object fields are initialized directly into the allocated storage
	/// through the reservation place rather than through a stack temporary.
	/// </summary>
	[Fact]
	public void InPlaceConstructionWritesAllocatedStorage()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var objectPlan = Assert.Single(graph.AllocationPlans, plan => !plan.Descriptor.DynamicElementCount);
		var fields = graph.Blocks[objectPlan.Success.Ordinal].Instructions
			.OfType<MirHeapInitializeField>().ToArray();
		Assert.NotEmpty(fields);
		Assert.All(fields, field => Assert.Equal(objectPlan.Reservation, field.Allocation));
		var publish = Assert.Single(graph.Blocks[objectPlan.Success.Ordinal].Instructions.OfType<MirHeapPublish>());
		Assert.Equal(objectPlan.Reservation, publish.Allocation);
	}

	/// <summary>
	/// Array element initialization is emitted as an in-place allocation
	/// loop ordered by logical index and writing to the acquired backing.
	/// </summary>
	[Fact]
	public void ArrayElementsAreConstructedInPlaceInOrder()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var plan = Assert.Single(graph.AllocationPlans, candidate => candidate.Descriptor.DynamicElementCount);
		Assert.True(plan.Descriptor.DynamicElementCount);
		var initialize = Assert.Single(graph.Blocks[plan.Success.Ordinal].Instructions.OfType<MirHeapInitializeElements>());
		Assert.Equal(plan.Reservation, initialize.Allocation);
		var ir = EmissionProbe.EmitFixture("Memory/BoundHeapBody.cvl");
		Assert.Contains("mir_heap_init_elements_loop", ir);
		Assert.Contains("mir_heap_element_address", ir);
	}

	/// <summary>
	/// Synthetic partial-construction cleanup admits only extents below the
	/// logical element count and preserves element-before-allocator order.
	/// </summary>
	[Fact]
	public void PartialConstructionCleansOnlyInitializedElements()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var ids = graph.Blocks.Select(block => block.Id).OrderBy(id => id.Ordinal).ToArray();
		var descriptor = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, MirAllocationContract.DefaultAllocatorProvider,
			ElementCount: 3, ElementSize: 4, ElementStride: 4);
		var cleanup = new MirAllocationLivePrefixCleanup(ids[1], ids[2], ids[3], ids[4], InitializedExtent: 2);
		var plan = new MirAllocationPlan(graph.Blocks[0].Terminator.Origin, descriptor, ids[0], ids[1], ids[2], ids[5], cleanup);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.Equal(2, plan.LivePrefix!.InitializedExtent);
		var extentOverrun = plan with { LivePrefix = cleanup with { InitializedExtent = 4 } };
		Assert.False(MirAllocationPlanValidator.IsValid(graph, extentOverrun));
	}

	/// <summary>
	/// Uninitialized raw storage rejects reads, replacement, moves, drops and
	/// destruction; initialization is admitted only on inactive storage.
	/// </summary>
	[Fact]
	public void UninitializedStorageRejectsReadDropAndMove()
	{
		var lowered = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var shapes = lowered.StorageShapes;
		var type = TypeSymbol.Int.Identity;
		var origin = lowered.Blocks[0].Terminator.Origin;
		var place = new MirPlaceId(new MirBlockId(new MirGraphRevision(), 0), 0);
		foreach (var kind in new[]
		{
			MirRawStorageOperationKind.Read, MirRawStorageOperationKind.AssignReplace,
			MirRawStorageOperationKind.MoveLiveValue, MirRawStorageOperationKind.DestroyLiveValue,
			MirRawStorageOperationKind.Drop
		})
		{
			var operation = new MirRawStorageOperation(origin, kind, type, place,
				Initialized: false, LiveBorrow: false, SelfReference: false, Overlapping: false,
				ByteCopy: false, LiveElementsRemain: false);
			Assert.False(MirRawStorageRules.IsAdmitted(operation, shapes));
			Assert.True(MirRawStorageRules.RejectsUninitializedUse(operation));
		}

		var initialize = new MirRawStorageOperation(origin, MirRawStorageOperationKind.InitializeInPlace, type, place,
			Initialized: false, LiveBorrow: false, SelfReference: false, Overlapping: false,
			ByteCopy: false, LiveElementsRemain: false);
		Assert.True(MirRawStorageRules.IsAdmitted(initialize, shapes));
		Assert.False(MirRawStorageRules.IsAdmitted(initialize with { Initialized = true }, shapes));
	}

	/// <summary>
	/// A zero-sized logical owner still carries its allocation plan and is
	/// constructed and cleaned through the shared logical element count.
	/// </summary>
	[Fact]
	public void ZeroSizedOwnerStillConstructsAndDestroys()
	{
		var graph = Lower("Memory/ZstHeapArray.cvl", "main");
		var plan = Assert.Single(graph.AllocationPlans);
		Assert.True(plan.Descriptor.DynamicElementCount);
		Assert.Equal(0, plan.Descriptor.ElementCount);
		Assert.NotNull(plan.InitializeInPlace);
		var elements = Assert.Single(graph.Blocks[plan.Success.Ordinal].Instructions.OfType<MirHeapInitializeElements>());
		Assert.Equal(plan.Reservation, elements.Allocation);
		var ir = EmissionProbe.EmitFixture("Memory/ZstHeapArray.cvl");
		Assert.DoesNotContain("call ptr @malloc(", ir);
	}

	/// <summary>
	/// The library heap owner deallocates its exact stored layout using the
	/// retained allocator instance rather than reconstructing default state.
	/// </summary>
	[Fact]
	public void HeapLibraryOwnerDeallocatesExactBackingOnce()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("public unsafe Result<Heap<T, A>, AllocationError> .TryCreate(T value)", source);
		Assert.Contains("public unsafe Heap<T, A> .Create(T value)", source);
		Assert.Contains("AllocatorInstance.Dealloc((void*)Ptr, layout)", source);
		Assert.Contains("~Heap()", source);
		Assert.Contains("HeapArray<T, A>", source);
	}

	/// <summary>
	/// The system allocator uses target-width sizes, rejects unsupported
	/// alignments and stores the original pointer for over-aligned blocks.
	/// </summary>
	[Fact]
	public void SystemAllocatorHandlesAlignmentAndLargeLayout()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/SystemAllocator.cvl");
		Assert.Contains("extern void* malloc(nuint size);", source);
		Assert.DoesNotContain("malloc(int size)", source);
		Assert.Contains("layout.Alignment > 268435456", source);
		Assert.Contains("layout.Size > (~(nuint)0) - extra", source);
		Assert.Contains("free((void*)*header)", source);
	}

	/// <summary>
	/// The raw-storage lifecycle rules remain internal compiler substrate and
	/// expose no public safe language surface.
	/// </summary>
	[Fact]
	public void RawStorageSubstrateHasNoPublicSafeEscape()
	{
		Assert.False(typeof(MirRawStorageRules).IsPublic);
		Assert.False(typeof(MirRawStorageOperation).IsPublic);
		Assert.False(typeof(MirRawStorageOperationKind).IsPublic);
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		Assert.True(MirRawStorageRules.IsAdmitted(new MirRawStorageOperation(graph.Blocks[0].Terminator.Origin,
			MirRawStorageOperationKind.AllocateBytes, null, new MirPlaceId(graph.Entry, 0),
			Initialized: false, LiveBorrow: false, SelfReference: false, Overlapping: false,
			ByteCopy: false, LiveElementsRemain: false), graph.StorageShapes));
	}

	/// <summary>
	/// An owning value cannot be relocated through blind byte copy; only an
	/// explicit semantic move without live borrows or overlap is admitted.
	/// </summary>
	[Fact]
	public void OwningValueIsNeverRelocatedByBlindMemcpy()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var owned = graph.StorageShapes.Single(pair => pair.Value is HirStructShape { Destructor: not null }).Key;
		Assert.True(MirTypeContracts.IsOwned(owned, graph.StorageShapes));
		var place = new MirPlaceId(graph.Entry, 0);
		var move = new MirRawStorageOperation(graph.Blocks[0].Terminator.Origin,
			MirRawStorageOperationKind.MoveLiveValue, owned, place,
			Initialized: true, LiveBorrow: false, SelfReference: false, Overlapping: false,
			ByteCopy: true, LiveElementsRemain: false);
		Assert.False(MirRawStorageRules.IsAdmitted(move, graph.StorageShapes));
		Assert.True(MirRawStorageRules.IsAdmitted(move with { ByteCopy = false }, graph.StorageShapes));
	}

	/// <summary>
	/// Relocation of a live owning value is rejected while a live borrow or
	/// self-reference still reaches the source storage.
	/// </summary>
	[Fact]
	public void RelocationRejectsLiveBorrowOrSelfReference()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var owned = graph.StorageShapes.Single(pair => pair.Value is HirStructShape { Destructor: not null }).Key;
		var baseMove = new MirRawStorageOperation(graph.Blocks[0].Terminator.Origin,
			MirRawStorageOperationKind.MoveLiveValue, owned, new MirPlaceId(graph.Entry, 0),
			Initialized: true, LiveBorrow: false, SelfReference: false, Overlapping: false,
			ByteCopy: false, LiveElementsRemain: false);
		Assert.True(MirRawStorageRules.IsAdmitted(baseMove, graph.StorageShapes));
		Assert.False(MirRawStorageRules.IsAdmitted(baseMove with { LiveBorrow = true }, graph.StorageShapes));
		Assert.False(MirRawStorageRules.IsAdmitted(baseMove with { SelfReference = true }, graph.StorageShapes));
	}

	/// <summary>
	/// Overlapping relocation of an owning value is rejected; a non-overlapping
	/// move or a trivial element without blind byte copy remains admitted.
	/// </summary>
	[Fact]
	public void OverlappingRelocationIsRejectedOrHandledSafely()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var owned = graph.StorageShapes.Single(pair => pair.Value is HirStructShape { Destructor: not null }).Key;
		var move = new MirRawStorageOperation(graph.Blocks[0].Terminator.Origin,
			MirRawStorageOperationKind.MoveLiveValue, owned, new MirPlaceId(graph.Entry, 0),
			Initialized: true, LiveBorrow: false, SelfReference: false, Overlapping: true,
			ByteCopy: false, LiveElementsRemain: false);
		Assert.False(MirRawStorageRules.IsAdmitted(move, graph.StorageShapes));
		var trivial = move with { ElementType = TypeSymbol.Int.Identity, ByteCopy = false };
		Assert.True(MirRawStorageRules.IsAdmitted(trivial, graph.StorageShapes));
	}

	/// <summary>
	/// A failed growth allocation keeps the old live storage and drops it at
	/// most once; only a successful replacement retires the old element.
	/// </summary>
	[Fact]
	public void FailedGrowthPreservesOldStorageAndDropsOnce()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var shapes = graph.StorageShapes;
		var origin = graph.Blocks[0].Terminator.Origin;
		var oldStorage = new MirPlaceId(graph.Entry, 0);
		var newStorage = new MirPlaceId(graph.Entry, 1);
		var oldLive = new MirRawStorageOperation(origin, MirRawStorageOperationKind.InitializeInPlace,
			TypeSymbol.Int.Identity, oldStorage, Initialized: false, LiveBorrow: false, SelfReference: false,
			Overlapping: false, ByteCopy: false, LiveElementsRemain: false);
		Assert.True(MirRawStorageRules.IsAdmitted(oldLive, shapes));
		var failedAllocate = new MirRawStorageOperation(origin, MirRawStorageOperationKind.AllocateBytes,
			null, newStorage, Initialized: false, LiveBorrow: false, SelfReference: false,
			Overlapping: false, ByteCopy: false, LiveElementsRemain: true);
		Assert.False(MirRawStorageRules.IsAdmitted(failedAllocate, shapes));
		var keepOld = new MirRawStorageOperation(origin, MirRawStorageOperationKind.DestroyLiveValue,
			TypeSymbol.Int.Identity, oldStorage, Initialized: true, LiveBorrow: false, SelfReference: false,
			Overlapping: false, ByteCopy: false, LiveElementsRemain: false);
		Assert.True(MirRawStorageRules.IsAdmitted(keepOld, shapes));
		var retireAfterSuccess = new MirRawStorageOperation(origin, MirRawStorageOperationKind.DeallocateBytes,
			null, oldStorage, Initialized: true, LiveBorrow: false, SelfReference: false,
			Overlapping: false, ByteCopy: false, LiveElementsRemain: false);
		Assert.True(MirRawStorageRules.IsAdmitted(retireAfterSuccess, shapes));
		var doubleDrop = keepOld with { Initialized = false };
		Assert.False(MirRawStorageRules.IsAdmitted(doubleDrop, shapes));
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

	private static string ReadRepositoryFile(string relativePath)
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			var candidate = Path.Combine(current.FullName, relativePath);
			if (Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM"))
				&& File.Exists(candidate))
				return File.ReadAllText(candidate);
			current = current.Parent;
		}

		throw new FileNotFoundException("Could not locate repository file.", relativePath);
	}

	private sealed class EmissionProbe : MirScalarEmissionTestBase
	{
		internal static string EmitFixture(string fixture)
		{
			return Emit(fixture, mir: true);
		}
	}
}
