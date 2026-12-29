using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// A named enum variant together with its encoded integer value.
/// </summary>
public sealed record EnumVariantSymbol(string Name, long Value);

/// <summary>
/// A nominal enum type storing an explicit or inferred integer storage type.
/// </summary>
public sealed class EnumTypeSymbol(
	string name,
	IReadOnlyList<EnumVariantSymbol> variants,
	TypeSymbol storageType, TypeIdentity? identity = null) : TypeSymbol(name, identity)
{
	/// <summary>
	/// Underlying integer storage type of the enum.
	/// </summary>
	public TypeSymbol StorageType { get; } = storageType;

	/// <summary>
	/// Declared variants in source order.
	/// </summary>
	public IReadOnlyList<EnumVariantSymbol> Variants { get; } = variants;

	/// <summary>
	/// True when the declaration names its storage type explicitly.
	/// </summary>
	public bool HasExplicitStorageType { get; set; }

	/// <summary>
	/// True when variants combine as flag bits.
	/// </summary>
	public bool IsFlags { get; set; }

	/// <summary>
	/// True when consumers must not assume every value is a declared variant.
	/// </summary>
	public bool IsNonExhaustive { get; set; }

	/// <summary>
	/// True when unused results of this enum type are rejected.
	/// </summary>
	public bool IsMustUse { get; set; } = false;

	/// <summary>
	/// Optional diagnostic message for an unused must-use result.
	/// </summary>
	public string? MustUseMessage { get; set; }

	/// <summary>
	/// Finds the declared variant with the given source name, or returns null.
	/// </summary>
	public EnumVariantSymbol? FindVariant(string variantName)
	{
		return Variants.FirstOrDefault(variant => variant.Name == variantName);
	}
}
