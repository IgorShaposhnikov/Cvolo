using System.Collections.Immutable;
using System.Text;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Identity of a logical owner responsibility, distinct from physical storage.
/// </summary>
internal readonly record struct OwnerIdentity(string Kind, string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Kind) && !string.IsNullOrWhiteSpace(Key);
	}

	/// <summary>
	/// Formats the owner identity as its kind and key pair.
	/// </summary>
	/// <returns>
	/// The canonical text "Kind:Key" used for deterministic ordering.
	/// </returns>
	public override string ToString()
	{
		return Kind + ":" + Key;
	}
}

/// <summary>
/// Identity of an allocated or formed resource tracked across transfers.
/// </summary>
internal readonly record struct ResourceIdentity(string Kind, string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Kind) && !string.IsNullOrWhiteSpace(Key);
	}
}

/// <summary>
/// Identity of a borrow dependency created by one evaluated borrow event.
/// </summary>
internal readonly record struct BorrowIdentity(string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Key);
	}
}

/// <summary>
/// Identity of an owner transfer obligation recorded by one outcome.
/// </summary>
internal readonly record struct TransferIdentity(string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Key);
	}
}

/// <summary>
/// Identity of a retention dependency attached to a returned or retained value.
/// </summary>
internal readonly record struct RetentionIdentity(string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Key);
	}
}

/// <summary>
/// Identity of a logical obligation opened or discharged by a replacement.
/// </summary>
internal readonly record struct ObligationIdentity(string Kind, string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Kind) && !string.IsNullOrWhiteSpace(Key);
	}
}

/// <summary>
/// Identity of an SSA or logical value carried by a retention effect.
/// </summary>
internal readonly record struct ValueIdentity(string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Key);
	}
}

/// <summary>
/// Identity of an approved escape or retention boundary.
/// </summary>
internal readonly record struct BoundaryIdentity(string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Key);
	}
}

/// <summary>
/// A dependency fact that can be invalidated by an effect.
/// </summary>
internal readonly record struct DependencyIdentity(string Key)
{
	internal bool IsValid
	{
		get => !string.IsNullOrWhiteSpace(Key);
	}
}

/// <summary>
/// A finite dependency set with an explicit unknown alternative.
/// </summary>
internal sealed class DependencySet : IEquatable<DependencySet>
{
	private readonly ImmutableArray<DependencyIdentity> _items;

	/// <summary>
	/// Creates a dependency set over the supplied materialized identities.
	/// </summary>
	/// <param name="items">
	/// The ordered dependency identities held by the set.
	/// </param>
	/// <param name="isUnknown">
	/// Whether the set also admits unknown dependencies.
	/// </param>
	private DependencySet(ImmutableArray<DependencyIdentity> items, bool isUnknown)
	{
		_items = items;
		IsUnknown = isUnknown;
	}

	internal static DependencySet Empty { get; } = new([], false);

	internal static DependencySet Unknown { get; } = new([], true);

	internal ImmutableArray<DependencyIdentity> Items
	{
		get => _items;
	}

	internal bool IsUnknown { get; }

	internal bool IsEmpty => !IsUnknown && _items.IsEmpty;

	internal string CanonicalKey
	{
		get => IsUnknown ? "*" : string.Join(',', _items.Select(item => item.Key));
	}

	internal bool IsClosed
	{
		get => _items.All(item => item.IsValid);
	}

	/// <summary>
	/// Creates a closed dependency set from the supplied identities.
	/// </summary>
	/// <param name="items">
	/// The dependency identities to include.
	/// </param>
	/// <returns>
	/// A deterministically ordered closed dependency set.
	/// </returns>
	internal static DependencySet Of(params DependencyIdentity[] items)
	{
		return From(items, false);
	}

