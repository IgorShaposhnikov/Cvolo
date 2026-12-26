using System.Collections.Immutable;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Layout;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Domain of one late-bound fact produced by the canonical MIR analyses.
/// </summary>
internal enum MirFactDomain
{
	PlaceStorage,
	Availability,
	Ownership,
	Borrow,
	EffectObligation,
	CleanupPlan,
	Reachability,
	Termination,
	EffectSummary,
	TargetAbi
}

/// <summary>
/// One fact record keyed by exact graph revision, body instance, semantic
/// policy revision and dependency identity. Values are observations from a
/// domain analysis, not calls back into a verifier.
/// </summary>
internal sealed record MirAnalysisFactRecord(
	string FactId,
	MirFactDomain Domain,
	MirGraphRevision Revision,
	MirBodyInstanceId Instance,
	string PolicyRevision,
	string Dependency,
	string Value,
	string FactDigest)
{
	internal bool IsFor(MirBody body, string policyRevision)
	{
		return ReferenceEquals(Revision, body.Revision) && Equals(Instance, body.BodyInstanceId)
			&& string.Equals(PolicyRevision, policyRevision, StringComparison.Ordinal)
			&& EffectTrustEvidence.IsDigest(FactDigest);
	}
}

/// <summary>
/// Complete late-bound fact closure for one final graph revision. It includes
/// the exact canonical cleanup plan, all active owner/allocation obligations,
/// reachability/termination partitions and the effect summary subject.
/// </summary>
internal sealed record MirFinalFactClosure(
	MirGraphRevision Revision,
	MirBodyInstanceId Instance,
	string PolicyRevision,
	string EffectSubject,
	string TargetTriple,
	int PointerBytes,
	ImmutableDictionary<string, string> DependencyVersions,
	ImmutableArray<MirAnalysisFactRecord> Facts,
	ImmutableArray<string> FeasibleOutcomes,
	ImmutableDictionary<OwnerObligationId, OwnerRequiredDisposition> ObligationDispositions,
	MirCleanupFactSnapshot CleanupFacts,
	string ClosureDigest)
{
	/// <summary>
	/// Exact allocation/provider/adapter/runtime-input binding captured with
	/// this closure. It is part of the closure digest and must match the
	/// graph and target on every reuse.
	/// </summary>
	internal MirAllocationProofBinding? AllocationBinding { get; init; }

	internal bool MatchesRevision(MirBody graph, TargetContext target)
	{
		return ReferenceEquals(Revision, graph.Revision) && Equals(Instance, graph.BodyInstanceId)
			&& string.Equals(EffectSubject, graph.Signature.Callable.ToDebugString(), StringComparison.Ordinal)
			&& string.Equals(TargetTriple, target.Triple, StringComparison.Ordinal)
			&& PointerBytes == target.PointerBytes
			&& graph.NativeIntegerBits == PointerBytes * 8
			&& AllocationBinding is { } allocationBinding && allocationBinding.Matches(graph, target)
			&& FeasibleOutcomes.Length > 0
			&& FeasibleOutcomes.All(IsKnownOutcome)
			&& DeterministicDigest(this) == ClosureDigest;
	}

	private static bool IsKnownOutcome(string outcome)
	{
		return outcome is "NormalReturn" or "ResultVariant" or "ApprovedFailure" or "NonReturn";
	}

	public bool Equals(MirFinalFactClosure? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		if (other is null || !ReferenceEquals(Revision, other.Revision) || Instance != other.Instance
			|| !string.Equals(PolicyRevision, other.PolicyRevision, StringComparison.Ordinal)
			|| !string.Equals(EffectSubject, other.EffectSubject, StringComparison.Ordinal)
			|| !string.Equals(TargetTriple, other.TargetTriple, StringComparison.Ordinal)
			|| PointerBytes != other.PointerBytes
			|| !Equals(AllocationBinding, other.AllocationBinding)
			|| !string.Equals(ClosureDigest, other.ClosureDigest, StringComparison.Ordinal)
			|| FeasibleOutcomes.Length != other.FeasibleOutcomes.Length
			|| !FeasibleOutcomes.SequenceEqual(other.FeasibleOutcomes)
			|| Facts.Length != other.Facts.Length || !Facts.SequenceEqual(other.Facts)
			|| DependencyVersions.Count != other.DependencyVersions.Count
			|| DependencyVersions.Any(pair => !other.DependencyVersions.TryGetValue(pair.Key, out var value)
				|| !string.Equals(pair.Value, value, StringComparison.Ordinal))
			|| ObligationDispositions.Count != other.ObligationDispositions.Count
			|| ObligationDispositions.Any(pair => !other.ObligationDispositions.TryGetValue(pair.Key, out var value)
				|| value != pair.Value))
		{
			return false;
		}

		return ReferenceEquals(CleanupFacts.Revision, other.CleanupFacts.Revision)
			&& Equals(CleanupFacts.Instance, other.CleanupFacts.Instance)
			&& string.Equals(CleanupFacts.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture),
				other.CleanupFacts.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
	}

	public override int GetHashCode()
	{
		return HashCode.Combine(Revision.Identity, Instance, PolicyRevision, EffectSubject, TargetTriple, PointerBytes,
			ClosureDigest, Facts.Length);
	}

	internal static bool TryPreserve(MirProof proof, MirBody graph, TargetContext target, MirCallEffects? effects,
		bool explicitValidation)
	{
		if (!explicitValidation || proof is null || graph.CleanupFacts is null)
			return false;

		return proof.MatchesGraph(graph, target, effects)
			&& MirFinalFactProducer.Capture(graph, target, effects) is { } closure
			&& proof.EffectRevision.FinalFacts is { } bound && closure.Equals(bound);
	}

	internal static string DeterministicDigest(MirFinalFactClosure closure)
	{
		var text = new System.Text.StringBuilder();
		VerifiedPublicationBoundary.AppendField(text, "revision", closure.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture));
		VerifiedPublicationBoundary.AppendField(text, "instance", closure.Instance.ToString());
		VerifiedPublicationBoundary.AppendField(text, "policy", closure.PolicyRevision);
		VerifiedPublicationBoundary.AppendField(text, "subject", closure.EffectSubject);
		VerifiedPublicationBoundary.AppendField(text, "target", closure.TargetTriple);
		VerifiedPublicationBoundary.AppendField(text, "pointer", closure.PointerBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
		foreach (var pair in closure.DependencyVersions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
			VerifiedPublicationBoundary.AppendField(text, "dependency:" + pair.Key, pair.Value);
		foreach (var fact in closure.Facts.OrderBy(fact => fact.FactId, StringComparer.Ordinal))
		{
			VerifiedPublicationBoundary.AppendField(text, "fact:" + fact.FactId, fact.Domain + "|" + fact.Dependency + "|" + fact.Value + "|" + fact.FactDigest);
		}

		foreach (var pair in closure.ObligationDispositions.OrderBy(pair => pair.Key.Value, StringComparer.Ordinal))
			VerifiedPublicationBoundary.AppendField(text, "obligation:" + pair.Key.Value, pair.Value.ToString());
		if (closure.AllocationBinding is { } binding)
		{
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.graph", binding.GraphRevision);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.instance", binding.BodyInstance);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.target", binding.TargetTriple);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.pointer", binding.PointerBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.plans", binding.AllocationPlanRevision);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.panics", binding.PanicPlanRevision);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.receipt", binding.CleanupReceiptRevision);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.receipt-instance", binding.CleanupReceiptInstance);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.adapters", binding.AdapterPlanRevision);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.runtime", binding.RuntimeInputRevision);
			VerifiedPublicationBoundary.AppendField(text, "allocation-binding.digest", binding.Digest);
		}

		return VerifiedPublicationBoundary.Hash(text.ToString());
	}
}

