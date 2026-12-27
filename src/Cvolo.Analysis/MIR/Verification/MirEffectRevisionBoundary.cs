using System.Collections.Immutable;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Statements;
using Cvolo.Syntax.Rewriters;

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
			&& closure.AllocationBinding is { } allocationBinding && allocationBinding.Matches(graph)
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
	RetainedMechanism,
	/// <summary>
	/// The legacy helper still supplies a source path that has not yet been migrated.
	/// </summary>
	NotMigrated,
	/// <summary>
	/// The helper remains temporarily as a bounded adapter while its replacement lands.
	/// </summary>
	AdapterTemporary,
	/// <summary>
	/// The helper has been replaced by the authoritative verified pipeline path.
	/// </summary>
	Migrated,
	/// <summary>
	/// The helper is a pure syntax or display index that makes no semantic decision.
	/// </summary>
	RetainedNonCompeting
}

internal enum MirRetirementGate
{
	Ownership,
	Flow,
	Effects,
	Cleanup,
	Emission,
	Cutover,
	Shared,
	Resolution,
	Syntax,
	Package,
	Tooling
}

internal enum MirRetirementCutoverOwner
{
	RetainedEngine,
	DeferredCompatibilityCutover
}

/// <summary>
/// Typed migration milestone naming the concrete cutover step that owns a
/// temporary adapter or legacy authority row. The enum avoids milestone text
/// as an authority identity while preserving a machine-checkable schedule.
/// </summary>
internal enum MirRetirementMilestone
{
	None,
	SharedSession,
	VerifiedBoundary,
	LegacySourceRetirement,
	FinalAcceptance
}

/// <summary>
/// One migration-ledger row distinguishing retired or temporary semantic
/// helpers from retained engine mechanisms. Each row records its owning gate,
/// replacement contract, live consumers, verification boundary, milestone and
/// cutover responsibility.
/// </summary>
internal sealed record MirRetirementLedgerEntry(
	string Helper,
	string Owner,
	MirRetirementDisposition Disposition,
	string Contract,
	string Replacement,
	MirRetirementGate Gate,
	MirRetirementCutoverOwner CutoverOwner,
	bool ReplacementRequired,
	string Producer = "",
	ImmutableArray<string> Consumers = default,
	string SemanticQuestion = "",
	string HirMirMapping = "",
	string VerificationBoundary = "",
	MirRetirementMilestone Milestone = MirRetirementMilestone.None,
	string TestsAndResults = "",
	string RemainingCallSites = "",
	ImmutableArray<string> RelatedSymbols = default);

/// <summary>
/// Code-visible migration ledger for the semantic retirement boundary.
/// </summary>
internal static class MirRetirementLedger
{
	private const string DefaultVerificationBoundary =
		"MirRetirementLedger inventory validation and static source/assembly boundary guards";

	private const string DefaultTests =
		"MirPipelineRetirementTests; MirRetirementBoundaryTests; consumer-specific acceptance tests";

	internal static readonly ImmutableArray<MirRetirementLedgerEntry> Entries = BuildEntries();

	private static ImmutableArray<MirRetirementLedgerEntry> BuildEntries()
	{
		var builders = ImmutableArray.CreateBuilder<MirRetirementLedgerEntry>();

		AddLegacyAuthorityRows(builders);
		AddResolvedMapRows(builders);
		AddLegacyOrchestrationRows(builders);
		AddEscapingEmitterRows(builders);
		AddRetainedMechanismRows(builders);
		AddNonCompetingSyntaxRow(builders);

		return builders.ToImmutable();
	}