	/// <summary>
	/// Materializes and validates a dependency set from an input sequence.
	/// </summary>
	/// <param name="items">
	/// The dependency identities to include; each must be valid.
	/// </param>
	/// <param name="isUnknown">
	/// Whether the set also admits unknown dependencies.
	/// </param>
	/// <returns>
	/// A deterministically ordered dependency set.
	/// </returns>
	/// <exception cref="ArgumentException">
	/// An included dependency identity is not valid.
	/// </exception>
	internal static DependencySet From(IEnumerable<DependencyIdentity> items, bool isUnknown)
	{
		var materialized = items
			.OrderBy(item => item.Key, StringComparer.Ordinal)
			.Distinct()
			.ToImmutableArray();
		if (materialized.Any(item => !item.IsValid))
		{
			throw new ArgumentException("Dependency identities must be non-empty.", nameof(items));
		}

		return new DependencySet(materialized, isUnknown);
	}

	/// <summary>
	/// Unions this dependency set with another dependency set.
	/// </summary>
	/// <param name="other">
	/// The dependency set to merge; read but not mutated.
	/// </param>
	/// <returns>
	/// A normalized set containing both dependency collections and unknown flags.
	/// </returns>
	internal DependencySet Union(DependencySet other)
	{
		ArgumentNullException.ThrowIfNull(other);

		return From(_items.Concat(other._items), IsUnknown || other.IsUnknown);
	}

	/// <summary>
	/// Checks whether the exact dependency identity is present in the set.
	/// </summary>
	/// <param name="item">
	/// The dependency identity to look up.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the identity is present.
	/// </returns>
	internal bool Contains(DependencyIdentity item)
	{
		return _items.Contains(item);
	}

	/// <summary>
	/// Checks whether two dependency sets may share any dependency identity.
	/// </summary>
	/// <param name="other">
	/// The dependency set to compare against; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the sets intersect or conservatively may intersect.
	/// </returns>
	internal bool Intersects(DependencySet other)
	{
		ArgumentNullException.ThrowIfNull(other);

		if (IsUnknown || other.IsUnknown)
		{
			if (!IsEmpty || !other.IsEmpty)
			{
				return true;
			}

			return IsUnknown && other.IsUnknown;
		}

		return _items.Any(other._items.Contains);
	}

	/// <summary>
	/// Checks whether this dependency set covers every dependency required by another set.
	/// </summary>
	/// <param name="required">
	/// The required dependency set; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when this set is unknown or contains every required item.
	/// </returns>
	internal bool Covers(DependencySet required)
	{
		if (IsUnknown)
		{
			return true;
		}

		if (required.IsUnknown)
		{
			return false;
		}

		return required._items.All(_items.Contains);
	}

	/// <summary>
	/// Checks structural equality of two dependency sets.
	/// </summary>
	/// <param name="other">
	/// The dependency set to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both sets have the same unknown flag and items.
	/// </returns>
	public bool Equals(DependencySet? other)
	{
		return other is not null && IsUnknown == other.IsUnknown && _items.SequenceEqual(other._items);
	}

	/// <summary>
	/// Checks equality against an arbitrary object.
	/// </summary>
	/// <param name="obj">
	/// The object to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="obj"/> is an equal dependency set.
	/// </returns>
	public override bool Equals(object? obj)
	{
		return Equals(obj as DependencySet);
	}

	/// <summary>
	/// Computes a deterministic hash code for the dependency set.
	/// </summary>
	/// <returns>
	/// A hash code combining the unknown flag and dependency keys.
	/// </returns>
	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(IsUnknown);

		foreach (var item in _items)
		{
			hash.Add(item.Key, StringComparer.Ordinal);
		}

		return hash.ToHashCode();
	}
}

/// <summary>
/// Finite set of owner identities with deterministic identity.
/// </summary>
internal sealed class OwnerSet : IEquatable<OwnerSet>
{
	private readonly ImmutableArray<OwnerIdentity> _owners;

	/// <summary>
	/// Creates an owner set over the supplied materialized owners.
	/// </summary>
	/// <param name="owners">
	/// The ordered owner identities held by the set.
	/// </param>
	private OwnerSet(ImmutableArray<OwnerIdentity> owners)
	{
		_owners = owners;
	}

