using System.Collections.Immutable;
using System.Text;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Relative root of an effect target. Call-site substitution replaces the
/// root with actual evaluated origins while preserving projection structure.
/// </summary>
internal enum RelativeOriginKind
{
	Receiver,
	Parameter,
	Global,
	Capture,
	Fresh,
	TrustedExternalHandle
}

/// <summary>
/// One symbolic callable-relative root before instantiation at a call site.
/// </summary>
internal sealed record RelativeOrigin(RelativeOriginKind Kind, int Ordinal, string Name)
{
	internal bool IsValid => Enum.IsDefined(Kind) && Ordinal >= 0 && !string.IsNullOrWhiteSpace(Name);

	internal static RelativeOrigin ReceiverRoot(string name = "receiver")
	{
		return new RelativeOrigin(RelativeOriginKind.Receiver, 0, name);
	}

	internal static RelativeOrigin ParameterRoot(int ordinal, string name)
	{
		return new RelativeOrigin(RelativeOriginKind.Parameter, ordinal, name);
	}

	internal static RelativeOrigin GlobalRoot(string name)
	{
		return new RelativeOrigin(RelativeOriginKind.Global, 0, name);
	}

	internal static RelativeOrigin CaptureRoot(int ordinal, string name)
	{
		return new RelativeOrigin(RelativeOriginKind.Capture, ordinal, name);
	}

	internal static RelativeOrigin FreshRoot(int ordinal, string name)
	{
		return new RelativeOrigin(RelativeOriginKind.Fresh, ordinal, name);
	}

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
	Field,
	Element,
	VariantPayload,
	Dereference,
	Composite
}

/// <summary>
/// One logical projection edge with a bound semantic identity.
/// </summary>
internal sealed record OriginProjection(OriginProjectionKind Kind, string Identity)
{
	internal bool IsValid => Enum.IsDefined(Kind) && !string.IsNullOrWhiteSpace(Identity);
}

/// <summary>
/// A relative origin path composed of an exact root and typed projections.
/// </summary>
internal sealed record OriginPath(RelativeOrigin Root, ImmutableList<OriginProjection> Projections)
{
	internal bool IsValid => Root is { IsValid: true } && Projections is not null && Projections.All(projection => projection.IsValid);

	internal static OriginPath RootOnly(RelativeOrigin root)
	{
		return new OriginPath(root, ImmutableList<OriginProjection>.Empty);
	}

	internal static OriginPath Receiver(string name = "receiver")
	{
		return RootOnly(RelativeOrigin.ReceiverRoot(name));
	}

	internal static OriginPath Parameter(int ordinal, string name)
	{
		return RootOnly(RelativeOrigin.ParameterRoot(ordinal, name));
	}

	internal static OriginPath Global(string name)
	{
		return RootOnly(RelativeOrigin.GlobalRoot(name));
	}

	internal static OriginPath Capture(int ordinal, string name)
	{
		return RootOnly(RelativeOrigin.CaptureRoot(ordinal, name));
	}

	internal static OriginPath Fresh(int ordinal, string name)
	{
		return RootOnly(RelativeOrigin.FreshRoot(ordinal, name));
	}

	internal static OriginPath TrustedExternal(string name)
	{
		return RootOnly(RelativeOrigin.TrustedExternalHandleRoot(name));
	}

	internal OriginPath Append(OriginProjection projection)
	{
		if (!projection.IsValid)
			throw new ArgumentException("Origin projection must carry a defined kind and identity.", nameof(projection));

		return this with { Projections = Projections.Add(projection) };
	}

	internal OriginPath Append(OriginProjectionKind kind, string identity)
	{
		return Append(new OriginProjection(kind, identity));
	}

	internal bool IsSameOrDescendantOf(OriginPath ancestor)
	{
		if (Root != ancestor.Root || ancestor.Projections.Count > Projections.Count)
			return false;

		for (var index = 0; index < ancestor.Projections.Count; index++)
		{
			if (!Projections[index].Equals(ancestor.Projections[index]))
				return false;
		}

		return true;
	}

	internal bool Overlaps(OriginPath other)
	{
		return IsSameOrDescendantOf(other) || other.IsSameOrDescendantOf(this);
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

	private OriginSet(ImmutableArray<OriginPath> paths, bool isUnknown)
	{
		_paths = paths;
		IsUnknown = isUnknown;
	}

	internal static OriginSet Empty { get; } = new([], false);

	internal static OriginSet Unknown { get; } = new([], true);

	internal ImmutableArray<OriginPath> Paths => _paths;

	internal bool IsUnknown { get; }

	internal bool IsEmpty => !IsUnknown && _paths.IsEmpty;

	internal string CanonicalKey => IsUnknown ? "*" : string.Join(',', _paths.Select(path => path.CanonicalKey));

	internal bool IsClosed => (!IsUnknown || _paths.All(path => path.IsValid)) && _paths.All(path => path.IsValid);

	internal static OriginSet Of(params OriginPath[] paths)
	{
		return From(paths, false);
	}

	internal static OriginSet Of(IEnumerable<OriginPath> paths)
	{
		return From(paths, false);
	}

	internal static OriginSet From(IEnumerable<OriginPath> paths, bool isUnknown)
	{
		var materialized = paths.Where(path => path is not null).OrderBy(path => path!.CanonicalKey, StringComparer.Ordinal)
			.Distinct().ToImmutableArray();
		if (materialized.Any(path => !path.IsValid))
			throw new ArgumentException("Origin paths in a set must be valid.", nameof(paths));

		return new OriginSet(materialized, isUnknown);
	}

	internal OriginSet Add(OriginPath path)
	{
		return From(_paths.Add(path), IsUnknown);
	}

	internal OriginSet Union(OriginSet other)
	{
		ArgumentNullException.ThrowIfNull(other);
		return From(_paths.Concat(other._paths), IsUnknown || other.IsUnknown);
	}

	internal OriginSet Intersect(OriginSet other)
	{
		ArgumentNullException.ThrowIfNull(other);
		if (IsUnknown || other.IsUnknown)
			return Unknown;

		return From(_paths.Where(other._paths.Contains), false);
	}

	internal bool Contains(OriginPath path)
	{
		return _paths.Contains(path);
	}

	internal bool Overlaps(OriginSet other)
	{
		ArgumentNullException.ThrowIfNull(other);
		if (IsUnknown || other.IsUnknown)
			return !IsEmpty && !other.IsEmpty || IsUnknown && other.IsUnknown;

		return _paths.Any(left => other._paths.Any(right => left.Overlaps(right)));
	}

	internal bool Covers(OriginSet required)
	{
		ArgumentNullException.ThrowIfNull(required);
		if (IsUnknown)
			return true;

		return !required.IsUnknown && required._paths.All(_paths.Contains);
	}

	public bool Equals(OriginSet? other)
	{
		return other is not null && IsUnknown == other.IsUnknown && _paths.SequenceEqual(other._paths);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as OriginSet);
	}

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
