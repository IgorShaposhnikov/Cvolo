namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// An immutable dependent application of a generic declaration. The bound argument identities,
/// rather than the written spelling, describe which declaration parameters are substituted.
/// No concrete storage, callable body or ABI is implied by the application.
/// </summary>
public sealed class OpenGenericApplication
{
	internal OpenGenericApplication(TypeSymbol definition, IReadOnlyList<TypeSymbol> arguments)
	{
		Definition = definition;
		Arguments = Array.AsReadOnly(arguments.ToArray());
	}

	public TypeSymbol Definition { get; }
	public IReadOnlyList<TypeSymbol> Arguments { get; }
}
