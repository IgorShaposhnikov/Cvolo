using System.Collections.Immutable;
using System.Numerics;
using Cvolo.Analysis.MIR;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Compiler-owned intrinsic identity for the fixed-array liveness query. A
/// spelling match alone never authorizes a liveness proof.
/// </summary>
internal static class IsLiveIntrinsicContract
{
	internal const string Identity = "cvolo.ownership.is_live.v1";

	internal static bool IsTrusted(string? identity)
	{
		return string.Equals(identity, Identity, StringComparison.Ordinal);
	}
}

/// <summary>
/// Canonical identity of one indexed candidate slot: the receiver array place,
/// the evaluated index identity and dependency version, and the logical extent.
/// </summary>
internal sealed record IndexedSlotIdentity(
	PlaceKey Array,
	PlaceKey Slot,
	string IndexKey,
	int DependencyVersion = 0,
	int Extent = -1)
{
	internal static IndexedSlotIdentity Fixed(PlaceKey array, int index, int extent = -1)
	{
		var slot = array.Append(PlaceProjection.FixedIndex(index, array.ResultType));
		return new IndexedSlotIdentity(array, slot, index.ToString(System.Globalization.CultureInfo.InvariantCulture),
			Extent: extent);
	}

	internal static IndexedSlotIdentity Dynamic(PlaceKey array, MirValueId evaluatedIndex, string indexKey,
		int dependencyVersion, int extent, ImmutableArray<PlaceDependency> dependencies = default)
	{
		var slot = array.Append(PlaceProjection.DynamicIndex(evaluatedIndex, array.ResultType, dependencies, extent));
		return new IndexedSlotIdentity(array, slot, indexKey, dependencyVersion, extent);
	}

	internal bool Matches(IndexedSlotIdentity other)
	{
		return Array.Equals(other.Array)
			&& string.Equals(IndexKey, other.IndexKey, StringComparison.Ordinal)
			&& DependencyVersion == other.DependencyVersion
			&& Extent == other.Extent;
	}
}

/// <summary>
/// Classification of a logical index before any slot lookup or payload access.
/// No truncation to the index storage width is ever used to turn out-of-range
/// values into in-range slots.
/// </summary>
internal enum IndexedBoundsResult
{
	InBounds,
	Negative,
	OutOfRange,
	UnknownExtent
}

/// <summary>
/// One validated true-edge liveness proof carrying its compiler intrinsic
/// identity and exact canonical slot dependency.
/// </summary>
internal sealed record IsLiveProofFact(
	string IntrinsicIdentity,
	PlaceKey Receiver,
	IndexedSlotIdentity Slot,
	bool IsTrueEdge)
{
	internal bool IsTrustedIntrinsic => IsLiveIntrinsicContract.IsTrusted(IntrinsicIdentity);

	internal bool IsValidFor(IndexedSlotIdentity currentSlot)
	{
		return IsTrustedIntrinsic
			&& IsTrueEdge
			&& Receiver.Equals(currentSlot.Array)
			&& Slot.Matches(currentSlot);
	}
}

/// <summary>
/// Result of validating one indexed slot against the canonical domain.
/// </summary>
internal enum IndexedAccessDisposition
{
	KnownLive,
	KnownUnavailable,
	RuntimeCheck,
	Unsupported
}

/// <summary>
/// Complete decision for an indexed slot: static result, runtime check
/// requirement, panic-on-failure policy, and whether payload access is legal.
/// </summary>
internal sealed record IndexedAccessDecision(
	IndexedAccessDisposition Disposition,
	bool RequiresBoundsCheck,
	bool RequiresRuntimeFlag,
	bool PanicOnCheckFailure,
	bool PayloadAccessAllowed)
{
	internal static IndexedAccessDecision KnownLive { get; } = new(IndexedAccessDisposition.KnownLive, false, false, false, true);

	internal static IndexedAccessDecision KnownUnavailable { get; } = new(IndexedAccessDisposition.KnownUnavailable, true, false, false, false);

	internal static IndexedAccessDecision RuntimeChecked { get; } = new(IndexedAccessDisposition.RuntimeCheck, true, true, true, true);

	internal static IndexedAccessDecision Unsupported { get; } = new(IndexedAccessDisposition.Unsupported, true, false, true, false);
}

