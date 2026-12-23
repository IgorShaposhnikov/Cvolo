using System.Collections.Immutable;
using System.Text;

namespace Cvolo.Analysis.Effects;

/// <summary>
/// Identity of a logical owner responsibility, distinct from physical storage.
/// </summary>
internal readonly record struct OwnerIdentity(string Kind, string Key)
{
	internal bool IsValid => !string.IsNullOrWhiteSpace(Kind) && !string.IsNullOrWhiteSpace(Key);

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
	internal bool IsValid => !string.IsNullOrWhiteSpace(Kind) && !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// Identity of a borrow dependency created by one evaluated borrow event.
/// </summary>
internal readonly record struct BorrowIdentity(string Key)
{
	internal bool IsValid => !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// Identity of an owner transfer obligation recorded by one outcome.
/// </summary>
internal readonly record struct TransferIdentity(string Key)
{
	internal bool IsValid => !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// Identity of a retention dependency attached to a returned or retained value.
/// </summary>
internal readonly record struct RetentionIdentity(string Key)
{
	internal bool IsValid => !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// Identity of a logical obligation opened or discharged by a replacement.
/// </summary>
internal readonly record struct ObligationIdentity(string Kind, string Key)
{
	internal bool IsValid => !string.IsNullOrWhiteSpace(Kind) && !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// Identity of an SSA or logical value carried by a retention effect.
/// </summary>
internal readonly record struct ValueIdentity(string Key)
{
	internal bool IsValid => !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// Identity of an approved escape or retention boundary.
/// </summary>
internal readonly record struct BoundaryIdentity(string Key)
{
	internal bool IsValid => !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// A dependency fact that can be invalidated by an effect.
/// </summary>
internal readonly record struct DependencyIdentity(string Key)
{
	internal bool IsValid => !string.IsNullOrWhiteSpace(Key);
}

/// <summary>
/// A finite dependency set with an explicit unknown alternative.
/// </summary>
internal sealed class DependencySet : IEquatable<DependencySet>
{
	private readonly ImmutableArray<DependencyIdentity> _items;

	private DependencySet(ImmutableArray<DependencyIdentity> items, bool isUnknown)
	{
		_items = items;
		IsUnknown = isUnknown;
	}

	internal static DependencySet Empty { get; } = new([], false);

	internal static DependencySet Unknown { get; } = new([], true);

	internal ImmutableArray<DependencyIdentity> Items => _items;

	internal bool IsUnknown { get; }

	internal bool IsEmpty => !IsUnknown && _items.IsEmpty;

	internal string CanonicalKey => IsUnknown ? "*" : string.Join(',', _items.Select(item => item.Key));

	internal bool IsClosed => _items.All(item => item.IsValid);

	internal static DependencySet Of(params DependencyIdentity[] items)
	{
		return From(items, false);
	}

	internal static DependencySet From(IEnumerable<DependencyIdentity> items, bool isUnknown)
	{
		var materialized = items.OrderBy(item => item.Key, StringComparer.Ordinal).Distinct().ToImmutableArray();
		if (materialized.Any(item => !item.IsValid))
			throw new ArgumentException("Dependency identities must be non-empty.", nameof(items));

		return new DependencySet(materialized, isUnknown);
	}

	internal DependencySet Union(DependencySet other)
	{
		ArgumentNullException.ThrowIfNull(other);
		return From(_items.Concat(other._items), IsUnknown || other.IsUnknown);
	}

	internal bool Contains(DependencyIdentity item)
	{
		return _items.Contains(item);
	}

	internal bool Intersects(DependencySet other)
	{
		ArgumentNullException.ThrowIfNull(other);
		if (IsUnknown || other.IsUnknown)
			return !IsEmpty || !other.IsEmpty || IsUnknown && other.IsUnknown;

		return _items.Any(other._items.Contains);
	}

	internal bool Covers(DependencySet required)
	{
		return IsUnknown || (!required.IsUnknown && required._items.All(_items.Contains));
	}

	public bool Equals(DependencySet? other)
	{
		return other is not null && IsUnknown == other.IsUnknown && _items.SequenceEqual(other._items);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as DependencySet);
	}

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

	private OwnerSet(ImmutableArray<OwnerIdentity> owners)
	{
		_owners = owners;
	}

	internal static OwnerSet Empty { get; } = new([]);

	internal ImmutableArray<OwnerIdentity> Owners => _owners;

	internal bool IsClosed => _owners.All(owner => owner.IsValid);

	internal static OwnerSet Of(OwnerIdentity owner)
	{
		return new OwnerSet([owner]);
	}

	internal static OwnerSet Of(IEnumerable<OwnerIdentity> owners)
	{
		var materialized = owners.OrderBy(owner => owner.ToString(), StringComparer.Ordinal).Distinct().ToImmutableArray();
		if (materialized.Any(owner => !owner.IsValid))
			throw new ArgumentException("Owner identities must be non-empty.", nameof(owners));

		return new OwnerSet(materialized);
	}

	internal bool Contains(OwnerIdentity owner)
	{
		return _owners.Contains(owner);
	}

	internal bool Overlaps(OwnerSet other)
	{
		ArgumentNullException.ThrowIfNull(other);
		return _owners.Any(other._owners.Contains);
	}

	public bool Equals(OwnerSet? other)
	{
		return other is not null && _owners.SequenceEqual(other._owners);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as OwnerSet);
	}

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

internal enum EffectKind
{
	Read,
	Write,
	Initialize,
	Move,
	Replace,
	Destroy,
	Borrow,
	UseBorrow,
	RetainOrEscape,
	Invalidate,
	Call,
	Unknown
}

internal enum DestinationRole
{
	LocalStorage,
	Receiver,
	Parameter,
	ReturnValue,
	CompositeProjection,
	ExternalBoundary
}

internal enum CapabilityKind
{
	Read,
	Write,
	Initialize,
	Move,
	Borrow,
	Destroy,
	Replace,
	Call
}

/// <summary>
/// Exact or may-set boundary target of a call. Unknown target remains explicit.
/// </summary>
internal sealed record BoundTarget(OriginSet Targets, string ContractKey)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(ContractKey) && Targets is { IsClosed: true };
}

/// <summary>
/// Boundary contract responsibility attached to a call effect.
/// </summary>
internal sealed record EffectBoundaryContract(string Key, bool IsClosed, bool AllowsNormalReturn, bool AllowsApprovedFailure)
{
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

	internal virtual DependencySet InvalidatedDependencies => DependencySet.Empty;

	internal abstract string CanonicalKey { get; }
}

internal sealed record Read(OriginSet Places) : Effect
{
	internal override EffectKind Kind => EffectKind.Read;
	internal override OriginSet Targets => Places;
	internal override bool IsClosed => Places is { IsClosed: true };
	internal override string CanonicalKey => "read:" + OriginSetKey(Places);

	internal static string OriginSetKey(OriginSet set)
	{
		return set.IsUnknown ? "*" : string.Join(',', set.Paths.Select(path => path.CanonicalKey));
	}
}

internal sealed record Write(OriginSet Places) : Effect
{
	internal override EffectKind Kind => EffectKind.Write;
	internal override OriginSet Targets => Places;
	internal override bool IsClosed => Places is { IsClosed: true };
	internal override string CanonicalKey => "write:" + Read.OriginSetKey(Places);
}

internal sealed record Initialize(OriginSet Places, OwnerIdentity? Owner) : Effect
{
	internal override EffectKind Kind => EffectKind.Initialize;
	internal override OriginSet Targets => Places;
	internal override bool IsClosed => Places is { IsClosed: true } && (Owner is null || Owner.Value.IsValid);
	internal override string CanonicalKey => "init:" + Read.OriginSetKey(Places) + ":" + (Owner?.ToString() ?? "-");
}

internal sealed record Move(OwnerSet SourceOwners, DestinationRole DestinationRole) : Effect
{
	internal Move(OwnerIdentity source, DestinationRole destinationRole)
		: this(OwnerSet.Of(source), destinationRole)
	{
	}

	internal override EffectKind Kind => EffectKind.Move;
	internal override OriginSet Targets => OriginSet.Empty;
	internal override bool IsClosed => SourceOwners is { IsClosed: true } && Enum.IsDefined(DestinationRole);
	internal override string CanonicalKey => "move:" + DestinationRole + ":" + string.Join(',', SourceOwners.Owners.Select(owner => owner.ToString()));
}

internal sealed record Replace(OriginSet Places, ObligationIdentity OldObligation, ObligationIdentity NewObligation) : Effect
{
	internal override EffectKind Kind => EffectKind.Replace;
	internal override OriginSet Targets => Places;
	internal override bool IsClosed => Places is { IsClosed: true } && OldObligation.IsValid && NewObligation.IsValid;
	internal override string CanonicalKey => "replace:" + Read.OriginSetKey(Places) + ":" + OldObligation + "->" + NewObligation;
}

internal sealed record Destroy(OwnerIdentity Owner, ResourceIdentity Resource) : Effect
{
	internal override EffectKind Kind => EffectKind.Destroy;
	internal override OriginSet Targets => OriginSet.Empty;
	internal override bool IsClosed => Owner.IsValid && Resource.IsValid;
	internal override string CanonicalKey => "destroy:" + Owner + ":" + Resource;
}

internal sealed record Borrow(OriginSet Places, CapabilityKind Capability, BorrowIdentity BorrowIdentity) : Effect
{
	internal override EffectKind Kind => EffectKind.Borrow;
	internal override OriginSet Targets => Places;
	internal override bool IsClosed => Places is { IsClosed: true } && Enum.IsDefined(Capability) && BorrowIdentity.IsValid;
	internal override string CanonicalKey => "borrow:" + Capability + ":" + BorrowIdentity.Key + ":" + Read.OriginSetKey(Places);
}

internal sealed record UseBorrow(BorrowIdentity BorrowIdentity) : Effect
{
	internal override EffectKind Kind => EffectKind.UseBorrow;
	internal override OriginSet Targets => OriginSet.Empty;
	internal override bool IsClosed => BorrowIdentity.IsValid;
	internal override string CanonicalKey => "use-borrow:" + BorrowIdentity.Key;
}

internal sealed record RetainOrEscape(ValueIdentity Value, BoundaryIdentity DestinationBoundary) : Effect
{
	internal override EffectKind Kind => EffectKind.RetainOrEscape;
	internal override OriginSet Targets => OriginSet.Empty;
	internal override bool IsClosed => Value.IsValid && DestinationBoundary.IsValid;
	internal override string CanonicalKey => "retain:" + Value.Key + ":" + DestinationBoundary.Key;
}

internal sealed record Invalidate(DependencySet Dependencies) : Effect
{
	internal override EffectKind Kind => EffectKind.Invalidate;
	internal override OriginSet Targets => OriginSet.Empty;
	internal override bool IsClosed => Dependencies is { IsClosed: true };
	internal override DependencySet InvalidatedDependencies => Dependencies;
	internal override string CanonicalKey => "invalidate:" + (Dependencies.IsUnknown ? "*" : string.Join(',', Dependencies.Items.Select(item => item.Key)));
}

internal sealed record Call(BoundTarget Target, EffectBoundaryContract Contract) : Effect
{
	internal override EffectKind Kind => EffectKind.Call;
	internal override OriginSet Targets => Target.Targets;
	internal override bool IsClosed => Target is { IsClosed: true } && Contract is { IsClosed: true };
	internal override string CanonicalKey => "call:" + Contract.Key + ":" + Target.ContractKey + ":" + Read.OriginSetKey(Target.Targets);
}

internal sealed record Unknown(OriginSet ConservativeAccessibleOrigins) : Effect
{
	internal override EffectKind Kind => EffectKind.Unknown;
	internal override OriginSet Targets => ConservativeAccessibleOrigins;
	internal override bool IsClosed => ConservativeAccessibleOrigins is { IsClosed: true };
	internal override string CanonicalKey => "unknown:" + Read.OriginSetKey(ConservativeAccessibleOrigins);
}

/// <summary>
/// Ordered typed effect identity attached to an operation contract.
/// </summary>
internal sealed record EffectEvent(string Identity, Effect Effect)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(Identity) && Effect is not null && Effect.IsClosed;
}

/// <summary>
/// A closed, deterministic set of may effects. Duplicate events collapse,
/// while unknown effects retain their conservative accessible origin set.
/// </summary>
internal sealed class EffectSet : IEquatable<EffectSet>
{
	private readonly ImmutableArray<Effect> _effects;

	private EffectSet(ImmutableArray<Effect> effects)
	{
		_effects = effects;
	}

	internal static EffectSet Empty { get; } = new([]);

	internal ImmutableArray<Effect> Effects => _effects;

	internal bool IsEmpty => _effects.IsEmpty;

	internal bool IsClosed => _effects.All(effect => effect is not null && effect.IsClosed);

	internal bool ContainsUnknown => _effects.Any(effect => effect is Unknown);

	internal static EffectSet Of(params Effect[] effects)
	{
		return From(effects);
	}

	internal static EffectSet From(IEnumerable<Effect> effects)
	{
		var materialized = effects.Where(effect => effect is not null)
			.GroupBy(effect => effect.CanonicalKey, StringComparer.Ordinal)
			.Select(group => group.First())
			.OrderBy(effect => effect.CanonicalKey, StringComparer.Ordinal)
			.ToImmutableArray();
		return new EffectSet(materialized);
	}

	internal EffectSet Add(Effect effect)
	{
		return From(_effects.Add(effect));
	}

	internal EffectSet Union(EffectSet other)
	{
		ArgumentNullException.ThrowIfNull(other);
		return From(_effects.Concat(other._effects));
	}

	internal EffectSet Union(Effect effect)
	{
		return Add(effect);
	}

	internal DependencySet InvalidatedDependencies
	{
		get
		{
			if (_effects.IsEmpty)
				return DependencySet.Empty;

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
			return _effects.SelectMany(effect => effect switch
			{
				Write write => write.Places.Paths,
				Initialize initialize => initialize.Places.Paths,
				Replace replace => replace.Places.Paths,
				Unknown unknown => unknown.ConservativeAccessibleOrigins.Paths,
				_ => []
			}).Distinct().OrderBy(path => path.CanonicalKey, StringComparer.Ordinal).ToImmutableArray();
		}
	}

	internal ImmutableArray<OwnerIdentity> MovedOrDestroyedOwners
	{
		get
		{
			return _effects.SelectMany(effect => effect switch
			{
				Move move => move.SourceOwners.Owners,
				Destroy destroy => [destroy.Owner],
				_ => []
			}).Distinct().ToImmutableArray();
		}
	}

	internal ImmutableArray<BorrowIdentity> UsedBorrows
	{
		get
		{
			return _effects.OfType<UseBorrow>().Select(effect => effect.BorrowIdentity).Distinct().ToImmutableArray();
		}
	}

	public bool Equals(EffectSet? other)
	{
		return other is not null && _effects.SequenceEqual(other._effects);
	}

	public override bool Equals(object? obj)
	{
		return Equals(obj as EffectSet);
	}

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
	internal bool IsClosed => !string.IsNullOrWhiteSpace(Predicate) && Subjects is { IsClosed: true };
}

/// <summary>
/// Required proof or capability for a transfer event.
/// </summary>
internal sealed record EffectCapabilityRequirement(CapabilityKind Capability, OriginSet Subjects, string ProofKind)
{
	internal bool IsClosed => Enum.IsDefined(Capability) && Subjects is { IsClosed: true } && !string.IsNullOrWhiteSpace(ProofKind);
}

/// <summary>
/// Explicit post-state fact established by an instruction contract.
/// </summary>
internal sealed record EffectFactChange(string Fact, OriginSet Subjects, bool Establishes)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(Fact) && Subjects is { IsClosed: true };
}

/// <summary>
/// Explicit dependency invalidation recorded by an instruction contract.
/// </summary>
internal sealed record EffectInvalidation(DependencySet Dependencies)
{
	internal bool IsClosed => Dependencies is { IsClosed: true };
}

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
