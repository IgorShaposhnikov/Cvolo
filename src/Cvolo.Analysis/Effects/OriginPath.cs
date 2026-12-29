using System.Collections.Immutable;
using System.Text;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Relative root of an effect target. Call-site substitution replaces the
/// root with actual evaluated origins while preserving projection structure.
/// </summary>
internal enum RelativeOriginKind
{
	/// <summary>
	/// The root is the receiver of the callable.
	/// </summary>
	Receiver,

	/// <summary>
	/// The root is a numbered callable parameter.
	/// </summary>
	Parameter,

	/// <summary>
	/// The root is a named global storage location.
	/// </summary>
	Global,

	/// <summary>
	/// The root is a numbered captured value.
	/// </summary>
	Capture,

	/// <summary>
	/// The root is a numbered freshly created value.
	/// </summary>
	Fresh,

	/// <summary>
	/// The root is a trusted external handle.
	/// </summary>
	TrustedExternalHandle
}

/// <summary>
/// One symbolic callable-relative root before instantiation at a call site.
/// </summary>
internal sealed record RelativeOrigin(RelativeOriginKind Kind, int Ordinal, string Name)
{
	internal bool IsValid
	{
		get
		{
			if (!Enum.IsDefined(Kind))
			{
				return false;
			}

			if (Ordinal < 0)
			{
				return false;
			}

			return !string.IsNullOrWhiteSpace(Name);
		}
	}

	/// <summary>
	/// Creates the receiver root with the supplied display name.
	/// </summary>
	/// <param name="name">
	/// The root name used for canonical keys and diagnostics.
	/// </param>
	/// <returns>
	/// A receiver root at ordinal zero.
	/// </returns>
	internal static RelativeOrigin ReceiverRoot(string name = "receiver")
	{
		return new RelativeOrigin(RelativeOriginKind.Receiver, 0, name);
	}

	/// <summary>
	/// Creates a numbered parameter root.
	/// </summary>
	/// <param name="ordinal">
	/// The parameter ordinal; must be non-negative.
	/// </param>
	/// <param name="name">
	/// The root name used for canonical keys and diagnostics.
	/// </param>
	/// <returns>
	/// A parameter root with the supplied ordinal and name.
	/// </returns>
	internal static RelativeOrigin ParameterRoot(int ordinal, string name)
	{
		return new RelativeOrigin(RelativeOriginKind.Parameter, ordinal, name);
	}

	/// <summary>
	/// Creates a global storage root with the supplied name.
	/// </summary>
	/// <param name="name">
	/// The root name used for canonical keys and diagnostics.
	/// </param>
	/// <returns>
	/// A global root at ordinal zero.
	/// </returns>
	internal static RelativeOrigin GlobalRoot(string name)
	{
		return new RelativeOrigin(RelativeOriginKind.Global, 0, name);
	}

	/// <summary>
	/// Creates a numbered capture root.
	/// </summary>
	/// <param name="ordinal">
	/// The capture ordinal; must be non-negative.
	/// </param>
	/// <param name="name">
	/// The root name used for canonical keys and diagnostics.
	/// </param>
	/// <returns>
	/// A capture root with the supplied ordinal and name.
	/// </returns>
	internal static RelativeOrigin CaptureRoot(int ordinal, string name)
	{
		return new RelativeOrigin(RelativeOriginKind.Capture, ordinal, name);
	}

	/// <summary>
	/// Creates a numbered fresh-value root.
	/// </summary>
	/// <param name="ordinal">
	/// The fresh-value ordinal; must be non-negative.
	/// </param>
	/// <param name="name">
	/// The root name used for canonical keys and diagnostics.
	/// </param>
	/// <returns>
	/// A fresh root with the supplied ordinal and name.
	/// </returns>
	internal static RelativeOrigin FreshRoot(int ordinal, string name)
	{
		return new RelativeOrigin(RelativeOriginKind.Fresh, ordinal, name);
	}

	/// <summary>
	/// Creates a trusted external handle root with the supplied name.
	/// </summary>
	/// <param name="name">
	/// The root name used for canonical keys and diagnostics.
	/// </param>
	/// <returns>
	/// A trusted external handle root at ordinal zero.
	/// </returns>
	internal static RelativeOrigin TrustedExternalHandleRoot(string name)
	{
		return new RelativeOrigin(RelativeOriginKind.TrustedExternalHandle, 0, name);
	}
}

/// <summary>
/// Typed logical projection applied to a root. Physical offsets are never
/// used as provenance identity.
/// </summary>
internal enum OriginProjectionKind
{
	/// <summary>
	/// A projection through a named field.
	/// </summary>
	Field,