/// <summary>
/// Produces final fact closure from the actual domain observations in the
/// elaborated graph. It consumes cleanup, ownership, borrow, reachability,
/// termination and effect projection outputs; it does not accept booleans or
/// verifier success flags as facts.
/// </summary>
internal static class MirFinalFactProducer
{
	internal const string FinalPolicyRevision = "mir.final-facts.v1";

	internal static MirFinalFactClosure? Capture(MirBody graph, TargetContext target, MirCallEffects? effects,
		IMirOwnershipFlowFacts? flow = null, CancellationToken cancellationToken = default)
	{
		if (target is null || graph.GraphState != MirGraphState.Verified || graph.BodyInstanceId is not { } instance
			|| graph.CleanupReceipt is not { } cleanup || !ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			|| !Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId)
			|| graph.NativeIntegerBits != target.PointerBytes * 8)
			return null;

		var facts = graph.CleanupFacts;
		if (facts is null || !facts.Matches(graph))
		{
			facts = MirCleanupPlanner.Build(graph, flow, effects);
			if (!MirCleanupPlanner.Validate(graph, facts, out _))
				return null;
		}
		else if (!MirCleanupPlanner.Validate(graph, facts, out _))
		{
			return null;
		}

		flow ??= MirOwnershipFlowFacts.Capture(graph, effects, cancellationToken);
		if (flow is not MirOwnershipFlowFacts concreteFlow || !concreteFlow.Matches(graph, MirOwnershipFlowFacts.SemanticPolicyRevision)
			|| !Equals(flow.Instance, instance) || !ReferenceEquals(flow.Revision, graph.Revision))
			return null;

