using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Logical ownership view of one partial aggregate derived from actual
/// initialized/live children. Completeness is never inferred from physical
/// bytes, parent writes, sibling states, or layout offsets.
/// </summary>
internal sealed record PartialAggregateState(
	PlaceKey Aggregate,
	int RequiredChildCount,
	ImmutableHashSet<PlaceKey> InitializedChildren,
	ImmutableHashSet<PlaceKey> LiveChildren,
	ImmutableHashSet<PlaceKey> UnavailableChildren,
	bool IsConditional,
	bool IsUnknown)
{
	internal bool IsComplete
	{
		get
		{
			if (IsUnknown || IsConditional || RequiredChildCount <= 0)
			{
				return false;
			}

			return InitializedChildren.Count == RequiredChildCount && InitializedChildren.All(LiveChildren.Contains);
		}
	}

	internal bool HasLiveChildren => LiveChildren.Count > 0;

	internal bool NeedsCleanup => HasLiveChildren;

	internal bool CanUseWholeValue => IsComplete;

	/// <summary>
	/// Whole-owner transfer of a partial aggregate is permitted only inside an
	/// approved transport contract and only when every logical child has a
	/// definite disposition. Conditional/unproven children reject transfer.
	/// </summary>
	internal bool CanTransferWholeOwner(bool approvedPartialOwnerTransfer)
	{
		if (IsUnknown || IsConditional)
		{
			return false;
		}

		if (IsComplete)
		{
			return true;
		}

		return approvedPartialOwnerTransfer && InitializedChildren.All(child => LiveChildren.Contains(child) || UnavailableChildren.Contains(child));
	}
}

/// <summary>
/// Derives partial-aggregate facts and canonical cleanup obligations from the
/// ownership domain. Cleanup visits only live logical children: struct fields
/// in declaration-forward order and array elements in reverse logical order.
/// </summary>
internal static class PartialStateAnalysis
{
	internal static readonly FlowDomainContract Contract = new(
		"partial.aggregate.v1",
		"correlated logical child completeness and cleanup obligations",
		"must-live/all-complete predicates with may alternatives",
		"no initialized children",
		"unknown child disposition",
		"join retains only live children on every alternative",
		"field-forward and array-reverse logical cleanup selection",
		"invalidate only children affected by logical writes",
		"cleanup planning and whole-value legality",
		"partial.aggregate.v1");

	internal static PartialAggregateState Derive(OwnershipDomainState domain, PlaceKey aggregate,
		IEnumerable<PlaceKey> canonicalChildren)
	{
		var children = canonicalChildren.Distinct().ToImmutableArray();
		if (domain.IsUnknown)
		{
			return new PartialAggregateState(aggregate, children.Length, ImmutableHashSet<PlaceKey>.Empty,
				ImmutableHashSet<PlaceKey>.Empty, ImmutableHashSet<PlaceKey>.Empty, false, true);
		}

		var initialized = ImmutableHashSet.CreateBuilder<PlaceKey>();
		var live = ImmutableHashSet.CreateBuilder<PlaceKey>();
		var unavailable = ImmutableHashSet.CreateBuilder<PlaceKey>();
		var conditional = false;
		foreach (var child in children)
		{
			var anyInitialized = domain.Worlds.Any(world => world.TryGetCell(child, out var cell)
				&& cell.Availability.Value != Availability.Uninitialized);
			if (anyInitialized)
			{
				initialized.Add(child);
			}

			if (domain.IsDefinitelyLive(child))
			{
				live.Add(child);
			}

			if (domain.IsDefinitelyUnavailable(child))
			{
				unavailable.Add(child);
			}

			if (domain.Worlds.Length > 1 && anyInitialized && !domain.IsDefinitelyUnavailable(child)
				&& !domain.IsDefinitelyLive(child))
			{
				conditional = true;
			}
		}

		return new PartialAggregateState(aggregate, children.Length, initialized.ToImmutable(), live.ToImmutable(),
			unavailable.ToImmutable(), conditional, false);
	}

