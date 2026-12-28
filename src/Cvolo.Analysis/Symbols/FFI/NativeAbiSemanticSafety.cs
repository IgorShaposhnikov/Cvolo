using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Symbols.FFI;

/// <summary>
/// Detects resource-bearing values that cannot safely cross the native ABI boundary.
/// </summary>
public static class NativeAbiSemanticSafety
{
	/// <summary>
	/// Checks whether a type transitively contains a resource-bearing value without binding context.
	/// </summary>
	public static bool ContainsResourceBearingValue(TypeSymbol type)
	{
		return ContainsStatic(type, []);
	}

	/// <summary>
	/// Checks whether a type transitively contains a resource-bearing value using bound destructor facts.
	/// </summary>
	public static bool ContainsResourceBearingValue(BindingContext context, TypeSymbol type)
	{
		return Contains(context, type, []);
	}

	/// <summary>
	/// Traverses a type graph with cycle tracking to find resource-bearing values using bound facts.
	/// </summary>
	private static bool Contains(BindingContext context, TypeSymbol type, HashSet<TypeSymbol> active)
	{
		switch (type)
		{
			case var candidate when ReferenceEquals(candidate, TypeSymbol.String):
				return true;

			case ArrayTypeSymbol array:
				return Contains(context, array.ElementType, active);

			case StructTypeSymbol structure:
				if (!active.Add(structure))
					return false;

				try
				{
					if (structure.HasDestructor || context.Destructors.ContainsKey(structure.Identity))
					{
						return true;
					}

					if (structure.EmbeddedType is { } embeddedType)
					{
						if (Contains(context, embeddedType, active))
							return true;
					}

					return structure.Fields.Any(field => Contains(context, field.Type, active));
				}
				finally
				{
					active.Remove(structure);
				}

			case UnionTypeSymbol { IsUnsafe: true } union:
				if (!active.Add(union))
					return false;

				try
				{
					return union.Fields.Any(field => !field.IsVoidVariant && Contains(context, field.Type, active));
				}
				finally
				{
					active.Remove(union);
				}

			default:
				return false;
		}
	}

	/// <summary>
	/// Traverses a type graph with cycle tracking to find resource-bearing values without binding context.
	/// </summary>
	private static bool ContainsStatic(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		switch (type)
		{
			case var candidate when ReferenceEquals(candidate, TypeSymbol.String):
				return true;

			case ArrayTypeSymbol array:
				return ContainsStatic(array.ElementType, active);

			case StructTypeSymbol structure:
				if (!active.Add(structure))
					return false;

				try
				{
					if (structure.HasDestructor)
					{
						return true;
					}

					if (structure.EmbeddedType is { } embeddedType)
					{
						if (ContainsStatic(embeddedType, active))
							return true;
					}

					return structure.Fields.Any(field => ContainsStatic(field.Type, active));
				}
				finally
				{
					active.Remove(structure);
				}

			case UnionTypeSymbol { IsUnsafe: true } union:
				if (!active.Add(union))
					return false;

				try
				{
					return union.Fields.Any(field => !field.IsVoidVariant && ContainsStatic(field.Type, active));
				}
				finally
				{
					active.Remove(union);
				}

			default:
				return false;
		}
	}
}
