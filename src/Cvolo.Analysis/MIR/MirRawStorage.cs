using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Internal raw-storage lifecycle steps used by allocation owners and
/// future growable containers. These operations are not a public unsafe
/// language surface: callers only bind them through verified MIR plans.
/// </summary>
internal enum MirRawStorageOperationKind
{
	AllocateBytes,
	InitializeInPlace,
	Read,
	AssignReplace,
	MoveLiveValue,
	DestroyLiveValue,
	Drop,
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
	internal static bool IsAdmitted(MirRawStorageOperation operation, IReadOnlyDictionary<TypeIdentity, HirStorageShape> shapes)
	{
		if (operation is null || operation.Origin is null)
			return false;

		if (operation.Kind == MirRawStorageOperationKind.AllocateBytes)
			return operation.ElementType is null && !operation.Initialized && !operation.LiveElementsRemain;
		if (operation.Kind == MirRawStorageOperationKind.DeallocateBytes)
			return !operation.LiveElementsRemain && !operation.LiveBorrow;

		if (operation.ElementType is not { } type
			|| !MirTypeContracts.SupportsValue(type, shapes))
			return false;

		var owned = MirTypeContracts.IsOwned(type, shapes);
		return operation.Kind switch
		{
			MirRawStorageOperationKind.Read or MirRawStorageOperationKind.AssignReplace
				or MirRawStorageOperationKind.MoveLiveValue or MirRawStorageOperationKind.DestroyLiveValue
				or MirRawStorageOperationKind.Drop => operation.Initialized && operation.Kind switch
				{
					MirRawStorageOperationKind.MoveLiveValue => !operation.SelfReference
						&& (!operation.Overlapping || !owned && !operation.ByteCopy)
						&& (!owned || !operation.ByteCopy && !operation.LiveBorrow),
					MirRawStorageOperationKind.DestroyLiveValue or MirRawStorageOperationKind.Drop => !operation.LiveBorrow,
					_ => true
				},
			MirRawStorageOperationKind.InitializeInPlace => !operation.Initialized && !operation.LiveBorrow,
			_ => false
		};
	}

	internal static bool RejectsUninitializedUse(MirRawStorageOperation operation)
	{
		return !operation.Initialized && operation.Kind is MirRawStorageOperationKind.Read
			or MirRawStorageOperationKind.AssignReplace or MirRawStorageOperationKind.MoveLiveValue
			or MirRawStorageOperationKind.DestroyLiveValue or MirRawStorageOperationKind.Drop;
	}

	internal static bool RequiresUnwindSafeRelease(MirRawStorageOperation operation)
	{
		return operation.Kind == MirRawStorageOperationKind.InitializeInPlace && operation.LiveBorrow;
	}
}
