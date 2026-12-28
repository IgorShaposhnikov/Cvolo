using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Collections;

/// <summary>
/// Represents a dynamic slice type such as <c>int[]</c>.
/// It is internally compiled as the fat pointer structure { ptr, i32 }.
/// </summary>
public sealed class SliceTypeSymbol(TypeSymbol elementType) : TypeSymbol($"{elementType.Name}[]", TypeIdentity.Slice(elementType))
{
	/// <summary>
	/// Element type addressed by the slice.
	/// </summary>
	public TypeSymbol ElementType { get; } = elementType;
}