	internal static OwnerSet Empty { get; } = new([]);

	internal ImmutableArray<OwnerIdentity> Owners
	{
		get => _owners;
	}

	internal bool IsClosed
	{
		get => _owners.All(owner => owner.IsValid);
	}

	/// <summary>
	/// Creates a single-owner set containing the supplied owner identity.
	/// </summary>
	/// <param name="owner">
	/// The owner identity to include.
	/// </param>
	/// <returns>
	/// A set containing only the supplied owner.
	/// </returns>
	internal static OwnerSet Of(OwnerIdentity owner)
	{
		return new OwnerSet([owner]);
	}

	/// <summary>
	/// Materializes and validates an owner set from an input sequence.
	/// </summary>
	/// <param name="owners">
	/// The owner identities to include; each must be valid.
	/// </param>
	/// <returns>
	/// A deterministically ordered owner set.
	/// </returns>
	/// <exception cref="ArgumentException">
	/// An included owner identity is not valid.
	/// </exception>
	internal static OwnerSet Of(IEnumerable<OwnerIdentity> owners)
	{
		var materialized = owners
			.OrderBy(owner => owner.ToString(), StringComparer.Ordinal)
			.Distinct()
			.ToImmutableArray();
		if (materialized.Any(owner => !owner.IsValid))
		{
			throw new ArgumentException("Owner identities must be non-empty.", nameof(owners));
		}

		return new OwnerSet(materialized);
	}

	/// <summary>
	/// Checks whether the exact owner identity is present in the set.
	/// </summary>
	/// <param name="owner">
	/// The owner identity to look up.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the owner is present.
	/// </returns>
	internal bool Contains(OwnerIdentity owner)
	{
		return _owners.Contains(owner);
	}

	/// <summary>
	/// Checks whether two owner sets share any owner identity.
	/// </summary>
	/// <param name="other">
	/// The owner set to compare against; read but not mutated.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when at least one owner appears in both sets.
	/// </returns>
	internal bool Overlaps(OwnerSet other)
	{
		ArgumentNullException.ThrowIfNull(other);

		return _owners.Any(other._owners.Contains);
	}

	/// <summary>
	/// Checks structural equality of two owner sets.
	/// </summary>
	/// <param name="other">
	/// The owner set to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both sets contain the same ordered owners.
	/// </returns>
	public bool Equals(OwnerSet? other)
	{
		return other is not null && _owners.SequenceEqual(other._owners);
	}

	/// <summary>
	/// Checks equality against an arbitrary object.
	/// </summary>
	/// <param name="obj">
	/// The object to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="obj"/> is an equal owner set.
	/// </returns>
	public override bool Equals(object? obj)
	{
		return Equals(obj as OwnerSet);
	}

	/// <summary>
	/// Computes a deterministic hash code for the owner set.
	/// </summary>
	/// <returns>
	/// A hash code combining every owner identity.
	/// </returns>
	public override int GetHashCode()
	{
		var hash = new HashCode();

		foreach (var owner in _owners)
		{
			hash.Add(owner);
		}

		return hash.ToHashCode();
	}
}

/// <summary>
/// Kind of typed semantic effect attached to an operation contract.
/// </summary>
internal enum EffectKind
{
	/// <summary>
	/// The operation reads the selected places.
	/// </summary>
	Read,

	/// <summary>
	/// The operation writes the selected places.
	/// </summary>
	Write,

	/// <summary>
	/// The operation initializes the selected places for an owner.
	/// </summary>
	Initialize,

	/// <summary>
	/// The operation moves owner responsibilities to a destination role.
	/// </summary>
	Move,

	/// <summary>
	/// The operation replaces obligations at the selected places.
	/// </summary>
	Replace,

	/// <summary>
	/// The operation destroys an owner resource.
	/// </summary>
	Destroy,

	/// <summary>
	/// The operation creates a borrow capability over the selected places.
	/// </summary>
	Borrow,

	/// <summary>
	/// The operation uses an existing borrow dependency.
	/// </summary>
	UseBorrow,

