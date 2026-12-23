using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Kinds of abstract storage origins tracked by the canonical place
/// vocabulary. A site identity describes an origin family, not one runtime
/// allocation instance.
/// </summary>
internal enum StorageOriginKind
{
	Local,
	Parameter,
	Global,
	Allocation,
	Derived,
	RawUnknown,
	LegacyCompatibility
}

/// <summary>
/// Abstract storage origin identity. It is separate from resource formation
/// and owner responsibility; equality never depends on a numeric address.
/// </summary>
internal sealed class StorageId : IEquatable<StorageId>
{
	private StorageId(StorageOriginKind kind, HirBodyRevision? revision, int ordinal, TypeIdentity type,
		MirProgramPoint? site = null, ImmutableArray<PlaceDependency> dependencies = default,
		string? compatibilityKey = null, TypeIdentity? globalIdentity = null)
	{
		Kind = kind;
		Revision = revision;
		Ordinal = ordinal;
		Type = type;
		Site = site;
		Dependencies = dependencies.IsDefault ? ImmutableArray<PlaceDependency>.Empty : dependencies;
		CompatibilityKey = compatibilityKey;
		GlobalIdentity = globalIdentity;
	}

	internal StorageOriginKind Kind { get; }

	internal HirBodyRevision? Revision { get; }

	internal int Ordinal { get; }

	internal TypeIdentity Type { get; }

	internal MirProgramPoint? Site { get; }

	internal TypeIdentity? GlobalIdentity { get; }

	internal ImmutableArray<PlaceDependency> Dependencies { get; }

	internal string? CompatibilityKey { get; }

	internal bool IsInstanceFamily => Kind is StorageOriginKind.Allocation or StorageOriginKind.RawUnknown;

	internal bool IsInlineLocal => Kind is StorageOriginKind.Local or StorageOriginKind.Parameter;

	internal static StorageId Local(HirLocalId local, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Local, local.Revision, local.Ordinal, type);
	}

	internal static StorageId Parameter(HirLocalId parameter, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Parameter, parameter.Revision, parameter.Ordinal, type);
	}

	internal static StorageId Global(TypeIdentity global, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Global, null, 0, type, globalIdentity: global);
	}

	internal static StorageId Allocation(MirProgramPoint site, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Allocation, null, 0, type, site: site);
	}

	internal static StorageId Derived(ImmutableArray<PlaceDependency> dependencies, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Derived, null, 0, type, dependencies: dependencies);
	}

	internal static StorageId RawUnknown(PlaceDependency authority, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.RawUnknown, null, 0, type,
			dependencies: ImmutableArray.Create(authority));
	}

	internal static StorageId LegacyCompatibility(string name, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.LegacyCompatibility, null, 0, type, compatibilityKey: name);
	}

	public bool Equals(StorageId? other)
	{
		if (other is null)
		{
			return false;
		}

		if (ReferenceEquals(this, other))
		{
			return true;
		}

		return Kind == other.Kind
			&& ReferenceEquals(Revision, other.Revision)
			&& Ordinal == other.Ordinal
			&& Type.Equals(other.Type)
			&& Site == other.Site
			&& Equals(GlobalIdentity, other.GlobalIdentity)
			&& string.Equals(CompatibilityKey, other.CompatibilityKey, StringComparison.Ordinal)
			&& Dependencies.SequenceEqual(other.Dependencies);
	}

	public override bool Equals(object? obj)
	{
		return obj is StorageId other && Equals(other);
	}

	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(Kind);
		hash.Add(Revision);
		hash.Add(Ordinal);
		hash.Add(Type);
		hash.Add(Site);
		hash.Add(GlobalIdentity);
		hash.Add(CompatibilityKey, StringComparer.Ordinal);
		foreach (var dependency in Dependencies)
		{
			hash.Add(dependency);
		}

		return hash.ToHashCode();
	}

	public static bool operator ==(StorageId? left, StorageId? right)
	{
		return Equals(left, right);
	}

	public static bool operator !=(StorageId? left, StorageId? right)
	{
		return !Equals(left, right);
	}
}

/// <summary>
/// Distinguishes destruction or cleanup responsibility from storage location
/// and from resource formation lineage.
/// </summary>
internal enum OwnerRoleKind
{
	StorageOwner,
	PayloadOwner,
	BorrowedView
}

