using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Layout;

/// <summary>
/// Selects the physical representation of a concrete union.
/// </summary>
public enum UnionRepresentation
{
	Raw,
	Tagged,
	NullPointer
}

/// <summary>
/// The target-bound storage decision for a union. PayloadExtent excludes the tag and
/// tail padding; AlignmentCarrier identifies a variant whose alignment the storage
/// must preserve without changing the payload extent.
/// </summary>
public sealed record UnionLayoutPlan(
	TargetContext Target,
	UnionRepresentation Representation,
	long Size,
	long Alignment,
	long PayloadExtent,
	long? TagOffset,
	TypeSymbol? AlignmentCarrier);
