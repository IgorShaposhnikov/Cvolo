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
	/// <summary>
	/// Storage is rooted at a local binding.
	/// </summary>
	Local,

	/// <summary>
	/// Storage is rooted at a parameter binding.
	/// </summary>
	Parameter,

	/// <summary>
	/// Storage is rooted at a global location.
	/// </summary>
	Global,

	/// <summary>
	/// Storage is rooted at an allocation site family.
	/// </summary>
	Allocation,

	/// <summary>
	/// Storage is derived from other provenance dependencies.
	/// </summary>
	Derived,

	/// <summary>
	/// Storage origin is raw and not provably safe.
	/// </summary>
	RawUnknown,

	/// <summary>
	/// Storage origin is a compatibility key rather than full MIR identity.
	/// </summary>
	LegacyCompatibility
}

/// <summary>
/// Abstract storage origin identity. It is separate from resource formation
/// and owner responsibility; equality never depends on a numeric address.
/// </summary>
internal sealed class StorageId : IEquatable<StorageId>
{
	/// <summary>
	/// Creates a normalized storage identity with an empty dependency array for default input.
	/// </summary>
	private StorageId(
		StorageOriginKind kind,
		HirBodyRevision? revision,
		int ordinal,
		TypeIdentity type,
		MirProgramPoint? site = null,
		ImmutableArray<PlaceDependency> dependencies = default,
		string? compatibilityKey = null,
		TypeIdentity? globalIdentity = null)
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

	/// <summary>
	/// Indicates whether the origin denotes an allocation or raw instance family.
	/// </summary>
	internal bool IsInstanceFamily => Kind is StorageOriginKind.Allocation or StorageOriginKind.RawUnknown;

	/// <summary>
	/// Indicates whether the origin denotes an inline local or parameter binding.
	/// </summary>
	internal bool IsInlineLocal => Kind is StorageOriginKind.Local or StorageOriginKind.Parameter;

	/// <summary>
	/// Creates a storage identity for a local binding with its body revision.
	/// </summary>
	internal static StorageId Local(HirLocalId local, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Local, local.Revision, local.Ordinal, type);
	}

	/// <summary>
	/// Creates a storage identity for a parameter binding with its body revision.
	/// </summary>
	internal static StorageId Parameter(HirLocalId parameter, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Parameter, parameter.Revision, parameter.Ordinal, type);
	}

	/// <summary>
	/// Creates a storage identity for a global location keyed by its global type identity.
	/// </summary>
	internal static StorageId Global(TypeIdentity global, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Global, null, 0, type, globalIdentity: global);
	}

	/// <summary>
	/// Creates a storage identity for an allocation site family.
	/// </summary>
	internal static StorageId Allocation(MirProgramPoint site, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Allocation, null, 0, type, site: site);
	}

	/// <summary>
	/// Creates a storage identity derived from provenance dependencies.
	/// </summary>
	internal static StorageId Derived(ImmutableArray<PlaceDependency> dependencies, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.Derived, null, 0, type, dependencies: dependencies);
	}

	/// <summary>
	/// Creates a raw unknown storage identity carrying the authority dependency.
	/// </summary>
	internal static StorageId RawUnknown(PlaceDependency authority, TypeIdentity type)
	{
		return new StorageId(
			StorageOriginKind.RawUnknown,
			null,
			0,
			type,
			dependencies: ImmutableArray.Create(authority));
	}

	/// <summary>
	/// Creates a compatibility-keyed storage identity for legacy place matching.
	/// </summary>
	internal static StorageId LegacyCompatibility(string name, TypeIdentity type)
	{
		return new StorageId(StorageOriginKind.LegacyCompatibility, null, 0, type, compatibilityKey: name);
	}

	/// <summary>
	/// Compares storage identities by origin kind, revision, and symbolic evidence.
	/// </summary>
	public bool Equals(StorageId? other)
	{
		if (other is null)
			return false;

		if (ReferenceEquals(this, other))
			return true;

		if (Kind != other.Kind)
			return false;

		if (!ReferenceEquals(Revision, other.Revision))
			return false;

		if (Ordinal != other.Ordinal)
			return false;

		if (!Type.Equals(other.Type))
			return false;

		if (Site != other.Site)
			return false;

		if (!Equals(GlobalIdentity, other.GlobalIdentity))
			return false;

		if (!string.Equals(CompatibilityKey, other.CompatibilityKey, StringComparison.Ordinal))
		{
			return false;
		}

		return Dependencies.SequenceEqual(other.Dependencies);
	}

	/// <summary>
	/// Compares this storage identity with another object by identity equality.
	/// </summary>
	public override bool Equals(object? obj)
	{
		return obj is StorageId other && Equals(other);
	}

	/// <summary>
	/// Computes a hash code consistent with storage identity equality.
	/// </summary>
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

	/// <summary>
	/// Compares two storage identities for equality.
	/// </summary>
	public static bool operator ==(StorageId? left, StorageId? right)
	{
		return Equals(left, right);
	}

	/// <summary>
	/// Compares two storage identities for inequality.
	/// </summary>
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
	/// <summary>
	/// The owner is responsible for the storage location.
	/// </summary>
	StorageOwner,

	/// <summary>
	/// The owner is responsible for a stored payload value.
	/// </summary>
	PayloadOwner,

	/// <summary>
	/// The owner is only a borrowed view and never destroys the referent.
	/// </summary>
	BorrowedView
}

