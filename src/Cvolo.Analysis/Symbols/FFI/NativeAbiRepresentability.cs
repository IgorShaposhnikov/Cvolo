using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Symbols.FFI;

/// <summary>
/// Fail-closed predicate answering whether a type is representable verbatim at a given
/// position of the C ABI boundary. Aggregate/data positions are validated transitively by value;
/// raw pointers and native delegates terminate that traversal because only one pointer word is
/// embedded.
/// </summary>
public static class NativeAbiRepresentability
{
	private static readonly IReadOnlyList<TypeSymbol> DirectScalarTypes =
	[
		TypeSymbol.Bool,
		TypeSymbol.SByte,
		TypeSymbol.Byte,
		TypeSymbol.Short,
		TypeSymbol.UShort,
		TypeSymbol.Int,
		TypeSymbol.UInt,
		TypeSymbol.Long,
		TypeSymbol.ULong,
		TypeSymbol.NInt,
		TypeSymbol.NUInt,
		TypeSymbol.Float,
		TypeSymbol.Double,
		TypeSymbol.Char,
		TypeSymbol.NChar
	];

	/// <summary>
	/// Checks whether a type is representable verbatim at the given C ABI boundary position.
	/// </summary>
	public static bool IsNativeAbiRepresentable(TypeSymbol type, NativeAbiPosition position)
	{
		return IsNativeAbiRepresentable(type, position, []);
	}

	/// <summary>
	/// Traverses aggregates by value with cycle tracking to decide native representability.
	/// </summary>
	private static bool IsNativeAbiRepresentable(TypeSymbol type, NativeAbiPosition position, HashSet<TypeSymbol> activeByValue)
	{
		switch (type)
		{
			case var candidate when ReferenceEquals(candidate, TypeSymbol.Void):
				return position == NativeAbiPosition.Return;

			case var candidate when IsDirectScalarType(candidate):
				return true;

			case var candidate when ReferenceEquals(candidate, TypeSymbol.String):
				return false;

			case RawPointerTypeSymbol:
				return true;

			case ArrayTypeSymbol array:
				if (position is NativeAbiPosition.Parameter
					or NativeAbiPosition.Return
					or NativeAbiPosition.ImportedExternParameter)
				{
					return false;
				}

				return IsNativeAbiRepresentable(array.ElementType, NativeAbiPosition.AggregateField, activeByValue);

			case EnumTypeSymbol enumType:
				if (!enumType.HasExplicitStorageType)
					return false;

				return IsNativeAbiRepresentable(enumType.StorageType, NativeAbiPosition.AggregateField, activeByValue);

			case DelegateTypeSymbol { IsNative: true } delegateType:
				return !string.IsNullOrEmpty(delegateType.CallingConvention);

			case DelegateTypeSymbol:
				return false;

			case StructTypeSymbol structure:
				// A native by-value aggregate (including nested fields and array elements)
				// must keep its C declaration order. Compiler-optimized field placement is
				// not observable to a foreign caller and is therefore rejected up front.
				// Zero-sized aggregates are rejected as by-value native values because
				// no approved native ABI rule provides them a non-null niche or address.
				if (IsZeroSizedByValue(structure, []))
					return false;

				if (structure.HasDestructor)
					return false;

				if (!structure.IsSequentialLayout)
					return false;

				return IsAbiSafeStruct(structure, activeByValue);

			case UnionTypeSymbol { IsUnsafe: true } rawUnion:
				return IsAbiSafeRawUnion(rawUnion, activeByValue);

			default:
				return false;
		}
	}