/// <summary>
/// Abstract owner responsibility identity. A resource may move to another
/// owner while its storage origin remains stable.
/// </summary>
internal readonly record struct OwnerId(StorageId Storage, OwnerRoleKind Role = OwnerRoleKind.StorageOwner,
	int FormationOrdinal = 0)
{
	internal static OwnerId ForStorage(StorageId storage)
	{
		return new OwnerId(storage);
	}
}

/// <summary>
/// Abstract resource formation lineage identity, independent of owner and
/// storage reuse. A replacement can create a new resource at the same place.
/// </summary>
internal readonly record struct ResourceId(OwnerId Owner, int Lineage = 0)
{
	internal static ResourceId ForOwner(OwnerId owner, int lineage = 0)
	{
		return new ResourceId(owner, lineage);
	}

	internal ResourceId NextLineage()
	{
		return this with { Lineage = Lineage + 1 };
	}
}

/// <summary>
/// Identity of one borrow-producing value or effect site in an exact graph
/// revision. A borrow value carries capability and dependencies separately.
/// </summary>
internal readonly record struct BorrowId(MirGraphRevision Revision, MirValueId Site, TypeIdentity? Type = null)
{
	internal static BorrowId At(MirValueId site, TypeIdentity? type = null)
	{
		return new BorrowId(site.Block.Revision, site, type);
	}
}

/// <summary>
/// Root category of a canonical logical place.
/// </summary>
internal enum PlaceRootKind
{
	Local,
	Parameter,
	Global,
	Allocated,
	Derived,
	RawUnknown
}

/// <summary>
/// Root of a logical place. Allocation roots remain instance families and
/// never assert a singleton runtime target.
/// </summary>
internal sealed record PlaceRoot(PlaceRootKind Kind, StorageId Storage, TypeIdentity Type);

/// <summary>
/// Provenance and lifetime origin attached to a place. Dependencies are
/// origin facts, not ownership flags.
/// </summary>
internal enum PlaceOriginKind
{
	Body,
	Parameter,
	Global,
	Allocation,
	Derived,
	RawUnknown
}

/// <summary>
/// Origin provenance set for a place. Provenance completeness is explicit:
/// unknown or incomplete alternatives cannot prove disjointness.
/// </summary>
internal sealed record PlaceOrigin(
	PlaceOriginKind Kind,
	ImmutableArray<PlaceDependency> Dependencies,
	bool ProvenanceComplete = true,
	BorrowId? Borrow = null)
{
	internal static PlaceOrigin None(PlaceOriginKind kind)
	{
		return new PlaceOrigin(kind, ImmutableArray<PlaceDependency>.Empty);
	}

	public bool Equals(PlaceOrigin? other)
	{
		if (other is null)
		{
			return false;
		}

		if (ReferenceEquals(this, other))
		{
			return true;
		}

		return Kind == other.Kind
			&& ProvenanceComplete == other.ProvenanceComplete
			&& Borrow == other.Borrow
			&& Dependencies.SequenceEqual(other.Dependencies);
	}

	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(Kind);
		hash.Add(ProvenanceComplete);
		hash.Add(Borrow);
		foreach (var dependency in Dependencies)
		{
			hash.Add(dependency);
		}

		return hash.ToHashCode();
	}
}

/// <summary>
/// One immutable canonical logical place: a storage or provenance root,
/// ordered typed projections, result type, access capability and origin set.
/// Names, physical offsets and pointer values never establish identity.
/// </summary>
internal sealed record PlaceKey
{
	private const PlaceCapability WritableOwnerCapability = PlaceCapability.Read | PlaceCapability.Write
		| PlaceCapability.Move | PlaceCapability.Borrow | PlaceCapability.Own | PlaceCapability.Destroy;

	private const PlaceCapability ReadableCapability = PlaceCapability.Read | PlaceCapability.Write
		| PlaceCapability.Borrow;

	private const PlaceCapability RawCapability = PlaceCapability.Read | PlaceCapability.Write
		| PlaceCapability.Borrow | PlaceCapability.UnsafeRaw;