	/// <summary>
	/// The operation retains or escapes a value to a boundary.
	/// </summary>
	RetainOrEscape,

	/// <summary>
	/// The operation invalidates dependency facts.
	/// </summary>
	Invalidate,

	/// <summary>
	/// The operation calls a boundary contract.
	/// </summary>
	Call,

	/// <summary>
	/// The operation has conservative unknown effects.
	/// </summary>
	Unknown
}

/// <summary>
/// Role of the destination receiving an owner move effect.
/// </summary>
internal enum DestinationRole
{
	/// <summary>
	/// The destination is local storage.
	/// </summary>
	LocalStorage,

	/// <summary>
	/// The destination is the callable receiver.
	/// </summary>
	Receiver,

	/// <summary>
	/// The destination is a callable parameter.
	/// </summary>
	Parameter,

	/// <summary>
	/// The destination is the callable return value.
	/// </summary>
	ReturnValue,

	/// <summary>
	/// The destination is a composite projection.
	/// </summary>
	CompositeProjection,

	/// <summary>
	/// The destination is an external boundary.
	/// </summary>
	ExternalBoundary
}

/// <summary>
/// Kind of capability established by a borrow effect or requirement.
/// </summary>
internal enum CapabilityKind
{
	/// <summary>
	/// The capability permits reading the borrowed place.
	/// </summary>
	Read,

	/// <summary>
	/// The capability permits writing the borrowed place.
	/// </summary>
	Write,

	/// <summary>
	/// The capability permits initializing the borrowed place.
	/// </summary>
	Initialize,

	/// <summary>
	/// The capability permits moving the borrowed place.
	/// </summary>
	Move,

	/// <summary>
	/// The capability permits borrowing the place.
	/// </summary>
	Borrow,

	/// <summary>
	/// The capability permits destroying the borrowed resource.
	/// </summary>
	Destroy,

	/// <summary>
	/// The capability permits replacing the borrowed obligation.
	/// </summary>
	Replace,

	/// <summary>
	/// The capability permits calling through the borrowed handle.
	/// </summary>
	Call
}

/// <summary>
/// Exact or may-set boundary target of a call. Unknown target remains explicit.
/// </summary>
internal sealed record BoundTarget(OriginSet Targets, string ContractKey)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(ContractKey))
			{
				return false;
			}

			return Targets is { IsClosed: true };
		}
	}
}

/// <summary>
/// Boundary contract responsibility attached to a call effect.
/// </summary>
internal sealed record EffectBoundaryContract(string Key, bool IsClosed, bool AllowsNormalReturn, bool AllowsApprovedFailure)
{
	/// <summary>
	/// Creates a closed boundary contract with the supplied allowances.
	/// </summary>
	/// <param name="key">
	/// The canonical contract key.
	/// </param>
	/// <param name="allowsNormalReturn">
	/// Whether the contract permits an ordinary return.
	/// </param>
	/// <param name="allowsApprovedFailure">
	/// Whether the contract permits an approved failure edge.
	/// </param>
	/// <returns>
	/// A closed boundary contract.
	/// </returns>
	internal static EffectBoundaryContract Closed(string key, bool allowsNormalReturn = true, bool allowsApprovedFailure = false)
	{
		return new EffectBoundaryContract(key, true, allowsNormalReturn, allowsApprovedFailure);
	}
}

/// <summary>
/// Base type for ordered typed semantic effect variants. Unknown is a
/// conservative accessible-origin effect, never an identity or empty effect.
/// </summary>
internal abstract record Effect
{
	internal abstract EffectKind Kind { get; }

	internal abstract OriginSet Targets { get; }

	internal abstract bool IsClosed { get; }

	internal virtual DependencySet InvalidatedDependencies
	{
		get => DependencySet.Empty;
	}

	internal abstract string CanonicalKey { get; }
}

/// <summary>
/// Effect that reads the selected places.
/// </summary>
internal sealed record Read(OriginSet Places) : Effect
{
	internal override EffectKind Kind => EffectKind.Read;

