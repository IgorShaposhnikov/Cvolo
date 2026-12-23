using System.Collections.Immutable;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;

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

	/// <summary>
	/// Attempts to supply an exact receipt bound to the final target triple
	/// and pointer width. Suppliers that do not bind target facts refuse.
	/// </summary>
	bool TrySupply(MirBody graph, MirCallEffects? effects, Layout.TargetContext target, out MirEffectRevisionReceipt receipt)
	{
		_ = target;
		receipt = default!;
		return false;
	}
}

/// <summary>
/// Revision-bound ownership/effect fact record supplied alongside a receipt.
/// It binds the exact graph revision, body instance, cleanup receipt, policy
/// and dependency versions rather than bare booleans or digest strings.
/// </summary>
internal sealed class MirEffectFactBinding : IEquatable<MirEffectFactBinding>
{
	internal MirEffectFactBinding(MirBodyInstanceId bodyInstance, MirGraphRevision revision,
		MirCleanupReceipt cleanupReceipt, HirBodyRevision sourceRevision, MirOwnershipFlowFacts ownershipFlowRecord,
		string policyRevision, string dependencyRevision, string effectSubject, string factDigest)
	{
		BodyInstance = bodyInstance;
		Revision = revision;
		CleanupReceipt = cleanupReceipt;
		SourceRevision = sourceRevision;
		OwnershipFlowRecord = ownershipFlowRecord;
		PolicyRevision = policyRevision;
		DependencyRevision = dependencyRevision;
		EffectSubject = effectSubject;
		FactDigest = factDigest;
	}

	internal MirBodyInstanceId BodyInstance { get; }
	internal MirGraphRevision Revision { get; }
	internal MirCleanupReceipt CleanupReceipt { get; }
	internal HirBodyRevision SourceRevision { get; }
	internal MirOwnershipFlowFacts OwnershipFlowRecord { get; }
	internal string PolicyRevision { get; }
	internal string DependencyRevision { get; }
	internal string EffectSubject { get; }
	internal string FactDigest { get; }

	internal static string CurrentPolicyRevision => MirOwnershipFlowFacts.SemanticPolicyRevision;

	internal bool HasEffectEvidence => EffectTrustEvidence.IsDigest(FactDigest);

	public bool Equals(MirEffectFactBinding? other)
	{
		return other is not null && Equals(BodyInstance, other.BodyInstance)
			&& ReferenceEquals(Revision, other.Revision)
			&& ReferenceEquals(CleanupReceipt, other.CleanupReceipt)
			&& ReferenceEquals(SourceRevision, other.SourceRevision)
			&& string.Equals(PolicyRevision, other.PolicyRevision, StringComparison.Ordinal)
			&& string.Equals(DependencyRevision, other.DependencyRevision, StringComparison.Ordinal)
			&& string.Equals(EffectSubject, other.EffectSubject, StringComparison.Ordinal)
			&& string.Equals(FactDigest, other.FactDigest, StringComparison.Ordinal);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as MirEffectFactBinding);
	}

	public override int GetHashCode()
	{
		return HashCode.Combine(BodyInstance, Revision, CleanupReceipt, SourceRevision, PolicyRevision, DependencyRevision,
			EffectSubject, FactDigest);
	}

	internal static MirEffectFactBinding? Capture(MirBody graph, MirCallEffects? effects, MirOwnershipFlowFacts flow)
	{
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| !Equals(flow.Instance, instance) || !ReferenceEquals(flow.Revision, graph.Revision)
			|| !ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision) || !Equals(cleanup.ElaboratedInstance, instance))
			return null;

		var dependencies = string.Join(";", flow.DependencyVersions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => pair.Key + "=" + pair.Value));
		var subject = graph.Signature.Callable.ToDebugString();
		var digest = VerifiedPublicationBoundary.Hash(subject + "|" + graph.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture)
			+ "|" + instance.ToString() + "|" + CurrentPolicyRevision + "|" + dependencies + "|" + (effects is null ? "no-call-evidence" : "call-evidence"));
		return new MirEffectFactBinding(instance, graph.Revision, cleanup, graph.SourceRevision, flow,
			CurrentPolicyRevision, dependencies, subject, digest);
	}

	internal bool Matches(MirBody graph)
	{
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| !Equals(instance, BodyInstance) || !ReferenceEquals(graph.Revision, Revision)
			|| !ReferenceEquals(cleanup, CleanupReceipt)
			|| !ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			|| !Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId)
			|| !ReferenceEquals(graph.SourceRevision, SourceRevision)
			|| !string.Equals(PolicyRevision, CurrentPolicyRevision, StringComparison.Ordinal)
			|| !string.Equals(EffectSubject, graph.Signature.Callable.ToDebugString(), StringComparison.Ordinal)
			|| !EffectTrustEvidence.IsDigest(FactDigest)
			|| !OwnershipFlowRecord.Matches(graph, PolicyRevision))
			return false;

		var dependencies = string.Join(";", OwnershipFlowRecord.DependencyVersions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
			.Select(pair => pair.Key + "=" + pair.Value));
		return string.Equals(DependencyRevision, dependencies, StringComparison.Ordinal);
	}
}

