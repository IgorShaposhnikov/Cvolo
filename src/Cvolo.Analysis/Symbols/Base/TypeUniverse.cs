namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Owns declaration handles and canonical compound keys for one binding snapshot.
/// A stable producer declaration key can be rehydrated in another universe, but its
/// local identity and completed semantic facts are never shared across snapshots.
/// </summary>
internal sealed class TypeUniverse
{
	private long _nextDeclaration;
	private readonly Dictionary<TypeIdentity, TypeIdentity> _identities = [];

	/// <summary>
	/// Allocates a declaration shell identity without depending on its fields or signature.
	/// The binder publishes the identity before computing dependent facts.
	/// </summary>
	public TypeIdentity AllocateDeclaration(PackageDeclarationKey? declarationKey = null, string? stableToken = null)
	{
		return TypeIdentity.ForDeclaration(this, checked(++_nextDeclaration), declarationKey, stableToken);
	}

	/// <summary>
	/// Interns immutable compound keys by full equality. A hash match alone is not sufficient.
	/// Only identities in this snapshot can enter this table.
	/// </summary>
	internal TypeIdentity Intern(TypeIdentity identity)
	{
		if (!ReferenceEquals(identity.Universe, this))
			throw new InvalidOperationException("Cannot intern a type from another compilation universe.");

		if (_identities.TryGetValue(identity, out var existing))
			return existing;

		_identities.Add(identity, identity);

		return identity;
	}
}