	internal override OriginSet Targets
	{
		get => Places;
	}

	internal override bool IsClosed => Places is { IsClosed: true };

	internal override string CanonicalKey
	{
		get => "read:" + OriginSetKey(Places);
	}

	/// <summary>
	/// Formats an origin set as its canonical path list or unknown marker.
	/// </summary>
	/// <param name="set">
	/// The origin set to format; read but not mutated.
	/// </param>
	/// <returns>
	/// The canonical origin set key.
	/// </returns>
	internal static string OriginSetKey(OriginSet set)
	{
		return set.IsUnknown ? "*" : string.Join(',', set.Paths.Select(path => path.CanonicalKey));
	}
}

/// <summary>
/// Effect that writes the selected places.
/// </summary>
internal sealed record Write(OriginSet Places) : Effect
{
	internal override EffectKind Kind => EffectKind.Write;

	internal override OriginSet Targets
	{
		get => Places;
	}

	internal override bool IsClosed => Places is { IsClosed: true };

	internal override string CanonicalKey
	{
		get => "write:" + Read.OriginSetKey(Places);
	}
}

/// <summary>
/// Effect that initializes the selected places for an optional owner.
/// </summary>
internal sealed record Initialize(OriginSet Places, OwnerIdentity? Owner) : Effect
{
	internal override EffectKind Kind => EffectKind.Initialize;

	internal override OriginSet Targets
	{
		get => Places;
	}

	internal override bool IsClosed
	{
		get
		{
			if (Places is not { IsClosed: true })
			{
				return false;
			}

			if (Owner is null)
			{
				return true;
			}

			return Owner.Value.IsValid;
		}
	}

	internal override string CanonicalKey
	{
		get => "init:" + Read.OriginSetKey(Places) + ":" + (Owner?.ToString() ?? "-");
	}
}

/// <summary>
/// Effect that moves owner responsibilities to a destination role.
/// </summary>
internal sealed record Move(OwnerSet SourceOwners, DestinationRole DestinationRole) : Effect
{
	/// <summary>
	/// Creates a move effect for one source owner.
	/// </summary>
	/// <param name="source">
	/// The owner identity being moved.
	/// </param>
	/// <param name="destinationRole">
	/// The role receiving the owner responsibility.
	/// </param>
	internal Move(OwnerIdentity source, DestinationRole destinationRole)
		: this(OwnerSet.Of(source), destinationRole)
	{
	}

	internal override EffectKind Kind => EffectKind.Move;

	internal override OriginSet Targets
	{
		get => OriginSet.Empty;
	}

	internal override bool IsClosed
	{
		get
		{
			if (SourceOwners is not { IsClosed: true })
			{
				return false;
			}

			return Enum.IsDefined(DestinationRole);
		}
	}

	internal override string CanonicalKey
	{
		get => "move:" + DestinationRole + ":" + string.Join(',', SourceOwners.Owners.Select(owner => owner.ToString()));
	}
}

/// <summary>
/// Effect that replaces old obligations with new obligations at the selected places.
/// </summary>
internal sealed record Replace(OriginSet Places, ObligationIdentity OldObligation, ObligationIdentity NewObligation) : Effect
{
	internal override EffectKind Kind => EffectKind.Replace;

	internal override OriginSet Targets
	{
		get => Places;
	}

	internal override bool IsClosed
	{
		get
		{
			if (Places is not { IsClosed: true })
			{
				return false;
			}

			if (!OldObligation.IsValid)
			{
				return false;
			}

			return NewObligation.IsValid;
		}
	}

	internal override string CanonicalKey
	{
		get => "replace:" + Read.OriginSetKey(Places) + ":" + OldObligation + "->" + NewObligation;
	}
}

/// <summary>
/// Effect that destroys an owner resource.
/// </summary>
internal sealed record Destroy(OwnerIdentity Owner, ResourceIdentity Resource) : Effect
{
	internal override EffectKind Kind => EffectKind.Destroy;

