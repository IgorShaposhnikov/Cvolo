using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// One named variant of a union type together with its payload type.
/// </summary>
public sealed class UnionFieldSymbol(string name, TypeSymbol type, bool isVoidVariant)
{
	/// <summary>
	/// Source name of the variant.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// Payload type stored by the variant.
	/// </summary>
	public TypeSymbol Type { get; } = type;

	/// <summary>
	/// True when the variant carries no payload.
	/// </summary>
	public bool IsVoidVariant { get; } = isVoidVariant;

	/// <summary>
	/// A union variant inherits the visibility tier of its parent union declaration.
	/// </summary>
	public Visibility Visibility { get; set; } = Visibility.Internal;
}