	/// <summary>
	/// A projection through a dynamically indexed element.
	/// </summary>
	Element,

	/// <summary>
	/// A projection into the payload of a variant value.
	/// </summary>
	VariantPayload,

	/// <summary>
	/// A projection through a pointer or reference dereference.
	/// </summary>
	Dereference,

	/// <summary>
	/// A projection into a composite value.
	/// </summary>
	Composite
}

/// <summary>
/// One logical projection edge with a bound semantic identity.
/// </summary>
internal sealed record OriginProjection(OriginProjectionKind Kind, string Identity)
{
	internal bool IsValid
	{
		get
		{
			if (!Enum.IsDefined(Kind))
			{
				return false;
			}

			return !string.IsNullOrWhiteSpace(Identity);
		}
	}
}

/// <summary>
/// A relative origin path composed of an exact root and typed projections.
/// </summary>
internal sealed record OriginPath(RelativeOrigin Root, ImmutableList<OriginProjection> Projections)
{
	internal bool IsValid
	{
		get
		{
			if (Root is not { IsValid: true })
			{
				return false;
			}

			if (Projections is null)
			{
				return false;
			}

			return Projections.All(projection => projection.IsValid);
		}
	}

	/// <summary>
	/// Creates a path containing only the supplied root.
	/// </summary>
	/// <param name="root">
	/// The relative root of the path.
	/// </param>
	/// <returns>
	/// A path with the supplied root and no projections.
	/// </returns>
	internal static OriginPath RootOnly(RelativeOrigin root)
	{
		return new OriginPath(root, ImmutableList<OriginProjection>.Empty);
	}

	/// <summary>
	/// Creates a receiver root path with the supplied display name.
	/// </summary>
	/// <param name="name">
	/// The receiver root name.
	/// </param>
	/// <returns>
	/// A root-only receiver path.
	/// </returns>
	internal static OriginPath Receiver(string name = "receiver")
	{
		return RootOnly(RelativeOrigin.ReceiverRoot(name));
	}

	/// <summary>
	/// Creates a parameter root path for the supplied ordinal and name.
	/// </summary>
	/// <param name="ordinal">
	/// The parameter ordinal; must be non-negative.
	/// </param>
	/// <param name="name">
	/// The parameter root name.
	/// </param>
	/// <returns>
	/// A root-only parameter path.
	/// </returns>
	internal static OriginPath Parameter(int ordinal, string name)
	{
		return RootOnly(RelativeOrigin.ParameterRoot(ordinal, name));
	}

	/// <summary>
	/// Creates a global root path with the supplied name.
	/// </summary>
	/// <param name="name">
	/// The global root name.
	/// </param>
	/// <returns>
	/// A root-only global path.
	/// </returns>
	internal static OriginPath Global(string name)
	{
		return RootOnly(RelativeOrigin.GlobalRoot(name));
	}

	/// <summary>
	/// Creates a capture root path for the supplied ordinal and name.
	/// </summary>
	/// <param name="ordinal">
	/// The capture ordinal; must be non-negative.
	/// </param>
	/// <param name="name">
	/// The capture root name.
	/// </param>
	/// <returns>
	/// A root-only capture path.
	/// </returns>
	internal static OriginPath Capture(int ordinal, string name)
	{
		return RootOnly(RelativeOrigin.CaptureRoot(ordinal, name));
	}

	/// <summary>
	/// Creates a fresh-value root path for the supplied ordinal and name.
	/// </summary>
	/// <param name="ordinal">
	/// The fresh-value ordinal; must be non-negative.
	/// </param>
	/// <param name="name">
	/// The fresh root name.
	/// </param>
	/// <returns>
	/// A root-only fresh path.
	/// </returns>
	internal static OriginPath Fresh(int ordinal, string name)
	{
		return RootOnly(RelativeOrigin.FreshRoot(ordinal, name));
	}

	/// <summary>
	/// Creates a trusted external handle root path with the supplied name.
	/// </summary>
	/// <param name="name">
	/// The external handle root name.
	/// </param>
	/// <returns>
	/// A root-only trusted external handle path.
	/// </returns>
	internal static OriginPath TrustedExternal(string name)
	{
		return RootOnly(RelativeOrigin.TrustedExternalHandleRoot(name));
	}