	private PlaceKey(PlaceRoot root, ImmutableArray<PlaceProjection> projections, TypeIdentity resultType,
		PlaceCapability capability, PlaceOrigin origin)
	{
		Root = root;
		Projections = projections;
		ResultType = resultType;
		Capability = capability;
		Origin = origin;
	}

	internal PlaceRoot Root { get; }

	internal ImmutableArray<PlaceProjection> Projections { get; }

	internal TypeIdentity ResultType { get; }

	internal PlaceCapability Capability { get; }

	internal PlaceOrigin Origin { get; }

	internal StorageId StorageId => Root.Storage;

	internal OwnerId OwnerId => OwnerId.ForStorage(Root.Storage);

	internal ResourceId ResourceId => ResourceId.ForOwner(OwnerId);

	internal bool IsInstanceFamily => StorageId.IsInstanceFamily;

	internal bool TryGetLocalId(out HirLocalId local)
	{
		if (StorageId.Revision is { } revision
			&& StorageId.Kind is StorageOriginKind.Local or StorageOriginKind.Parameter)
		{
			local = new HirLocalId(revision, StorageId.Ordinal);
			return true;
		}

		local = default;
		return false;
	}

	internal bool HasDynamicIndex => Projections.Any(projection => projection.Kind == PlaceProjectionKind.DynamicIndex);

	internal bool HasVariantPayload => Projections.Any(projection => projection.Kind == PlaceProjectionKind.VariantPayload);

	internal VariantId? ProjectedVariant
	{
		get
		{
			foreach (var projection in Projections)
			{
				if (projection.Kind == PlaceProjectionKind.VariantPayload)
				{
					return projection.Variant;
				}
			}

			return null;
		}
	}

	internal static PlaceKey Local(HirLocalId local, TypeIdentity type,
		PlaceCapability capability = WritableOwnerCapability, PlaceOrigin? origin = null)
	{
		var storage = StorageId.Local(local, type);
		return new PlaceKey(new PlaceRoot(PlaceRootKind.Local, storage, type), ImmutableArray<PlaceProjection>.Empty,
			type, capability, origin ?? PlaceOrigin.None(PlaceOriginKind.Body));
	}

	internal static PlaceKey Parameter(HirLocalId parameter, TypeIdentity type,
		PlaceCapability capability = WritableOwnerCapability, PlaceOrigin? origin = null)
	{
		var storage = StorageId.Parameter(parameter, type);
		return new PlaceKey(new PlaceRoot(PlaceRootKind.Parameter, storage, type), ImmutableArray<PlaceProjection>.Empty,
			type, capability, origin ?? PlaceOrigin.None(PlaceOriginKind.Parameter));
	}

	internal static PlaceKey Global(TypeIdentity global, TypeIdentity type,
		PlaceCapability capability = ReadableCapability, PlaceOrigin? origin = null)
	{
		var storage = StorageId.Global(global, type);
		return new PlaceKey(new PlaceRoot(PlaceRootKind.Global, storage, type), ImmutableArray<PlaceProjection>.Empty,
			type, capability, origin ?? PlaceOrigin.None(PlaceOriginKind.Global));
	}

	internal static PlaceKey Allocated(MirProgramPoint site, TypeIdentity type,
		PlaceCapability capability = WritableOwnerCapability, PlaceOrigin? origin = null)
	{
		var storage = StorageId.Allocation(site, type);
		var dependencies = ImmutableArray.Create(PlaceDependency.At(PlaceDependencyKind.ProgramPoint, site));
		return new PlaceKey(new PlaceRoot(PlaceRootKind.Allocated, storage, type), ImmutableArray<PlaceProjection>.Empty,
			type, capability, origin ?? new PlaceOrigin(PlaceOriginKind.Allocation, dependencies));
	}

	internal static PlaceKey Derived(PlaceOrigin origin, TypeIdentity type,
		PlaceCapability capability = ReadableCapability)
	{
		var storage = StorageId.Derived(origin.Dependencies, type);
		return new PlaceKey(new PlaceRoot(PlaceRootKind.Derived, storage, type), ImmutableArray<PlaceProjection>.Empty,
			type, capability, origin);
	}

