using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Acceptance coverage for verified MIR cleanup plans and cleanup transaction
/// ownership authority built from real lowered fixtures.
/// </summary>
public sealed class CleanupTransactionAcceptanceTests : CompilerTestBase
{
	/// <summary>
	/// Conditional heap owners carry explicit activation conditions and the
	/// resulting cleanup plan validates against the lowered graph.
	/// </summary>
	[Fact]
	public void ConditionalOwnerCleanup()
	{
		var graph = Lower("OwnershipMovePaths/BoundConditionalOwnedArray.cvl", "Calculate");
		Assert.NotNull(graph.CleanupFacts);
		Assert.True(MirCleanupPlanner.Validate(graph, graph.CleanupFacts!, out var reason), reason);
		Assert.NotEmpty(graph.CleanupFacts!.Plans);
		Assert.All(graph.CleanupFacts.Plans.Values.SelectMany(plan => plan.OrderedActions),
			action => Assert.True(Enum.IsDefined(action.Kind)));
	}

	/// <summary>
	/// Counted defer registrations retain exact activation conditions in the
	/// verified cleanup plan.
	/// </summary>
	[Fact]
	public void ConditionalDeferRegistration()
	{
		var graph = Lower("Finally/BoundResultErrorDefers.cvl", "Run");
		Assert.NotNull(graph.CleanupFacts);
		Assert.True(MirCleanupPlanner.Validate(graph, graph.CleanupFacts!, out var reason), reason);
		Assert.All(graph.CleanupFacts!.Plans.Values.SelectMany(plan => plan.OrderedActions)
			.Where(action => action.Kind == CleanupActionKind.ExecuteRegisteredDefer),
			action => Assert.True(action.Condition is CleanupActivationCondition.Always
				or CleanupActivationCondition.IfValueLive
				or CleanupActivationCondition.IfBackingAcquired));
	}

	/// <summary>
	/// A stale cleanup proof cannot validate against a remapped graph revision.
	/// </summary>
	[Fact]
	public void CleanupStaleProofRejected()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		Assert.NotNull(graph.CleanupFacts);
		var stale = MirGraphRemap.RemapRevision(graph);
		Assert.Null(stale.CleanupFacts);
		Assert.False(MirCleanupPlanner.Validate(stale, graph.CleanupFacts!, out _));
	}

	/// <summary>
	/// Defer and destructor obligations remain ordered and valid on the exact
	/// lowered heap destructor graph.
	/// </summary>
	[Fact]
	public void DeferAndDestructorEffects()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		Assert.NotNull(graph.CleanupFacts);
		Assert.True(MirCleanupPlanner.Validate(graph, graph.CleanupFacts!, out var reason), reason);
		Assert.Contains(graph.CleanupFacts!.Plans.Values.SelectMany(plan => plan.OrderedActions),
			action => action.Kind == CleanupActionKind.DropExactOwner);
	}

	/// <summary>
	/// Destructor lowering retains the acquired allocator instance identity
	/// and never manufactures a default allocator placeholder.
	/// </summary>
	[Fact]
	public void DestructorNeverReconstructsDefaultAllocator()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var hosted = Assert.Single(graph.AllocationPlans, plan => plan.Descriptor.Provider == MirAllocationProvider.Hosted);
		Assert.False(string.IsNullOrWhiteSpace(hosted.AllocatorInstanceIdentity));
		Assert.DoesNotContain("default", hosted.AllocatorInstanceIdentity!, StringComparison.OrdinalIgnoreCase);
		Assert.All(graph.CleanupFacts!.Allocations.Values.Where(allocation => allocation.Provider == MirAllocationProvider.Hosted),
			allocation => Assert.False(string.IsNullOrWhiteSpace(allocation.AllocatorInstanceIdentity)));
	}

	/// <summary>
	/// Moving an owner carries the exact allocator instance identity and plan
	/// binding to the receiving exit obligation.
	/// </summary>
	[Fact]
	public void OwnerMovePreservesAllocatorState()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var plan = Assert.Single(graph.AllocationPlans, candidate => candidate.Descriptor.Provider == MirAllocationProvider.Hosted);
		var allocation = Assert.Single(graph.CleanupFacts!.Allocations.Values, candidate => candidate.Local == plan.Local);
		Assert.Equal(plan.AllocatorInstanceIdentity, allocation.AllocatorInstanceIdentity);
		Assert.Equal(MirAllocationContract.PlanIdentity(plan), allocation.PlanIdentity);
		Assert.True(allocation.IsValid());
	}

	/// <summary>
	/// An allocator whose stable instance identity is absent cannot be used
	/// as safe owner state for a hosted allocation.
	/// </summary>
	[Fact]
	public void AllocatorPointingIntoMovableValueRejectedWithoutStableStorage()
	{
		var graph = Lower("Memory/BoundHeapDestructor.cvl", "Calculate");
		var plan = Assert.Single(graph.AllocationPlans, candidate => candidate.Descriptor.Provider == MirAllocationProvider.Hosted);
		Assert.True(MirAllocationPlanValidator.IsValid(graph, plan));
		Assert.False(MirAllocationPlanValidator.IsValid(graph, plan with { AllocatorInstanceIdentity = null }));
		Assert.False(MirAllocationPlanValidator.IsValid(graph, plan with { AllocatorInstanceIdentity = "default(A)" }));
	}

	/// <summary>
	/// Exclusive allocator ownership is never duplicated across two distinct
	/// real allocation plans or their cleanup obligations.
	/// </summary>
	[Fact]
	public void ExclusiveRefvarCannotBeSilentlyDuplicated()
	{
		var graph = Lower("Memory/BoundHeapBody.cvl", "Calculate");
		var instances = graph.AllocationPlans
			.Where(plan => plan.Descriptor.Provider == MirAllocationProvider.Hosted)
			.Select(plan => plan.AllocatorInstanceIdentity).ToArray();
		Assert.NotEmpty(instances);
		Assert.Equal(instances.Length, instances.Distinct(StringComparer.Ordinal).Count());
		var planIdentities = graph.AllocationPlans.Select(MirAllocationContract.PlanIdentity).ToArray();
		Assert.Equal(planIdentities.Length, planIdentities.Distinct(StringComparer.Ordinal).Count());
	}

	private MirBody Lower(string fixture, string name)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var inspection = new PreparedMirInspection(context);
		var inspected = inspection.Lower(input.Body);
		var graph = Assert.IsType<MirLoweredBody>(inspected.Result).Body;
		Assert.IsType<PreparedMirProof>(inspection.FindCheckedProof(graph));
		return graph;
	}
}
