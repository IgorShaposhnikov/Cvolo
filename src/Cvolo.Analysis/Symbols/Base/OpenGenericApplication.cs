namespace Cvolo.Analysis.Symbols.Base;

/// <summary>
/// An immutable dependent application of a generic declaration. The bound argument identities,
/// rather than the written spelling, describe which declaration parameters are substituted.
/// No concrete storage, callable body or ABI is implied by the application.
/// </summary>
public sealed class OpenGenericApplication
{
	/// <summary>
	/// Captures a generic declaration together with its bound arguments as an immutable snapshot.
	/// </summary>
	internal OpenGenericApplication(TypeSymbol definition, IReadOnlyList<TypeSymbol> arguments)
	{
		Definition = definition;
		Arguments = Array.AsReadOnly(arguments.ToArray());
	}

	/// <summary>
	/// The generic declaration that receives the arguments.
	/// </summary>
	public TypeSymbol Definition { get; }

	/// <summary>
	/// Ordered bound argument identities of the application.
	/// </summary>
	public IReadOnlyList<TypeSymbol> Arguments { get; }
}