/// <summary>
/// Abstract owner responsibility identity. A resource may move to another
/// owner while its storage origin remains stable.
/// </summary>
internal readonly record struct OwnerId(
	StorageId Storage,
	OwnerRoleKind Role = OwnerRoleKind.StorageOwner,
	int FormationOrdinal = 0)
{
	/// <summary>
	/// Creates the default storage owner identity for the supplied storage origin.
	/// </summary>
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
	/// <summary>
	/// Creates a resource identity for the supplied owner and lineage.
	/// </summary>
	internal static ResourceId ForOwner(OwnerId owner, int lineage = 0)
	{
		return new ResourceId(owner, lineage);
	}

	/// <summary>
	/// Creates the next resource lineage identity for the same owner.
	/// </summary>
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
	/// <summary>
	/// Creates a borrow identity at a site using the site block revision.
	/// </summary>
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
	/// <summary>
	/// The place is rooted at a local binding.
	/// </summary>
	Local,

	/// <summary>
	/// The place is rooted at a parameter binding.
	/// </summary>
	Parameter,

	/// <summary>
	/// The place is rooted at a global location.
	/// </summary>
	Global,

	/// <summary>
	/// The place is rooted at an allocation instance family.
	/// </summary>
	Allocated,

	/// <summary>
	/// The place is rooted at derived provenance.
	/// </summary>
	Derived,

	/// <summary>
	/// The place is rooted at a raw unknown origin.
	/// </summary>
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
	/// <summary>
	/// The origin comes from the current function body.
	/// </summary>
	Body,

	/// <summary>
	/// The origin comes from a parameter binding.
	/// </summary>
	Parameter,

	/// <summary>
	/// The origin comes from a global location.
	/// </summary>
	Global,

	/// <summary>
	/// The origin comes from an allocation site.
	/// </summary>
	Allocation,

	/// <summary>
	/// The origin comes from derived provenance dependencies.
	/// </summary>
	Derived,

	/// <summary>
	/// The origin comes from a raw unknown source.
	/// </summary>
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
	/// <summary>
	/// Creates an origin with no dependencies for the supplied origin kind.
	/// </summary>
	internal static PlaceOrigin None(PlaceOriginKind kind)
	{
		return new PlaceOrigin(kind, ImmutableArray<PlaceDependency>.Empty);
	}

	/// <summary>
	/// Compares origins by kind, completeness, borrow identity, and dependency order.
	/// </summary>
	public bool Equals(PlaceOrigin? other)
	{
		if (other is null)
			return false;

		if (ReferenceEquals(this, other))
			return true;

		if (Kind != other.Kind)
			return false;

		if (ProvenanceComplete != other.ProvenanceComplete)
			return false;

		if (Borrow != other.Borrow)
			return false;

		return Dependencies.SequenceEqual(other.Dependencies);
	}

	/// <summary>
	/// Computes a hash code consistent with origin identity equality.
	/// </summary>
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
	private const PlaceCapability WritableOwnerCapability = PlaceCapability.Read
		| PlaceCapability.Write
		| PlaceCapability.Move
		| PlaceCapability.Borrow
		| PlaceCapability.Own
		| PlaceCapability.Destroy;

	private const PlaceCapability ReadableCapability = PlaceCapability.Read
		| PlaceCapability.Write
		| PlaceCapability.Borrow;

	private const PlaceCapability RawCapability = PlaceCapability.Read
		| PlaceCapability.Write
		| PlaceCapability.Borrow
		| PlaceCapability.UnsafeRaw;

	/// <summary>
	/// Creates an immutable canonical place from already normalized components.
	/// </summary>
	private PlaceKey(
		PlaceRoot root,
		ImmutableArray<PlaceProjection> projections,
		TypeIdentity resultType,
		PlaceCapability capability,
		PlaceOrigin origin)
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

	/// <summary>
	/// Gets the storage origin identity of the place root.
	/// </summary>
	internal StorageId StorageId
	{
		get => Root.Storage;
	}

	/// <summary>
	/// Gets the owner identity derived from the place storage root.
	/// </summary>
	internal OwnerId OwnerId
	{
		get => OwnerId.ForStorage(Root.Storage);
	}

	/// <summary>
	/// Gets the resource identity derived from the place owner identity.
	/// </summary>
	internal ResourceId ResourceId
	{
		get => ResourceId.ForOwner(OwnerId);
	}

	/// <summary>
	/// Indicates whether the place root denotes an instance family.
	/// </summary>
	internal bool IsInstanceFamily
	{
		get => StorageId.IsInstanceFamily;
	}

	/// <summary>
	/// Tries to reconstruct the local binding identity for a local or parameter root.
	/// </summary>
	internal bool TryGetLocalId(out HirLocalId local)
	{
		if (StorageId.Revision is not { } revision)
		{
			local = default;

			return false;
		}

		if (StorageId.Kind is not (StorageOriginKind.Local or StorageOriginKind.Parameter))
		{
			local = default;

			return false;
		}

		local = new HirLocalId(revision, StorageId.Ordinal);

		return true;
	}

	/// <summary>
	/// Indicates whether any projection selects a dynamic runtime index.
	/// </summary>
	internal bool HasDynamicIndex
	{
		get => Projections.Any(projection => projection.Kind == PlaceProjectionKind.DynamicIndex);
	}

	/// <summary>
	/// Indicates whether any projection selects a union variant payload.
	/// </summary>
	internal bool HasVariantPayload
	{
		get => Projections.Any(projection => projection.Kind == PlaceProjectionKind.VariantPayload);
	}

	/// <summary>
	/// Gets the variant selected by the first variant-payload projection, if any.
	/// </summary>
	internal VariantId? ProjectedVariant
	{
		get
		{
			foreach (var projection in Projections)
			{
				if (projection.Kind == PlaceProjectionKind.VariantPayload)
					return projection.Variant;
			}

			return null;
		}
	}

	/// <summary>
	/// Creates a canonical place rooted at a local binding.
	/// </summary>
	internal static PlaceKey Local(
		HirLocalId local,
		TypeIdentity type,
		PlaceCapability capability = WritableOwnerCapability,
		PlaceOrigin? origin = null)
	{
		var storage = StorageId.Local(local, type);

		return new PlaceKey(
			new PlaceRoot(PlaceRootKind.Local, storage, type),
			ImmutableArray<PlaceProjection>.Empty,
			type,
			capability,
			origin ?? PlaceOrigin.None(PlaceOriginKind.Body));
	}

	/// <summary>
	/// Creates a canonical place rooted at a parameter binding.
	/// </summary>
	internal static PlaceKey Parameter(
		HirLocalId parameter,
		TypeIdentity type,
		PlaceCapability capability = WritableOwnerCapability,
		PlaceOrigin? origin = null)
	{
		var storage = StorageId.Parameter(parameter, type);

		return new PlaceKey(
			new PlaceRoot(PlaceRootKind.Parameter, storage, type),
			ImmutableArray<PlaceProjection>.Empty,
			type,
			capability,
			origin ?? PlaceOrigin.None(PlaceOriginKind.Parameter));
	}

	/// <summary>
	/// Creates a canonical place rooted at a global location.
	/// </summary>
	internal static PlaceKey Global(
		TypeIdentity global,
		TypeIdentity type,
		PlaceCapability capability = ReadableCapability,
		PlaceOrigin? origin = null)
	{
		var storage = StorageId.Global(global, type);

		return new PlaceKey(
			new PlaceRoot(PlaceRootKind.Global, storage, type),
			ImmutableArray<PlaceProjection>.Empty,
			type,
			capability,
			origin ?? PlaceOrigin.None(PlaceOriginKind.Global));
	}

	/// <summary>
	/// Creates a canonical place rooted at an allocation site family.
	/// </summary>
	internal static PlaceKey Allocated(
		MirProgramPoint site,
		TypeIdentity type,
		PlaceCapability capability = WritableOwnerCapability,
		PlaceOrigin? origin = null)
	{
		var storage = StorageId.Allocation(site, type);
		var dependencies = ImmutableArray.Create(PlaceDependency.At(PlaceDependencyKind.ProgramPoint, site));

		return new PlaceKey(
			new PlaceRoot(PlaceRootKind.Allocated, storage, type),
			ImmutableArray<PlaceProjection>.Empty,
			type,
			capability,
			origin ?? new PlaceOrigin(PlaceOriginKind.Allocation, dependencies));
	}

	/// <summary>
	/// Creates a canonical place rooted at derived provenance.
	/// </summary>
	internal static PlaceKey Derived(
		PlaceOrigin origin,
		TypeIdentity type,
		PlaceCapability capability = ReadableCapability)
	{
		var storage = StorageId.Derived(origin.Dependencies, type);

		return new PlaceKey(
			new PlaceRoot(PlaceRootKind.Derived, storage, type),
			ImmutableArray<PlaceProjection>.Empty,
			type,
			capability,
			origin);
	}

	/// <summary>
	/// Creates a derived place targeting one storage origin at a version.
	/// </summary>
	internal static PlaceKey Derived(
		StorageId target,
		TypeIdentity type,
		PlaceCapability capability = ReadableCapability,
		bool complete = true,
		int version = 0)
	{
		var dependencies = ImmutableArray.Create(
			new PlaceDependency(PlaceDependencyKind.Provenance, Storage: target, Version: version));

		return Derived(new PlaceOrigin(PlaceOriginKind.Derived, dependencies, complete), type, capability);
	}

	/// <summary>
	/// Creates a canonical place rooted at a raw unknown authority.
	/// </summary>
	internal static PlaceKey RawUnknown(
		PlaceDependency authority,
		TypeIdentity type,
		PlaceCapability capability = RawCapability,
		bool provenanceComplete = false)
	{
		var storage = StorageId.RawUnknown(authority, type);

		return new PlaceKey(
			new PlaceRoot(PlaceRootKind.RawUnknown, storage, type),
			ImmutableArray<PlaceProjection>.Empty,
			type,
			capability,
			new PlaceOrigin(PlaceOriginKind.RawUnknown, ImmutableArray.Create(authority), provenanceComplete));
	}

	/// <summary>
	/// Creates a compatibility place from a legacy root name and projections.
	/// </summary>
	internal static PlaceKey LegacyCompatibility(
		string root,
		TypeIdentity type,
		ImmutableArray<PlaceProjection> projections = default)
	{
		var storage = StorageId.LegacyCompatibility(root, type);
		var selected = projections.IsDefault ? ImmutableArray<PlaceProjection>.Empty : projections;
		var result = selected.IsEmpty ? type : selected[^1].ResultType;

		return new PlaceKey(
			new PlaceRoot(PlaceRootKind.Local, storage, type),
			selected,
			result,
			WritableOwnerCapability,
			PlaceOrigin.None(PlaceOriginKind.Body));
	}

	/// <summary>
	/// Creates a canonical place from an existing storage identity and root kind.
	/// </summary>
	internal static PlaceKey FromStorage(
		StorageId storage,
		TypeIdentity type,
		PlaceRootKind rootKind,
		ImmutableArray<PlaceProjection> projections = default,
		PlaceCapability capability = WritableOwnerCapability,
		PlaceOrigin? origin = null)
	{
		var selected = projections.IsDefault ? ImmutableArray<PlaceProjection>.Empty : projections;
		var result = selected.IsEmpty ? type : selected[^1].ResultType;
		var originKind = rootKind switch
		{
			PlaceRootKind.Parameter => PlaceOriginKind.Parameter,
			PlaceRootKind.Global => PlaceOriginKind.Global,
			PlaceRootKind.Allocated => PlaceOriginKind.Allocation,
			PlaceRootKind.Derived => PlaceOriginKind.Derived,
			PlaceRootKind.RawUnknown => PlaceOriginKind.RawUnknown,
			_ => PlaceOriginKind.Body
		};
		var resolvedOrigin = origin ?? PlaceOrigin.None(originKind);

		return new PlaceKey(
			new PlaceRoot(rootKind, storage, type),
			selected,
			result,
			capability,
			resolvedOrigin);
	}

	/// <summary>
	/// Creates a place with one additional projection and its result type.
	/// </summary>
	internal PlaceKey Append(PlaceProjection projection)
	{
		var selected = Projections.Add(projection);

		return new PlaceKey(Root, selected, projection.ResultType, Capability, Origin);
	}

	/// <summary>
	/// Creates a place with additional projections, ignoring default or empty input.
	/// </summary>
	internal PlaceKey AppendRange(ImmutableArray<PlaceProjection> projections)
	{
		if (projections.IsDefaultOrEmpty)
			return this;

		var selected = Projections.AddRange(projections);

		return new PlaceKey(Root, selected, projections[^1].ResultType, Capability, Origin);
	}

	/// <summary>
	/// Creates the same place with a different capability set.
	/// </summary>
	internal PlaceKey WithCapability(PlaceCapability capability)
	{
		return new PlaceKey(Root, Projections, ResultType, capability, Origin);
	}

	/// <summary>
	/// Creates the same place with a different provenance origin.
	/// </summary>
	internal PlaceKey WithOrigin(PlaceOrigin origin)
	{
		return new PlaceKey(Root, Projections, ResultType, Capability, origin);
	}

	/// <summary>
	/// Checks whether every variant projection matches the active variant.
	/// </summary>
	internal bool IsAddressableUnderVariant(VariantId activeVariant)
	{
		foreach (var projection in Projections)
		{
			if (projection.Kind != PlaceProjectionKind.VariantPayload)
				continue;

			if (projection.Variant is not { } projected)
				continue;

			if (projected == activeVariant)
				continue;

			return false;
		}

		return true;
	}

	/// <summary>
	/// Compares place identities by root, capability, origin, result type, and projections.
	/// </summary>
	public bool Equals(PlaceKey? other)
	{
		if (other is null)
			return false;

		if (ReferenceEquals(this, other))
			return true;

		if (!Root.Equals(other.Root))
			return false;

		if (Capability != other.Capability)
			return false;

		if (!Origin.Equals(other.Origin))
			return false;

		if (!ResultType.Equals(other.ResultType))
			return false;

		return Projections.SequenceEqual(other.Projections);
	}

	/// <summary>
	/// Computes a hash code consistent with canonical place identity equality.
	/// </summary>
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