	private static void AddLegacyAuthorityRows(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(RetiredRow(
			"InferBackingTransfers",
			"Removed legacy compatibility route",
			"Provisional inference wrapper was deleted; only verified backing-transfer lowering remains.",
			"MirCallEffects and MirDropRecipes",
			MirRetirementGate.Flow,
			"MirLowerer.InferVerifiedBackingTransfers",
			["src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"],
			"Can provisional source inference supply final backing-transfer facts?",
			"InferBackingTransfers removed; InferVerifiedBackingTransfers -> MirCallEffects/MirDropRecipes -> verified MIR revision receipt"));
		builders.Add(RetiredRow(
			"InferPrivateBackingReleases",
			"Removed legacy compatibility route",
			"Legacy private-release inference wrapper was deleted; verified private backing lowering is the sole path.",
			"MirCallEffects and MirCleanupElaboration",
			MirRetirementGate.Ownership,
			"MirLowerer.InferVerifiedPrivateBackingReleases",
			["src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"],
			"Can provisionally inferred private releases become cleanup authority?",
			"InferPrivateBackingReleases removed; InferVerifiedPrivateBackingReleases -> MirCallEffects/MirCleanupElaboration -> verified cleanup receipt"));
		builders.Add(CompatibilityDebtRow(
			"OwnershipAnalyzer",
			"Verified graph facts diagnostic projection",
			"OwnershipAnalyzer requires verified BindingOwnershipFlowFactsSource facts for every supported executable body and fails closed on missing, stale, policy-mismatched, or revision-mismatched facts; moved and declaration availability state queries read verified GraphFacts.IsMovedAt facts. The remaining syntax-tree diagnostic projection in OwnershipAnalyzer is accepted compatibility debt gated on final cutover rather than Migrated authority; verified MIR ownership and cleanup facts remain the sole final authority.",
			"MirOwnershipFlowFacts and MirCleanupFactSnapshot",
			MirRetirementGate.Ownership,
			"OwnershipAnalyzer",
			[
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/Ownership/State/IndexedAccessProof.cs",
				"src/Cvolo.Analysis/Passes/OwnershipPass.cs"
			],
			"Which legacy source ownership analysis still inspects source facts?",
			"OwnershipAnalyzer -> MirOwnershipFlowFacts/MirCleanupFactSnapshot -> verified MIR facts; syntax diagnostic projection remains accepted compatibility debt gated on final cutover"));
		builders.Add(MigratedRow(
			"OwnershipPass",
			"Verified graph facts diagnostic projection",
			"OwnershipPass requires the BindingOwnershipFlowFactsSource supplied by Binder and projects binding-time diagnostics through the ledgered OwnershipAnalyzer compatibility-debt projection against exact verified graph facts; the analyzer fails closed when executable facts are unavailable or mismatched, and verified MIR ownership obligations remain final.",
			"Verified MIR ownership obligations",
			MirRetirementGate.Ownership,
			"OwnershipPass",
			[
				"src/Cvolo.Analysis/Binder.cs",
				"src/Cvolo.Analysis/Ownership/State/OwnershipDomain.cs",
				"src/Cvolo.Analysis/Passes/OwnershipPass.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs"
			],
			"Can the legacy ownership pass publish executable ownership obligations?",
			"OwnershipPass -> verified MIR ownership obligations -> MirProof admission"));
		builders.Add(MigratedRow(
			"FlowAnalysisPass",
			"Verified graph facts diagnostic projection",
			"FlowAnalysisPass requires the BindingOwnershipFlowFactsSource supplied by Binder, fails closed when a supported executable body cannot resolve matching verified graph facts, and records flow diagnostics through the ledgered DefiniteAssignmentAnalyzer compatibility-debt projection against exact verified graph revisions; verified MIR flow revision facts remain final.",
			"MirOwnershipFlowFacts",
			MirRetirementGate.Flow,
			"FlowAnalysisPass",
			[
				"src/Cvolo.Analysis/Binder.cs",
				"src/Cvolo.Analysis/Passes/FlowAnalysisPass.cs",
				"src/Cvolo.Analysis/Passes/DefiniteAssignmentAnalyzer.cs"
			],
			"Can syntax flow publication establish final liveness or initialization?",
			"FlowAnalysisPass -> MirOwnershipFlowFacts -> verified flow revision"));
		builders.Add(CompatibilityDebtRow(
			"DefiniteAssignmentAnalyzer",
			"Verified graph facts diagnostic projection",
			"DefiniteAssignmentAnalyzer requires and validates verified graph facts for executable bodies, fails closed on missing or mismatched facts, and consumes GraphFacts.IsMovedAt for moved-local declaration projection. The remaining syntax-tree definite-assignment diagnostic projection is accepted compatibility debt gated on final cutover rather than Migrated authority; revision-local recovery stays isolated to tooling snapshots and verified MIR flow revision facts remain the published authority.",
			"Verified MIR flow revision facts",
			MirRetirementGate.Flow,
			"DefiniteAssignmentAnalyzer",
			[
				"src/Cvolo.Analysis/Ownership/State/OwnershipDomain.cs",
				"src/Cvolo.Analysis/Ownership/State/InitializeDomain.cs",
				"src/Cvolo.Analysis/Passes/ClosedBodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/FlowAnalysisPass.cs",
				"src/Cvolo.Analysis/Passes/DefiniteAssignmentAnalyzer.cs"
			],
			"Does definite assignment derive from a verified graph revision?",
			"DefiniteAssignmentAnalyzer -> verified MIR flow revision facts -> final proof; syntax diagnostic projection remains accepted compatibility debt gated on final cutover"));
		builders.Add(CompatibilityDebtRow(
			"SafetyPass",
			"Verified graph facts diagnostic projection",
			"SafetyPass and SafetyAnalysisServices require the BindingOwnershipFlowFactsSource supplied by Binder; FunctionSafetyAnalyzer validates resolved facts, fails closed on missing or mismatched executable facts, and threads GraphFacts into MoveAnalyzer and SafetyTraversal so moved-variable state queries read verified graph facts. The remaining syntax-tree safety diagnostic projection in FunctionSafetyAnalyzer is accepted compatibility debt gated on final cutover rather than Migrated authority; canonical verified MIR facts remain final.",
			"Canonical MIR borrow and delegate facts",
			MirRetirementGate.Ownership,
			"SafetyPass",
			[
				"src/Cvolo.Syntax/Rewriters/OptionalSyntaxRewriter.cs",
				"src/Cvolo.Analysis/Visibility/VisibilityChecker.cs",
				"src/Cvolo.Analysis/Symbols/FunctionSymbol.cs",
				"src/Cvolo.Analysis/Binder.cs",
				"src/Cvolo.Analysis/Passes/SafetyPass.cs",
				"src/Cvolo.Analysis/Passes/Safety/FunctionSafetyAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Safety/SafetyTraversal.cs",
				"src/Cvolo.Analysis/Passes/Safety/MoveAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Validation/StatementValidator.cs",
				"src/Cvolo.Analysis/Passes/Declaration/GlobalVariableRegistrar.cs"
			],
			"Which source safety pass can supply final borrow or escape facts?",
			"SafetyPass -> FunctionSafetyAnalyzer -> SafetyTraversal/MoveAnalyzer -> canonical MIR borrow, move, and delegate facts -> verified safety admission; syntax diagnostic projection in FunctionSafetyAnalyzer remains accepted compatibility debt gated on final cutover"));
	}

	private static void AddResolvedMapRows(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		foreach (var entry in HirResolvedMapLedger.Entries)
		{
			builders.Add(ResolvedMapRow(entry));
		}
	}

