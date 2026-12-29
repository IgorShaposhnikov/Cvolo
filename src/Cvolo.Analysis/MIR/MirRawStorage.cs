using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Internal raw-storage lifecycle steps used by allocation owners and
/// future growable containers. These operations are not a public unsafe
/// language surface: callers only bind them through verified MIR plans.
/// </summary>
internal enum MirRawStorageOperationKind
{
	/// <summary>
	/// Allocates an uninitialized range of raw bytes.
	/// </summary>
	AllocateBytes,

	/// <summary>
	/// Initializes one value in place inside existing raw storage.
	/// </summary>
	InitializeInPlace,

	/// <summary>
	/// Reads a live value from raw storage.
	/// </summary>
	Read,

	/// <summary>
	/// Replaces the value stored in raw storage by assignment.
	/// </summary>
	AssignReplace,

	/// <summary>
	/// Moves a live value out of raw storage.
	/// </summary>
	MoveLiveValue,

	/// <summary>
	/// Destroys a live value without releasing the underlying bytes.
	/// </summary>
	DestroyLiveValue,

	/// <summary>
	/// Drops a live value from raw storage.
	/// </summary>
	Drop,

	/// <summary>
	/// Deallocates raw storage bytes.
	/// </summary>
	DeallocateBytes
}

/// <summary>
/// One typed raw-storage step. The flags record the independently proven
/// preconditions of the operation rather than inferring liveness from bytes.
/// </summary>
internal sealed record MirRawStorageOperation(
	HirOrigin Origin,
	MirRawStorageOperationKind Kind,
	TypeIdentity? ElementType,
	MirPlaceId Storage,
	bool Initialized,
	bool LiveBorrow,
	bool SelfReference,
	bool Overlapping,
	bool ByteCopy,
	bool LiveElementsRemain);

/// <summary>
/// Admission rules for the internal raw-storage substrate. Uninitialized
/// storage rejects reads, moves, drops and deallocation with live elements;
/// owning values are never relocated by blind byte copy or across live
/// borrows, self references or overlapping ranges.
/// </summary>
internal static class MirRawStorageRules
{
	/// <summary>
	/// Checks that one raw-storage operation satisfies the admission
	/// preconditions for its kind and storage type.
	/// </summary>
	internal static bool IsAdmitted(MirRawStorageOperation operation, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (operation is null || operation.Origin is null)
			return false;

		if (operation.Kind == MirRawStorageOperationKind.AllocateBytes)
			return operation.ElementType is null && !operation.Initialized && !operation.LiveElementsRemain;

		if (operation.Kind == MirRawStorageOperationKind.DeallocateBytes)
			return !operation.LiveElementsRemain && !operation.LiveBorrow;

		if (operation.ElementType is not { } type || !MirTypeContracts.SupportsValue(type, shapes))
			return false;

		var owned = MirTypeContracts.IsOwned(type, shapes);

		switch (operation.Kind)
		{
			case MirRawStorageOperationKind.Read:
			case MirRawStorageOperationKind.AssignReplace:
			case MirRawStorageOperationKind.MoveLiveValue:
			case MirRawStorageOperationKind.DestroyLiveValue:
			case MirRawStorageOperationKind.Drop:
				if (!operation.Initialized)
					return false;

				return IsAdmittedInitialized(operation, owned);

			case MirRawStorageOperationKind.InitializeInPlace:
				return !operation.Initialized && !operation.LiveBorrow;

			default:
				return false;
		}
	}

	/// <summary>
	/// Reports whether the operation uses storage that has not been
	/// initialized yet.
	/// </summary>
	internal static bool RejectsUninitializedUse(MirRawStorageOperation operation)
	{
		if (operation.Initialized)
			return false;

		return operation.Kind is MirRawStorageOperationKind.Read
			or MirRawStorageOperationKind.AssignReplace
			or MirRawStorageOperationKind.MoveLiveValue
			or MirRawStorageOperationKind.DestroyLiveValue
			or MirRawStorageOperationKind.Drop;
	}

	/// <summary>
	/// Reports whether an in-place initialization over a live borrow requires
	/// an unwind-safe release path.
	/// </summary>
	internal static bool RequiresUnwindSafeRelease(MirRawStorageOperation operation)
	{
		return operation.Kind == MirRawStorageOperationKind.InitializeInPlace && operation.LiveBorrow;
	}

	/// <summary>
	/// Checks the kind-specific rules for an operation that requires
	/// initialized storage and reports whether relocated bytes may be copied.
	/// </summary>
	private static bool IsAdmittedInitialized(MirRawStorageOperation operation, bool owned)
	{
		switch (operation.Kind)
		{
			case MirRawStorageOperationKind.MoveLiveValue:
				if (operation.SelfReference)
					return false;

				if (operation.Overlapping)
				{
					if (owned)
						return false;

					if (operation.ByteCopy)
						return false;
				}

				if (owned)
				{
					if (operation.ByteCopy)
						return false;

					if (operation.LiveBorrow)
						return false;
				}

				return true;

			case MirRawStorageOperationKind.DestroyLiveValue:
			case MirRawStorageOperationKind.Drop:
				return !operation.LiveBorrow;

			default:
				return true;
		}
	}
}
