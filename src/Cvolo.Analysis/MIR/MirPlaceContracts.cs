using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

internal enum MirPlaceRole
{
	Storage,
	Owner,
	BorrowedReference,
	MovedSource,
	Unavailable
}

/// <summary>
/// Explicit logical state of a place: allocation and initialization are
/// distinct, and ownership or borrow responsibility never implies liveness.
/// </summary>
internal sealed record MirPlaceContract(MirPlaceId Place, TypeIdentity Type, bool IsWritable,
	MirStorageState Storage, MirPlaceRole Role, TypeIdentity? Referent = null)
{
	internal bool IsAllocated => Storage.Allocation == MirAllocationState.Allocated;

	internal bool IsLive => Storage.Initialization is MirInitializationState.Initialized or MirInitializationState.Live;

	internal bool AllowsRead => IsAllocated && IsLive && Role is not (MirPlaceRole.MovedSource or MirPlaceRole.Unavailable);

	internal bool AllowsMove => AllowsRead && Role is MirPlaceRole.Owner or MirPlaceRole.Storage;

	internal bool AllowsBorrow => AllowsRead && Role is not MirPlaceRole.Unavailable;

	internal bool AllowsWrite => AllowsRead && IsWritable;

	internal bool AllowsDeallocate(bool exactAllocator, bool staticOrBorrowed)
	{
		return IsAllocated && !staticOrBorrowed && exactAllocator && Role == MirPlaceRole.Owner;
	}

	internal bool AllowsStorageEnd
	{
		get
		{
			return !IsAllocated || Storage.Initialization is MirInitializationState.Uninitialized
				or MirInitializationState.Moved or MirInitializationState.Destroyed;
		}
	}
}

/// <summary>
/// Edge-attached refinement obligation; a predicate never creates data or
/// transfers ownership without the corresponding typed edge action.
/// </summary>
internal sealed record MirEdgeRefinement(MirEdgeId Edge, MirProgramPoint Point, TypeIdentity SubjectType,
	MirObligationKind Obligation, bool RequiresActiveVariant);
