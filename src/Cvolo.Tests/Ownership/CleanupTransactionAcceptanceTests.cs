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
