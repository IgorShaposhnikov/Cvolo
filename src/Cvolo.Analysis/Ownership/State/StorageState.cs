namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Abstract storage validity. Valid storage may still hold moved,
/// uninitialized or destroying contents; validity alone is not liveness.
/// </summary>
internal enum StorageValidity
{
	NotBegun,
	Valid,
	Ended
}

/// <summary>
/// Validity and abstract generation of one storage origin. A static
/// allocation site remains an instance family and cannot authorize a strong
/// update without a separate runtime-singleton proof.
/// </summary>
internal sealed record StorageState(StorageId Storage, StorageValidity Validity, int Generation = 0)
{
	internal bool IsValid => Validity == StorageValidity.Valid;

	internal bool IsRuntimeInstanceFamily => Storage.IsInstanceFamily;

	internal bool CanProveStrongUpdate => IsValid && !IsRuntimeInstanceFamily;

	internal static StorageState NotBegun(StorageId storage)
	{
		return new StorageState(storage, StorageValidity.NotBegun);
	}

	internal static StorageState Valid(StorageId storage, int generation = 0)
	{
		return new StorageState(storage, StorageValidity.Valid, generation);
	}

	internal static StorageState Ended(StorageId storage, int generation = 0)
	{
		return new StorageState(storage, StorageValidity.Ended, generation);
	}
}
