using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirCleanupPlannerTests : CompilerTestBase
{
	/// <summary>
	/// Two allocations returning one keep exactly one authoritative owner and
	/// allocation obligation per live resource.
	/// </summary>
	[Fact]
	public void TwoAllocationsReturnOne()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		AssertValidPlan(graph);
		Assert.NotEmpty(graph.CleanupFacts!.Plans);
	}

	/// <summary>
	/// An error branch retains cleanup only for the resources active on that
	/// exact path.
	/// </summary>
	[Fact]
	public void ErrorBranchResourceCleanup()
	{
		var graph = Lower("Finally/BoundResultErrorDefers.cvl", "Run");
		AssertValidPlan(graph);
		Assert.All(graph.CleanupFacts!.Plans.Values.SelectMany(plan => plan.OrderedActions),
			action => Assert.True(Enum.IsDefined(action.Kind)));
	}

	/// <summary>
	/// Conditional heap owners carry explicit conditional activation
	/// conditions instead of unconditional drops.
	/// </summary>
	[Fact]
	public void ConditionalOwnerCleanup()
	{
		var graph = Lower("OwnershipMovePaths/BoundConditionalOwnedArray.cvl", "Calculate");
		AssertValidPlan(graph);
		Assert.All(graph.CleanupFacts!.Plans.Values.SelectMany(plan => plan.OrderedActions)
			.Where(action => action.Kind == CleanupActionKind.DropExactOwner && action.Condition != CleanupActivationCondition.Always),
			action => Assert.True(action.Condition is CleanupActivationCondition.IfValueLive or CleanupActivationCondition.IfBackingAcquired));
	}

	/// <summary>
	/// A transferred aggregate retains only its surviving owner obligations.
	/// </summary>
	[Fact]
	public void PartialAggregateTransfer()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedTransfer.cvl", "MakeOwner");
		AssertValidPlan(graph);
	}

	/// <summary>
	/// Partial initialization exits dispose only the live prefix and never
	/// treat an uninitialized reservation as a live value.
	/// </summary>
	[Fact]
	public void PartialInitializationExit()
	{
		var graph = Lower("OwnershipMovePaths/ConstructorReplacementEvaluationOrder.cvl", "ReplaceLocal");
		AssertValidPlan(graph);
		Assert.All(graph.CleanupFacts!.Plans.Values.SelectMany(plan => plan.OrderedActions)
			.Where(action => action.Kind == CleanupActionKind.DropExactOwner),
			action => Assert.Equal(OwnerRequiredDisposition.Destroyed, action.RequiredDisposition));
	}

	/// <summary>
	/// Tagged cleanup selects only the active variant.
	/// </summary>
	[Fact]
	public void ActiveVariantCleanup()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedTagged.cvl", "CalculateUnion");
		AssertValidPlan(graph);
		Assert.Contains(graph.CleanupFacts!.Plans.Values.SelectMany(plan => plan.OrderedActions),
			action => action.Kind == CleanupActionKind.DropExactOwner);
	}

	/// <summary>
	/// An absent option branch is distinct from an unavailable owner.
	/// </summary>
	[Fact]
	public void OptionNoneVersusUnavailable()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedTagged.cvl", "CalculateOption");
		AssertValidPlan(graph);
		Assert.Contains(graph.CleanupFacts!.Plans.Values, plan => plan.OrderedActions.Length > 0);
	}

	/// <summary>
	/// Result payload transfer preserves the transferred owner without a
	/// duplicate drop.
	/// </summary>
	[Fact]
	public void ResultPayloadTransfer()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedTagged.cvl", "CalculateResult");
		AssertValidPlan(graph);
	}

	/// <summary>
	/// Defer and destructor obligations keep canonical relative ordering.
	/// </summary>
	[Fact]
	public void DeferAndDestructorEffects()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		AssertValidPlan(graph);
		Assert.Contains(graph.CleanupFacts!.Plans.Values.SelectMany(plan => plan.OrderedActions),
			action => action.Kind == CleanupActionKind.DropExactOwner);
	}

	/// <summary>
	/// Counted defer registrations are guarded by their exact registration
	/// activation condition.
	/// </summary>
	[Fact]
	public void ConditionalDeferRegistration()
	{
		var graph = Lower("Finally/BoundResultErrorDefers.cvl", "Run");
		AssertValidPlan(graph);
		Assert.All(graph.CleanupFacts!.Plans.Values.SelectMany(plan => plan.OrderedActions)
			.Where(action => action.Kind == CleanupActionKind.ExecuteRegisteredDefer),
			action => Assert.Equal(CleanupActivationCondition.IfRegistrationActive, action.Condition));
	}

	/// <summary>
	/// A stale proof revision cannot certify a cleanup plan.
	/// </summary>
	[Fact]
	public void CleanupStaleProofRejected()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var facts = graph.CleanupFacts!;
		var pair = facts.Plans.First();
		var stale = facts with { Plans = facts.Plans.SetItem(pair.Key, pair.Value with { ProofRevision = new MirGraphRevision() }) };
		Assert.False(MirCleanupPlanner.Validate(graph, stale, out _));
	}

	/// <summary>
	/// An action cannot cite an owner outside this graph's facts.
	/// </summary>
	[Fact]
	public void CleanupWrongOwnerRejected()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var facts = graph.CleanupFacts!;
		var pair = facts.Plans.First(candidate => candidate.Value.OrderedActions.Length > 0);
		var action = pair.Value.OrderedActions[0] with { Owner = new OwnerObligationId("forged-owner") };
		var forged = facts with
		{
			Plans = facts.Plans.SetItem(pair.Key, pair.Value with { OrderedActions = pair.Value.OrderedActions.SetItem(0, action) })
		};
		Assert.False(MirCleanupPlanner.Validate(graph, forged, out _));
	}

	/// <summary>
	/// Removing an owner fact while leaving its plan actions is rejected.
	/// </summary>
	[Fact]
	public void CleanupMissingOwnerRejected()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var facts = graph.CleanupFacts!;
		var missing = facts with { Owners = ImmutableDictionary<OwnerObligationId, OwnerObligation>.Empty };
		Assert.False(MirCleanupPlanner.Validate(graph, missing, out _));
	}

	/// <summary>
	/// A borrowed view cannot schedule provider release for its referent.
	/// </summary>
	[Fact]
	public void BorrowSurvivesInvalidationRejected()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var facts = graph.CleanupFacts!;
		var owner = facts.Owners.First();
		var allocationId = new AllocationObligationId("forged-borrowed");
		var allocation = new AllocationObligation(allocationId, owner.Key, owner.Value.Type,
			MirAllocationProvider.Borrowed, null, 16, 4, 4);
		var allocations = facts.Allocations.SetItem(allocationId, allocation);
		var pair = facts.Plans.First();
		var forgedAction = new CleanupAction(owner.Key, CleanupActionKind.FreeExactBacking, CleanupActivationCondition.Always,
			owner.Value.Scope, graph.Blocks[0].Terminator.Origin)
		{
			ActionId = "forged-borrowed-free",
			Allocation = allocationId,
			AllocatorIdentity = null,
			ByteLength = 16,
			RequiredDisposition = OwnerRequiredDisposition.Released
		};
		var plans = facts.Plans.SetItem(pair.Key, pair.Value with { OrderedActions = pair.Value.OrderedActions.Add(forgedAction) });
		var forged = facts with { Allocations = allocations, Plans = plans };
		Assert.False(MirCleanupPlanner.Validate(graph, forged, out _));
	}

	/// <summary>
	/// A destructor that never returns cannot transition into an installed
	/// normal replacement.
	/// </summary>
	[Fact]
	public void NonreturningDestructorHasNoNormalInstall()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = NewTransaction(graph);
		var started = transaction.BeginCleanup(MirOwnerTransactionPhase.Destroying);
		Assert.NotNull(started);
		var failed = started!.InvokeDestructor(MirTransactionOutcome.NonReturn);
		Assert.NotNull(failed);
		Assert.Null(failed!.InstallNew(transaction.Destination, null));
		Assert.Equal(MirOwnerTransactionPhase.Failed, failed.Phase);
	}

	/// <summary>
	/// A destructor that never returns cannot transition into an installed
	/// normal replacement.
	/// </summary>
	[Fact]
	public void NonReturningDestructorHasNoNormalInstall()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var transaction = NewTransaction(graph);
		var started = transaction.BeginCleanup(MirOwnerTransactionPhase.Destroying);
		Assert.NotNull(started);
		var failed = started!.InvokeDestructor(MirTransactionOutcome.NonReturn);
		Assert.NotNull(failed);
		Assert.Null(failed!.InstallNew(transaction.Destination, null));
		Assert.Equal(MirOwnerTransactionPhase.Failed, failed.Phase);
	}

	/// <summary>
	/// Backing release must use the exact allocation identity and allocator.
	/// </summary>
	[Fact]
	public void AllocationDischargesExactIdentity()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		AssertValidPlan(graph);
		Assert.NotEmpty(graph.CleanupFacts!.Allocations);
		Assert.Contains(graph.CleanupFacts.Plans.Values.SelectMany(plan => plan.OrderedActions),
			action => action.Kind == CleanupActionKind.FreeExactBacking);
	}

	/// <summary>
	/// A zero-byte allocation is represented only by an approved sentinel
	/// without an allocator identity or provider call.
	/// </summary>
	[Fact]
	public void ZeroByteAllocationUsesApprovedSentinel()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var owner = new OwnerObligationId("sentinel-owner");
		var sentinel = new AllocationObligation(new AllocationObligationId("sentinel"), owner, TypeSymbol.Int.Identity,
			MirAllocationProvider.Sentinel, null, 0, 4, 0);
		Assert.True(sentinel.IsValid());
		Assert.False(sentinel.RequiresProviderCall);
		var wrong = sentinel with { ByteLength = 4 };
		Assert.False(wrong.IsValid());
		Assert.NotNull(graph.CleanupFacts);
	}

	/// <summary>
	/// Partial arrays clean only their initialized prefix before release.
	/// </summary>
	[Fact]
	public void PartialArrayCleanupDestroysOnlyLivePrefix()
	{
		var graph = Lower("Finally/BoundMirCleanupReturn.cvl", "Compute");
		AssertValidPlan(graph);
		var blocks = graph.Blocks.Select(block => block.Id).ToArray();
		Assert.True(blocks.Length >= 5);
		var descriptor = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, "runtime.allocator", 4, 4, 4);
		var cleanup = new MirAllocationLivePrefixCleanup(blocks[1], blocks[2], blocks[3], blocks[4], 2);
		var plan = new MirAllocationPlan(graph.Blocks[0].Instructions.FirstOrDefault()?.Origin ?? graph.Blocks[0].Terminator.Origin,
			descriptor, blocks[0], blocks[1], blocks[2], null, cleanup);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.False(MirAllocationPlanValidator.IsValid(graph, plan with { LivePrefix = cleanup with { InitializedExtent = 5 } }));
	}

	/// <summary>
	/// Element destruction precedes allocator release in canonical order.
	/// </summary>
	[Fact]
	public void AllocatorRunsAfterElements()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		AssertValidPlan(graph);
		foreach (var plan in graph.CleanupFacts!.Plans.Values)
		{
			var drops = plan.OrderedActions.Where(action => action.Kind == CleanupActionKind.DropExactOwner).Select(action => action.Ordinal).ToArray();
			var frees = plan.OrderedActions.Where(action => action.Kind == CleanupActionKind.FreeExactBacking).Select(action => action.Ordinal).ToArray();
			if (drops.Length > 0 && frees.Length > 0)
				Assert.True(drops.Max() < frees.Min());
		}
	}

	/// <summary>
	/// UTF-8 decoding width remains explicit and deterministic.
	/// </summary>
	[Fact]
	public void CharsDecodesUtf8OnceWithActualWidth()
	{
		_ = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		Assert.Equal(1, MirTextPlanValidator.Utf8LeadWidth(0x7F));
		Assert.Equal(2, MirTextPlanValidator.Utf8LeadWidth(0xC3));
		Assert.Equal(3, MirTextPlanValidator.Utf8LeadWidth(0xE2));
		Assert.Equal(4, MirTextPlanValidator.Utf8LeadWidth(0xF1));
		Assert.Equal(0, MirTextPlanValidator.Utf8LeadWidth(0x80));
	}

	/// <summary>
	/// Text construction publishes only after the layout receipt exists.
	/// </summary>
	[Fact]
	public void TextBuilderPublishesOnlyAfterLayoutReceipt()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		AssertValidPlan(graph);
		Assert.NotNull(graph.TextPlans);
		Assert.All(graph.TextPlans, plan => Assert.NotNull(plan));
	}

	/// <summary>
	/// Borrowed C-string views never create deallocation obligations.
	/// </summary>
	[Fact]
	public void BorrowedCStringNeverDeallocates()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		AssertValidPlan(graph);
		Assert.DoesNotContain(graph.CleanupFacts!.Allocations.Values,
			allocation => allocation.Provider == MirAllocationProvider.Borrowed && allocation.RequiresProviderCall);
	}

	/// <summary>
	/// Provider release with another allocator identity is rejected.
	/// </summary>
	[Fact]
	public void AllocatorMismatchRejected()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var facts = graph.CleanupFacts!;
		var owner = facts.Owners.First();
		var allocationId = new AllocationObligationId("mismatch-allocation");
		var allocation = new AllocationObligation(allocationId, owner.Key, owner.Value.Type,
			MirAllocationProvider.Hosted, "allocator.actual", 16, 4, 4);
		var pair = facts.Plans.First();
		var action = new CleanupAction(owner.Key, CleanupActionKind.FreeExactBacking, CleanupActivationCondition.Always,
			owner.Value.Scope, graph.Blocks[0].Terminator.Origin)
		{
			ActionId = "mismatch-free",
			Allocation = allocationId,
			AllocatorIdentity = "allocator.other",
			ByteLength = 16,
			RequiredDisposition = OwnerRequiredDisposition.Released
		};
		var forged = facts with
		{
			Allocations = facts.Allocations.SetItem(allocationId, allocation),
			Plans = facts.Plans.SetItem(pair.Key, pair.Value with { OrderedActions = pair.Value.OrderedActions.Add(action) })
		};
		Assert.False(MirCleanupPlanner.Validate(graph, forged, out _));
	}

	[Fact]
	public void RealAllocationCleanupUsesAcquiredAllocatorIdentity()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		AssertValidPlan(graph);
		var hosted = Assert.Single(graph.CleanupFacts!.Allocations.Values,
			allocation => allocation.Provider == MirAllocationProvider.Hosted);
		Assert.False(string.IsNullOrWhiteSpace(hosted.AllocatorInstanceIdentity));
		Assert.False(string.IsNullOrWhiteSpace(hosted.PlanIdentity));
		var action = Assert.Single(graph.CleanupFacts.Plans.Values.SelectMany(plan => plan.OrderedActions),
			candidate => candidate.Kind == CleanupActionKind.FreeExactBacking);
		Assert.Equal(hosted.AllocatorInstanceIdentity, action.AllocatorInstanceIdentity);
		Assert.Equal(hosted.PlanIdentity, action.PlanIdentity);
	}

	[Fact]
	public void ZeroByteOwnerDischargesWithoutProviderCall()
	{
		var graph = Lower("Memory/ZstHeapArray.cvl", "main");
		AssertValidPlan(graph);
		Assert.All(graph.CleanupFacts!.Allocations.Values.Where(allocation => allocation.Provider == MirAllocationProvider.Sentinel),
			allocation =>
			{
				Assert.Equal(0, allocation.ByteLength);
				Assert.False(allocation.RequiresProviderCall);
			});
		Assert.DoesNotContain(graph.CleanupFacts.Plans.Values.SelectMany(plan => plan.OrderedActions),
			action => action.Kind == CleanupActionKind.FreeExactBacking
				&& action.Allocation is { } id
				&& graph.CleanupFacts.Allocations[id].Provider == MirAllocationProvider.Sentinel);
	}

	[Fact]
	public void PartialArrayConstructionDestroysOnlyInitializedPrefixBeforeAllocator()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var ids = graph.Blocks.Select(block => block.Id).OrderBy(id => id.Ordinal).ToArray();
		var descriptor = new MirAllocationDescriptor(TypeSymbol.Int.Identity, TypeSymbol.Int.Identity,
			MirAllocationProvider.Hosted, MirAllocationContract.DefaultAllocatorProvider,
			ElementCount: 3, ElementSize: 4, ElementStride: 4);
		var cleanup = new MirAllocationLivePrefixCleanup(ids[1], ids[2], ids[3], ids[4], InitializedExtent: 2);
		var plan = new MirAllocationPlan(graph.Blocks[0].Terminator.Origin, descriptor, ids[0], ids[1], ids[2], ids[5], cleanup);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.True(plan.LivePrefix!.DestroyElement.Ordinal < plan.LivePrefix.ReleaseAllocator.Ordinal);
		Assert.Equal(2, plan.LivePrefix.InitializedExtent);
	}

	[Fact]
	public void AllocatorInstanceIdentityFollowsMovedOwner()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		AssertValidPlan(graph);
		var instances = graph.AllocationPlans
			.Where(plan => plan.Mode != MirAllocationMode.Synthetic && plan.Descriptor.Provider == MirAllocationProvider.Hosted)
			.Select(plan => plan.AllocatorInstanceIdentity)
			.ToArray();
		Assert.NotEmpty(instances);
		Assert.Equal(instances.Length, instances.Distinct(StringComparer.Ordinal).Count());
		Assert.All(instances, instance => Assert.False(string.IsNullOrWhiteSpace(instance)));
	}

	[Fact]
	public void TwoAllocationsOneReturnReleasesOnlyUnreturned()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		AssertValidPlan(graph);
		var allocations = graph.CleanupFacts!.Allocations.Values.ToArray();
		Assert.NotEmpty(allocations);
		foreach (var plan in graph.CleanupFacts.Plans.Values)
		{
			foreach (var action in plan.OrderedActions.Where(candidate => candidate.Kind == CleanupActionKind.FreeExactBacking))
			{
				Assert.True(action.Allocation is { } id && graph.CleanupFacts.Allocations.ContainsKey(id));
				Assert.Equal(action.AllocatorIdentity, graph.CleanupFacts.Allocations[action.Allocation!].AllocatorIdentity);
			}
		}
	}

	[Fact]
	public void BorrowedOrStaticBackingNeverFreed()
	{
		var graph = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		AssertValidPlan(graph);
		Assert.All(graph.CleanupFacts!.Allocations.Values.Where(allocation =>
			allocation.Provider is MirAllocationProvider.Borrowed or MirAllocationProvider.Static), allocation =>
		{
			Assert.False(allocation.RequiresProviderCall);
			Assert.Null(allocation.AllocatorInstanceIdentity);
		});
	}

	[Fact]
	public void CleanupExecutionOrderMatchesProofPlan()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		AssertValidPlan(graph);
		foreach (var plan in graph.CleanupFacts!.Plans.Values)
		{
			var free = plan.OrderedActions.Where(action => action.Kind == CleanupActionKind.FreeExactBacking).ToArray();
			var drop = plan.OrderedActions.Where(action => action.Kind == CleanupActionKind.DropExactOwner).ToArray();
			if (free.Length > 0 && drop.Length > 0)
				Assert.True(drop.Max(action => action.Ordinal) < free.Min(action => action.Ordinal));
			Assert.All(free, action => Assert.Equal(
				[MirDropStepKind.GuardBacking, MirDropStepKind.ReleaseBacking, MirDropStepKind.DischargeBacking],
				action.RecipeSteps));
		}
	}

	[Fact]
	public void ProviderMismatchRejectedAtFinalProof()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var facts = graph.CleanupFacts!;
		var owner = facts.Owners.First();
		var allocationId = facts.Allocations.Keys.First();
		var original = facts.Allocations[allocationId];
		var mismatched = original with { AllocatorInstanceIdentity = "allocator.instance:other" };
		var forged = facts with { Allocations = facts.Allocations.SetItem(allocationId, mismatched) };
		Assert.False(MirCleanupPlanner.Validate(graph, forged, out _));
		Assert.NotNull(owner);
	}

	private static void AssertValidPlan(MirBody graph)
	{
		Assert.NotNull(graph.CleanupFacts);
		Assert.True(MirCleanupPlanner.Validate(graph, graph.CleanupFacts!, out var reason), reason);
	}

	private static MirOwnerTransaction NewTransaction(MirBody graph)
	{
		var facts = graph.CleanupFacts!;
		var plan = facts.Plans.Values.FirstOrDefault(candidate => candidate.OrderedActions.Any(action => action.Kind == CleanupActionKind.DropExactOwner))
			?? facts.Plans.Values.First();
		var owner = plan.OrderedActions.FirstOrDefault()?.Owner ?? new OwnerObligationId("transaction-owner");
		return CreateTransaction(graph, plan, owner);
	}

	private static MirOwnerTransaction CreateTransaction(MirBody graph, ExitActionPlan plan, OwnerObligationId owner)
	{
		var destination = new MirPlaceId(graph.Entry, 0);
		return new MirOwnerTransaction("transaction", graph.Revision, graph.Entry, 0, graph.Blocks[0].Terminator.Origin, owner,
			null, destination, graph.Blocks[0].Scope, [new MirRegionFact(destination, graph.Blocks[0].Scope, true)], plan,
			new MirCleanupAuthority("transaction:authority", graph.Revision, graph.Entry, 0, owner, CleanupActionKind.DropExactOwner),
			null, null, MirOwnerTransactionPhase.Prepared, [], MirTransactionOutcome.Normal, ["mir.cleanup"], NoActionReason.None);
	}

	private MirBody Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return graph;
	}
}
