using System.Collections.Immutable;
using Cvolo.Analysis.Layout;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Exact revision and body-instance evidence produced only after both the
/// structural and semantic layers accepted one immutable graph. A receipt
/// cannot be reused for a copied graph, a remapped revision or another
/// cleanup elaboration.
/// </summary>
internal sealed record MirVerificationReceipt(
	MirBodyInstanceId BodyInstance,
	MirGraphRevision Revision,
	MirGraphState State,
	int NativeIntegerBits,
	bool Structural,
	bool Semantic,
	bool CleanupElaborated,
	MirCleanupReceipt? CleanupReceipt);

/// <summary>
/// Verified module evidence for one graph. The proof binds the target,
/// final revision, body instance, backing dispositions and optional effect
/// environment; matching never falls back to untyped or stale evidence.
/// </summary>
internal sealed record MirProof(
	TargetContext Target,
	MirVerificationReceipt Receipt,
	ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> Dispositions,
	MirCallEffects? Effects,
	MirEffectRevisionReceipt EffectRevision)
{
	/// <summary>
	/// Issues a proof only after an explicit ownership/effect facts supplier
	/// returns a receipt for the exact graph revision and both verification
	/// layers plus cleanup elaboration accept that same graph.
	/// </summary>
	internal static MirProof? Issue(MirBody body, TargetContext target, MirCallEffects? effects,
		ImmutableDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions,
		IMirOwnershipEffectFactsSupplier? supplier)
	{
		if (body.GraphState != MirGraphState.Verified || body.BodyInstanceId is null
			|| body.NativeIntegerBits != target.PointerBytes * 8 || body.CleanupReceipt is null
			|| !MirStructuralVerifier.IsStructurallyValid(body)
			|| !MirSemanticVerifier.IsValid(body, effects)
			|| !new MirCleanupElaboration(body, effects).IsValid()
			|| !MirBackingReceipts.Matches(body, dispositions)
			|| !MirEffectRevisionBoundary.TrySupplyReceipt(supplier, body, effects, target, out var effectRevision)
			|| effectRevision.FinalFacts is not { } closure || !closure.MatchesRevision(body, target)
			|| closure.AllocationBinding is not { } allocationBinding || !allocationBinding.Matches(body, target))
		{
			return null;
		}

		var receipt = new MirVerificationReceipt(body.BodyInstanceId, body.Revision, body.GraphState,
			body.NativeIntegerBits, Structural: true, Semantic: true, CleanupElaborated: true, body.CleanupReceipt);
		return new MirProof(target, receipt, dispositions, effects, effectRevision);
	}

	/// <summary>
	/// Checks that this proof was computed for exactly this target, graph,
	/// revision, body instance, cleanup elaboration and effect environment.
	/// </summary>
	internal bool MatchesGraph(MirBody graph, TargetContext target, MirCallEffects? effects)
	{
		if (!ReferenceEquals(Target, target) || !ReferenceEquals(Effects, effects)
			|| graph.BodyInstanceId is not { } instance
			|| !Equals(instance, Receipt.BodyInstance)
			|| !ReferenceEquals(instance.Revision, graph.Revision)
			|| !ReferenceEquals(Receipt.Revision, graph.Revision)
			|| graph.GraphState != MirGraphState.Verified || graph.GraphState != Receipt.State
			|| graph.NativeIntegerBits != Receipt.NativeIntegerBits
			|| graph.NativeIntegerBits != target.PointerBytes * 8
			|| !Receipt.Structural || !Receipt.Semantic || !Receipt.CleanupElaborated)
		{
			return false;
		}

		if (graph.CleanupReceipt is not { } cleanup
			|| !ReferenceEquals(cleanup, Receipt.CleanupReceipt)
			|| !ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			|| !Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId)
			|| !EffectRevision.Matches(graph)
			|| EffectRevision.FinalFacts is not { } closure || !closure.MatchesRevision(graph, target)
			|| closure.AllocationBinding is not { } allocationBinding || !allocationBinding.Matches(graph, target)
			|| MirFinalFactProducer.Capture(graph, target, Effects) is not { } fresh || !fresh.Equals(closure)
			|| !ReferenceEquals(EffectRevision.CleanupReceipt, Receipt.CleanupReceipt)
			|| !ReferenceEquals(EffectRevision.Revision, graph.Revision)
			|| !MirEffectRevisionBoundary.MatchesCleanupContract(graph, effects, EffectRevision))
		{
			return false;
		}

		return MirBackingReceipts.Matches(graph, Dispositions);
	}
}