	internal override OriginSet Targets
	{
		get => OriginSet.Empty;
	}

	internal override bool IsClosed => Owner.IsValid && Resource.IsValid;

	internal override string CanonicalKey
	{
		get => "destroy:" + Owner + ":" + Resource;
	}
}

/// <summary>
/// Effect that creates a borrow capability over selected places.
/// </summary>
internal sealed record Borrow(OriginSet Places, CapabilityKind Capability, BorrowIdentity BorrowIdentity) : Effect
{
	internal override EffectKind Kind => EffectKind.Borrow;

	internal override OriginSet Targets
	{
		get => Places;
	}

	internal override bool IsClosed
	{
		get
		{
			if (Places is not { IsClosed: true })
			{
				return false;
			}

			if (!Enum.IsDefined(Capability))
			{
				return false;
			}

			return BorrowIdentity.IsValid;
		}
	}

	internal override string CanonicalKey
	{
		get => "borrow:" + Capability + ":" + BorrowIdentity.Key + ":" + Read.OriginSetKey(Places);
	}
}

/// <summary>
/// Effect that uses an existing borrow dependency.
/// </summary>
internal sealed record UseBorrow(BorrowIdentity BorrowIdentity) : Effect
{
	internal override EffectKind Kind => EffectKind.UseBorrow;

	internal override OriginSet Targets
	{
		get => OriginSet.Empty;
	}

	internal override bool IsClosed => BorrowIdentity.IsValid;

	internal override string CanonicalKey
	{
		get => "use-borrow:" + BorrowIdentity.Key;
	}
}

/// <summary>
/// Effect that retains or escapes a value to a boundary identity.
/// </summary>
internal sealed record RetainOrEscape(ValueIdentity Value, BoundaryIdentity DestinationBoundary) : Effect
{
	internal override EffectKind Kind => EffectKind.RetainOrEscape;

	internal override OriginSet Targets
	{
		get => OriginSet.Empty;
	}

	internal override bool IsClosed => Value.IsValid && DestinationBoundary.IsValid;

	internal override string CanonicalKey
	{
		get => "retain:" + Value.Key + ":" + DestinationBoundary.Key;
	}
}

/// <summary>
/// Effect that invalidates dependency facts.
/// </summary>
internal sealed record Invalidate(DependencySet Dependencies) : Effect
{
	internal override EffectKind Kind => EffectKind.Invalidate;

	internal override OriginSet Targets
	{
		get => OriginSet.Empty;
	}

	internal override bool IsClosed => Dependencies is { IsClosed: true };

	internal override DependencySet InvalidatedDependencies
	{
		get => Dependencies;
	}

	internal override string CanonicalKey
	{
		get => "invalidate:" + (Dependencies.IsUnknown ? "*" : string.Join(',', Dependencies.Items.Select(item => item.Key)));
	}
}

/// <summary>
/// Effect that calls a boundary contract with a bound target.
/// </summary>
internal sealed record Call(BoundTarget Target, EffectBoundaryContract Contract) : Effect
{
	internal override EffectKind Kind => EffectKind.Call;

	internal override OriginSet Targets
	{
		get => Target.Targets;
	}

	internal override bool IsClosed => Target is { IsClosed: true } && Contract is { IsClosed: true };

	internal override string CanonicalKey
	{
		get => "call:" + Contract.Key + ":" + Target.ContractKey + ":" + Read.OriginSetKey(Target.Targets);
	}
}

/// <summary>
/// Conservative unknown effect over accessible origins.
/// </summary>
internal sealed record Unknown(OriginSet ConservativeAccessibleOrigins) : Effect
{
	internal override EffectKind Kind => EffectKind.Unknown;

	internal override OriginSet Targets
	{
		get => ConservativeAccessibleOrigins;
	}

	internal override bool IsClosed => ConservativeAccessibleOrigins is { IsClosed: true };

	internal override string CanonicalKey
	{
		get => "unknown:" + Read.OriginSetKey(ConservativeAccessibleOrigins);
	}
}

