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
	public static bool IsNativeAbiRepresentable(TypeSymbol type, NativeAbiPosition position)
	{
		return IsNativeAbiRepresentable(type, position, []);
	}

	private static bool IsNativeAbiRepresentable(TypeSymbol type, NativeAbiPosition position, HashSet<TypeSymbol> activeByValue)
	{
		switch (type)
		{
			case var t when ReferenceEquals(t, TypeSymbol.Void):
				return position == NativeAbiPosition.Return;

			case var t when ReferenceEquals(t, TypeSymbol.Bool)
				|| ReferenceEquals(t, TypeSymbol.SByte)
				|| ReferenceEquals(t, TypeSymbol.Byte)
				|| ReferenceEquals(t, TypeSymbol.Short)
				|| ReferenceEquals(t, TypeSymbol.UShort)
				|| ReferenceEquals(t, TypeSymbol.Int)
				|| ReferenceEquals(t, TypeSymbol.UInt)
				|| ReferenceEquals(t, TypeSymbol.Long)
				|| ReferenceEquals(t, TypeSymbol.ULong)
				|| ReferenceEquals(t, TypeSymbol.NInt)
				|| ReferenceEquals(t, TypeSymbol.NUInt)
				|| ReferenceEquals(t, TypeSymbol.Float)
				|| ReferenceEquals(t, TypeSymbol.Double)
				|| ReferenceEquals(t, TypeSymbol.Char):
				return true;

			case var t when ReferenceEquals(t, TypeSymbol.String):
				return position == NativeAbiPosition.ImportedExternParameter;

			case RawPointerTypeSymbol:
				return true;

			case ArrayTypeSymbol array:
				if (position is NativeAbiPosition.Parameter or NativeAbiPosition.Return or NativeAbiPosition.ImportedExternParameter)
					return false;
				return IsNativeAbiRepresentable(array.ElementType, NativeAbiPosition.AggregateField, activeByValue);

			case EnumTypeSymbol enumType:
				return enumType.HasExplicitStorageType
					&& IsNativeAbiRepresentable(enumType.StorageType, NativeAbiPosition.AggregateField, activeByValue);

			case DelegateTypeSymbol { IsNative: true } del:
				return !string.IsNullOrEmpty(del.CallingConvention);

			case DelegateTypeSymbol:
				return false;

			case StructTypeSymbol str:
				// A native by-value aggregate (including nested fields and array elements)
				// must keep its C declaration order. Compiler-optimized field placement is
				// not observable to a foreign caller and is therefore rejected up front.
				// Zero-sized aggregates are rejected as by-value native values because
				// no approved native ABI rule provides them a non-null niche or address.
				if (IsZeroSizedByValue(str, []))
					return false;

				return !str.HasDestructor && str.IsSequentialLayout && IsAbiSafeStruct(str, activeByValue);

			case UnionTypeSymbol { IsUnsafe: true } rawUnion:
				return IsAbiSafeRawUnion(rawUnion, activeByValue);

			default:
				return false;
		}
	}

	private static bool IsZeroSizedByValue(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (!active.Add(type))
			return false;

		try
		{
			return type switch
			{
				StructTypeSymbol structure => structure.StorageFields.Count == 0
					|| structure.StorageFields.All(field => IsZeroSizedByValue(field.Type, active)),
				ArrayTypeSymbol array => array.Size == 0
					|| array.Size > 0 && IsZeroSizedByValue(array.ElementType, active),
				_ => false
			};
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

	private static string? FindUnsequencedAggregate(TypeSymbol type, NativeAbiPosition position, HashSet<TypeSymbol> active)
	{
		switch (type)
		{
			case StructTypeSymbol str:
				if (!str.IsSequentialLayout)
					return str.Name;

				if (!active.Add(str))
					return null;

				try
				{
					foreach (var field in str.Fields)
					{
						if (FindUnsequencedAggregate(field.Type, NativeAbiPosition.AggregateField, active) is { } nested)
						{
							return nested;
						}
					}
				}
				finally
				{
					active.Remove(str);
				}

				return null;
			case ArrayTypeSymbol array when position != NativeAbiPosition.Parameter && position != NativeAbiPosition.Return:
				return FindUnsequencedAggregate(array.ElementType, NativeAbiPosition.AggregateField, active);
			case UnionTypeSymbol { IsUnsafe: true } union:
				if (!active.Add(union))
					return null;

				try
				{
					foreach (var field in union.Fields)
					{
						if (!field.IsVoidVariant && FindUnsequencedAggregate(field.Type, NativeAbiPosition.RawUnionField, active) is { } nested)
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

	/// <summary>Actionable suffix for a native representability diagnostic, or empty.</summary>
	public static string SequentialLayoutHint(TypeSymbol type, NativeAbiPosition position)
	{
		return FindUnsequencedAggregate(type, position) is { } name
				? $" Struct '{name}' crosses the boundary by value and must be marked [SequentialLayout] (including nested by-value structs)."
				: string.Empty;
	}

	public static bool ContainsEnumWithoutExplicitStorage(TypeSymbol type)
		=> ContainsEnumWithoutExplicitStorage(type, []);

	private static bool ContainsEnumWithoutExplicitStorage(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		switch (type)
		{
			case EnumTypeSymbol e: return !e.HasExplicitStorageType;
			case ArrayTypeSymbol a: return ContainsEnumWithoutExplicitStorage(a.ElementType, active);
			case StructTypeSymbol s:
				if (!active.Add(s))
					return false;

				try
				{
					return s.Fields.Any(f => ContainsEnumWithoutExplicitStorage(f.Type, active));
				}
				finally
				{
					active.Remove(s);
				}
			case UnionTypeSymbol { IsUnsafe: true } u:
				if (!active.Add(u))
				{
					return false;
				}

				try
				{
					return u.Fields.Where(f => !f.IsVoidVariant).Any(f => ContainsEnumWithoutExplicitStorage(f.Type, active));
				}
				finally
				{
					active.Remove(u);
				}
			default:
				return false;
		}
	}

	public static bool IsAbiSafeStruct(StructTypeSymbol str) => !NativeAbiSemanticSafety.ContainsResourceBearingValue(str) && IsAbiSafeStruct(str, []);

	private static bool IsAbiSafeStruct(StructTypeSymbol str, HashSet<TypeSymbol> activeByValue)
	{
		if (str.HasDestructor)
		{
			return false;
		}
		// A recursive by-value aggregate has no finite C object layout. Pointer recursion never
		// reaches this branch because RawPointerTypeSymbol terminates the traversal above.
		if (!activeByValue.Add(str))
		{
			return false;
		}

		try
		{
			foreach (var field in str.Fields)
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
			activeByValue.Remove(str);
		}
	}

	public static bool IsAbiSafeRawUnion(UnionTypeSymbol union) => !NativeAbiSemanticSafety.ContainsResourceBearingValue(union) && IsAbiSafeRawUnion(union, []);

	private static bool IsAbiSafeRawUnion(UnionTypeSymbol union, HashSet<TypeSymbol> activeByValue)
	{
		if (union.Fields.Count == 0 || !activeByValue.Add(union))
		{
			return false;
		}

		try
		{
			foreach (var field in union.Fields)
			{
				if (field.IsVoidVariant
					|| !IsNativeAbiRepresentable(field.Type, NativeAbiPosition.RawUnionField, activeByValue))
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
