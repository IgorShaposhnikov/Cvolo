using Cvolo.Analysis;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Declarations;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Published analysis facts are bound to one exact graph revision, body
/// instance, cleanup receipt, and policy revision. Stale, cancelled, or
/// provisional attempts cannot supply ownership or flow proof.
/// </summary>
public sealed class AnalysisRevisionTests : CompilerTestBase
{
	/// <summary>
	/// Facts captured for one graph revision are rejected for a different
	/// graph revision even when the source and body shape are unchanged.
	/// </summary>
	[Fact]
	public void StaleGraphRevisionCannotSupplyFlowFacts()
	{
		var body = Lower(out _, out _);
		var facts = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(facts);
		Assert.True(facts!.Matches(body, MirOwnershipFlowFacts.SemanticPolicyRevision));

		var stale = body with { Revision = new MirGraphRevision() };
		Assert.False(facts.Matches(stale, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.Null(MirOwnershipFlowFacts.Capture(stale, cancellationToken: TestContext.Current.CancellationToken));
		Assert.NotSame(body.Revision, stale.Revision);
		Assert.NotEqual(body.Revision.Identity, stale.Revision.Identity);
	}

	/// <summary>
	/// Re-running cleanup elaboration changes the graph revision and
	/// invalidates facts produced before that elaboration.
	/// </summary>
	[Fact]
	public void CleanupElaborationInvalidatesPriorOwnershipFacts()
	{
		var body = Lower(out _, out _);
		var prior = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(prior);

		var elaborated = new MirCleanupElaboration(body).Elaborate();
		var verified = elaborated with { GraphState = MirGraphState.Verified };
		Assert.NotSame(body.Revision, verified.Revision);
		Assert.False(prior!.Matches(verified, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.False(ReferenceEquals(prior.FlowFacts.GraphRevision, verified.Revision));

		var current = MirOwnershipFlowFacts.Capture(verified, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(current);
		Assert.True(current!.Matches(verified, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.True(current.DependencyVersions.ContainsKey("mir.cleanup"));
	}

	/// <summary>
	/// A policy revision change invalidates cached facts even when the graph
	/// revision itself did not change.
	/// </summary>
	[Fact]
	public void PolicyRevisionChangeInvalidatesCachedFacts()
	{
		var body = Lower(out _, out _);
		var facts = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(facts);
		Assert.True(facts!.Matches(body, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.False(facts.Matches(body, "mir.ownership-flow.next"));
		Assert.False(facts.FlowFacts.Matches(body.Revision, body.BodyInstanceId, "mir.value-liveness.v1"));
		Assert.True(facts.FlowFacts.Matches(
			body.Revision, body.BodyInstanceId, MirOwnershipFlowFacts.SemanticPolicyRevision));

		var liveness = MirValueLiveness.Analyze(body, Transitions(body), cancellationToken: TestContext.Current.CancellationToken);
		Assert.True(liveness.Facts.Matches(body.Revision, body.BodyInstanceId, MirValueLiveness.PolicyRevision));
		Assert.False(liveness.Facts.Matches(body.Revision, body.BodyInstanceId, "mir.value-liveness.next"));
	}

	/// <summary>
	/// Cancellation and exhausted budgets return no ownership facts and never
	/// publish a partial result.
	/// </summary>
	[Fact]
	public void CancellationPublishesNoFacts()
	{
		var body = Lower(out _, out _);
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		Assert.Null(MirOwnershipFlowFacts.Capture(body, cancellationToken: cancellation.Token));
		Assert.Null(MirOwnershipFlowFacts.Capture(body, limits: new FlowTerminationPolicy(MaxSteps: 1), cancellationToken: TestContext.Current.CancellationToken));

		Assert.False(MirValueLiveness.TryAnalyze(
			body, Transitions(body), out var liveness, out var failure, cancellation.Token));
		Assert.Null(liveness);
		Assert.Equal(FlowSolveStatus.Cancelled, failure!.Status);
	}

	/// <summary>
	/// Identical syntax allocated to a different body instance does not
	/// reuse flow facts from the previous instance.
	/// </summary>
	[Fact]
	public void IdenticalSyntaxDifferentBodyInstanceDoesNotReuseFacts()
	{
		var body = Lower(out var context, out var declaration);
		var current = context.GetCurrentHirBodyInstance(declaration);
		Assert.NotNull(current);
		var other = new HirBodyInstanceId(current!.Snapshot, current.Ordinal + 1);
		var cached = new BodyFlowAnalysisResult([], [])
		{
			BodyInstance = current,
			PolicyRevision = "definite-assignment.syntax.v1"
		};
		Assert.True(cached.MatchesBodyInstance(current));
		Assert.False(cached.MatchesBodyInstance(other));
		Assert.False(cached.MatchesBodyInstance(null));

		var facts = MirOwnershipFlowFacts.Capture(body, cancellationToken: TestContext.Current.CancellationToken);
		Assert.NotNull(facts);
		var replacementInstance = new MirBodyInstanceId(other, body.Revision);
		var replacementReceipt = body.CleanupReceipt! with { ElaboratedInstance = replacementInstance };
		var replacement = body with { CleanupReceipt = replacementReceipt };
		Assert.False(facts!.Matches(replacement, MirOwnershipFlowFacts.SemanticPolicyRevision));
		Assert.Null(MirOwnershipFlowFacts.Capture(replacement, cancellationToken: TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Syntax-only flow results cannot stand in for unavailable or invalid
	/// authoritative MIR facts.
	/// </summary>
	[Fact]
	public void SourceFactsCannotRepairUnavailableMir()
	{
		var body = Lower(out _, out _);
		var unelaborated = body with { CleanupReceipt = null };
		Assert.Null(MirOwnershipFlowFacts.Capture(unelaborated, cancellationToken: TestContext.Current.CancellationToken));

		var provisional = body with { GraphState = MirGraphState.Built };
		Assert.Null(MirOwnershipFlowFacts.Capture(provisional, cancellationToken: TestContext.Current.CancellationToken));

		var wrongInstance = body.CleanupReceipt! with
		{
			ElaboratedInstance = new MirBodyInstanceId(
				new HirBodyInstanceId(new HirSnapshotRevision(new object()), 99), body.Revision)
		};
		Assert.Null(MirOwnershipFlowFacts.Capture(body with { CleanupReceipt = wrongInstance }, cancellationToken: TestContext.Current.CancellationToken));
	}

	private static IReadOnlyDictionary<MirFlowPosition, List<MirFlowTransition>> Transitions(MirBody body)
	{
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>();
		foreach (var block in body.Blocks)
		{
			var position = new MirFlowPosition(block.Id, null);
			var outgoing = new List<MirFlowTransition>();
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				outgoing.Add(new MirFlowTransition(new MirFlowPosition(edge.Target, null), edge));
			}

			transitions[position] = outgoing;
		}

		return transitions;
	}

	private MirBody Lower(out BindingContext context, out FunctionDeclarationSyntax declaration)
	{
		(_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		return Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
	}
}
