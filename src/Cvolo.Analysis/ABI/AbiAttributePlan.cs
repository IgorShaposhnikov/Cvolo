using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// ABI-affecting attributes shared by declaration and call materialization.
/// </summary>
public enum AbiAttributeKind
{
	/// <summary>
	/// Requests zero-extension of a native boolean scalar at the C boundary.
	/// </summary>
	ZeroExtend,

	/// <summary>
	/// Passes a hidden pointer to caller-allocated storage for an indirect aggregate result.
	/// </summary>
	StructureReturn,

	/// <summary>
	/// Passes an aggregate argument by value according to the SysV x64 ABI.
	/// </summary>
	ByValue
}

/// <summary>
/// An attribute at a physical signature position, optionally carrying its storage type.
/// </summary>
/// <param name="Index">
/// One-based physical attribute position; zero is reserved for the return value.
/// </param>
/// <param name="Kind">
/// ABI attribute kind to apply at that position.
/// </param>
/// <param name="StorageType">
/// Semantic storage type supplying the payload for a structure-return or by-value attribute;
/// null when the attribute carries no payload.
/// </param>
public sealed record AbiAttributePlan(int Index, AbiAttributeKind Kind, TypeSymbol? StorageType = null);
