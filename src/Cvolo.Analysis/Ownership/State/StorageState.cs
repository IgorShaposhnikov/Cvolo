namespace Cvolo.Analysis.Ownership;

/// <summary>
/// Abstract storage validity. Valid storage may still hold moved,
/// uninitialized or destroying contents; validity alone is not liveness.
/// </summary>
internal enum StorageValidity
{
	/// <summary>
	/// Storage validity has not begun for the origin.
	/// </summary>
	NotBegun,

	/// <summary>
	/// Storage is valid and may hold contents.
	/// </summary>
	Valid,

	/// <summary>
	/// Storage validity has ended and the origin is no longer usable.
	/// </summary>
	Ended
}

/// <summary>
/// Validity and abstract generation of one storage origin. A static
/// allocation site remains an instance family and cannot authorize a strong
/// update without a separate runtime-singleton proof.
/// </summary>
internal sealed record StorageState(StorageId Storage, StorageValidity Validity, int Generation = 0)
{
	/// <summary>
	/// Indicates whether the storage origin is currently valid.
	/// </summary>
	internal bool IsValid => Validity == StorageValidity.Valid;

	/// <summary>
	/// Indicates whether the storage origin represents a runtime instance family.
	/// </summary>
	internal bool IsRuntimeInstanceFamily
	{
		get => Storage.IsInstanceFamily;
	}

	/// <summary>
	/// Indicates whether a strong update is permitted without a runtime-singleton proof.
	/// </summary>
	internal bool CanProveStrongUpdate => IsValid && !IsRuntimeInstanceFamily;

	/// <summary>
	/// Creates a storage state whose storage validity has not begun.
	/// </summary>
	internal static StorageState NotBegun(StorageId storage)
	{
		return new StorageState(storage, StorageValidity.NotBegun);
	}

	/// <summary>
	/// Creates a valid storage state at the requested generation.
	/// </summary>
	internal static StorageState Valid(StorageId storage, int generation = 0)
	{
		return new StorageState(storage, StorageValidity.Valid, generation);
	}

	/// <summary>
	/// Creates a storage state whose storage validity has ended.
	/// </summary>
	internal static StorageState Ended(StorageId storage, int generation = 0)
	{
		return new StorageState(storage, StorageValidity.Ended, generation);
	}
}
