using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// ABI-affecting attributes shared by declaration and call materialization.
/// </summary>
public enum AbiAttributeKind
{
	ZeroExtend,
	StructureReturn,
	ByValue
}

/// <summary>
/// An attribute at a physical signature position, optionally carrying its storage type.
/// </summary>
public sealed record AbiAttributePlan(int Index, AbiAttributeKind Kind, TypeSymbol? StorageType = null);
