using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// Represents a raw pointer type (T*) — distinct from PointerTypeSymbol (ref/refvar T).
/// Only valid inside unsafe contexts.
/// </summary>
public sealed class RawPointerTypeSymbol(TypeSymbol elementType) : TypeSymbol($"{elementType.Name}*", TypeIdentity.RawPointer(elementType))
{
	/// <summary>
	/// Pointee type addressed by the raw pointer.
	/// </summary>
	public TypeSymbol ElementType { get; } = elementType;

	/// <summary>
	/// Display spelling of the raw pointer type.
	/// </summary>
	public override string Name => $"{ElementType.Name}*";
}