	/// <summary>
	/// Appends one validated projection to the path.
	/// </summary>
	/// <param name="projection">
	/// The projection to append; must carry a defined kind and identity.
	/// </param>
	/// <returns>
	/// A new path with the projection appended.
	/// </returns>
	/// <exception cref="ArgumentException">
	/// <paramref name="projection"/> is not valid.
	/// </exception>
	internal OriginPath Append(OriginProjection projection)
	{
		if (!projection.IsValid)
		{
			throw new ArgumentException("Origin projection must carry a defined kind and identity.", nameof(projection));
		}

		return this with { Projections = Projections.Add(projection) };
	}

	/// <summary>
	/// Appends a projection built from the supplied kind and identity.
	/// </summary>
	/// <param name="kind">
	/// The projection kind to append.
	/// </param>
	/// <param name="identity">
	/// The bound semantic identity of the projection.
	/// </param>
	/// <returns>
	/// A new path with the constructed projection appended.
	/// </returns>
	internal OriginPath Append(OriginProjectionKind kind, string identity)
	{
		return Append(new OriginProjection(kind, identity));
	}

	/// <summary>
	/// Checks whether this path equals or descends from the supplied ancestor.
	/// </summary>
	/// <param name="ancestor">
	/// The candidate ancestor path to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the root matches and every ancestor projection
	/// is an exact prefix of this path.
	/// </returns>
	internal bool IsSameOrDescendantOf(OriginPath ancestor)
	{
		if (Root != ancestor.Root || ancestor.Projections.Count > Projections.Count)
		{
			return false;
		}

		for (var index = 0; index < ancestor.Projections.Count; index++)
		{
			if (!Projections[index].Equals(ancestor.Projections[index]))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Checks whether either origin path is the same as or a descendant of the other.
	/// </summary>
	/// <param name="other">
	/// The path to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the paths share a root and one is a prefix of
	/// the other.
	/// </returns>
	internal bool Overlaps(OriginPath other)
	{
		if (IsSameOrDescendantOf(other))
		{
			return true;
		}

		return other.IsSameOrDescendantOf(this);
	}

	internal string CanonicalKey
	{
		get
		{
			var builder = new StringBuilder();
			builder.Append(Root.Kind).Append('#').Append(Root.Ordinal).Append('#').Append(Root.Name);

			foreach (var projection in Projections)
			{
				builder.Append('/').Append(projection.Kind).Append(':').Append(projection.Identity);
			}

			return builder.ToString();
		}
	}
}

/// <summary>
/// A finite set of relative origins with an explicit unknown alternative.
/// Unknown is never equivalent to an empty set and loses precision monotonically.
/// </summary>
internal sealed class OriginSet : IEquatable<OriginSet>
{
	private readonly ImmutableArray<OriginPath> _paths;

	/// <summary>
	/// Creates a deterministically ordered origin set with an explicit unknown flag.
	/// </summary>
	/// <param name="paths">
	/// The materialized valid paths of the set.
	/// </param>
	/// <param name="isUnknown">
	/// Whether the set may also contain unknown origins.
	/// </param>
	private OriginSet(ImmutableArray<OriginPath> paths, bool isUnknown)
	{
		_paths = paths;
		IsUnknown = isUnknown;
	}

	internal static OriginSet Empty { get; } = new([], false);

	internal static OriginSet Unknown { get; } = new([], true);

	internal ImmutableArray<OriginPath> Paths
	{
		get => _paths;
	}

	internal bool IsUnknown { get; }

	internal bool IsEmpty => !IsUnknown && _paths.IsEmpty;

	internal string CanonicalKey
	{
		get => IsUnknown ? "*" : string.Join(',', _paths.Select(path => path.CanonicalKey));
	}

	internal bool IsClosed
	{
		get
		{
			var pathsValid = _paths.All(path => path.IsValid);
			if (!pathsValid)
			{
				return false;
			}

			return !IsUnknown || pathsValid;
		}
	}

	/// <summary>
	/// Creates an origin set from the supplied paths with a closed finite state.
	/// </summary>
	/// <param name="paths">
	/// The paths to include; each path must be valid.
	/// </param>
	/// <returns>
	/// A deterministically ordered closed origin set.
	/// </returns>
	internal static OriginSet Of(params OriginPath[] paths)
	{
		return From(paths, false);
	}

	/// <summary>
	/// Creates an origin set from the supplied paths with a closed finite state.
	/// </summary>
	/// <param name="paths">
	/// The paths to include; each path must be valid.
	/// </param>
	/// <returns>
	/// A deterministically ordered closed origin set.
	/// </returns>
	internal static OriginSet Of(IEnumerable<OriginPath> paths)
	{
		return From(paths, false);
	}

	/// <summary>
	/// Materializes and validates an origin set from an input sequence.
	/// </summary>
	/// <param name="paths">
	/// The input paths; null entries are ignored and every retained path must be valid.
	/// </param>
	/// <param name="isUnknown">
	/// Whether the set may also contain unknown origins.
	/// </param>
	/// <returns>
	/// A deterministically ordered origin set.
	/// </returns>
	/// <exception cref="ArgumentException">
	/// A retained path is not valid.
	/// </exception>
	internal static OriginSet From(IEnumerable<OriginPath> paths, bool isUnknown)
	{
		var materialized = paths
			.Where(path => path is not null)
			.OrderBy(path => path!.CanonicalKey, StringComparer.Ordinal)
			.Distinct()
			.ToImmutableArray();
		if (materialized.Any(path => !path.IsValid))
		{
			throw new ArgumentException("Origin paths in a set must be valid.", nameof(paths));
		}

		return new OriginSet(materialized, isUnknown);
	}

	/// <summary>
	/// Adds one path to the set and returns the normalized result.
	/// </summary>
	/// <param name="path">
	/// The path to add; it must be valid for the resulting set to close.
	/// </param>
	/// <returns>
	/// A new origin set containing the added path and preserving the unknown flag.
	/// </returns>
	internal OriginSet Add(OriginPath path)
	{
		return From(_paths.Add(path), IsUnknown);
	}

	/// <summary>
	/// Unions this origin set with another origin set.
	/// </summary>
	/// <param name="other">
	/// The origin set to merge; read but not mutated.
	/// </param>
	/// <returns>
	/// A normalized set containing both path collections and unknown flags.
	/// </returns>
	internal OriginSet Union(OriginSet other)
	{
		ArgumentNullException.ThrowIfNull(other);

		return From(_paths.Concat(other._paths), IsUnknown || other.IsUnknown);
	}

	/// <summary>
	/// Intersects this origin set with another origin set.
	/// </summary>
	/// <param name="other">
	/// The origin set to intersect with; read but not mutated.
	/// </param>
	/// <returns>
	/// An unknown set when either input is unknown; otherwise the common paths.
	/// </returns>
	internal OriginSet Intersect(OriginSet other)
	{
		ArgumentNullException.ThrowIfNull(other);

		if (IsUnknown || other.IsUnknown)
		{
			return Unknown;
		}

		return From(_paths.Where(other._paths.Contains), false);
	}

	/// <summary>
	/// Checks whether the exact path is present in the set.
	/// </summary>
	/// <param name="path">
	/// The path to look up.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the path is present.
	/// </returns>
	internal bool Contains(OriginPath path)
	{
		return _paths.Contains(path);
	}

	/// <summary>
	/// Checks whether the two origin sets may share any overlapping path.
	/// </summary>
	/// <param name="other">
	/// The origin set to compare against; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the sets overlap or conservatively may overlap.
	/// </returns>
	internal bool Overlaps(OriginSet other)
	{
		ArgumentNullException.ThrowIfNull(other);

		if (IsUnknown || other.IsUnknown)
		{
			if (!IsEmpty && !other.IsEmpty)
			{
				return true;
			}

			return IsUnknown && other.IsUnknown;
		}

		return _paths.Any(left => other._paths.Any(right => left.Overlaps(right)));
	}

	/// <summary>
	/// Checks whether this origin set covers every origin required by another set.
	/// </summary>
	/// <param name="required">
	/// The required origin set; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when this set is unknown or contains every required path.
	/// </returns>
	internal bool Covers(OriginSet required)
	{
		ArgumentNullException.ThrowIfNull(required);

		if (IsUnknown)
		{
			return true;
		}

		return !required.IsUnknown && required._paths.All(_paths.Contains);
	}

	/// <summary>
	/// Checks structural equality of two origin sets.
	/// </summary>
	/// <param name="other">
	/// The origin set to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both sets have the same unknown flag and paths.
	/// </returns>
	public bool Equals(OriginSet? other)
	{
		return other is not null && IsUnknown == other.IsUnknown && _paths.SequenceEqual(other._paths);
	}

	/// <summary>
	/// Checks equality against an arbitrary object.
	/// </summary>
	/// <param name="obj">
	/// The object to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="obj"/> is an equal origin set.
	/// </returns>
	public override bool Equals(object? obj)
	{
		return Equals(obj as OriginSet);
	}

	/// <summary>
	/// Computes a deterministic hash code for the origin set.
	/// </summary>
	/// <returns>
	/// A hash code combining the unknown flag and canonical path keys.
	/// </returns>
	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(IsUnknown);

		foreach (var path in _paths)
		{
			hash.Add(path.CanonicalKey, StringComparer.Ordinal);
		}

		return hash.ToHashCode();
	}
}
