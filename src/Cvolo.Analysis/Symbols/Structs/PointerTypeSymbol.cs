using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Structs;

public sealed class PointerTypeSymbol(TypeSymbol referencedType, bool isMutable)
: TypeSymbol($"{(isMutable ? "refvar" : "ref")} {referencedType.Name}", TypeIdentity.Reference(referencedType, isMutable))
{
	public TypeSymbol ReferencedType { get; } = referencedType;
	public bool IsMutable { get; } = isMutable;
	public override string Name => $"{(IsMutable ? "refvar" : "ref")} {ReferencedType.Name}";
}