	/// <summary>
	/// Selects live children requiring destruction in canonical relative order.
	/// This order is semantic (declaration ordinal for fields, reverse logical
	/// index for arrays), never physical offset, hash, or source name order.
	/// </summary>
	internal static ImmutableArray<PlaceKey> SelectCleanupObligations(PartialAggregateState state)
	{
		return state.LiveChildren.OrderBy(place => place, CanonicalCleanupComparer.Instance).ToImmutableArray();
	}

	internal static bool RequiresWholeValueCompleteness(PartialAggregateState state, bool approvedPartialOwnerTransfer = false)
	{
		return !state.CanUseWholeValue && !state.CanTransferWholeOwner(approvedPartialOwnerTransfer);
	}

	private sealed class CanonicalCleanupComparer : IComparer<PlaceKey>
	{
		internal static CanonicalCleanupComparer Instance { get; } = new();

		public int Compare(PlaceKey? left, PlaceKey? right)
		{
			if (ReferenceEquals(left, right))
			{
				return 0;
			}

			if (left is null)
			{
				return -1;
			}

			if (right is null)
			{
				return 1;
			}

			var count = Math.Min(left.Projections.Length, right.Projections.Length);
			for (var i = 0; i < count; i++)
			{
				var comparison = CompareProjection(left.Projections[i], right.Projections[i]);
				if (comparison != 0)
				{
					return comparison;
				}
			}

			if (left.Projections.Length != right.Projections.Length)
			{
				return left.Projections.Length.CompareTo(right.Projections.Length);
			}

			// Equal logical projection shape is decided by canonical place identity,
			// never by a display name or pointer value.
			return string.CompareOrdinal(left.ToString(), right.ToString());
		}

		private static int CompareProjection(PlaceProjection left, PlaceProjection right)
		{
			if (left.Kind != right.Kind)
			{
				return left.Kind.CompareTo(right.Kind);
			}

			return left.Kind switch
			{
				// Struct fields are destroyed in declaration-forward order.
				PlaceProjectionKind.Field or PlaceProjectionKind.Embed => left.Ordinal.CompareTo(right.Ordinal),
				// Array logical slots are destroyed in reverse logical index order.
				PlaceProjectionKind.FixedIndex => right.Ordinal.CompareTo(left.Ordinal),
				// Union variants compare by stable declaring type and ordinal; only the
				// selected active payload reaches cleanup selection.
				PlaceProjectionKind.VariantPayload => CompareVariant(left.Variant, right.Variant),
				PlaceProjectionKind.DynamicIndex => CompareDynamicIndex(left, right),
				_ => left.Ordinal.CompareTo(right.Ordinal)
			};
		}

		private static int CompareVariant(VariantId? left, VariantId? right)
		{
			if (left == right)
			{
				return 0;
			}

			if (left is null)
			{
				return -1;
			}

			if (right is null)
			{
				return 1;
			}

			var ownerComparison = string.CompareOrdinal(left.Value.OwnerType.ToString(), right.Value.OwnerType.ToString());
			return ownerComparison != 0 ? ownerComparison : left.Value.Ordinal.CompareTo(right.Value.Ordinal);
		}

		private static int CompareDynamicIndex(PlaceProjection left, PlaceProjection right)
		{
			var leftValue = left.EvaluatedIndex;
			var rightValue = right.EvaluatedIndex;
			if (leftValue == rightValue)
			{
				return left.Extent.GetValueOrDefault().CompareTo(right.Extent.GetValueOrDefault());
			}

			if (leftValue is null)
			{
				return -1;
			}

			if (rightValue is null)
			{
				return 1;
			}

			var versionComparison = left.Dependencies.Length.CompareTo(right.Dependencies.Length);
			if (versionComparison != 0)
			{
				return versionComparison;
			}

			return string.CompareOrdinal(leftValue.Value.ToString(), rightValue.Value.ToString());
		}
	}
}
