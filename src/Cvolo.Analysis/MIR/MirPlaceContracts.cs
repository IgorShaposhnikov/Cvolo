using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Logical ownership and availability role of one MIR place.
/// </summary>
internal enum MirPlaceRole
{
	/// <summary>
	/// The place denotes ordinary writable storage.
	/// </summary>
	Storage,

	/// <summary>
	/// The place denotes an owning local.
	/// </summary>
	Owner,

	/// <summary>
	/// The place denotes a read-only borrowed reference.
	/// </summary>
	BorrowedReference,

	/// <summary>
	/// The place denotes the source of a completed move.
	/// </summary>
	MovedSource,

	/// <summary>
	/// The place denotes temporarily unavailable storage.
	/// </summary>
	Unavailable
}

/// <summary>
/// Explicit logical state of a place: allocation and initialization are
/// distinct, and ownership or borrow responsibility never implies liveness.
/// </summary>
internal sealed record MirPlaceContract(MirPlaceId Place, TypeIdentity Type, bool IsWritable,
	MirStorageState Storage, MirPlaceRole Role, TypeIdentity? Referent = null)
{
	/// <summary>
	/// Optional canonical logical identity when the contract is bound to a
	/// resolved MIR place. Existing storage/role checks remain independent of
	/// that identity; availability and ownership projections are derived from it.
	/// </summary>
	internal PlaceKey? CanonicalPlace { get; init; }

	internal StorageState? CanonicalStorage
	{
		get
		{
			if (CanonicalPlace is not { } key)
			{
				return null;
			}

			return Storage.Allocation == MirAllocationState.Allocated
				? StorageState.Valid(key.StorageId)
				: StorageState.NotBegun(key.StorageId);
		}
	}

	internal AvailabilityFact CanonicalAvailability
	{
		get
		{
			var owner = CanonicalPlace?.OwnerId;
			var resource = CanonicalPlace?.ResourceId;

			return Storage.Initialization switch
			{
				MirInitializationState.Uninitialized => new AvailabilityFact(Availability.Uninitialized, owner, resource),
				MirInitializationState.Moved => new AvailabilityFact(Availability.Moved, owner, resource),
				MirInitializationState.Destroyed => new AvailabilityFact(Availability.Destroyed, owner, resource),
				_ => new AvailabilityFact(Availability.Live, owner, resource)
			};
		}
	}

	internal OwnerState? CanonicalOwner
	{
		get
		{
			if (CanonicalPlace is not { } key)
			{
				return null;
			}

			return Role switch
			{
				MirPlaceRole.Owner => OwnerState.Held(key.OwnerId, key, key.ResourceId),
				MirPlaceRole.BorrowedReference => new OwnerState(
					key.OwnerId,
					OwnerDisposition.Absent,
					key,
					key.ResourceId),
				MirPlaceRole.MovedSource or MirPlaceRole.Unavailable => OwnerState.Discharged(
					key.OwnerId,
					key,
					key.ResourceId),
				_ => OwnerState.Held(key.OwnerId, key, key.ResourceId)
			};
		}
	}

	/// <summary>
	/// Returns a copy of this contract bound to the supplied canonical place
	/// identity.
	/// </summary>
	internal MirPlaceContract BindCanonical(PlaceKey place)
	{
		return this with { CanonicalPlace = place };
	}

	internal bool IsAllocated => Storage.Allocation == MirAllocationState.Allocated;

	internal bool IsLive => Storage.Initialization is MirInitializationState.Initialized or MirInitializationState.Live;

	internal bool AllowsRead => IsAllocated && IsLive && Role is not (MirPlaceRole.MovedSource or MirPlaceRole.Unavailable);

	internal bool AllowsMove => AllowsRead && Role is MirPlaceRole.Owner or MirPlaceRole.Storage;

	internal bool AllowsBorrow => AllowsRead && Role is not MirPlaceRole.Unavailable;

	internal bool AllowsWrite => AllowsRead && IsWritable;

	/// <summary>
	/// Checks whether the place is an allocated owner that may be deallocated
	/// by the exact allocator and is not static or borrowed.
	/// </summary>
	internal bool AllowsDeallocate(bool exactAllocator, bool staticOrBorrowed)
	{
		if (!IsAllocated)
			return false;

		if (staticOrBorrowed)
			return false;

		if (!exactAllocator)
			return false;

		return Role == MirPlaceRole.Owner;
	}

	internal bool AllowsStorageEnd
	{
		get
		{
			if (!IsAllocated)
				return true;

			return Storage.Initialization is MirInitializationState.Uninitialized
				or MirInitializationState.Moved
				or MirInitializationState.Destroyed;
		}
	}
}

/// <summary>
/// Edge-attached refinement obligation; a predicate never creates data or
/// transfers ownership without the corresponding typed edge action.
/// </summary>
internal sealed record MirEdgeRefinement(MirEdgeId Edge, MirProgramPoint Point, TypeIdentity SubjectType,
	MirObligationKind Obligation, bool RequiresActiveVariant);