/// <summary>
/// Revision-scoped ownership and effect facts for one elaborated graph.
/// A receipt is valid only while all graph, body-instance, cleanup and
/// supplied fact-record identities still equal the values it was issued for.
/// </summary>
internal sealed record MirEffectRevisionReceipt(
	MirBodyInstanceId BodyInstance,
	MirGraphRevision Revision,
	MirCleanupReceipt CleanupReceipt,
	string Authority,
	MirEffectFactBinding Binding,
	int SchemaRevision = EffectTrustEvidence.CurrentSchemaRevision,
	MirFinalFactClosure? FinalFacts = null)
{
	internal bool OwnershipFacts => Binding is { OwnershipFlowRecord: not null };

	internal bool EffectFacts => Binding is { OwnershipFlowRecord: not null, HasEffectEvidence: true };

	internal bool HasFinalFactClosure => FinalFacts is not null && EffectTrustEvidence.IsDigest(FinalFacts.ClosureDigest);

	/// <summary>
	/// Compatibility shape for callers that only compare graph/revision
	/// identity. It never carries a real fact record and cannot match a graph.
	/// </summary>
	internal MirEffectRevisionReceipt(MirBodyInstanceId bodyInstance, MirGraphRevision revision, MirCleanupReceipt cleanup,
		string authority, bool ownershipFacts, bool effectFacts)
		: this(bodyInstance, revision, cleanup, authority, null!, EffectTrustEvidence.CurrentSchemaRevision)
	{
		_ = ownershipFacts;
		_ = effectFacts;
	}

	/// <summary>
	/// Checks exact graph, revision, body-instance, cleanup and fact-record identity.
	/// </summary>
	internal bool Matches(MirBody graph)
	{
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| graph.GraphState != MirGraphState.Verified || string.IsNullOrWhiteSpace(Authority)
			|| !OwnershipFacts || !EffectFacts || SchemaRevision != EffectTrustEvidence.CurrentSchemaRevision
			|| Binding is null || FinalFacts is not { } closure || graph.CleanupFacts is not { } cleanupFacts)
		{
			return false;
		}

		var closureDigestValid = MirFinalFactClosure.DeterministicDigest(closure) == closure.ClosureDigest;
		var closureMatches = ReferenceEquals(closure.Revision, graph.Revision) && Equals(closure.Instance, instance)
			&& string.Equals(closure.PolicyRevision, MirFinalFactProducer.FinalPolicyRevision, StringComparison.Ordinal)
			&& string.Equals(closure.EffectSubject, graph.Signature.Callable.ToDebugString(), StringComparison.Ordinal)
			&& closure.PointerBytes * 8 == graph.NativeIntegerBits
			&& closure.CleanupFacts.Matches(graph)
			&& ReferenceEquals(closure.CleanupFacts.Revision, graph.Revision)
			&& Equals(closure.CleanupFacts, cleanupFacts)
			&& closure.Facts.Length > 0
			&& closure.Facts.All(fact => fact.IsFor(graph, MirFinalFactProducer.FinalPolicyRevision))
			&& closure.FeasibleOutcomes.Length > 0
			&& closure.FeasibleOutcomes.All(IsKnownOutcome)
			&& closure.ObligationDispositions.Count == cleanupFacts.Owners.Count;
		return Equals(BodyInstance, instance)
			&& ReferenceEquals(Revision, graph.Revision)
			&& ReferenceEquals(CleanupReceipt, cleanup)
			&& ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			&& Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId)
			&& Binding.Matches(graph) && closureDigestValid && closureMatches;
	}

	private static bool IsKnownOutcome(string outcome)
	{
		return outcome is "NormalReturn" or "ResultVariant" or "ApprovedFailure" or "NonReturn";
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
		var target = Layout.TargetContext.CreateLayoutProbe("host", Math.Max(1, graph.NativeIntegerBits / 8), null);
		return TrySupplyCore(graph, effects, target, out receipt);
	}

	public bool TrySupply(MirBody graph, MirCallEffects? effects, Layout.TargetContext target, out MirEffectRevisionReceipt receipt)
	{
		return TrySupplyCore(graph, effects, target, out receipt);
	}

	private bool TrySupplyCore(MirBody graph, MirCallEffects? effects, Layout.TargetContext target,
		out MirEffectRevisionReceipt receipt)
	{
		receipt = default!;
		if (graph.BodyInstanceId is not { } instance || graph.CleanupReceipt is not { } cleanup
			|| graph.GraphState != MirGraphState.Verified || graph.CleanupFacts is not { } cleanupFacts
			|| !MirCleanupPlanner.Validate(graph, cleanupFacts, out _))
		{
			return false;
		}

		if (!MirStructuralVerifier.IsStructurallyValid(graph)
			|| !MirSemanticVerifier.IsValid(graph, effects)
			|| MirOwnershipFlowFacts.Capture(graph, effects) is not { } flow
			|| MirFinalFactProducer.Capture(graph, target, effects, flow) is not { } closure
			|| MirEffectFactBinding.Capture(graph, effects, flow) is not { } binding
			|| !closure.MatchesRevision(graph, target))
		{
			return false;
		}

		var candidate = new MirEffectRevisionReceipt(instance, graph.Revision, cleanup, Authority, binding,
			FinalFacts: closure);
		if (!MirEffectRevisionBoundary.MatchesCleanupContract(graph, effects, candidate))
		{
			return false;
		}

		receipt = candidate;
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
	/// Obtains a matching receipt for the exact target and ABI width.
	/// </summary>
	internal static bool TrySupplyReceipt(IMirOwnershipEffectFactsSupplier? supplier, MirBody graph,
		MirCallEffects? effects, Layout.TargetContext target, out MirEffectRevisionReceipt receipt)
	{
		receipt = default!;
		if (supplier is null || !supplier.TrySupply(graph, effects, target, out var supplied)
			|| supplied is null || !supplied.Matches(graph) || supplied.FinalFacts is not { } closure
			|| !closure.MatchesRevision(graph, target)
			|| MirFinalFactProducer.Capture(graph, target, effects) is not { } fresh
			|| !fresh.Equals(closure))
			return false;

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
			&& graph.CleanupFacts is { } cleanupFacts
			&& MirCleanupPlanner.Validate(graph, cleanupFacts, out _)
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

internal enum MirRetirementGate
{
	Ownership,
	Flow,
	Effects,
	Cleanup,
	Emission,
	Cutover,
	Shared
}

internal enum MirRetirementCutoverOwner
{
	RetainedEngine,
	DeferredCompatibilityCutover
}

/// <summary>
/// One migration-ledger row distinguishing retired semantic helpers from
/// retained engine mechanisms. Each row records its owning gate, typed
/// replacement contract and cutover responsibility.
/// </summary>
internal sealed record MirRetirementLedgerEntry(
	string Helper,
	string Owner,
	MirRetirementDisposition Disposition,
	string Contract,
	string Replacement,
	MirRetirementGate Gate,
	MirRetirementCutoverOwner CutoverOwner,
	bool ReplacementRequired);

/// <summary>
/// Code-visible migration ledger for the semantic retirement boundary.
/// </summary>
internal static class MirRetirementLedger
{
	internal static readonly ImmutableArray<MirRetirementLedgerEntry> Entries =
	[
		new("InferBackingTransfers", "Explicit legacy compatibility route", MirRetirementDisposition.Retired,
			"Provisional inference cannot issue a final proof or replace strict lowering.",
			"MirCallEffects and MirDropRecipes", MirRetirementGate.Flow,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("InferPrivateBackingReleases", "Explicit legacy compatibility route", MirRetirementDisposition.Retired,
			"Private release inference is bounded compatibility evidence only.",
			"MirCallEffects and MirCleanupElaboration", MirRetirementGate.Ownership,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("ResolvedFormattingOperations", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "MIR formatting operations are the authoritative consumer contract.",
			"MIR formatting operation facts", MirRetirementGate.Effects,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("ResolvedFormatterInterpolations", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "MIR formatting operations are the authoritative consumer contract.",
			"MIR formatter interpolation facts", MirRetirementGate.Effects,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("ResolvedBinaryExpressions", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "HIR binary operations and MIR lowering consume selected facts.",
			"HIR binary operation and MIR lowering", MirRetirementGate.Flow,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("ResolvedScalarUnaryExpressions", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "HIR unary operations and MIR lowering consume selected facts.",
			"HIR unary operation and MIR lowering", MirRetirementGate.Flow,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("ResolvedCoalesceExpressions", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "HIR coalesce operations and MIR lowering consume selected facts.",
			"HIR coalesce operation and MIR lowering", MirRetirementGate.Flow,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("ResolvedOptionalChains", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "HIR optional chains and MIR lowering consume selected facts.",
			"HIR optional chain and MIR lowering", MirRetirementGate.Flow,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("OwnershipAnalyzer", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "Verified MIR ownership and cleanup facts are the sole ownership authority.",
			"MirOwnershipFlowFacts and MirCleanupFactSnapshot", MirRetirementGate.Ownership,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("OwnershipPass", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "Syntax ownership publication is gated compatibility analysis only.",
			"Verified MIR ownership obligations", MirRetirementGate.Ownership,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("FlowAnalysisPass", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "Syntax definite-assignment publication is gated compatibility analysis only.",
			"MirOwnershipFlowFacts", MirRetirementGate.Flow,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("DefiniteAssignmentAnalyzer", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "Definite-assignment facts must consume verified graph revisions when published as authority.",
			"Verified MIR flow revision facts", MirRetirementGate.Flow,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("SafetyPass", "Legacy source-resolution compatibility route",
			MirRetirementDisposition.Retired, "Borrow, escape and delegate safety facts are derived from verified MIR graph facts.",
			"Canonical MIR borrow and delegate facts", MirRetirementGate.Ownership,
			MirRetirementCutoverOwner.DeferredCompatibilityCutover, true),
		new("MirCallEffects", "MIR effect analysis", MirRetirementDisposition.RetainedMechanism,
			"Revision-scoped call effect evidence supplied to the final proof.",
			"Revision-scoped MIR effect facts supplier", MirRetirementGate.Effects,
			MirRetirementCutoverOwner.RetainedEngine, false),
		new("MirDropRecipes", "MIR cleanup elaboration", MirRetirementDisposition.RetainedMechanism,
			"Canonical logical drop recipes consumed by cleanup elaboration.",
			"Canonical logical drop recipe engine", MirRetirementGate.Cleanup,
			MirRetirementCutoverOwner.RetainedEngine, false),
		new("MirCleanupElaboration", "MIR cleanup elaboration", MirRetirementDisposition.RetainedMechanism,
			"Inserted cleanup effects and receipt bound to the elaborated revision.",
			"Revision-scoped cleanup receipt", MirRetirementGate.Cleanup,
			MirRetirementCutoverOwner.RetainedEngine, false),
		new("MirScalarModulePlan", "Verified module admission", MirRetirementDisposition.RetainedMechanism,
			"Physical inventory that consumes the composed MIR proof and cleanup contract.",
			"Verified scalar module inventory", MirRetirementGate.Cutover,
			MirRetirementCutoverOwner.RetainedEngine, false),
		new("MirScalarBodyEmitter", "LLVM backend", MirRetirementDisposition.RetainedMechanism,
			"Physical realization only; never selects source semantics or cleanup order.",
			"Physical scalar body realization", MirRetirementGate.Emission,
			MirRetirementCutoverOwner.RetainedEngine, false)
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
		return Entries.Length > 0
			&& Entries.Select(entry => entry.Helper).Distinct(StringComparer.Ordinal).Count() == Entries.Length
			&& Entries.All(entry => !string.IsNullOrWhiteSpace(entry.Helper)
				&& !string.IsNullOrWhiteSpace(entry.Owner)
				&& !string.IsNullOrWhiteSpace(entry.Contract)
				&& !string.IsNullOrWhiteSpace(entry.Replacement)
				&& Enum.IsDefined(entry.Disposition)
				&& Enum.IsDefined(entry.Gate)
				&& Enum.IsDefined(entry.CutoverOwner)
				&& (entry.Disposition == MirRetirementDisposition.Retired
					? entry.ReplacementRequired && entry.CutoverOwner == MirRetirementCutoverOwner.DeferredCompatibilityCutover
					: !entry.ReplacementRequired && entry.CutoverOwner == MirRetirementCutoverOwner.RetainedEngine));
	}

	/// <summary>
	/// Confirms that retired semantic authorities still require the explicit
	/// compatibility cutover owner rather than acting as retained engines.
	/// </summary>
	internal static bool RetiredAuthoritiesAwaitCutover()
	{
		return Entries.Any(entry => entry.Disposition == MirRetirementDisposition.Retired)
			&& Entries.Where(entry => entry.Disposition == MirRetirementDisposition.Retired)
				.All(entry => entry.ReplacementRequired && entry.CutoverOwner == MirRetirementCutoverOwner.DeferredCompatibilityCutover);
	}
}
