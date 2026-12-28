using System.Collections.Immutable;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Finite set of canonical places with an explicit unknown/top alternative.
/// Unknown never narrows to an empty set and is never treated as disjoint.
/// </summary>
internal sealed class PlaceSet : IEquatable<PlaceSet>
{
	private readonly ImmutableHashSet<PlaceKey> _places;

	/// <summary>
	/// Creates a finite place set with the explicit unknown state.
	/// </summary>
	private PlaceSet(ImmutableHashSet<PlaceKey> places, bool isUnknown)
	{
		_places = places;
		IsUnknown = isUnknown;
	}

	/// <summary>
	/// Creates the empty set containing no canonical places.
	/// </summary>
	internal static PlaceSet Empty { get; } = new(ImmutableHashSet<PlaceKey>.Empty, false);

	/// <summary>
	/// Creates the unknown top set that never narrows to empty.
	/// </summary>
	internal static PlaceSet Unknown { get; } = new(ImmutableHashSet<PlaceKey>.Empty, true);

	/// <summary>
	/// Indicates whether the set represents the unknown top alternative.
	/// </summary>
	internal bool IsUnknown { get; }

	/// <summary>
	/// Indicates whether the set is known and contains no places.
	/// </summary>
	internal bool IsEmpty => !IsUnknown && _places.IsEmpty;

	/// <summary>
	/// Gets the count of known places, or zero for unknown sets.
	/// </summary>
	internal int Count => IsUnknown ? 0 : _places.Count;

	/// <summary>
	/// Enumerates the known places, or an empty sequence for unknown sets.
	/// </summary>
	internal IEnumerable<PlaceKey> Places
	{
		get => IsUnknown ? [] : _places;
	}

	/// <summary>
	/// Creates a known set from the supplied places.
	/// </summary>
	internal static PlaceSet Of(params PlaceKey[] places)
	{
		return new PlaceSet(ImmutableHashSet.CreateRange(places), false);
	}

	/// <summary>
	/// Creates a known set from a sequence of places.
	/// </summary>
	internal static PlaceSet Of(IEnumerable<PlaceKey> places)
	{
		return new PlaceSet(places.ToImmutableHashSet(), false);
	}

	/// <summary>
	/// Adds one place while leaving unknown sets explicit top.
	/// </summary>
	internal PlaceSet Add(PlaceKey place)
	{
		return IsUnknown ? this : new PlaceSet(_places.Add(place), false);
	}

	/// <summary>
	/// Removes one place while leaving unknown sets explicit top.
	/// </summary>
	internal PlaceSet Remove(PlaceKey place)
	{
		return IsUnknown ? this : new PlaceSet(_places.Remove(place), false);
	}

	/// <summary>
	/// Checks whether the known set contains the supplied place.
	/// </summary>
	internal bool Contains(PlaceKey place)
	{
		return !IsUnknown && _places.Contains(place);
	}

	/// <summary>
	/// May-target join: finite alternatives union, while an unknown alternative
	/// remains explicit top instead of being discarded.
	/// </summary>
	internal PlaceSet Join(PlaceSet other)
	{
		if (IsUnknown || other.IsUnknown)
			return Unknown;

		return new PlaceSet(_places.Union(other._places), false);
	}

	/// <summary>
	/// Unions additional places into a known set while preserving unknown top.
	/// </summary>
	internal PlaceSet Union(IEnumerable<PlaceKey> places)
	{
		if (IsUnknown)
			return this;

		return new PlaceSet(_places.Union(places), false);
	}

	/// <summary>
	/// Compares place sets by unknown state and known place membership.
	/// </summary>
	public bool Equals(PlaceSet? other)
	{
		if (other is null)
			return false;

		if (ReferenceEquals(this, other))
			return true;

		if (IsUnknown != other.IsUnknown)
			return false;

		return IsUnknown || _places.SetEquals(other._places);
	}

	/// <summary>
	/// Compares this set with another object by place-set equality.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return obj is PlaceSet other && Equals(other);
	}

	/// <summary>
	/// Computes a hash code from the unknown state and known place members.
	/// </summary>
	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(IsUnknown);

		foreach (var place in _places)
		{
			hash.Add(place);
		}

		return hash.ToHashCode();
	}
}