/// <summary>
/// Ordered typed effect identity attached to an operation contract.
/// </summary>
internal sealed record EffectEvent(string Identity, Effect Effect)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Identity))
			{
				return false;
			}

			if (Effect is null)
			{
				return false;
			}

			return Effect.IsClosed;
		}
	}
}

/// <summary>
/// A closed, deterministic set of may effects. Duplicate events collapse,
/// while unknown effects retain their conservative accessible origin set.
/// </summary>
internal sealed class EffectSet : IEquatable<EffectSet>
{
	private readonly ImmutableArray<Effect> _effects;

	/// <summary>
	/// Creates an effect set over the supplied materialized effects.
	/// </summary>
	/// <param name="effects">
	/// The ordered distinct effects held by the set.
	/// </param>
	private EffectSet(ImmutableArray<Effect> effects)
	{
		_effects = effects;
	}

	internal static EffectSet Empty { get; } = new([]);

	internal ImmutableArray<Effect> Effects
	{
		get => _effects;
	}

	internal bool IsEmpty => _effects.IsEmpty;

	internal bool IsClosed
	{
		get => _effects.All(effect => effect is not null && effect.IsClosed);
	}

	internal bool ContainsUnknown
	{
		get => _effects.Any(effect => effect is Unknown);
	}

	/// <summary>
	/// Creates an effect set from the supplied effects.
	/// </summary>
	/// <param name="effects">
	/// The effects to normalize and include.
	/// </param>
	/// <returns>
	/// A deterministically ordered effect set.
	/// </returns>
	internal static EffectSet Of(params Effect[] effects)
	{
		return From(effects);
	}

	/// <summary>
	/// Normalizes and materializes an effect set from an input sequence.
	/// </summary>
	/// <param name="effects">
	/// The effects to normalize; null entries are ignored and duplicates collapse
	/// by canonical key.
	/// </param>
	/// <returns>
	/// A deterministically ordered effect set.
	/// </returns>
	internal static EffectSet From(IEnumerable<Effect> effects)
	{
		var materialized = effects
			.Where(effect => effect is not null)
			.GroupBy(effect => effect.CanonicalKey, StringComparer.Ordinal)
			.Select(group => group.First())
			.OrderBy(effect => effect.CanonicalKey, StringComparer.Ordinal)
			.ToImmutableArray();

		return new EffectSet(materialized);
	}

	/// <summary>
	/// Adds one effect to the set and returns the normalized result.
	/// </summary>
	/// <param name="effect">
	/// The effect to add.
	/// </param>
	/// <returns>
	/// A new normalized effect set containing the added effect.
	/// </returns>
	internal EffectSet Add(Effect effect)
	{
		return From(_effects.Add(effect));
	}

	/// <summary>
	/// Unions this effect set with another effect set.
	/// </summary>
	/// <param name="other">
	/// The effect set to merge; read but not mutated.
	/// </param>
	/// <returns>
	/// A normalized set containing both effect collections.
	/// </returns>
	internal EffectSet Union(EffectSet other)
	{
		ArgumentNullException.ThrowIfNull(other);

		return From(_effects.Concat(other._effects));
	}

	/// <summary>
	/// Adds one effect to the set.
	/// </summary>
	/// <param name="effect">
	/// The effect to add.
	/// </param>
	/// <returns>
	/// A new normalized effect set containing the added effect.
	/// </returns>
	internal EffectSet Union(Effect effect)
	{
		return Add(effect);
	}

	internal DependencySet InvalidatedDependencies
	{
		get
		{
			if (_effects.IsEmpty)
			{
				return DependencySet.Empty;
			}

			var result = DependencySet.Empty;

			foreach (var effect in _effects.OfType<Invalidate>())
			{
				result = result.Union(effect.Dependencies);
			}

			return result;
		}
	}