		if (MirAllocationProofBinding.Capture(graph, target) is not { } allocationBinding)
			return null;

		var dependencyBuilder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
		foreach (var pair in concreteFlow.DependencyVersions)
			dependencyBuilder[pair.Key] = pair.Value;

		dependencyBuilder["mir.graph"] = graph.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture);
		dependencyBuilder["mir.cleanup"] = cleanup.ElaboratedRevision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture);
		dependencyBuilder["mir.policy"] = FinalPolicyRevision;
		dependencyBuilder["mir.allocation.plans"] = allocationBinding.AllocationPlanRevision;
		dependencyBuilder["mir.panic.plans"] = allocationBinding.PanicPlanRevision;
		dependencyBuilder["mir.adapters"] = allocationBinding.AdapterPlanRevision;
		dependencyBuilder["mir.runtime.inputs"] = allocationBinding.RuntimeInputRevision;
		dependencyBuilder["mir.cleanup.receipt"] = allocationBinding.CleanupReceiptRevision;
		var dependencies = dependencyBuilder.ToImmutable();

		var records = new List<MirAnalysisFactRecord>();
		Add(records, graph, MirFactDomain.EffectObligation, "allocation-plan-revision", allocationBinding.AllocationPlanRevision);
		Add(records, graph, MirFactDomain.EffectObligation, "panic-plan-revision", allocationBinding.PanicPlanRevision);
		Add(records, graph, MirFactDomain.EffectObligation, "adapter-plan-revision", allocationBinding.AdapterPlanRevision);
		Add(records, graph, MirFactDomain.TargetAbi, "runtime-input-revision", allocationBinding.RuntimeInputRevision);
		Add(records, graph, MirFactDomain.CleanupPlan, "cleanup-receipt-revision", allocationBinding.CleanupReceiptRevision);
		for (var index = 0; index < graph.AllocationPlans.Length; index++)
		{
			var plan = graph.AllocationPlans[index];
			if (plan is null)
				continue;

			Add(records, graph, MirFactDomain.EffectObligation, "allocation-plan:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
				MirAllocationContract.PlanIdentity(plan) + "|" + plan.Mode);
		}

		for (var index = 0; index < graph.PanicPlans.Length; index++)
		{
			var panic = graph.PanicPlans[index];
			if (panic is null)
				continue;

			Add(records, graph, MirFactDomain.EffectObligation, "panic-plan:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
				panic.HandlerIdentity);
		}
		var dispositions = ImmutableDictionary.CreateBuilder<OwnerObligationId, OwnerRequiredDisposition>();
		foreach (var local in graph.Locals)
		{
			var storage = local.IsHeapAllocated ? "storage:heap" : local.IsParameter ? "storage:parameter" : "storage:local";
			var availability = flow.IsMoved(local.Id) ? "availability:moved" : "availability:live-or-uninitialized";
			var owner = facts.Owners.TryGetValue(OwnerObligationId.ForLocal(local.Id), out var obligation)
				? obligation.Disposition.ToString() : OwnerRequiredDisposition.NoAction.ToString();
			Add(records, graph, MirFactDomain.PlaceStorage, $"place:{local.Id.Ordinal}", storage);
			Add(records, graph, MirFactDomain.Availability, $"availability:{local.Id.Ordinal}", availability);
			Add(records, graph, MirFactDomain.Ownership, $"owner:{local.Id.Ordinal}", owner);
			if (obligation is not null && !dispositions.ContainsKey(obligation.Id))
				dispositions[obligation.Id] = obligation.Disposition;
		}

		foreach (var pair in facts.Owners)
			dispositions[pair.Key] = pair.Value.Disposition;

		foreach (var pair in facts.Allocations)
		{
			Add(records, graph, MirFactDomain.Ownership, "allocation:" + pair.Key.Value,
				$"{pair.Value.Provider}:{pair.Value.AllocatorIdentity}:{pair.Value.ByteLength}");
			Add(records, graph, MirFactDomain.EffectObligation, "allocation-obligation:" + pair.Key.Value,
				pair.Value.RequiresProviderCall ? "release-through-provider" : "no-provider-release");
		}

		foreach (var pair in facts.Plans)
		{
			var site = pair.Key;
			var key = $"{site.Source.Ordinal}:{site.Source.Ordinal}:{(site.Target is { } targetBlock ? targetBlock.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture) : "return")}";
			var planText = string.Join(",", pair.Value.OrderedActions.Select(action =>
				$"{action.ActionId}={action.Kind}:{action.Owner.Value}:{action.Reason}"));
			Add(records, graph, MirFactDomain.CleanupPlan, "plan:" + key, planText);
		}

		var controlFlow = MirControlFlow.Create(graph);
		foreach (var block in graph.Blocks)
		{
			var reachable = controlFlow?.IsReachable(block.Id) == true;
			Add(records, graph, MirFactDomain.Reachability, "block:" + block.Id.Ordinal, reachable ? "reachable" : "unreachable");
			var termination = block.Terminator switch
			{
				MirReturn => "NormalReturn",
				MirResultBranch => "NormalReturn+ResultVariant+ApprovedFailure",
				MirTrap => "NonReturn",
				MirGoto jump when jump.SourceError is not null => "ApprovedFailure",
				_ => "NormalReturn"
			};
			Add(records, graph, MirFactDomain.Termination, "terminator:" + block.Id.Ordinal, termination);
		}

		var outcomes = FeasibleOutcomes(graph);
		var borrowCount = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirBorrow>().Count();
		Add(records, graph, MirFactDomain.Borrow, "borrows", borrowCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
		Add(records, graph, MirFactDomain.TargetAbi, "target", $"{target.Triple}|{target.PointerBytes}");
		Add(records, graph, MirFactDomain.EffectSummary, "subject", graph.Signature.Callable.ToDebugString());
		foreach (var outcome in outcomes)
			Add(records, graph, MirFactDomain.EffectSummary, "outcome:" + outcome.ToString(), "covered");

		var orderedFacts = records.OrderBy(record => record.FactId, StringComparer.Ordinal).ToImmutableArray();
		var closure = new MirFinalFactClosure(graph.Revision, instance, FinalPolicyRevision, graph.Signature.Callable.ToDebugString(),
			target.Triple, target.PointerBytes, dependencies, orderedFacts, outcomes, dispositions.ToImmutable(), facts, string.Empty)
		{
			AllocationBinding = allocationBinding
		};
		return closure with { ClosureDigest = MirFinalFactClosure.DeterministicDigest(closure) };
	}

	/// <summary>
	/// Derives the stable feasible outcome summary from verified terminator
	/// shapes without consulting runtime state or source syntax.
	/// </summary>
	internal static ImmutableArray<string> FeasibleOutcomes(MirBody graph)
	{
		return graph.Blocks.SelectMany(block => Outcomes(graph, block)).Distinct(StringComparer.Ordinal).ToImmutableArray();
	}

	private static bool TerminatesInvoke(MirBody graph, MirInvoke invoke)
	{
		return invoke.Type.Equals(Symbols.Base.TypeSymbol.Void.Identity);
	}

	private static IEnumerable<string> Outcomes(MirBody graph, MirBlock block)
	{
		switch (block.Terminator)
		{
			case MirResultBranch:
				yield return "NormalReturn";
				yield return "ResultVariant";
				yield return "ApprovedFailure";
				break;

			case MirTrap:
				yield return "NonReturn";
				break;

			default:
				yield return "NormalReturn";
				break;
		}
	}

	private static void Add(List<MirAnalysisFactRecord> records, MirBody graph, MirFactDomain domain, string key, string value)
	{
		var digest = VerifiedPublicationBoundary.Hash(graph.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture)
			+ "|" + graph.BodyInstanceId + "|" + FinalPolicyRevision + "|" + domain + "|" + key + "|" + value);
		records.Add(new MirAnalysisFactRecord($"{domain}:{key}", domain, graph.Revision, graph.BodyInstanceId,
			FinalPolicyRevision, $"dependency:{domain}:{key}", value, digest));
	}
}
