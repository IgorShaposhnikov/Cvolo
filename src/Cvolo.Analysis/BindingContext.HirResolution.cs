using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	/// <summary>
	/// Materializes the semantic type symbol for a concrete identity retained by
	/// published HIR or a selected call plan. Missing symbols return null instead
	/// of fabricating a fallback type.
	/// </summary>
	internal TypeSymbol? ResolveTypeIdentity(TypeIdentity identity)
	{
		var primitive = identity.Primitive;
		if (primitive != PrimitiveKind.None)
		{
			var primitiveName = primitive.ToString().ToLowerInvariant();

			return TypeSymbol.FromName(primitiveName);
		}

		if (_constructedTypes.TryGetValue(identity, out var constructed))
		{
			return constructed;
		}

		if (FindDeclaredType(identity) is { } declared)
		{
			return declared;
		}

		var elementIdentity = identity.ElementIdentity;

		if (identity.ReferenceReferent is { } referentIdentity)
		{
			if (ResolveTypeIdentity(referentIdentity) is { } referent)
			{
				return new PointerTypeSymbol(referent, identity.ReferenceIsMutable);
			}
		}

		if (identity.IsRawPointer && elementIdentity is not null)
		{
			if (ResolveTypeIdentity(elementIdentity) is { } rawElement)
			{
				return new RawPointerTypeSymbol(rawElement);
			}
		}

		if (identity.IsArray && elementIdentity is not null)
		{
			if (ResolveTypeIdentity(elementIdentity) is { } arrayElement)
			{
				return new ArrayTypeSymbol(arrayElement, identity.ArrayExtent);
			}
		}

		if (identity.IsSlice && elementIdentity is not null)
		{
			if (ResolveTypeIdentity(elementIdentity) is { } sliceElement)
			{
				return new SliceTypeSymbol(sliceElement);
			}
		}

		return null;
	}

	/// <summary>
	/// Finds the selected function symbol whose stable callable identity is stored
	/// in a published HIR call selection.
	/// </summary>
	internal FunctionSymbol? FindSelectedFunction(TypeIdentity callableIdentity)
	{
		foreach (var pair in _selectedCallableIdentities)
		{
			if (pair.Value.Equals(callableIdentity))
			{
				return pair.Key;
			}
		}

		return null;
	}

	/// <summary>
	/// Searches the declared type tables for a symbol with the exact identity.
	/// </summary>
	private TypeSymbol? FindDeclaredType(TypeIdentity identity)
	{
		var tables = new IEnumerable<TypeSymbol>[]
		{
			StructTypes.Values,
			UnionTypes.Values,
			EnumTypes.Values,
			DelegateTypes.Values,
			InterfaceTypes.Values,
			ProtocolTypes.Values,
		};

		foreach (var table in tables)
		{
			foreach (var type in table)
			{
				if (type.Identity.Equals(identity))
				{
					return type;
				}
			}
		}

		return null;
	}
}
