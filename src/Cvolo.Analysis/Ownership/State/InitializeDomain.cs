using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Must-initialization domain over canonical places. Explicit initialization
/// records only the written place; a parent write never fabricates child
/// initialization. Complete aggregate facts are derived from actual required
/// children or recorded explicitly only after every child is accounted for.
/// </summary>
internal sealed class InitializeDomainState : IEquatable<InitializeDomainState>
{
	private InitializeDomainState(ImmutableHashSet<PlaceKey> initialized, ImmutableHashSet<PlaceKey> completeAggregates, bool isUnknown)
	{
		Initialized = initialized;
		CompleteAggregates = completeAggregates;
		IsUnknown = isUnknown;
	}

	internal static readonly FlowDomainContract Contract = new(
		"initialize.domain.v2",
		"must-initialized canonical places and complete aggregates",
		"must-intersection over finite place universe",
		"empty initialized set",
		"unknown initialization facts",
		"intersection of must facts at control-flow joins",
		"explicit place initialization and explicit child-complete promotion",
		"remove written place, invalidated descendants, and stale complete aggregates",
		"DefiniteAssignmentAnalyzer and cleanup legality",
		"initialize.domain.v2");

	internal static InitializeDomainState Empty { get; } = new(ImmutableHashSet<PlaceKey>.Empty,
		ImmutableHashSet<PlaceKey>.Empty, false);

	internal static InitializeDomainState Unknown { get; } = new(ImmutableHashSet<PlaceKey>.Empty,
		ImmutableHashSet<PlaceKey>.Empty, true);

	internal static FlowDomain<InitializeDomainState> Domain { get; } = new(
		Contract.Name,
		FlowDirection.Forward,
		FlowLatticeKind.Must,
		Unknown,
		Unknown,
		Empty,
		(left, right) => left.Join(right),
		(left, right) => left.Equivalent(right),
		(operation, state) => state,
		(_, state) => state,
		_ => Unknown,
		[],
		FlowTerminationPolicy.Finite,
		Contract.ProofConsumer);

	internal ImmutableHashSet<PlaceKey> Initialized { get; }

	internal ImmutableHashSet<PlaceKey> CompleteAggregates { get; }

	internal bool IsUnknown { get; }

	internal bool IsEmpty => !IsUnknown && Initialized.IsEmpty && CompleteAggregates.IsEmpty;

	internal InitializeDomainState MarkInitialized(PlaceKey place)
	{
		if (IsUnknown)
		{
			return this;
		}

		var initialized = Initialized.Add(place);
		var complete = CompleteAggregates.Where(aggregate => !OverlapAnalysis.Contains(place, aggregate)).ToImmutableHashSet();
		return new InitializeDomainState(initialized, complete, false);
	}

	internal InitializeDomainState MarkAggregateComplete(PlaceKey aggregate)
	{
		if (IsUnknown)
		{
			return this;
		}

		return new InitializeDomainState(Initialized.Add(aggregate), CompleteAggregates.Add(aggregate), false);
	}

	internal InitializeDomainState MarkChildrenComplete(PlaceKey aggregate, IEnumerable<PlaceKey> children)
	{
		if (IsUnknown)
		{
			return this;
		}

		var updated = Initialized;
		var count = 0;
		foreach (var child in children)
		{
			updated = updated.Add(child);
			count++;
		}

		if (count == 0)
		{
			return this;
		}

		return new InitializeDomainState(updated, CompleteAggregates.Add(aggregate), false);
	}

	internal InitializeDomainState MarkMoved(PlaceKey place)
	{
		return Invalidate(place);
	}

	internal InitializeDomainState Invalidate(PlaceKey target)
	{
		if (IsUnknown)
		{
			return Unknown;
		}

		var initialized = Initialized
			.Where(place => !place.Equals(target) && !OverlapAnalysis.Contains(target, place))
			.ToImmutableHashSet();
		var complete = CompleteAggregates
			.Where(aggregate => !aggregate.Equals(target)
				&& !OverlapAnalysis.Contains(aggregate, target)
				&& !OverlapAnalysis.Contains(target, aggregate))
			.ToImmutableHashSet();
		return new InitializeDomainState(initialized, complete, false);
	}

	internal bool IsDefinitelyInitialized(PlaceKey place)
	{
		if (IsUnknown)
		{
			return false;
		}

		if (Initialized.Contains(place))
		{
			return true;
		}

		return CompleteAggregates.Any(aggregate => OverlapAnalysis.Contains(aggregate, place));
	}

	internal bool IsCompleteAggregate(PlaceKey aggregate)
	{
		return !IsUnknown && CompleteAggregates.Contains(aggregate);
	}

	internal bool IsFullyInitialized(IEnumerable<PlaceKey> children)
	{
		var required = children.ToArray();
		return required.Length > 0 && required.All(IsDefinitelyInitialized);
	}

	/// <summary>
	/// Reconciles two must-initialization states at a join. Complete aggregate
	/// facts survive only when every predecessor agrees that the aggregate is
	/// complete; individual place facts intersect exactly.
	/// </summary>
	internal InitializeDomainState Join(InitializeDomainState other)
	{
		if (IsUnknown)
		{
			return other;
		}

		if (other.IsUnknown)
		{
			return this;
		}

		return new InitializeDomainState(
			Initialized.Intersect(other.Initialized),
			CompleteAggregates.Intersect(other.CompleteAggregates),
			false);
	}

	internal bool Equivalent(InitializeDomainState other)
	{
		return Equals(other);
	}

	public bool Equals(InitializeDomainState? other)
	{
		if (other is null)
		{
			return false;
		}

		if (ReferenceEquals(this, other))
		{
			return true;
		}

		return IsUnknown == other.IsUnknown
			&& (IsUnknown
				|| Initialized.SetEquals(other.Initialized)
					&& CompleteAggregates.SetEquals(other.CompleteAggregates));
	}

	public override bool Equals(object? obj)
	{
		return obj is InitializeDomainState other && Equals(other);
	}

	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(IsUnknown);
		foreach (var place in Initialized)
		{
			hash.Add(place);
		}

		foreach (var aggregate in CompleteAggregates)
		{
			hash.Add(aggregate);
		}

		return hash.ToHashCode();
	}
}
