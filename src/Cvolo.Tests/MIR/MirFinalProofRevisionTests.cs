using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirFinalProofRevisionTests : CompilerTestBase
{
	[Fact]
	public void FactsSupplierRequiredForFinalProof()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		Assert.Null(MirProof.Issue(graph, prepared.Target, prepared.Effects, prepared.Dispositions, null));
		Assert.Null(MirProof.Issue(graph, prepared.Target, prepared.Effects, prepared.Dispositions, new RejectingSupplier()));
		Assert.NotNull(proof.EffectRevision.FinalFacts);
		Assert.True(proof.EffectRevision.HasFinalFactClosure);
		Assert.True(proof.MatchesGraph(graph, prepared.Target, prepared.Effects));
	}

	[Fact]
	public void CleanupInsertionInvalidatesOldProof()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var altered = graph with { CleanupReceipt = graph.CleanupReceipt! with { Effects = [] } };
		Assert.False(proof.MatchesGraph(altered, prepared.Target, prepared.Effects));
		Assert.Null(MirProof.Issue(altered, prepared.Target, prepared.Effects, prepared.Dispositions,
			MirLocalOwnershipEffectFactsSupplier.Instance));
	}

	[Fact]
	public void PostElaborationOwnershipReanalysisExists()
	{
		var (_, graph, _) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var oldFlow = MirOwnershipFlowFacts.Capture(graph)!;
		var elaborated = new MirCleanupElaboration(graph).Elaborate() with { GraphState = MirGraphState.Verified };
		elaborated = elaborated with { CleanupFacts = MirCleanupPlanner.Build(elaborated) };
		Assert.NotNull(elaborated.CleanupFacts);
		Assert.False(oldFlow.Matches(elaborated, MirOwnershipFlowFacts.SemanticPolicyRevision));
		var fresh = MirOwnershipFlowFacts.Capture(elaborated);
		Assert.NotNull(fresh);
		Assert.NotSame(oldFlow.Revision, fresh!.Revision);
		Assert.True(fresh.Matches(elaborated, MirOwnershipFlowFacts.SemanticPolicyRevision));
	}

	[Fact]
	public void PostElaborationEffectReanalysisExists()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var elaborated = new MirCleanupElaboration(graph).Elaborate() with { GraphState = MirGraphState.Verified };
		elaborated = elaborated with { CleanupFacts = MirCleanupPlanner.Build(elaborated) };
		Assert.True(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(elaborated, prepared.Effects, prepared.Target,
			out var receipt));
		Assert.NotSame(proof.EffectRevision.Revision, receipt.Revision);
		Assert.True(receipt.FinalFacts!.MatchesRevision(elaborated, prepared.Target));
	}

	/// <summary>
	/// Re-elaborating rewrite cleanup facts issues a fresh final proof revision;
	/// the previous proof and receipt no longer match the transformed graph.
	/// </summary>
	[Fact]
	public void FinalCleanupProofRevision()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var oldClosure = proof.EffectRevision.FinalFacts!;
		Assert.True(oldClosure.MatchesRevision(graph, prepared.Target));
		var elaborated = new MirCleanupElaboration(graph).Elaborate() with { GraphState = MirGraphState.Verified };
		elaborated = elaborated with { CleanupFacts = MirCleanupPlanner.Build(elaborated) };
		Assert.False(proof.MatchesGraph(elaborated, prepared.Target, prepared.Effects));
		Assert.True(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(elaborated, prepared.Effects,
			prepared.Target, out var receipt));
		Assert.NotSame(oldClosure, receipt.FinalFacts);
		Assert.True(receipt.FinalFacts!.MatchesRevision(elaborated, prepared.Target));
	}

	[Fact]
	public void AllActiveOwnersDischargedOrTransferredExactlyOnce()
	{
		var (_, graph, _) = Inspect("Memory/BoundHeapDestructor.cvl", "Calculate");
		Assert.True(MirCleanupPlanner.Validate(graph, graph.CleanupFacts!, out var reason), reason);
		foreach (var plan in graph.CleanupFacts!.Plans.Values)
		{
			var drops = plan.OrderedActions.Where(action => action.Kind == CleanupActionKind.DropExactOwner).Select(action => action.Owner).ToArray();
			Assert.Equal(drops.Length, drops.Distinct().Count());
		}
	}

	[Fact]
	public void MissingLiveObligationRejected()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var closure = proof.EffectRevision.FinalFacts!;
		var mutated = closure with { Facts = closure.Facts.RemoveAt(0) };
		mutated = mutated with { ClosureDigest = MirFinalFactClosure.DeterministicDigest(mutated) };
		var receipt = proof.EffectRevision with { FinalFacts = mutated };
		var forged = proof with { EffectRevision = receipt };
		Assert.False(forged.MatchesGraph(graph, prepared.Target, prepared.Effects));
	}

	[Fact]
	public void TransferredOwnerDropRejected()
	{
		var (_, graph, proof) = Inspect("Memory/BoundHeapDestructor.cvl", "Calculate");
		var closure = proof.EffectRevision.FinalFacts!;
		var facts = closure.CleanupFacts;
		var pair = facts.Plans.First(candidate => candidate.Value.OrderedActions.Any(action => action.Kind == CleanupActionKind.DropExactOwner));
		var action = pair.Value.OrderedActions.First(candidate => candidate.Kind == CleanupActionKind.DropExactOwner);
		var owner = facts.Owners[action.Owner];
		var forgedOwners = facts.Owners.SetItem(action.Owner, owner with { Disposition = OwnerRequiredDisposition.Transferred });
		var forgedFacts = facts with { Owners = forgedOwners };
		Assert.False(MirCleanupPlanner.Validate(graph, forgedFacts, out _));
	}

	[Fact]
	public void StaleGenerationProofRejected()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var next = MirGraphRemap.RemapRevision(graph);
		Assert.False(proof.MatchesGraph(next, prepared.Target, prepared.Effects));
		Assert.Null(next.CleanupFacts);
	}

	[Fact]
	public void CopiedReceiptWithChangedFactsRejected()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var closure = proof.EffectRevision.FinalFacts!;
		var altered = closure with { Facts = closure.Facts.SetItem(0, closure.Facts[0] with { Value = "fabricated" }) };
		altered = altered with { ClosureDigest = MirFinalFactClosure.DeterministicDigest(altered) };
		var forged = proof with { EffectRevision = proof.EffectRevision with { FinalFacts = altered } };
		Assert.False(forged.MatchesGraph(graph, prepared.Target, prepared.Effects));
	}

	[Fact]
	public void WrongPolicyRevisionRejected()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var closure = proof.EffectRevision.FinalFacts!;
		var altered = closure with { PolicyRevision = "mir.other-policy" };
		altered = altered with { ClosureDigest = MirFinalFactClosure.DeterministicDigest(altered) };
		var forged = proof with { EffectRevision = proof.EffectRevision with { FinalFacts = altered } };
		Assert.False(forged.MatchesGraph(graph, prepared.Target, prepared.Effects));
	}

	[Fact]
	public void WrongTargetOrAbiRevisionRejected()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var closure = proof.EffectRevision.FinalFacts!;
		var altered = closure with { TargetTriple = "wasm32-unknown-unknown", PointerBytes = 4 };
		altered = altered with { ClosureDigest = MirFinalFactClosure.DeterministicDigest(altered) };
		Assert.False(altered.MatchesRevision(graph, prepared.Target));
		var forged = proof with { EffectRevision = proof.EffectRevision with { FinalFacts = altered } };
		Assert.False(forged.MatchesGraph(graph, prepared.Target, prepared.Effects));
	}

	[Fact]
	public void GhostProofCannotBeConstructedByEmitter()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var ghost = proof with { Receipt = proof.Receipt with { Structural = false } };
		Assert.False(ghost.MatchesGraph(graph, prepared.Target, prepared.Effects));
		var missingClosure = proof with { EffectRevision = proof.EffectRevision with { FinalFacts = null } };
		Assert.False(missingClosure.MatchesGraph(graph, prepared.Target, prepared.Effects));
	}

	[Fact]
	public void GeneratedBodyRequiresVerifiedFacts()
	{
		var (prepared, graph, proof) = Inspect("Delegates/BoundLambdaBodies.cvl", "Borrowed");
		Assert.NotNull(proof.EffectRevision.FinalFacts);
		Assert.True(proof.MatchesGraph(graph, prepared.Target, prepared.Effects));
	}

	[Fact]
	public void UnknownOutcomeCannotPassFinalProof()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var closure = proof.EffectRevision.FinalFacts!;
		var altered = closure with { FeasibleOutcomes = closure.FeasibleOutcomes.Add("UnknownOutcome") };
		altered = altered with { ClosureDigest = MirFinalFactClosure.DeterministicDigest(altered) };
		var forged = proof with { EffectRevision = proof.EffectRevision with { FinalFacts = altered } };
		Assert.False(forged.MatchesGraph(graph, prepared.Target, prepared.Effects));
		Assert.False(altered.MatchesRevision(graph, prepared.Target));
	}

	[Fact]
	public void PreservationTransformRequiresExplicitValidation()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		Assert.False(MirFinalFactClosure.TryPreserve(proof, graph, prepared.Target, prepared.Effects, explicitValidation: false));
		Assert.True(MirFinalFactClosure.TryPreserve(proof, graph, prepared.Target, prepared.Effects, explicitValidation: true));
	}

	[Fact]
	public void NoFactFallbackToLegacyAnalysis()
	{
		var (prepared, graph, _) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var stripped = graph with { CleanupFacts = null };
		Assert.Null(MirProof.Issue(stripped, prepared.Target, prepared.Effects, prepared.Dispositions,
			MirLocalOwnershipEffectFactsSupplier.Instance));
		Assert.False(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(stripped, prepared.Effects, out _));
	}

	private (PreparedMirProof Prepared, MirBody Graph, MirProof Proof) Inspect(string fixture, string name)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var inspection = new PreparedMirInspection(context);
		var inspected = inspection.Lower(input.Body);
		var graph = Assert.IsType<MirLoweredBody>(inspected.Result).Body;
		var prepared = Assert.IsType<PreparedMirProof>(inspection.FindCheckedProof(graph));
		return (prepared, graph, Assert.IsType<MirProof>(prepared.Proof));
	}

	private sealed class RejectingSupplier : IMirOwnershipEffectFactsSupplier
	{
		public string Authority => "rejecting-supplier";

		public bool TrySupply(MirBody graph, MirCallEffects? effects, out MirEffectRevisionReceipt receipt)
		{
			receipt = default!;
			return false;
		}
	}
}
