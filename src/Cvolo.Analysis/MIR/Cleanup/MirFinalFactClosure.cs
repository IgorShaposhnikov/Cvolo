using System.Collections.Immutable;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Layout;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Domain of one late-bound fact produced by the canonical MIR analyses.
/// </summary>
internal enum MirFactDomain
{
	/// <summary>
	/// Storage classification facts for a local place.
	/// </summary>
	PlaceStorage,

	/// <summary>
	/// Move and availability facts for a local place.
	/// </summary>
	Availability,

	/// <summary>
	/// Owner and allocation obligation facts for a graph revision.
	/// </summary>
	Ownership,

	/// <summary>
	/// Borrow count and borrowing facts for the graph.
	/// </summary>
	Borrow,

	/// <summary>
	/// Effect obligation facts derived from allocation and error plan revisions.
	/// </summary>
	EffectObligation,

	/// <summary>
	/// Cleanup plan facts for one exit or replacement site.
	/// </summary>
	CleanupPlan,

	/// <summary>
	/// Reachability classification facts for a graph block.
	/// </summary>
	Reachability,

	/// <summary>
	/// Terminator outcome facts for a graph block.
	/// </summary>
	Termination,

	/// <summary>
	/// Effect summary subject and feasible outcome facts.
	/// </summary>
	EffectSummary,