	internal static PlaceKey Derived(StorageId target, TypeIdentity type,
		PlaceCapability capability = ReadableCapability, bool complete = true, int version = 0)
	{
		var dependencies = ImmutableArray.Create(new PlaceDependency(PlaceDependencyKind.Provenance, Storage: target,
			Version: version));
		return Derived(new PlaceOrigin(PlaceOriginKind.Derived, dependencies, complete), type, capability);
	}

	internal static PlaceKey RawUnknown(PlaceDependency authority, TypeIdentity type,
		PlaceCapability capability = RawCapability, bool provenanceComplete = false)
	{
		var storage = StorageId.RawUnknown(authority, type);
		return new PlaceKey(new PlaceRoot(PlaceRootKind.RawUnknown, storage, type), ImmutableArray<PlaceProjection>.Empty,
			type, capability, new PlaceOrigin(PlaceOriginKind.RawUnknown, ImmutableArray.Create(authority), provenanceComplete));
	}

	internal static PlaceKey LegacyCompatibility(string root, TypeIdentity type,
		ImmutableArray<PlaceProjection> projections = default)
	{
		var storage = StorageId.LegacyCompatibility(root, type);
		var selected = projections.IsDefault ? ImmutableArray<PlaceProjection>.Empty : projections;
		var result = selected.IsEmpty ? type : selected[^1].ResultType;
		return new PlaceKey(new PlaceRoot(PlaceRootKind.Local, storage, type), selected, result,
			WritableOwnerCapability, PlaceOrigin.None(PlaceOriginKind.Body));
	}

	internal static PlaceKey FromStorage(StorageId storage, TypeIdentity type, PlaceRootKind rootKind,
		ImmutableArray<PlaceProjection> projections = default, PlaceCapability capability = WritableOwnerCapability,
		PlaceOrigin? origin = null)
	{
		var selected = projections.IsDefault ? ImmutableArray<PlaceProjection>.Empty : projections;
		var result = selected.IsEmpty ? type : selected[^1].ResultType;
		return new PlaceKey(new PlaceRoot(rootKind, storage, type), selected, result, capability,
			origin ?? PlaceOrigin.None(rootKind switch
			{
				PlaceRootKind.Parameter => PlaceOriginKind.Parameter,
				PlaceRootKind.Global => PlaceOriginKind.Global,
				PlaceRootKind.Allocated => PlaceOriginKind.Allocation,
				PlaceRootKind.Derived => PlaceOriginKind.Derived,
				PlaceRootKind.RawUnknown => PlaceOriginKind.RawUnknown,
				_ => PlaceOriginKind.Body
			}));
	}

	internal PlaceKey Append(PlaceProjection projection)
	{
		var selected = Projections.Add(projection);
		return new PlaceKey(Root, selected, projection.ResultType, Capability, Origin);
	}

	internal PlaceKey AppendRange(ImmutableArray<PlaceProjection> projections)
	{
		if (projections.IsDefaultOrEmpty)
		{
			return this;
		}

		var selected = Projections.AddRange(projections);
		return new PlaceKey(Root, selected, projections[^1].ResultType, Capability, Origin);
	}

	internal PlaceKey WithCapability(PlaceCapability capability)
	{
		return new PlaceKey(Root, Projections, ResultType, capability, Origin);
	}

	internal PlaceKey WithOrigin(PlaceOrigin origin)
	{
		return new PlaceKey(Root, Projections, ResultType, Capability, origin);
	}

	internal bool IsAddressableUnderVariant(VariantId activeVariant)
	{
		foreach (var projection in Projections)
		{
			if (projection.Kind == PlaceProjectionKind.VariantPayload
				&& projection.Variant is { } projected
				&& projected != activeVariant)
			{
				return false;
			}
		}

		return true;
	}

	public bool Equals(PlaceKey? other)
	{
		if (other is null)
		{
			return false;
		}

		if (ReferenceEquals(this, other))
		{
			return true;
		}

		return Root.Equals(other.Root)
			&& Capability == other.Capability
			&& Origin.Equals(other.Origin)
			&& ResultType.Equals(other.ResultType)
			&& Projections.SequenceEqual(other.Projections);
	}

	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(Root);
		hash.Add(Capability);
		hash.Add(Origin);
		hash.Add(ResultType);
		foreach (var projection in Projections)
		{
			hash.Add(projection);
		}

		return hash.ToHashCode();
	}
}
