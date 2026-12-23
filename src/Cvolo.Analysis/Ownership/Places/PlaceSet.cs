using System.Collections.Immutable;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Finite set of canonical places with an explicit unknown/top alternative.
/// Unknown never narrows to an empty set and is never treated as disjoint.
/// </summary>
internal sealed class PlaceSet : IEquatable<PlaceSet>
{
	private readonly ImmutableHashSet<PlaceKey> _places;

	private PlaceSet(ImmutableHashSet<PlaceKey> places, bool isUnknown)
	{
		_places = places;
		IsUnknown = isUnknown;
	}

	internal static PlaceSet Empty { get; } = new(ImmutableHashSet<PlaceKey>.Empty, false);

	internal static PlaceSet Unknown { get; } = new(ImmutableHashSet<PlaceKey>.Empty, true);

	internal bool IsUnknown { get; }

	internal bool IsEmpty => !IsUnknown && _places.IsEmpty;

	internal int Count => IsUnknown ? 0 : _places.Count;

	internal IEnumerable<PlaceKey> Places => IsUnknown ? [] : _places;

	internal static PlaceSet Of(params PlaceKey[] places)
	{
		return new PlaceSet(ImmutableHashSet.CreateRange(places), false);
	}

	internal static PlaceSet Of(IEnumerable<PlaceKey> places)
	{
		return new PlaceSet(places.ToImmutableHashSet(), false);
	}

	internal PlaceSet Add(PlaceKey place)
	{
		return IsUnknown ? this : new PlaceSet(_places.Add(place), false);
	}

	internal PlaceSet Remove(PlaceKey place)
	{
		return IsUnknown ? this : new PlaceSet(_places.Remove(place), false);
	}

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
		{
			return Unknown;
		}

		return new PlaceSet(_places.Union(other._places), false);
	}

	internal PlaceSet Union(IEnumerable<PlaceKey> places)
	{
		if (IsUnknown)
		{
			return this;
		}

		return new PlaceSet(_places.Union(places), false);
	}

	public bool Equals(PlaceSet? other)
	{
		if (other is null)
		{
			return false;
		}

		if (ReferenceEquals(this, other))
		{
			return true;
		}

		if (IsUnknown != other.IsUnknown)
		{
			return false;
		}

		return IsUnknown || _places.SetEquals(other._places);
	}

	public override bool Equals(object? obj)
	{
		return obj is PlaceSet other && Equals(other);
	}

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
