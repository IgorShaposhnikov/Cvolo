using System.Collections.Immutable;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Supplies final ownership and effect revision facts bound to one exact
/// verified graph revision. The final proof consumes a supplied receipt and
/// never re-derives ownership or cleanup decisions from source syntax.
/// </summary>
internal interface IMirOwnershipEffectFactsSupplier
{
	/// <summary>
	/// Stable identity of the authority that supplied the revision receipt.
	/// </summary>
	string Authority { get; }
	/// <summary>
	/// Attempts to supply an exact ownership/effect receipt for the graph.
	/// </summary>
	bool TrySupply(MirBody graph, MirCallEffects? effects, out MirEffectRevisionReceipt receipt);
}

/// <summary>
/// Revision-scoped ownership and effect facts for one elaborated graph.
/// A receipt is valid only while all graph, body-instance and cleanup
/// identities still equal the values it was issued for.
/// </summary>
internal sealed record MirEffectRevisionReceipt(
	MirBodyInstanceId BodyInstance,
	MirGraphRevision Revision,
	MirCleanupReceipt CleanupReceipt,
	string Authority,
	bool OwnershipFacts,
	bool EffectFacts)
{
	/// <summary>
	/// Checks exact graph, revision, body-instance and cleanup identity.
	/// </summary>
	internal bool Matches(MirBody graph)
	{
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| graph.GraphState != MirGraphState.Verified || string.IsNullOrWhiteSpace(Authority)
			|| !OwnershipFacts || !EffectFacts)
		{
			return false;
		}

		return Equals(BodyInstance, instance)
			&& ReferenceEquals(Revision, graph.Revision)
			&& ReferenceEquals(CleanupReceipt, cleanup)
			&& ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			&& Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId);
	}
}

/// <summary>
/// Adapter that exposes the current local MIR ownership and effect analysis
/// through the final receipt seam. It remains an explicit supplier rather
/// than an implicit fallback inside the verifier or emitter.
/// </summary>
internal sealed class MirLocalOwnershipEffectFactsSupplier : IMirOwnershipEffectFactsSupplier
{
	internal static MirLocalOwnershipEffectFactsSupplier Instance { get; } = new();

	private MirLocalOwnershipEffectFactsSupplier()
	{
	}

	public string Authority => "local-mir-ownership-effect-analysis";

	public bool TrySupply(MirBody graph, MirCallEffects? effects, out MirEffectRevisionReceipt receipt)
	{
		receipt = default!;
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| graph.GraphState != MirGraphState.Verified)
		{
			return false;
		}

		if (!MirStructuralVerifier.IsStructurallyValid(graph)
			|| !MirSemanticVerifier.IsValid(graph, effects)
			|| !MirEffectRevisionBoundary.MatchesCleanupContract(graph, effects,
				new MirEffectRevisionReceipt(instance, graph.Revision, cleanup, Authority, true, true)))
		{
			return false;
		}

		receipt = new MirEffectRevisionReceipt(instance, graph.Revision, cleanup, Authority, true, true);
		return true;
	}
}

/// <summary>
/// Boundary helpers that require a supplied receipt and confirm that the
/// cleanup plan consumed by consumers is the exact elaborated contract.
/// </summary>
internal static class MirEffectRevisionBoundary
{
	/// <summary>
	/// Obtains a matching receipt from an explicit supplier only. A missing,
	/// rejecting or stale supplier never produces final proof evidence.
	/// </summary>
	internal static bool TrySupplyReceipt(IMirOwnershipEffectFactsSupplier? supplier, MirBody graph,
		MirCallEffects? effects, out MirEffectRevisionReceipt receipt)
	{
		receipt = default!;
		if (supplier is null)
		{
			return false;
		}

		if (!supplier.TrySupply(graph, effects, out var supplied) || supplied is null || !supplied.Matches(graph))
		{
			return false;
		}

		receipt = supplied;
		return true;
	}

