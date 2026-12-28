using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// Represents a safe reference type (<c>ref T</c> or <c>refvar T</c>) with optional mutability.
/// </summary>
public sealed class PointerTypeSymbol(TypeSymbol referencedType, bool isMutable)
	: TypeSymbol($"{(isMutable ? "refvar" : "ref")} {referencedType.Name}", TypeIdentity.Reference(referencedType, isMutable))
{
	/// <summary>
	/// Type referenced through the safe reference.
	/// </summary>
	public TypeSymbol ReferencedType { get; } = referencedType;

	/// <summary>
	/// True when the reference grants mutable access.
	/// </summary>
	public bool IsMutable { get; } = isMutable;

	/// <summary>
	/// Display spelling of the reference type.
	/// </summary>
	public override string Name => $"{(IsMutable ? "refvar" : "ref")} {ReferencedType.Name}";
}