	/// <summary>
	/// Checks whether a type belongs to the fixed set of scalar primitives accepted by value.
	/// </summary>
	private static bool IsDirectScalarType(TypeSymbol type)
	{
		foreach (var scalarType in DirectScalarTypes)
		{
			if (ReferenceEquals(type, scalarType))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether a type has zero physical size when embedded by value in a native aggregate.
	/// </summary>
	private static bool IsZeroSizedByValue(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (!active.Add(type))
			return false;

		try
		{
			switch (type)
			{
				case StructTypeSymbol structure:
					if (structure.StorageFields.Count == 0)
						return true;

					return structure.StorageFields.All(field => IsZeroSizedByValue(field.Type, active));

				case ArrayTypeSymbol array:
					if (array.Size == 0)
						return true;

					if (array.Size > 0)
						return IsZeroSizedByValue(array.ElementType, active);

					return false;

				default:
					return false;
			}
		}
		finally
		{
			active.Remove(type);
		}
	}

	/// <summary>
	/// Names the first by-value struct on a native boundary that lacks [SequentialLayout],
	/// so callers can add an actionable hint to their representability diagnostic.
	/// </summary>
	public static string? FindUnsequencedAggregate(TypeSymbol type, NativeAbiPosition position)
	{
		return FindUnsequencedAggregate(type, position, []);
	}

	/// <summary>
	/// Recursively searches by-value aggregates with cycle tracking for the first unsequenced struct.
	/// </summary>
	private static string? FindUnsequencedAggregate(TypeSymbol type, NativeAbiPosition position, HashSet<TypeSymbol> active)
	{
		switch (type)
		{
			case StructTypeSymbol structure:
				if (!structure.IsSequentialLayout)
					return structure.Name;

				if (!active.Add(structure))
					return null;

				try
				{
					foreach (var field in structure.Fields)
					{
						if (FindUnsequencedAggregate(field.Type, NativeAbiPosition.AggregateField, active) is { } nested)
						{
							return nested;
						}
					}
				}
				finally
				{
					active.Remove(structure);
				}

				return null;

			case ArrayTypeSymbol array:
				if (position is NativeAbiPosition.Parameter or NativeAbiPosition.Return)
					return null;

				return FindUnsequencedAggregate(array.ElementType, NativeAbiPosition.AggregateField, active);

			case UnionTypeSymbol { IsUnsafe: true } union:
				if (!active.Add(union))
					return null;

				try
				{
					foreach (var field in union.Fields)
					{
						if (field.IsVoidVariant)
							continue;

						if (FindUnsequencedAggregate(field.Type, NativeAbiPosition.RawUnionField, active) is { } nested)
						{
							return nested;
						}
					}
				}
				finally
				{
					active.Remove(union);
				}

				return null;

			default:
				return null;
		}
	}

	/// <summary>
	/// Returns an actionable suffix for a native representability diagnostic, or an empty string.
	/// </summary>
	public static string SequentialLayoutHint(TypeSymbol type, NativeAbiPosition position)
	{
		if (FindUnsequencedAggregate(type, position) is { } name)
		{
			var message = $" Struct '{name}' crosses the boundary by value and must be marked [SequentialLayout] (including nested by-value structs).";

			return message;
		}

		return string.Empty;
	}

	/// <summary>
	/// Checks whether a type transitively contains an enum without an explicit storage type.
	/// </summary>
	public static bool ContainsEnumWithoutExplicitStorage(TypeSymbol type)
	{
		return ContainsEnumWithoutExplicitStorage(type, []);
	}

	/// <summary>
	/// Traverses aggregates with cycle tracking to find enums lacking explicit storage types.
	/// </summary>
	private static bool ContainsEnumWithoutExplicitStorage(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		switch (type)
		{
			case EnumTypeSymbol enumType:
				return !enumType.HasExplicitStorageType;

			case ArrayTypeSymbol array:
				return ContainsEnumWithoutExplicitStorage(array.ElementType, active);

			case StructTypeSymbol structure:
				if (!active.Add(structure))
					return false;

				try
				{
					return structure.Fields.Any(field => ContainsEnumWithoutExplicitStorage(field.Type, active));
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
					return union.Fields.Any(field => !field.IsVoidVariant && ContainsEnumWithoutExplicitStorage(field.Type, active));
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
	/// Checks whether a struct is safe to pass by value at the C ABI boundary.
	/// </summary>
	public static bool IsAbiSafeStruct(StructTypeSymbol structure)
	{
		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(structure))
			return false;

		return IsAbiSafeStruct(structure, []);
	}

	/// <summary>
	/// Validates a struct's layout and fields by value with recursive cycle tracking.
	/// </summary>
	private static bool IsAbiSafeStruct(StructTypeSymbol structure, HashSet<TypeSymbol> activeByValue)
	{
		if (structure.HasDestructor)
			return false;

		// A recursive by-value aggregate has no finite C object layout. Pointer recursion never
		// reaches this branch because RawPointerTypeSymbol terminates the traversal above.
		if (!activeByValue.Add(structure))
			return false;

		try
		{
			foreach (var field in structure.Fields)
			{
				if (!IsNativeAbiRepresentable(field.Type, NativeAbiPosition.AggregateField, activeByValue))
				{
					return false;
				}
			}

			return true;
		}
		finally
		{
			activeByValue.Remove(structure);
		}
	}

	/// <summary>
	/// Checks whether an unsafe raw union is safe to pass by value at the C ABI boundary.
	/// </summary>
	public static bool IsAbiSafeRawUnion(UnionTypeSymbol union)
	{
		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(union))
			return false;

		return IsAbiSafeRawUnion(union, []);
	}

	/// <summary>
	/// Validates a raw union's variants by value with recursive cycle tracking.
	/// </summary>
	private static bool IsAbiSafeRawUnion(UnionTypeSymbol union, HashSet<TypeSymbol> activeByValue)
	{
		if (union.Fields.Count == 0)
			return false;

		if (!activeByValue.Add(union))
			return false;

		try
		{
			foreach (var field in union.Fields)
			{
				if (field.IsVoidVariant)
					return false;

				if (!IsNativeAbiRepresentable(field.Type, NativeAbiPosition.RawUnionField, activeByValue))
				{
					return false;
				}
			}

			return true;
		}
		finally
		{
			activeByValue.Remove(union);
		}
	}
}
