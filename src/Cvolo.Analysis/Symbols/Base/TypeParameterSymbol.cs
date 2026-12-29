namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// Represents a generic type parameter whose identity denotes a dependent substitution slot.
/// </summary>
public sealed class TypeParameterSymbol(string name, TypeIdentity? identity = null) : TypeSymbol(name, identity ?? TypeIdentity.Parameter(TypeIdentity.NewDeclaration(), 0))
{
}
