using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Collections;

/// <summary>
/// Represents a fixed-size array type whose element type and extent form its identity.
/// </summary>
public sealed class ArrayTypeSymbol(TypeSymbol elementType, int size) : TypeSymbol($"{elementType.Name}[{size}]", TypeIdentity.Array(elementType, size))
{
	/// <summary>
	/// Element type stored in each array slot.
	/// </summary>
	public TypeSymbol ElementType { get; } = elementType;

	/// <summary>
	/// Declared number of elements in the array.
	/// </summary>
	public int Size { get; } = size;
}