/// <summary>
/// Bounded runtime-state metadata for one array's logical slots. Runtime
/// flags are compiler-private state bits, never part of the value payload or
/// public ABI, and are allocated only when static uniformity cannot prove all
/// slots identical.
/// </summary>
internal sealed record LogicalArrayTransportState(
	PlaceKey Array,
	int LogicalSlotCount,
	ImmutableDictionary<int, Availability> Slots,
	bool HasRuntimeFlags,
	int SchemaVersion = 1)
{
	internal bool PreservesLogicalState(LogicalArrayTransportState other)
	{
		if (SchemaVersion != other.SchemaVersion || LogicalSlotCount != other.LogicalSlotCount)
		{
			return false;
		}

		for (var index = 0; index < LogicalSlotCount; index++)
		{
			if (!Slots.TryGetValue(index, out var left) || !other.Slots.TryGetValue(index, out var right)
				|| left != right)
			{
				return false;
			}
		}

		return true;
	}

	internal bool HasUniformStaticState
	{
		get
		{
			if (LogicalSlotCount == 0)
			{
				return true;
			}

			var first = Slots.GetValueOrDefault(0, Availability.Uninitialized);
			for (var index = 1; index < LogicalSlotCount; index++)
			{
				if (Slots.GetValueOrDefault(index, Availability.Uninitialized) != first)
				{
					return false;
				}
			}

			return true;
		}
	}
}

/// <summary>
/// Evaluates indexed liveness and bounded overlap conflict proof obligations.
/// Known-unavailable slots reject access; uncertain fully-checkable candidate
/// sets use approved runtime checks and panic on failure when no diagnostic
/// applies; incomplete or unknown sets reject instead of relaxing exclusion.
/// </summary>
internal static class IndexedAccessProofRules
{
	internal const int SupportedIndexWidthBits = 64;

	internal static readonly Cvolo.Analysis.Dataflow.FlowDomainContract Contract = new(
		"indexed.ownership.proof.v1",
		"canonical indexed slot identity, intrinsic proof, bounds and transport metadata",
		"known-live, known-unavailable, bounded runtime-check, unsupported",
		"no proven slots",
		"unknown origin, backing, projection, effect, or lifetime",
		"join retains live proof only for identical canonical slot/dependency version",
		"bind intrinsic, capture index once, bounds-check without truncation, refine true edge",
		"invalidate on index mutation, move, write, alias, unknown call, or stale version",
		"OwnershipAnalyzer, MIR array-state flow, cleanup elaboration, and emitter",
		"indexed.ownership.proof.v1");

	internal static IndexedBoundsResult ClassifyIndex(BigInteger value, int extent)
	{
		if (extent < 0)
		{
			return IndexedBoundsResult.UnknownExtent;
		}

		if (value < BigInteger.Zero)
		{
			return IndexedBoundsResult.Negative;
		}

		if (value >= new BigInteger(extent))
		{
			return IndexedBoundsResult.OutOfRange;
		}

		return IndexedBoundsResult.InBounds;
	}

	internal static bool CanAccessPayload(IndexedBoundsResult result)
	{
		return result == IndexedBoundsResult.InBounds;
	}

	/// <summary>
	/// Evaluates a runtime liveness query result after non-truncating bounds
	/// validation. Negative and out-of-range values are false immediately and
	/// never read the slot flag or payload.
	/// </summary>
	internal static bool EvaluateRuntimeQueryValue(BigInteger index, int extent, bool slotFlag)
	{
		var bounds = ClassifyIndex(index, extent);
		if (!CanAccessPayload(bounds))
		{
			return false;
		}

		return slotFlag;
	}

	internal static IndexedAccessDecision EvaluateSlot(OwnershipDomainState state, IndexedSlotIdentity slot,
		bool supportsRuntimeCheck, bool candidateSetComplete = true)
	{
		if (state.IsUnknown || !candidateSetComplete)
		{
			return IndexedAccessDecision.Unsupported;
		}

		if (state.IsDefinitelyLive(slot.Slot))
		{
			return IndexedAccessDecision.KnownLive;
		}

		if (state.IsDefinitelyUnavailable(slot.Slot))
		{
			return IndexedAccessDecision.KnownUnavailable;
		}

		return supportsRuntimeCheck ? IndexedAccessDecision.RuntimeChecked : IndexedAccessDecision.Unsupported;
	}

	internal static IndexedAccessDecision EvaluateCandidates(OwnershipDomainState state, ImmutableArray<IndexedSlotIdentity> candidates, bool supportsRuntimeCheck)
	{
		if (candidates.IsDefaultOrEmpty || state.IsUnknown)
		{
			return IndexedAccessDecision.Unsupported;
		}

		var decisions = candidates.Select(candidate => EvaluateSlot(state, candidate, supportsRuntimeCheck, true)).ToArray();
		if (decisions.All(decision => decision.Disposition == IndexedAccessDisposition.KnownLive))
		{
			return IndexedAccessDecision.KnownLive;
		}

		if (decisions.All(decision => decision.Disposition == IndexedAccessDisposition.KnownUnavailable))
		{
			return IndexedAccessDecision.KnownUnavailable;
		}

		if (decisions.Any(decision => decision.Disposition == IndexedAccessDisposition.Unsupported))
		{
			return IndexedAccessDecision.Unsupported;
		}

		if (!supportsRuntimeCheck)
		{
			return IndexedAccessDecision.Unsupported;
		}

		return IndexedAccessDecision.RuntimeChecked;
	}