	/// <summary>
	/// Target ABI, runtime input and pointer-width facts for the graph.
	/// </summary>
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
	/// <summary>
	/// Checks whether this fact belongs to the exact graph revision, body instance and policy revision.
	/// </summary>
	internal bool IsFor(MirBody body, string policyRevision)
	{
		if (!ReferenceEquals(Revision, body.Revision))
			return false;

		if (!Equals(Instance, body.BodyInstanceId))
			return false;

		if (!string.Equals(PolicyRevision, policyRevision, StringComparison.Ordinal))
			return false;

		return EffectTrustEvidence.IsDigest(FactDigest);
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

	/// <summary>
	/// Checks whether this closure was captured for the exact graph revision and target configuration.
	/// </summary>
	internal bool MatchesRevision(MirBody graph, TargetContext target)
	{
		if (!ReferenceEquals(Revision, graph.Revision))
			return false;

		if (!Equals(Instance, graph.BodyInstanceId))
			return false;

		if (!string.Equals(EffectSubject, graph.Signature.Callable.ToDebugString(), StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(TargetTriple, target.Triple, StringComparison.Ordinal))
			return false;

		if (PointerBytes != target.PointerBytes)
			return false;

		if (graph.NativeIntegerBits != PointerBytes * 8)
			return false;

		if (AllocationBinding is not { } allocationBinding)
			return false;

		if (!allocationBinding.Matches(graph, target))
			return false;

		if (FeasibleOutcomes.Length == 0)
			return false;

		if (!FeasibleOutcomes.All(IsKnownOutcome))
			return false;

		return DeterministicDigest(this) == ClosureDigest;
	}

	/// <summary>
	/// Checks whether a feasible outcome name is one of the documented closure outcomes.
	/// </summary>
	private static bool IsKnownOutcome(string outcome)
	{
		return outcome is "NormalReturn" or "ResultVariant" or "ApprovedFailure" or "NonReturn";
	}

	/// <summary>
	/// Compares all closure fields, dependency versions, facts and cleanup revisions for exact equality.
	/// </summary>
	public bool Equals(MirFinalFactClosure? other)
	{
		if (ReferenceEquals(this, other))
			return true;

		if (other is null)
			return false;

		if (!ReferenceEquals(Revision, other.Revision))
			return false;

		if (Instance != other.Instance)
			return false;

		if (!string.Equals(PolicyRevision, other.PolicyRevision, StringComparison.Ordinal))
			return false;

		if (!string.Equals(EffectSubject, other.EffectSubject, StringComparison.Ordinal))
			return false;

		if (!string.Equals(TargetTriple, other.TargetTriple, StringComparison.Ordinal))
			return false;

		if (PointerBytes != other.PointerBytes)
			return false;

		if (!Equals(AllocationBinding, other.AllocationBinding))
			return false;

		if (!string.Equals(ClosureDigest, other.ClosureDigest, StringComparison.Ordinal))
			return false;

		if (FeasibleOutcomes.Length != other.FeasibleOutcomes.Length)
			return false;

		if (!FeasibleOutcomes.SequenceEqual(other.FeasibleOutcomes))
			return false;

		if (Facts.Length != other.Facts.Length)
			return false;

		if (!Facts.SequenceEqual(other.Facts))
			return false;

		if (DependencyVersions.Count != other.DependencyVersions.Count)
			return false;

		if (!HasMatchingDependencyVersions(other))
			return false;

		if (ObligationDispositions.Count != other.ObligationDispositions.Count)
			return false;

		if (!HasMatchingObligationDispositions(other))
			return false;

		if (!ReferenceEquals(CleanupFacts.Revision, other.CleanupFacts.Revision))
			return false;

		if (!Equals(CleanupFacts.Instance, other.CleanupFacts.Instance))
			return false;

		return string.Equals(
			CleanupFacts.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture),
			other.CleanupFacts.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture),
			StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks that every dependency version has the same value in the other closure.
	/// </summary>
	private bool HasMatchingDependencyVersions(MirFinalFactClosure other)
	{
		foreach (var pair in DependencyVersions)
		{
			if (!other.DependencyVersions.TryGetValue(pair.Key, out var existingValue))
				return false;

			if (!string.Equals(pair.Value, existingValue, StringComparison.Ordinal))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks that every obligation disposition has the same value in the other closure.
	/// </summary>
	private bool HasMatchingObligationDispositions(MirFinalFactClosure other)
	{
		foreach (var pair in ObligationDispositions)
		{
			if (!other.ObligationDispositions.TryGetValue(pair.Key, out var existingValue))
				return false;

			if (existingValue != pair.Value)
				return false;
		}

		return true;
	}

	/// <summary>
	/// Computes a hash code from the stable closure identity and digest fields.
	/// </summary>
	public override int GetHashCode()
	{
		return HashCode.Combine(
			Revision.Identity,
			Instance,
			PolicyRevision,
			EffectSubject,
			TargetTriple,
			PointerBytes,
			ClosureDigest,
			Facts.Length);
	}

	/// <summary>
	/// Checks whether an existing proof still matches the graph and captures the same final closure.
	/// </summary>
	internal static bool TryPreserve(MirProof proof, MirBody graph, TargetContext target, MirCallEffects? effects,
		bool explicitValidation)
	{
		if (!explicitValidation || proof is null || graph.CleanupFacts is null)
			return false;

		if (!proof.MatchesGraph(graph, target, effects))
			return false;

		if (MirFinalFactProducer.Capture(graph, target, effects) is not { } closure)
			return false;

		if (proof.EffectRevision.FinalFacts is not { } bound)
			return false;

		return closure.Equals(bound);
	}

	/// <summary>
	/// Computes the canonical digest over closure identity, facts, dispositions and allocation binding.
	/// </summary>
	internal static string DeterministicDigest(MirFinalFactClosure closure)
	{
		var digestText = new System.Text.StringBuilder();
		VerifiedPublicationBoundary.AppendField(digestText, "revision", closure.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture));
		VerifiedPublicationBoundary.AppendField(digestText, "instance", closure.Instance.ToString());
		VerifiedPublicationBoundary.AppendField(digestText, "policy", closure.PolicyRevision);
		VerifiedPublicationBoundary.AppendField(digestText, "subject", closure.EffectSubject);
		VerifiedPublicationBoundary.AppendField(digestText, "target", closure.TargetTriple);
		VerifiedPublicationBoundary.AppendField(digestText, "pointer", closure.PointerBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));

		foreach (var pair in closure.DependencyVersions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
		{
			VerifiedPublicationBoundary.AppendField(digestText, "dependency:" + pair.Key, pair.Value);
		}

		foreach (var fact in closure.Facts.OrderBy(fact => fact.FactId, StringComparer.Ordinal))
		{
			VerifiedPublicationBoundary.AppendField(digestText, "fact:" + fact.FactId, fact.Domain + "|" + fact.Dependency + "|" + fact.Value + "|" + fact.FactDigest);
		}

		foreach (var pair in closure.ObligationDispositions.OrderBy(pair => pair.Key.Value, StringComparer.Ordinal))
		{
			VerifiedPublicationBoundary.AppendField(digestText, "obligation:" + pair.Key.Value, pair.Value.ToString());
		}

		if (closure.AllocationBinding is { } binding)
		{
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.graph", binding.GraphRevision);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.instance", binding.BodyInstance);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.target", binding.TargetTriple);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.pointer", binding.PointerBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.plans", binding.AllocationPlanRevision);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.panics", binding.PanicPlanRevision);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.receipt", binding.CleanupReceiptRevision);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.receipt-instance", binding.CleanupReceiptInstance);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.adapters", binding.AdapterPlanRevision);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.runtime", binding.RuntimeInputRevision);
			VerifiedPublicationBoundary.AppendField(digestText, "allocation-binding.digest", binding.Digest);
		}

		return VerifiedPublicationBoundary.Hash(digestText.ToString());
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

	/// <summary>
	/// Captures the final fact closure from verified graph observations, cleanup plans and ownership flow facts.
	/// </summary>
	internal static MirFinalFactClosure? Capture(MirBody graph, TargetContext target, MirCallEffects? effects,
		IMirOwnershipFlowFacts? flow = null, CancellationToken cancellationToken = default)
	{
		if (target is null)
			return null;

		if (graph.GraphState != MirGraphState.Verified)
			return null;

		if (graph.BodyInstanceId is not { } instance)
			return null;

		if (graph.CleanupReceipt is not { } cleanup)
			return null;

		if (!ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision))
			return null;

