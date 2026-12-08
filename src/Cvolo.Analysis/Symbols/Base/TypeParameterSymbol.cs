namespace Cvolo.Analysis.Symbols.Base;

public sealed class TypeParameterSymbol(string name, TypeIdentity? identity = null) : TypeSymbol(name, identity ?? TypeIdentity.Parameter(TypeIdentity.NewDeclaration(), 0))
{
}