	/// <summary>
	/// Confirms that the supplied receipt, canonical drop recipes and
	/// elaborated cleanup operations all belong to the same graph revision.
	/// </summary>
	internal static bool MatchesCleanupContract(MirBody graph, MirCallEffects? effects,
		MirEffectRevisionReceipt receipt)
	{
		return receipt.Matches(graph)
			&& MirDropRecipes.Matches(graph, effects)
			&& new MirCleanupElaboration(graph, effects).IsValid();
	}
}

internal enum MirRetirementDisposition
{
	/// <summary>
	/// The helper remains only as bounded compatibility evidence and has no final authority.
	/// </summary>
	Retired,
	/// <summary>
	/// The helper is retained as a physical or verification engine mechanism.
	/// </summary>
	RetainedMechanism
}

/// <summary>
/// One migration-ledger row distinguishing retired semantic helpers from
/// retained engine mechanisms so later cutover work cannot resurrect a
/// second semantic authority through an old entry point.
/// </summary>
internal sealed record MirRetirementLedgerEntry(string Helper, string Owner, MirRetirementDisposition Disposition, string Contract);

/// <summary>
/// Code-visible migration ledger for the semantic retirement boundary.
/// </summary>
internal static class MirRetirementLedger
{
	internal static readonly ImmutableArray<MirRetirementLedgerEntry> Entries =
	[
		new("InferBackingTransfers", "Explicit legacy compatibility route", MirRetirementDisposition.Retired,
			"Provisional inference cannot issue a final proof or replace strict lowering."),
		new("InferPrivateBackingReleases", "Explicit legacy compatibility route", MirRetirementDisposition.Retired,
			"Private release inference is bounded compatibility evidence only."),
		new("ResolvedFormattingOperations", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "MIR formatting operations are the authoritative consumer contract."),
		new("ResolvedFormatterInterpolations", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "MIR formatting operations are the authoritative consumer contract."),
		new("ResolvedBinaryExpressions", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "HIR binary operations and MIR lowering consume selected facts."),
		new("ResolvedScalarUnaryExpressions", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "HIR unary operations and MIR lowering consume selected facts."),
		new("ResolvedCoalesceExpressions", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "HIR coalesce operations and MIR lowering consume selected facts."),
		new("ResolvedOptionalChains", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "HIR optional chains and MIR lowering consume selected facts."),
		new("MirCallEffects", "MIR effect analysis", MirRetirementDisposition.RetainedMechanism,
			"Revision-scoped call effect evidence supplied to the final proof."),
		new("MirDropRecipes", "MIR cleanup elaboration", MirRetirementDisposition.RetainedMechanism,
			"Canonical logical drop recipes consumed by cleanup elaboration."),
		new("MirCleanupElaboration", "MIR cleanup elaboration", MirRetirementDisposition.RetainedMechanism,
			"Inserted cleanup effects and receipt bound to the elaborated revision."),
		new("MirScalarModulePlan", "Verified module admission", MirRetirementDisposition.RetainedMechanism,
			"Physical inventory that consumes the composed MIR proof and cleanup contract."),
		new("MirScalarBodyEmitter", "LLVM backend", MirRetirementDisposition.RetainedMechanism,
			"Physical realization only; never selects source semantics or cleanup order.")
	];

	/// <summary>
	/// Confirms that a named helper is recorded as retired rather than as an
	/// alternate authority.
	/// </summary>
	internal static bool IsRetired(string helper)
	{
		return Entries.Any(entry => entry.Helper == helper && entry.Disposition == MirRetirementDisposition.Retired);
	}

	/// <summary>
	/// Confirms that every ledger row has an owner and a replacement or
	/// retained-contract description.
	/// </summary>
	internal static bool IsComplete()
	{
		return Entries.All(entry => !string.IsNullOrWhiteSpace(entry.Owner) && !string.IsNullOrWhiteSpace(entry.Contract));
	}
}