	/// <summary>
	/// Builds a true-edge proof only when the bound query carries the trusted
	/// compiler intrinsic identity and the exact evaluated index dependency.
	/// </summary>
	internal static bool TryAcceptTrueEdge(IsLiveQuery query, IndexedSlotIdentity currentSlot, out IsLiveProofFact? proof)
	{
		proof = null;
		if (!IsLiveIntrinsicContract.IsTrusted(query.IntrinsicIdentity)
			|| string.IsNullOrEmpty(query.IndexKey)
			|| !string.Equals(query.IndexKey, currentSlot.IndexKey, StringComparison.Ordinal)
			|| query.DependencyVersion != currentSlot.DependencyVersion)
		{
			return false;
		}

		if (!query.SlotIdentity.Matches(currentSlot) || !query.ReceiverPlace.Equals(currentSlot.Array))
		{
			return false;
		}

		proof = new IsLiveProofFact(query.IntrinsicIdentity, query.ReceiverPlace, currentSlot, true);
		return true;
	}

	internal static bool IsProofStale(IsLiveProofFact proof, IndexedSlotIdentity currentSlot)
	{
		return !proof.IsValidFor(currentSlot);
	}

	/// <summary>
	/// Derives transport metadata from actual child cells. A zero-sized array
	/// still carries its independent logical-state schema version even though
	/// it has zero runtime slot flags. Runtime flags are emitted only when the
	/// logical slots are non-uniform, never for statically uniform arrays.
	/// </summary>
	internal static LogicalArrayTransportState BuildTransport(PlaceKey array, IEnumerable<PlaceKey> canonicalChildren, OwnershipDomainState domain)
	{
		var slots = ImmutableDictionary.CreateBuilder<int, Availability>();
		var childArray = canonicalChildren.ToArray();
		for (var index = 0; index < childArray.Length; index++)
		{
			var child = childArray[index];
			Availability availability = Availability.Uninitialized;
			if (!domain.IsUnknown)
			{
				if (domain.IsDefinitelyLive(child))
				{
					availability = Availability.Live;
				}
				else if (domain.IsDefinitelyUnavailable(child))
				{
					availability = Availability.Moved;
				}
				else
				{
					availability = Availability.Replacing;
				}
			}

			slots[index] = availability;
		}

		var state = new LogicalArrayTransportState(array, childArray.Length, slots.ToImmutable(), false);
		return state with { HasRuntimeFlags = childArray.Length > 0 && !state.HasUniformStaticState };
	}

	/// <summary>
	/// Bounded exclusive conflict classification over proven canonical
	/// candidate sets. Proven disjoint candidates need no check; a proven same
	/// candidate is a diagnostic; uncertain but fully checkable candidates use
	/// a runtime conflict check with panic on conflict; incomplete/unknown
	/// origin or projection rejects.
	/// </summary>
	internal static PlaceOverlapConfidence ClassifyBoundedConflict(PlaceKey left, PlaceKey right, PlaceOverlapContext? context = null)
	{
		var relation = OverlapAnalysis.Relate(left, right, context);
		if (relation.Confidence == PlaceOverlapConfidence.Unknown || context is { UnknownAlias: true } or { UnknownWrite: true })
		{
			return PlaceOverlapConfidence.Unknown;
		}

		if (relation.ProvenDisjoint)
		{
			return PlaceOverlapConfidence.ProvenDisjoint;
		}

		if (relation.SameLogicalPlace || relation.MustAlias)
		{
			return PlaceOverlapConfidence.ProvenConflict;
		}

		if (left.IsInstanceFamily || right.IsInstanceFamily)
		{
			return PlaceOverlapConfidence.Unknown;
		}

		return relation.MayOverlap ? PlaceOverlapConfidence.ExplicitMay : PlaceOverlapConfidence.Unknown;
	}

	internal static bool RequiresRuntimeConflictPanic(PlaceOverlapConfidence confidence)
	{
		// Uncertain same-backing candidates are fully checkable and panic on
		// conflict; unknown origin/projection never reaches a runtime relaxation.
		return confidence == PlaceOverlapConfidence.ExplicitMay;
	}
}
