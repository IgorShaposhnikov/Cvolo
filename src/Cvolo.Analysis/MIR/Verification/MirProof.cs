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
		if (body.GraphState != MirGraphState.Verified)
			return null;

		if (body.BodyInstanceId is null)
			return null;

		if (body.NativeIntegerBits != target.PointerBytes * 8)
			return null;

		if (body.CleanupReceipt is null)
			return null;

		if (!MirStructuralVerifier.IsStructurallyValid(body))
			return null;

		if (!MirSemanticVerifier.IsValid(body, effects))
			return null;

		var cleanupElaboration = new MirCleanupElaboration(body, effects);
		if (!cleanupElaboration.IsValid())
			return null;

		if (!MirBackingReceipts.Matches(body, dispositions))
			return null;

		if (!MirEffectRevisionBoundary.TrySupplyReceipt(supplier, body, effects, target, out var effectRevision))
			return null;

		if (effectRevision.FinalFacts is not { } closure)
			return null;

		if (!closure.MatchesRevision(body, target))
			return null;

		if (closure.AllocationBinding is not { } allocationBinding)
			return null;

		if (!allocationBinding.Matches(body, target))
			return null;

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
		if (!ReferenceEquals(Target, target))
			return false;

		if (!ReferenceEquals(Effects, effects))
			return false;

		if (graph.BodyInstanceId is not { } instance)
			return false;

		if (!Equals(instance, Receipt.BodyInstance))
			return false;

		if (!ReferenceEquals(instance.Revision, graph.Revision))
			return false;

		if (!ReferenceEquals(Receipt.Revision, graph.Revision))
			return false;

		if (graph.GraphState != MirGraphState.Verified)
			return false;

		if (graph.GraphState != Receipt.State)
			return false;

		if (graph.NativeIntegerBits != Receipt.NativeIntegerBits)
			return false;

		if (graph.NativeIntegerBits != target.PointerBytes * 8)
			return false;

		if (!Receipt.Structural || !Receipt.Semantic || !Receipt.CleanupElaborated)
			return false;

		if (graph.CleanupReceipt is not { } cleanup)
			return false;

		if (!ReferenceEquals(cleanup, Receipt.CleanupReceipt))
			return false;

		if (!ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision))
			return false;

		if (!Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId))
			return false;

		if (!EffectRevision.Matches(graph))
			return false;

		if (EffectRevision.FinalFacts is not { } closure)
			return false;

		if (!closure.MatchesRevision(graph, target))
			return false;

		if (closure.AllocationBinding is not { } allocationBinding)
			return false;

		if (!allocationBinding.Matches(graph, target))
			return false;

		if (MirFinalFactProducer.Capture(graph, target, Effects) is not { } fresh)
			return false;

		if (!fresh.Equals(closure))
			return false;

		if (!ReferenceEquals(EffectRevision.CleanupReceipt, Receipt.CleanupReceipt))
			return false;

		if (!ReferenceEquals(EffectRevision.Revision, graph.Revision))
			return false;

		if (!MirEffectRevisionBoundary.MatchesCleanupContract(graph, effects, EffectRevision))
			return false;

		return MirBackingReceipts.Matches(graph, Dispositions);
	}
}