	internal ImmutableArray<OriginPath> WrittenOrDestroyedOrigins
	{
		get
		{
			return _effects
				.SelectMany(effect => effect switch
				{
					Write write => write.Places.Paths,
					Initialize initialize => initialize.Places.Paths,
					Replace replace => replace.Places.Paths,
					Unknown unknown => unknown.ConservativeAccessibleOrigins.Paths,
					_ => []
				})
				.Distinct()
				.OrderBy(path => path.CanonicalKey, StringComparer.Ordinal)
				.ToImmutableArray();
		}
	}

	internal ImmutableArray<OwnerIdentity> MovedOrDestroyedOwners
	{
		get
		{
			return _effects
				.SelectMany(effect => effect switch
				{
					Move move => move.SourceOwners.Owners,
					Destroy destroy => [destroy.Owner],
					_ => []
				})
				.Distinct()
				.ToImmutableArray();
		}
	}

	internal ImmutableArray<BorrowIdentity> UsedBorrows
	{
		get
		{
			return _effects
				.OfType<UseBorrow>()
				.Select(effect => effect.BorrowIdentity)
				.Distinct()
				.ToImmutableArray();
		}
	}

	/// <summary>
	/// Checks structural equality of two effect sets.
	/// </summary>
	/// <param name="other">
	/// The effect set to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when both sets contain the same ordered effects.
	/// </returns>
	public bool Equals(EffectSet? other)
	{
		return other is not null && _effects.SequenceEqual(other._effects);
	}

	/// <summary>
	/// Checks equality against an arbitrary object.
	/// </summary>
	/// <param name="obj">
	/// The object to compare against.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when <paramref name="obj"/> is an equal effect set.
	/// </returns>
	public override bool Equals(object? obj)
	{
		return Equals(obj as EffectSet);
	}

	/// <summary>
	/// Computes a deterministic hash code for the effect set.
	/// </summary>
	/// <returns>
	/// A hash code combining every effect canonical key.
	/// </returns>
	public override int GetHashCode()
	{
		var hash = new HashCode();

		foreach (var effect in _effects)
		{
			hash.Add(effect.CanonicalKey, StringComparer.Ordinal);
		}

		return hash.ToHashCode();
	}

	internal string CanonicalKey
	{
		get
		{
			var builder = new StringBuilder();

			foreach (var effect in _effects)
			{
				builder.Append(effect.CanonicalKey).Append(';');
			}

			return builder.ToString();
		}
	}
}

/// <summary>
/// Required predicate for a transfer contract. Preconditions are checked
/// before entry transfers and never inferred from a signature name.
/// </summary>
internal sealed record EffectPrecondition(string Predicate, OriginSet Subjects)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Predicate))
			{
				return false;
			}

			return Subjects is { IsClosed: true };
		}
	}
}

/// <summary>
/// Required proof or capability for a transfer event.
/// </summary>
internal sealed record EffectCapabilityRequirement(CapabilityKind Capability, OriginSet Subjects, string ProofKind)
{
	internal bool IsClosed
	{
		get
		{
			if (!Enum.IsDefined(Capability))
			{
				return false;
			}

			if (Subjects is not { IsClosed: true })
			{
				return false;
			}

			return !string.IsNullOrWhiteSpace(ProofKind);
		}
	}
}

/// <summary>
/// Explicit post-state fact established by an instruction contract.
/// </summary>
internal sealed record EffectFactChange(string Fact, OriginSet Subjects, bool Establishes)
{
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Fact))
			{
				return false;
			}

			return Subjects is { IsClosed: true };
		}
	}
}

/// <summary>
/// Explicit dependency invalidation recorded by an instruction contract.
/// </summary>
internal sealed record EffectInvalidation(DependencySet Dependencies)
{
	internal bool IsClosed => Dependencies is { IsClosed: true };
}

/// <summary>
/// Path accessors for the actual target origins of a semantic effect.
/// </summary>
internal static class EffectTargets
{
	/// <summary>
	/// Returns every actual path named by an effect. Owner-only effects are empty.
	/// </summary>
	internal static OriginSet Paths(Effect effect)
	{
		return effect.Targets;
	}
}