	private static MirRetirementLedgerEntry ResolvedMapRow(HirResolvedMapLedgerEntry entry)
	{
		var consumers = entry.Name switch
		{
			"ResolvedCalls" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Semantics/SymbolResolver.cs",
				"src/Cvolo.Analysis/BindingContext.HirResolution.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/BindingContext.ConstructorDelegation.cs",
				"src/Cvolo.Analysis/BindingContext.CallArguments.cs",
				"src/Cvolo.Analysis/BindingContext.CallableSpecializations.cs",
				"src/Cvolo.Analysis/PreparedCallableRevisions.cs",
				"src/Cvolo.Analysis/PreparedPhysicalContracts.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Validation/ConstructorValidator.cs",
				"src/Cvolo.Analysis/Passes/Safety/StructReferenceProvenanceTracker.cs",
				"src/Cvolo.Analysis/Passes/Safety/SafetyExpressionFacts.cs",
				"src/Cvolo.Analysis/Passes/BodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/ClosedBodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/Safety/ForEachSafetyValidator.cs"
			],
			"ResolvedIsLiveQueries" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ResultTryBinder.cs",
				"src/Cvolo.Analysis/Passes/Safety/CapturedIndexLoanDomain.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedCapturedIndexLoans" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/Passes/Safety/BorrowTracker.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedDynamicMoves" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedFormattingOperations" =>
			[
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/FormattingEmitter.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ResultTryBinder.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Formatting/ResolvedFormattingOperation.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedFormatterInterpolations" =>
			[
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/FormattingEmitter.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ResultTryBinder.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Formatting/ResolvedFormatterInterpolationOperation.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"
			],
			"ResolvedStringInterpolations" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Formatting/FormattingResolver.cs",
				"src/Cvolo.Analysis/Formatting/ResolvedFormatterInterpolationOperation.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"
			],
			"ResolvedFormatterReceivers" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Formatting/FormattingResolver.cs"
			],
			"ResolvedBinaryExpressions" =>
			[
				"src/Cvolo.Analysis/BindingContext.HirResolution.cs",
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Constants/ConstantOperationQueries.cs",
				"src/Cvolo.Analysis/Constants/ConstantExpressionEvaluator.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/NoAliasAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Semantics/BinaryExpressionBinder.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Safety/CapturedIndexLoanDomain.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedValueConversions" =>
			[
				"src/Cvolo.Analysis/Passes/Validation/StatementValidator.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Safety/CapturedIndexLoanDomain.cs"
			],
			"ResolvedScalarUnaryExpressions" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"
			],
			"ResolvedUserUnaryExpressions" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedEnumUnaryExpressions" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedRawUnaryExpressions" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedInlineAsm" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/InlineAsmValidator.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs"
			],
			"ResolvedReceiverFields" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs"
			],
			"ResolvedGlobalPlaces" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"
			],
			"ResolvedFieldPlaces" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Passes/Safety/CapturedIndexLoanDomain.cs"
			],
			"ResolvedUnionPlaces" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedRawUnionPlaces" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs"
			],
			"ResolvedArrayPlaces" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedSlicePlaces" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedRawPointerPlaces" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"
			],
			"ResolvedSliceLengths" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedStringCalls" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedStringViews" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedStringCharIndexes" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedTaggedInitializers" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedRawUnionInitializers" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedStructInitializers" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedOwnedInitializers" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedEnumVariants" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedEnumVariantIdentifiers" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedEnumMetadata" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedSwitchSubjects" =>
			[
				"src/Cvolo.Analysis/Passes/Validation/SwitchValidator.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs"
			],
			"ResolvedSwitchCases" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/SwitchValidator.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedVariantTests" =>
			[
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedAssignments" =>
			[
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/BindingContext.HirResolution.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedReferenceRebinds" =>
			[
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/NoAliasAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Safety/CapturedIndexLoanDomain.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs"
			],
			"ResolvedDeclarationMoves" =>
			[
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs"
			],
			"ResolvedWholeOwnerMoves" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs"
			],
			"ResolvedConditionalArrayResults" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs"
			],
			"ResolvedOwnedProjectionMoves" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs"
			],
			"ResolvedCoalesceExpressions" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Semantics/ResolvedCoalesceExpression.cs",
				"src/Cvolo.Analysis/Semantics/CoalesceExpressionBinder.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedTargetTypedOptionNone" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"
			],
			"ResolvedOptionalChains" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedLayoutConstants" =>
			[
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedNameofValues" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/IntrinsicValidator.cs"
			],
			"ResolvedTypeofConstants" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/IntrinsicValidator.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedLambdas" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/PreparedDelegateDemand.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/DefiniteAssignmentAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/ClosedBodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/Safety/LambdaBodySafetyValidator.cs"
			],
			"ResolvedDelegateCalls" =>
			[
				"src/Cvolo.Analysis/PreparedDelegateDemand.cs",
				"src/Cvolo.Analysis/BindingContext.CallArguments.cs",
				"src/Cvolo.Analysis/BindingContext.HirResolution.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Passes/BodyFlowQueries.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs"
			],
			"ResolvedDelegateTargets" =>
			[
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/PreparedDelegateDemand.cs",
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/CallEmitter.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Resolution/CallResolver.cs"
			],
			"ResolvedFunctionConversions" =>
			[
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/PreparedCallableRevisions.cs",
				"src/Cvolo.Analysis/PreparedDelegateDemand.cs",
				"src/Cvolo.Analysis/Passes/ValidationPass.cs",
				"src/Cvolo.Analysis/PreparedPhysicalContracts.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedNativeFunctionAddresses" =>
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/PreparedPhysicalContracts.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/PreparedCallableRevisions.cs",
				"src/Cvolo.Analysis/BindingContext.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/Safety/SafetyTraversal.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs"
			],
			"ResolvedDefaultPlans" =>
			[
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/BindingContext.cs"
			],
			"ResolvedForeachPlans" => new[]
			{
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs",
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/HIR/HirSyntaxCoverageManifest.cs",
				"src/Cvolo.Analysis/Passes/Validation/StatementValidator.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs"
			},
			_ => throw new InvalidOperationException("Missing consumer inventory for " + entry.Name)
		};

		return AdapterRow(
			entry.Name,
			"Retired BindingContext map replaced by frozen BoundFactStore snapshot",
			$"{entry.Name} was removed from BindingContext; binding now freezes its BoundFactStore facts and {entry.HirReplacement} plus verified MIR facts decide final semantics.",
			entry.HirReplacement + " and verified MIR facts",
			ResolvedMapGate(entry.Name),
			"BoundFactStore." + entry.Name["Resolved".Length..],
			consumers,
			$"Which source semantic operation was formerly decided by {entry.Name}?",
			$"{entry.Name} -> {entry.HirReplacement} -> verified MIR revision receipt");
	}

	private static MirRetirementGate ResolvedMapGate(string name)
	{
		if (HirResolvedMapLedger.OwnershipMapNames.Contains(name))
		{
			return MirRetirementGate.Ownership;
		}

		if (name is "ResolvedFormattingOperations"
			or "ResolvedFormatterInterpolations"
			or "ResolvedFormatterReceivers"
			or "ResolvedValueConversions"
			or "ResolvedInlineAsm"
			or "ResolvedNativeFunctionAddresses")
		{
			return MirRetirementGate.Effects;
		}

		return MirRetirementGate.Flow;
	}

	private static void AddLegacyOrchestrationRows(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(AdapterRow(
			"GetEffectiveCallArguments",
			"Legacy source call-selection adapter",
			"Effective call argument selection is compatibility-only until call selection is read exclusively from verified MIR.",
			"HirCallSelection and verified MIR call argument facts",
			MirRetirementGate.Flow,
			"BindingContext.GetEffectiveCallArguments",
			[
				"src/Cvolo.Analysis/BodyGraphBoundary.cs",
				"src/Cvolo.Analysis/BindingContext.ConstructorDelegation.cs",
				"src/Cvolo.Analysis/BindingContext.CallArguments.cs",
				"src/Cvolo.Analysis/Passes/Validation/ScalarBodyBindingQueries.cs",
				"src/Cvolo.Analysis/Passes/ClosedBodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/NoAliasAnalyzer.cs",
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/CallEmitter.cs",
				"src/Cvolo.Analysis/Passes/BodyFlowQueries.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Passes/Safety/StructReferenceProvenanceTracker.cs",
				"src/Cvolo.Analysis/Passes/Safety/SafetyTraversal.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs",
				"src/Cvolo.Analysis/Ownership/OwnershipAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/Safety/CapturedIndexLoanDomain.cs",
				"src/Cvolo.Analysis/Passes/DefiniteAssignmentAnalyzer.cs",
				"src/Cvolo.Analysis/HIR/ScalarHirBuilder.cs"
			],
			"Which effective call argument list should consumers select?",
			"GetEffectiveCallArguments -> HirCallSelection -> verified MIR call argument facts"));
		builders.Add(AdapterRow(
			"GetEffectiveConstructorArguments",
			"Legacy source constructor-delegation adapter",
			"Constructor delegation argument selection remains temporary until verified MIR call facts own it.",
			"HirCallSelection constructor delegation and verified MIR facts",
			MirRetirementGate.Flow,
			"BindingContext.GetEffectiveConstructorArguments",
			[
				"src/Cvolo/Drivers/CompilerDriver.cs",
				"src/Cvolo.Analysis/BindingContext.ConstructorDelegation.cs"
			],
			"Which constructor delegation arguments should the source compatibility route expose?",
			"GetEffectiveConstructorArguments -> HirCallSelection -> verified MIR constructor call facts"));
		builders.Add(RetiredRow(
			"MirLegacyInferenceOptIn",
			"Removed legacy source inference gate",
			"Legacy inference opt-in token was deleted from production and tests; verified lowering needs no opt-in.",
			"Verified MIR lowering with no source inference opt-in",
			MirRetirementGate.Flow,
			"MirLegacyInferenceOptIn removed from MirLowerer and BodyLowerer",
			["src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"],
			"Can legacy source inference opt-in authorize backing transfer or private release inference?",
			"MirLegacyInferenceOptIn deleted -> strict verified MIR lowering only"));
		builders.Add(RetiredRow(
			"RequireLegacySourceResolution",
			"Removed legacy source-resolution gate",
			"Legacy source-resolution gate and compatibility helpers were deleted; no production consumer can re-enter mutable source maps.",
			"Verified MIR pipeline entry without source fallback",
			MirRetirementGate.Resolution,
			"BindingContext legacy source-resolution gate removed",
			["src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"],
			"May a consumer re-enter mutable source resolution instead of using verified MIR facts?",
			"RequireLegacySourceResolution removed -> shared verified MIR pipeline contract"));
		builders.Add(AdapterRow(
			"CompilerDriver.CompileOrchestration",
			"CLI compile orchestration adapter",
			"CompilerDriver manually coordinates source preparation, binding, lowering and emission until the shared session cutover owns orchestration.",
			"Shared managed compilation session orchestration",
			MirRetirementGate.Cutover,
			"CompilerDriver.Compile",
			[
				"src/Cvolo/Drivers/CompilerDriver.cs"
			],
			"Which component owns the exact compile pipeline input and stage boundary?",
			"CompilerDriver.Compile -> CompilationSession/QuerySnapshot -> shared verification and emission"));
		builders.Add(AdapterRow(
			"PackCompilation.CompileOrchestration",
			"Package compile orchestration adapter",
			"PackCompilation repeats source orchestration and metadata publication until package cutover uses the shared session pipeline.",
			"Shared managed compilation session package orchestration",
			MirRetirementGate.Package,
			"PackCompilation.Compile",
			[
				"src/Cvolo.Packaging/PackCompilation.cs"
			],
			"Which component owns package semantic orchestration and publication?",
			"PackCompilation.Compile -> shared session -> verified package publication"));
		builders.Add(AdapterRow(
			"CompilationSession.Create",
			"Shared managed session entry adapter",
			"Session creation is the approved shared input boundary, but tooling and harness callers still route around its query contract until cutover completes.",
			"Shared CompilationSession query and snapshot contract",
			MirRetirementGate.Cutover,
			"CompilationSession.Create",
			[
				"src/Cvolo.Packaging/PackCompilation.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs",
				"src/Cvolo.Analysis/Queries/CompilationSession.cs"
			],
			"Which component owns immutable compilation inputs and semantic query lifecycle?",
			"CompilationSession.Create -> exact input snapshot -> shared semantic queries"));
		builders.Add(AdapterRow(
			"BinderAdapter",
			"Tooling binder orchestration adapter",
			"Tooling BinderAdapter still constructs and configures a binder directly instead of using the shared semantic query contract.",
			"Shared session semantic snapshot queries",
			MirRetirementGate.Tooling,
			"BinderAdapter",
			[
				"src/Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs",
				"src/Cvolo.Compiler.Tooling/Internal/BinderAdapter.cs"
			],
			"May tooling construct an independent binder state outside the shared session?",
			"BinderAdapter -> shared session semantic queries and recovery status"));
		builders.Add(AdapterRow(
			"ProjectSnapshot",
			"Tooling immutable snapshot adapter",
			"ProjectSnapshot owns snapshot inputs and query objects that move behind the shared compilation session boundary.",
			"Shared session snapshot handle over exact immutable inputs",
			MirRetirementGate.Tooling,
			"ProjectSnapshot",
			[
				"src/Cvolo.Compiler.Tooling/Workspace/ProjectSnapshot.cs",
				"src/Cvolo.Compiler.Tooling/Workspace/CvoloWorkspace.cs"
			],
			"Which component owns immutable tooling snapshot input and semantic revision identity?",
			"ProjectSnapshot -> CompilationInputDomain and shared session snapshot"));
		builders.Add(AdapterRow(
			"UsesSourceFallback",
			"Package source compatibility adapter",
			"Source fallback flags keep package loading on the legacy source route instead of released verified package facts.",
			"Released verified package artifacts and exact target contracts",
			MirRetirementGate.Package,
			"UsesSourceFallback",
			[
				"src/Cvolo.Projects/ProjectUniverse.cs",
				"src/Cvolo.Packaging/ResolvedPackageSelection.cs",
				"src/Cvolo.Packaging/PackageDependencyLoader.cs",
				"src/Cvolo.Packaging/ProjectReferenceArtifactLoader.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs"
			],
			"May package consumers read source fallback paths instead of verified artifacts?",
			"UsesSourceFallback -> verified package artifacts -> shared session"));
		builders.Add(AdapterRow(
			"LegacyPublicationMode",
			"Package publication compatibility mode",
			"Legacy publication mode remains a temporary package adapter until fresh verified publication is mandatory.",
			"Fresh verified package publication mode",
			MirRetirementGate.Package,
			"LegacyPublicationMode",
			[
				"src/Cvolo.Packaging/PackPipeline.cs",
				"src/Cvolo.Packaging/PackageApiTargetLayout.cs"
			],
			"Which package publication mode is authoritative?",
			"LegacyPublicationMode -> fresh verified package publication"));
		builders.Add(AdapterRow(
			"ResolvedPackageSelection",
			"Package selection compatibility result",
			"Resolved package selection still records source fallback and artifact selection outside a verified publication receipt.",
			"Verified package artifact selection bound to target and revision",
			MirRetirementGate.Package,
			"ResolvedPackageSelection",
			[
				"src/Cvolo.Packaging/ResolvedPackageSelection.cs",
				"src/Cvolo.Packaging/PackageDependencyLoader.cs"
			],
			"Which package artifact selection facts are authoritative for a target?",
			"ResolvedPackageSelection -> verified package artifact selection"));
		builders.Add(AdapterRow(
			"PackageTemplateSource",
			"Package template source compatibility path",
			"Package template source materialization remains an adapter until template closure is emitted from verified package inputs.",
			"Verified package template closure metadata",
			MirRetirementGate.Package,
			"PackageTemplateSource",
			[
				"src/Cvolo.Projects/ProjectUniverse.cs",
				"src/Cvolo.Packaging/ProjectReferenceArtifactLoader.cs",
				"src/Cvolo.Packaging/PackCompilation.cs",
				"src/Cvolo.Packaging/PackageTemplateSource.cs",
				"src/Cvolo.Packaging/PackageApiMetadata.cs",
				"src/Cvolo.Packaging/PackageDependencyLoader.cs"
			],
			"Where do package template declarations and metadata originate?",
			"PackageTemplateSource -> verified package template inputs"));
		builders.Add(AdapterRow(
			"PackCompilation.LegacyMetadataPublication",
			"Package metadata publication adapter",
			"Callable defaults, ABI contracts and defaultability certificates still use legacy package computation paths until verified publication replaces them.",
			"Verified package API metadata and target layout receipts",
			MirRetirementGate.Package,
			"PackCompilation.CaptureMetadata",
			[
				"src/Cvolo.Packaging/PackCompilation.cs",
				"src/Cvolo.Packaging/PackageApiMetadata.cs"
			],
			"Which package metadata computation is authoritative?",
			"PackCompilation metadata capture -> verified package API metadata"));
		builders.Add(AdapterRow(
			"ToolingInspectionConsumers",
			"Tooling inspection service consumers",
			"Tooling inspection services read binding context and lower per declaration until shared immutable publication queries own them.",
			"Shared immutable HIR/MIR publication query facts",
			MirRetirementGate.Tooling,
			"ToolingInspectionConsumers",
			[
				"src/Cvolo.Compiler.Tooling/Internal/CompletionService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/NavigationService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/SignatureHelpService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/SemanticTokenService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/MirDumpService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/HirDumpService.cs",
				"src/Cvolo.Compiler.Tooling/Internal/ToolingCaptureService.cs"
			],
			"Which facts may tooling inspection consume without driving compilation?",
			"Tooling inspection -> shared immutable query snapshot",
			relatedSymbols:
			[
				"CompletionService",
				"NavigationService",
				"SignatureHelpService",
				"SemanticTokenService",
				"MirDumpService",
				"HirDumpService",
				"ToolingCaptureService"
			]));
		builders.Add(AdapterRow(
			"SourceSyntaxRewriters",
			"Source syntax rewriter compatibility path",
			"Source syntax rewriters still transform executable AST before binding until typed HIR lowering owns those projections.",
			"Typed HIR lowering over immutable syntax with no semantic AST rewrite authority",
			MirRetirementGate.Syntax,
			"SourceSyntaxRewriters",
			[
				"src/Cvolo.Syntax/Rewriters/DeferRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/StringInterpolationRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/OptionalSyntaxRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/ForeachLoweringRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/TryCatchRewriter.cs",
				"src/Cvolo.Syntax/Rewriters/SelectedTryLowering.cs"
			],
			"Which phase owns syntax-level desugaring of executable constructs?",
			"SourceSyntaxRewriters -> typed HIR lowering -> verified MIR facts",
			relatedSymbols:
			[
				"DeferRewriter",
				"StringInterpolationRewriter",
				"OptionalSyntaxRewriter",
				"ForeachLoweringRewriter",
				"TryCatchRewriter",
				"SelectedTryLowering"
			]));
		builders.Add(RetiredRow(
			"LegacySourceAstEmission",
			"Removed legacy AST/prepared emission path",
			"AST/prepared emission overloads and the legacy source emitter files were deleted; only VerifiedModule emission remains, and lowered-source printing is a read-only selected-fact dump.",
			"Sealed VerifiedModule emission and shared pipeline inspection products",
			MirRetirementGate.Emission,
			"LegacySourceAstEmission removed; CodeGenerator exposes only VerifiedModule",
			[
				"src/Cvolo.Emitter.LLVM/CodeGenerator.cs",
				"src/Cvolo.Core/AST/CvoloSourcePrinter.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs"
			],
			"May emission or lowered printing resolve executable semantics from prepared AST instead of a sealed VerifiedModule?",
			"LegacySourceAstEmission deleted -> VerifiedModule.Emit -> verified MIR revision receipts",
			relatedSymbols:
			[
				"EmitCore",
				"PrintLowered",
				"Emit("
			]));
		builders.Add(AdapterRow(
			"ResolvedStructTypeName",
			"Legacy source type-resolution helper map",
			"ResolvedStructTypeName remains an adapter for source type spelling until HIR/MIR type facts own struct type resolution.",
			"HIR/MIR struct value type facts",
			MirRetirementGate.Flow,
			"BindingContext.ResolvedStructTypeName",
			[
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/Completion/ExpressionTypeResolver.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Core/AST/Expressions/ParenthesizedStructInitializerExpressionSyntax.cs",
				"src/Cvolo.Analysis/Passes/Validation/ExpressionValidator.cs",
				"src/Cvolo.Analysis/Passes/DefiniteAssignmentAnalyzer.cs",
				"src/Cvolo.Analysis/Passes/ClosedBodyFlowQueries.cs"
			],
			"Which struct type identity is authoritative for a parenthesized initializer?",
			"ResolvedStructTypeName -> HIR/MIR struct value type"));
		builders.Add(AdapterRow(
			"CompilationService.RequiresLegacyCompatibility",
			"Shared compilation service migration adapter",
			"Unrepresented HIR/MIR revisions may reach the source emitter only behind this explicit compatibility status; it cannot authorize a verified module or proof.",
			"VerifiedModule-only admission for every required concrete body",
			MirRetirementGate.Cutover,
			"CompilationService.RequiresLegacyCompatibility",
			[
				"src/Cvolo.Analysis/Queries/CompilationService.cs",
				"src/Cvolo/Drivers/CompilerDriver.cs",
				"src/Cvolo.Packaging/PackCompilation.cs"
			],
			"Can a source revision without complete HIR/MIR facts use the source emitter as a verified result?",
			"CompilationService.RequiresLegacyCompatibility -> explicit compatibility status -> retired at verified-only cutover"));
	}

	private static void AddEscapingEmitterRows(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(RetiredRow(
			"FindEscapingReturnOwners",
			"Removed legacy emitter escape-closure adapter",
			"Emitter-scoped return escape discovery was deleted with the legacy source emitters; verified MIR cleanup plans own returned heap-owner facts.",
			"Verified MIR cleanup plans and returned heap-owner facts",
			MirRetirementGate.Cleanup,
			"FunctionEmitter.FindEscapingReturnOwners removed",
			["src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"],
			"How are escaping return heap owners determined for a callable?",
			"FindEscapingReturnOwners deleted -> verified MIR return and cleanup escape facts",
			relatedSymbols:
			[
				"FindEscapingReturnOwners",
				"CollectReturnEscapeOwners",
				"EscapingReturnOwners",
				"EscapingHeapOwners",
				"AddEscapingRoot"
			]));
		builders.Add(RetiredRow(
			"EscapingReturnOwners",
			"Removed legacy emitter escape-closure adapter",
			"EscapingReturnOwners state and cache were deleted with the legacy function and statement emitters; verified MIR return facts own live returns.",
			"Verified MIR returned-owner and cleanup facts",
			MirRetirementGate.Cleanup,
			"FunctionCodegenContext.EscapingReturnOwners removed",
			["src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"],
			"Which values escape through return sites and must stay live?",
			"EscapingReturnOwners deleted -> verified MIR return escape and cleanup facts",
			relatedSymbols:
			[
				"EscapingReturnOwners",
				"preserveEscapingOwners",
				"CollectReturnEscapeOwners",
				"FindEscapingReturnOwners"
			]));
		builders.Add(RetiredRow(
			"EscapingHeapOwners",
			"Removed legacy emitter heap-owner adapter",
			"EscapingHeapOwners closure and cleanup decisions were deleted with the legacy emitters; verified MIR heap-owner facts own cleanup.",
			"Verified MIR heap owner and cleanup release facts",
			MirRetirementGate.Cleanup,
			"FunctionCodegenContext.EscapingHeapOwners removed",
			["src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"],
			"Which heap owner values escape and require cleanup preservation?",
			"EscapingHeapOwners deleted -> verified MIR heap owner/cleanup facts",
			relatedSymbols:
			[
				"EscapingHeapOwners",
				"preserveEscapingOwners",
				"AddEscapingRoot",
				"MatchesHeapOwner",
				"RegisterHeapOwner",
				"CollectReturnEscapeOwners"
			]));
		builders.Add(RetiredRow(
			"CarriesHeapReference",
			"Removed legacy emitter heap-reference adapter",
			"CarriesHeapReference recursive emitter scan was deleted; verified MIR heap ownership type and cleanup facts decide ownership.",
			"Verified MIR heap-owned type and cleanup requirement facts",
			MirRetirementGate.Cleanup,
			"FunctionCodegenContext.CarriesHeapReference removed",
			["src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"],
			"Does a value type carry a heap reference that needs ownership handling?",
			"CarriesHeapReference deleted -> verified MIR heap ownership type facts",
			relatedSymbols:
			[
				"CarriesHeapReference",
				"MatchesHeapOwner",
				"RegisterHeapOwner"
			]));
	}

	private static void AddRetainedMechanismRows(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(RetainedRow(
			"MirCallEffects",
			"MIR effect analysis",
			"Revision-scoped call effect evidence supplied to the final proof.",
			"Revision-scoped MIR effect facts supplier",
			MirRetirementGate.Effects,
			"MirCallEffects",
			[
				"src/Cvolo.Analysis/BindingContext.BodyAnalysis.cs",
				"src/Cvolo.Analysis/VerifiedModule.cs",
				"src/Cvolo.Analysis/PreparedCallableRevisions.cs",
				"src/Cvolo.Analysis/Passes/Validation/NoAliasAnalyzer.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirStructuralVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirSemanticVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirProof.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirCleanupActivationVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirCapturedLoanVerifier.cs",
				"src/Cvolo.Analysis/MIR/MirDump.cs",
				"src/Cvolo.Analysis/MIR/MirDropRecipes.cs",
				"src/Cvolo.Analysis/MIR/MirScalarModulePlan.cs",
				"src/Cvolo.Analysis/MIR/MirCleanupElaboration.cs",
				"src/Cvolo.Analysis/MIR/MirCallEffects.cs",
				"src/Cvolo.Analysis/Passes/Safety/BorrowTracker.cs",
				"src/Cvolo.Analysis/MIR/MirArrayStateFlow.cs",
				"src/Cvolo.Analysis/MIR/MirOwnershipFlowFacts.cs"
			],
			"Which revision-bound effect evidence is consumed by final proof?",
			"MirCallEffects -> revision-scoped MIR effect facts supplier"));
		builders.Add(RetainedRow(
			"MirDropRecipes",
			"MIR cleanup elaboration",
			"Canonical logical drop recipes consumed by cleanup elaboration.",
			"Canonical logical drop recipe engine",
			MirRetirementGate.Cleanup,
			"MirDropRecipes",
			[
				"src/Cvolo.Analysis/MIR/Verification/MirSemanticVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/MirDropRecipes.cs",
				"src/Cvolo.Analysis/MIR/MirArrayStateFlow.cs",
				"src/Cvolo.Analysis/MIR/Lowering/BodyLowerer.cs"
			],
			"Which logical drop recipe set is canonical for cleanup?",
			"MirDropRecipes -> retained cleanup elaboration mechanism"));
		builders.Add(RetainedRow(
			"MirCleanupElaboration",
			"MIR cleanup elaboration",
			"Inserted cleanup effects and receipt bound to the elaborated revision.",
			"Revision-scoped cleanup receipt",
			MirRetirementGate.Cleanup,
			"MirCleanupElaboration",
			[
				"src/Cvolo.Analysis/MIR/Verification/MirSemanticVerifier.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirProof.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/MirScalarModulePlan.cs",
				"src/Cvolo.Analysis/MIR/MirCleanupElaboration.cs",
				"src/Cvolo.Analysis/MIR/MirOwnershipFlowFacts.cs",
				"src/Cvolo.Analysis/MIR/MirReplacementTransaction.cs",
				"src/Cvolo.Analysis/MIR/Lowering/BodyLowerer.cs"
			],
			"How are cleanup effects inserted and bound to a graph revision?",
			"MirCleanupElaboration -> revision-scoped cleanup receipt"));
		builders.Add(RetainedRow(
			"MirScalarModulePlan",
			"Verified module admission",
			"Physical inventory that consumes the composed MIR proof and cleanup contract.",
			"Verified scalar module inventory",
			MirRetirementGate.Cutover,
			"MirScalarModulePlan",
			[
				"src/Cvolo.Analysis/VerifiedModuleBoundaries.cs",
				"src/Cvolo.Analysis/VerifiedModule.cs",
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/MirScalarBodyEmitter.cs",
				"src/Cvolo.Analysis/BodyGraphBoundary.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs",
				"src/Cvolo.Analysis/MIR/MirScalarModulePlan.cs"
			],
			"Which physical inventory consumes the verified module proof?",
			"MirScalarModulePlan -> verified scalar module inventory"));
		builders.Add(RetainedRow(
			"MirScalarBodyEmitter",
			"LLVM backend",
			"Physical realization only; never selects source semantics or cleanup order.",
			"Physical scalar body realization",
			MirRetirementGate.Emission,
			"MirScalarBodyEmitter",
			[
				"src/Cvolo.Emitter.LLVM/CodeGenerator.cs",
				"src/Cvolo.Emitter.LLVM/Codegen/Emitters/MirScalarBodyEmitter.cs",
				"src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs"
			],
			"How is a verified scalar MIR body physically realized?",
			"MirScalarBodyEmitter -> physical realization of verified MIR only"));
	}

	private static void AddNonCompetingSyntaxRow(ImmutableArray<MirRetirementLedgerEntry>.Builder builders)
	{
		builders.Add(new MirRetirementLedgerEntry(
			"DeclarationIndex",
			"Pure syntax navigation index",
			MirRetirementDisposition.RetainedNonCompeting,
			"Pure syntax declaration navigation indexes declaration spelling and error attribute shapes only; it makes no callable, overload, overload-ranking, Result, payload, default or semantic decision.",
			"RETAINED pure syntax navigation; semantic declarations come from HIR/MIR facts",
			MirRetirementGate.Syntax,
			MirRetirementCutoverOwner.RetainedEngine,
			false,
			Producer: "Cvolo.Syntax.DeclarationIndex",
			Consumers: ["src/Cvolo.Syntax/DeclarationIndex.cs"],
			SemanticQuestion: "Where is a declaration name spelled in syntax for navigation?",
			HirMirMapping: "DeclarationIndex -> syntax spelling index only; non-competing with HIR declaration facts",
			VerificationBoundary: "PureSyntaxIndexesAreDocumentedAsNonCompeting and tooling syntax-only checks",
			Milestone: MirRetirementMilestone.None,
			TestsAndResults: "MirPipelineRetirementTests.PureSyntaxIndexesAreDocumentedAsNonCompeting",
			RemainingCallSites: "None; retained as a non-competing pure syntax navigation index.",
			RelatedSymbols: ["DeclarationIndex"]));
	}

	private static MirRetirementLedgerEntry RetiredRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		string[]? relatedSymbols = null)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.Retired,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			MirRetirementMilestone.LegacySourceRetirement,
			relatedSymbols);
	}

	private static MirRetirementLedgerEntry NotMigratedRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		string[]? relatedSymbols = null)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.NotMigrated,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			MirRetirementMilestone.LegacySourceRetirement,
			relatedSymbols);
	}

	private static MirRetirementLedgerEntry MigratedRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		string[]? relatedSymbols = null)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.Migrated,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			MirRetirementMilestone.LegacySourceRetirement,
			relatedSymbols);
	}

	private static MirRetirementLedgerEntry CompatibilityDebtRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		string[]? relatedSymbols = null)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.AdapterTemporary,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			MirRetirementMilestone.FinalAcceptance,
			relatedSymbols);
	}

	private static MirRetirementLedgerEntry AdapterRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		string[]? relatedSymbols = null,
		MirRetirementMilestone milestone = MirRetirementMilestone.LegacySourceRetirement)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.AdapterTemporary,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			milestone,
			relatedSymbols);
	}

	private static MirRetirementLedgerEntry RetainedRow(
		string helper,
		string owner,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping)
	{
		return CreateRow(
			helper,
			owner,
			MirRetirementDisposition.RetainedMechanism,
			contract,
			replacement,
			gate,
			producer,
			consumers,
			question,
			mapping,
			MirRetirementMilestone.VerifiedBoundary,
			null);
	}

	private static MirRetirementLedgerEntry CreateRow(
		string helper,
		string owner,
		MirRetirementDisposition disposition,
		string contract,
		string replacement,
		MirRetirementGate gate,
		string producer,
		string[] consumers,
		string question,
		string mapping,
		MirRetirementMilestone milestone,
		string[]? relatedSymbols)
	{
		var deferred = RequiresDeferredCutover(disposition);
		var cutoverOwner = deferred
			? MirRetirementCutoverOwner.DeferredCompatibilityCutover
			: MirRetirementCutoverOwner.RetainedEngine;
		return new MirRetirementLedgerEntry(
			helper,
			owner,
			disposition,
			contract,
			replacement,
			gate,
			cutoverOwner,
			deferred,
			Producer: producer,
			Consumers: [.. consumers],
			SemanticQuestion: question,
			HirMirMapping: mapping,
			VerificationBoundary: DefaultVerificationBoundary,
			Milestone: milestone,
			TestsAndResults: DefaultTests,
			RemainingCallSites: deferred
				? string.Join(", ", consumers)
				: "None; retained non-competing or retained engine mechanism.",
			RelatedSymbols: relatedSymbols is { Length: > 0 }
				? [.. relatedSymbols]
				: DefaultRelatedSymbols(helper));
	}

	private static ImmutableArray<string> DefaultRelatedSymbols(string helper)
	{
		var separator = helper.IndexOf('.', StringComparison.Ordinal);
		if (separator <= 0)
		{
			return [helper];
		}

		return
		[
			helper,
			helper[..separator],
			helper[(separator + 1)..]
		];
	}

	private static bool RequiresDeferredCutover(MirRetirementDisposition disposition)
	{
		return disposition is MirRetirementDisposition.Retired
			or MirRetirementDisposition.AdapterTemporary
			or MirRetirementDisposition.NotMigrated;
	}

	/// <summary>
	/// Confirms that a named helper is recorded as retired rather than as an
	/// alternate authority.
	/// </summary>
	internal static bool IsRetired(string helper)
	{
		return Entries.Any(entry => entry.Helper == helper && entry.Disposition == MirRetirementDisposition.Retired);
	}

	/// <summary>
	/// Confirms that every ledger row has an owner, live consumers, explicit
	/// verification metadata and a replacement or retained-contract description.
	/// </summary>
	internal static bool IsComplete()
	{
		return Entries.Length > 0
			&& Entries.Select(entry => entry.Helper).Distinct(StringComparer.Ordinal).Count() == Entries.Length
			&& Entries.All(entry => !string.IsNullOrWhiteSpace(entry.Helper)
				&& !string.IsNullOrWhiteSpace(entry.Owner)
				&& !string.IsNullOrWhiteSpace(entry.Contract)
				&& !string.IsNullOrWhiteSpace(entry.Replacement)
				&& !string.IsNullOrWhiteSpace(entry.Producer)
				&& !string.IsNullOrWhiteSpace(entry.SemanticQuestion)
				&& !string.IsNullOrWhiteSpace(entry.HirMirMapping)
				&& !string.IsNullOrWhiteSpace(entry.VerificationBoundary)
				&& !string.IsNullOrWhiteSpace(entry.TestsAndResults)
				&& !string.IsNullOrWhiteSpace(entry.RemainingCallSites)
				&& !entry.Consumers.IsDefaultOrEmpty
				&& entry.Consumers.All(consumer => !string.IsNullOrWhiteSpace(consumer))
				&& !entry.RelatedSymbols.IsDefaultOrEmpty
				&& entry.RelatedSymbols.All(symbol => !string.IsNullOrWhiteSpace(symbol))
				&& Enum.IsDefined(entry.Disposition)
				&& Enum.IsDefined(entry.Gate)
				&& Enum.IsDefined(entry.CutoverOwner)
				&& Enum.IsDefined(entry.Milestone)
				&& (RequiresDeferredCutover(entry.Disposition)
					? entry.ReplacementRequired
						&& entry.CutoverOwner == MirRetirementCutoverOwner.DeferredCompatibilityCutover
						&& entry.Milestone != MirRetirementMilestone.None
					: !entry.ReplacementRequired
						&& entry.CutoverOwner == MirRetirementCutoverOwner.RetainedEngine));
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

/// <summary>
/// Materializes the post-binding presentation syntax from already selected
/// typed plans while preserving the source identities used by cleanup plans.
/// </summary>
internal static class ExecutableSyntaxProjection
{
	/// <summary>
	/// Rebuilds executable declaration containers, lowers selected try
	/// presentation, indexed foreach loops and lexical defer splices.
	/// </summary>
	internal static List<CompilationUnitSyntax> Lower(
		IReadOnlyList<CompilationUnitSyntax> units,
		BindingContext context,
		ISet<CompilationUnitSyntax>? trackedUnits)
	{
		var lowered = new List<CompilationUnitSyntax>(units.Count);
		foreach (var unit in units)
		{
			if (context.ExternalPackageUnits.Contains(unit))
			{
				lowered.Add(unit);
				continue;
			}

			var presentation = new ForeachLoweringRewriter(
				registerSynthesizedBinary: binary => context.RegisterSynthesizedBinary(binary),
				getExecutableTry: context.GetExecutableTry,
				getExecutableCatchStatements: context.GetExecutableCatchStatements,
				transferCallableBinding: context.TransferLoweredCallableBinding,
				transferConstructorBinding: context.TransferLoweredConstructorBinding,
				recordExecutionDeclaration: context.RecordExecutionDeclaration);
			var intermediate = (CompilationUnitSyntax)presentation.Rewrite(unit);
			var expanded = intermediate;
			if (HasSourceDefer(intermediate))
			{
				var before = EnumerateCallables(intermediate);
				var file = context.FileContexts.GetValueOrDefault(unit) ?? context.FileContexts.GetValueOrDefault(intermediate);
				expanded = (CompilationUnitSyntax)new DeferRewriter(context.Diagnostics, file!).Rewrite(intermediate);
				var after = EnumerateCallables(expanded);
				if (before.Count == after.Count)
				{
					for (var index = 0; index < before.Count; index++)
					{
						TransferCallable(context, before[index], after[index]);
					}
				}
			}

			if (context.FileContexts.TryGetValue(unit, out var contextFile))
			{
				context.FileContexts[expanded] = contextFile;
			}

			if (trackedUnits?.Remove(unit) == true)
			{
				trackedUnits.Add(expanded);
			}

			if (context.PackageTemplateUnits.Remove(unit))
			{
				context.PackageTemplateUnits.Add(expanded);
			}

			lowered.Add(expanded);
		}

		return lowered;
	}

	private static void TransferCallable(BindingContext context, SyntaxNode before, SyntaxNode after)
	{
		if (before.GetType() != after.GetType())
		{
			return;
		}

		switch (before)
		{
			case FunctionDeclarationSyntax original when after is FunctionDeclarationSyntax lowered:
				context.TransferLoweredCallableBinding(original, lowered);
				context.RecordExecutionDeclaration(original, lowered);
				break;
			case ConstructorDeclarationSyntax original when after is ConstructorDeclarationSyntax lowered:
				context.TransferLoweredConstructorBinding(original, lowered);
				context.RecordExecutionDeclaration(original, lowered);
				break;
			default:
				context.RecordExecutionDeclaration(before, after);
				break;
		}
	}

	private static List<SyntaxNode> EnumerateCallables(CompilationUnitSyntax unit)
	{
		var result = new List<SyntaxNode>();
		AddMembers(unit.Members);
		if (unit.NamespaceDeclaration is { } ns)
		{
			AddMembers(ns.Members);
		}

		return result;

		void AddMembers(IEnumerable<SyntaxNode> members)
		{
			foreach (var member in members)
			{
				switch (member)
				{
					case FunctionDeclarationSyntax function:
						result.Add(function);
						break;
					case ConstructorDeclarationSyntax constructor:
						result.Add(constructor);
						break;
					case DestructorDeclarationSyntax destructor:
						result.Add(destructor);
						break;
					case OperatorDeclarationSyntax operation:
						result.Add(operation);
						break;
					case ExtensionDeclarationSyntax extension:
						result.AddRange(extension.Methods);
						result.AddRange(extension.Constructors);
						result.AddRange(extension.Destructors);
						result.AddRange(extension.Operators);
						break;
				}
			}
		}
	}

	private static bool HasSourceDefer(SyntaxNode node)
	{
		if (node is DeferStatementSyntax)
		{
			return true;
		}

		foreach (var child in node.GetChildren())
		{
			if (HasSourceDefer(child))
			{
				return true;
			}
		}

		return false;
	}
}
