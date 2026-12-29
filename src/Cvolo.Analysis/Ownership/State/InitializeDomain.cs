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
	/// <summary>
	/// Creates an initialization state from normalized must-facts and its unknown flag.
	/// </summary>
	private InitializeDomainState(
		ImmutableHashSet<PlaceKey> initialized,
		ImmutableHashSet<PlaceKey> completeAggregates,
		bool isUnknown)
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

	internal static InitializeDomainState Empty { get; } = new(
		ImmutableHashSet<PlaceKey>.Empty,
		ImmutableHashSet<PlaceKey>.Empty,
		false);

	internal static InitializeDomainState Unknown { get; } = new(
		ImmutableHashSet<PlaceKey>.Empty,
		ImmutableHashSet<PlaceKey>.Empty,
		true);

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

	/// <summary>
	/// Indicates whether the state is known and holds no initialization facts.
	/// </summary>
	internal bool IsEmpty => !IsUnknown && Initialized.IsEmpty && CompleteAggregates.IsEmpty;

	/// <summary>
	/// Marks a place initialized and drops complete aggregates invalidated by that write.
	/// </summary>
	internal InitializeDomainState MarkInitialized(PlaceKey place)
	{
		if (IsUnknown)
			return this;

		var initialized = Initialized.Add(place);
		var complete = CompleteAggregates
			.Where(aggregate => !OverlapAnalysis.Contains(place, aggregate))
			.ToImmutableHashSet();

		return new InitializeDomainState(initialized, complete, false);
	}

	/// <summary>
	/// Records a complete aggregate explicitly and keeps its place initialized.
	/// </summary>
	internal InitializeDomainState MarkAggregateComplete(PlaceKey aggregate)
	{
		if (IsUnknown)
			return this;

		return new InitializeDomainState(
			Initialized.Add(aggregate),
			CompleteAggregates.Add(aggregate),
			false);
	}

	/// <summary>
	/// Marks every supplied child initialized and records the aggregate complete when at least one child exists.
	/// </summary>
	internal InitializeDomainState MarkChildrenComplete(PlaceKey aggregate, IEnumerable<PlaceKey> children)
	{
		if (IsUnknown)
			return this;

		var updated = Initialized;
		var count = 0;

		foreach (var child in children)
		{
			updated = updated.Add(child);
			count++;
		}

		if (count == 0)
			return this;

		return new InitializeDomainState(
			updated,
			CompleteAggregates.Add(aggregate),
			false);
	}

	/// <summary>
	/// Invalidates a moved place through the write invalidation path.
	/// </summary>
	internal InitializeDomainState MarkMoved(PlaceKey place)
	{
		return Invalidate(place);
	}

	/// <summary>
	/// Removes the target and overlapping descendants from must-initialization facts and stale aggregates.
	/// </summary>
	internal InitializeDomainState Invalidate(PlaceKey target)
	{
		if (IsUnknown)
			return Unknown;

		var initialized = Initialized
			.Where(place => !place.Equals(target) && !OverlapAnalysis.Contains(target, place))
			.ToImmutableHashSet();
		var complete = CompleteAggregates
			.Where(IsUnaffectedAggregate)
			.ToImmutableHashSet();

		return new InitializeDomainState(initialized, complete, false);

		// <summary>
		// Keeps only aggregates whose identity and containment are unaffected by the target.
		// </summary>
		bool IsUnaffectedAggregate(PlaceKey aggregate)
		{
			if (aggregate.Equals(target))
				return false;

			if (OverlapAnalysis.Contains(aggregate, target))
				return false;

			return !OverlapAnalysis.Contains(target, aggregate);
		}
	}

	/// <summary>
	/// Checks whether a place is initialized directly or through a complete enclosing aggregate.
	/// </summary>
	internal bool IsDefinitelyInitialized(PlaceKey place)
	{
		if (IsUnknown)
			return false;

		if (Initialized.Contains(place))
			return true;

		return CompleteAggregates.Any(aggregate => OverlapAnalysis.Contains(aggregate, place));
	}

	/// <summary>
	/// Checks whether the aggregate is explicitly recorded complete in a known state.
	/// </summary>
	internal bool IsCompleteAggregate(PlaceKey aggregate)
	{
		return !IsUnknown && CompleteAggregates.Contains(aggregate);
	}

	/// <summary>
	/// Checks whether a non-empty child list is entirely initialized.
	/// </summary>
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
			return other;

		if (other.IsUnknown)
			return this;

		return new InitializeDomainState(
			Initialized.Intersect(other.Initialized),
			CompleteAggregates.Intersect(other.CompleteAggregates),
			false);
	}

	/// <summary>
	/// Checks whether two initialization states carry equivalent must-facts.
	/// </summary>
	internal bool Equivalent(InitializeDomainState other)
	{
		return Equals(other);
	}

	/// <summary>
	/// Compares initialization states by unknown flag and must-fact sets.
	/// </summary>
	public bool Equals(InitializeDomainState? other)
	{
		if (other is null)
			return false;

		if (ReferenceEquals(this, other))
			return true;

		if (IsUnknown != other.IsUnknown)
			return false;

		if (IsUnknown)
			return true;

		if (!Initialized.SetEquals(other.Initialized))
			return false;

		return CompleteAggregates.SetEquals(other.CompleteAggregates);
	}

	/// <summary>
	/// Compares this initialization state with another object by value equality.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return obj is InitializeDomainState other && Equals(other);
	}

	/// <summary>
	/// Computes a hash code consistent with must-initialization state equality.
	/// </summary>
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
