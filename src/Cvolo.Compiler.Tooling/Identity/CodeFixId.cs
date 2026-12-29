namespace Cvolo.Compiler.Tooling;

/// <summary>
/// Opaque identity of one compiler-provided code fix within one immutable project snapshot.
/// Equality is meaningful only for ids obtained from the same snapshot; the backing
/// representation is not public API and must not be persisted or serialized as a durable identity.
/// </summary>
public readonly record struct CodeFixId
{
	/// <summary>
	/// The token of the snapshot that produced this identifier.
	/// </summary>
	internal Guid SnapshotToken { get; }

	/// <summary>
	/// The snapshot-local numeric identity of the code fix.
	/// </summary>
	internal int Value { get; }

	/// <summary>
	/// Creates an identifier scoped to one snapshot.
	/// </summary>
	internal CodeFixId(Guid snapshotToken, int value)
	{
		SnapshotToken = snapshotToken;
		Value = value;
	}

	/// <summary>
	/// Formats the identifier for diagnostics without exposing the snapshot token.
	/// </summary>
	public override string ToString()
	{
		return $"code-fix:{Value}";
	}
}