		if (!Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId))
			return null;

		if (graph.NativeIntegerBits != target.PointerBytes * 8)
			return null;

		var facts = graph.CleanupFacts;
		if (facts is null || !facts.Matches(graph))
		{
			facts = MirCleanupPlanner.Build(graph, flow, effects);
		}

		if (!MirCleanupPlanner.Validate(graph, facts, out _))
			return null;

		flow ??= MirOwnershipFlowFacts.Capture(graph, effects, cancellationToken);

		if (flow is not MirOwnershipFlowFacts concreteFlow)
			return null;

		if (!concreteFlow.Matches(graph, MirOwnershipFlowFacts.SemanticPolicyRevision))
			return null;

		if (!Equals(flow.Instance, instance))
			return null;

		if (!ReferenceEquals(flow.Revision, graph.Revision))
			return null;

		if (MirAllocationProofBinding.Capture(graph, target) is not { } allocationBinding)
			return null;

		var dependencyBuilder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

		foreach (var pair in concreteFlow.DependencyVersions)
		{
			dependencyBuilder[pair.Key] = pair.Value;
		}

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
			string ownerDisposition;

			if (facts.Owners.TryGetValue(OwnerObligationId.ForLocal(local.Id), out var obligation))
			{
				ownerDisposition = obligation.Disposition.ToString();
			}
			else
			{
				ownerDisposition = OwnerRequiredDisposition.NoAction.ToString();
			}

			Add(records, graph, MirFactDomain.PlaceStorage, $"place:{local.Id.Ordinal}", storage);
			Add(records, graph, MirFactDomain.Availability, $"availability:{local.Id.Ordinal}", availability);
			Add(records, graph, MirFactDomain.Ownership, $"owner:{local.Id.Ordinal}", ownerDisposition);

			if (obligation is not null && !dispositions.ContainsKey(obligation.Id))
			{
				dispositions[obligation.Id] = obligation.Disposition;
			}
		}

		foreach (var pair in facts.Owners)
		{
			dispositions[pair.Key] = pair.Value.Disposition;
		}

		foreach (var pair in facts.Allocations)
		{
			Add(
				records,
				graph,
				MirFactDomain.Ownership,
				"allocation:" + pair.Key.Value,
				$"{pair.Value.Provider}:{pair.Value.AllocatorIdentity}:{pair.Value.ByteLength}");
			Add(
				records,
				graph,
				MirFactDomain.EffectObligation,
				"allocation-obligation:" + pair.Key.Value,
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
		var borrowCount = graph.Blocks
			.SelectMany(block => block.Instructions)
			.OfType<MirBorrow>()
			.Count();
		Add(records, graph, MirFactDomain.Borrow, "borrows", borrowCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
		Add(records, graph, MirFactDomain.TargetAbi, "target", $"{target.Triple}|{target.PointerBytes}");
		Add(records, graph, MirFactDomain.EffectSummary, "subject", graph.Signature.Callable.ToDebugString());

		foreach (var outcome in outcomes)
		{
			Add(records, graph, MirFactDomain.EffectSummary, "outcome:" + outcome.ToString(), "covered");
		}

		var orderedFacts = records
			.OrderBy(record => record.FactId, StringComparer.Ordinal)
			.ToImmutableArray();
		var closure = new MirFinalFactClosure(
			graph.Revision,
			instance,
			FinalPolicyRevision,
			graph.Signature.Callable.ToDebugString(),
			target.Triple,
			target.PointerBytes,
			dependencies,
			orderedFacts,
			outcomes,
			dispositions.ToImmutable(),
			facts,
			string.Empty)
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
		return graph.Blocks
			.SelectMany(block => Outcomes(graph, block))
			.Distinct(StringComparer.Ordinal)
			.ToImmutableArray();
	}

	/// <summary>
	/// Checks whether an invocation has a void result type.
	/// </summary>
	private static bool TerminatesInvoke(MirBody graph, MirInvoke invoke)
	{
		return invoke.Type.Equals(Symbols.Base.TypeSymbol.Void.Identity);
	}

	/// <summary>
	/// Enumerates the feasible outcome names contributed by one block terminator.
	/// </summary>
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

	/// <summary>
	/// Appends one domain fact with a digest bound to the graph revision and policy.
	/// </summary>
	private static void Add(List<MirAnalysisFactRecord> records, MirBody graph, MirFactDomain domain, string key, string value)
	{
		if (graph.BodyInstanceId is not { } instance)
		{
			throw new InvalidOperationException("Final fact closure requires a captured body instance.");
		}

		var revisionIdentity = graph.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture);
		var digestInput = revisionIdentity + "|" + instance + "|" + FinalPolicyRevision + "|" + domain + "|" + key + "|" + value;
		var digest = VerifiedPublicationBoundary.Hash(digestInput);
		records.Add(new MirAnalysisFactRecord(
			$"{domain}:{key}",
			domain,
			graph.Revision,
			instance,
			FinalPolicyRevision,
			$"dependency:{domain}:{key}",
			value,
			digest));
	}
}
