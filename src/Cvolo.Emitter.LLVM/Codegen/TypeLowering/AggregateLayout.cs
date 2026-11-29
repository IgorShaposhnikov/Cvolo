using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Provides the LLVM-facing view of the compiler's single authoritative layout service.
/// </summary>
/// <remarks>
/// Struct field indices and aggregate sizes are read from <see cref="TypeLayoutService"/>. The
/// declaration-order rules remain only as a fallback for contexts that have not been bound yet.
/// Union variant indices stay semantic: they are tag values, not physical field indices.
/// </remarks>
internal sealed class AggregateLayout(int nativePointerBits = 64, Func<TypeLayoutService?>? layoutServiceProvider = null)
{
	private readonly int _nativePointerBytes = Math.Max(1, nativePointerBits / 8);
	private readonly Func<TypeLayoutService?>? _layoutServiceProvider = layoutServiceProvider;

	private TypeLayoutService? Service => _layoutServiceProvider?.Invoke();

	/// <summary>
	/// Returns the authoritative physical index of a semantic struct field.
	/// </summary>
	/// <exception cref="KeyNotFoundException">Thrown when the requested field is not declared.</exception>
	public int GetFieldIndex(StructTypeSymbol type, string name)
	{
		var service = Service;
		if (service is not null)
			return service.GetStructPlan(type).PhysicalIndex(name);

		for (var i = 0; i < type.Fields.Count; i++)
		{
			if (type.Fields[i].Name == name)
				return i;
		}

		throw new KeyNotFoundException($"Field {name} not found in struct {type.Name}");
	}

	/// <summary>
	/// Returns semantic fields in authoritative physical order: use this for LLVM struct bodies,
	/// global constant construction and any loop that currently walks declaration order.
	/// </summary>
	public IReadOnlyList<StructFieldSymbol> GetPhysicalFields(StructTypeSymbol type)
	{
		var service = Service;
		if (service is null)
			return [.. type.Fields];

		return [.. service.GetStructPlan(type).PhysicalFields
			.Select(field => type.Fields[field.DeclarationIndex])];
	}

	/// <summary>
	/// Returns the semantic field occupying a physical LLVM slot.
	/// </summary>
	public StructFieldSymbol GetFieldAtPhysicalIndex(StructTypeSymbol type, int physicalIndex)
	{
		var service = Service;
		if (service is null)
			return type.Fields[physicalIndex];

		var field = service.GetStructPlan(type).FieldAtPhysicalIndex(physicalIndex);
		return type.Fields[field.DeclarationIndex];
	}

	/// <summary>
	/// Returns the declaration-order index of a variant in a Cvolo union.
	/// </summary>
	/// <exception cref="KeyNotFoundException">Thrown when the requested variant is not declared.</exception>
	public int GetFieldIndex(UnionTypeSymbol type, string name)
	{
		for (var i = 0; i < type.Fields.Count; i++)
		{
			if (type.Fields[i].Name == name)
				return i;
		}

		throw new KeyNotFoundException($"Variant {name} not found in union {type.Name}");
	}

	/// <summary>
	/// Returns the compiler's current byte-size estimate for a semantic Cvolo type.
	/// </summary>
	/// <remarks>
	/// Structs and raw unions use natural padding/alignment and pointer-sized forms follow the
	/// active target width. Function-call ABI classification is intentionally not inferred here.
	/// </remarks>
	public int GetByteSize(TypeSymbol type)
	{
		if (type is null) return 0;
		if (Service is { } service) return checked((int)service.GetLayout(type).Size);
		if (type.Equals(TypeSymbol.String) || type is PointerTypeSymbol or RawPointerTypeSymbol) return _nativePointerBytes;
		if (type is SliceTypeSymbol) return AlignUp(_nativePointerBytes + 4, Math.Max(_nativePointerBytes, 4));
		if (type is DelegateTypeSymbol delegateType)
			return delegateType.IsNative
				? _nativePointerBytes
				: DelegateTypeSymbol.SafeDelegateWordCount * _nativePointerBytes;
		if (type.Equals(TypeSymbol.Int) || type.Equals(TypeSymbol.UInt) || type.Equals(TypeSymbol.Float)) return 4;
		if (type.Equals(TypeSymbol.Long) || type.Equals(TypeSymbol.ULong) || type.Equals(TypeSymbol.Double)) return 8;
		if (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt)) return _nativePointerBytes;
		if (type.Equals(TypeSymbol.Short) || type.Equals(TypeSymbol.UShort)) return 2;
		if (type.Equals(TypeSymbol.SByte) || type.Equals(TypeSymbol.Byte) || type.Equals(TypeSymbol.Bool) || type.Equals(TypeSymbol.Char)) return 1;
		if (type is ArrayTypeSymbol arrayType) return GetByteSize(arrayType.ElementType) * arrayType.Size;

		if (type is StructTypeSymbol structType)
			return GetNativeAggregateLayout(structType).Size;

		if (type is UnionTypeSymbol unionType)
		{
			if (unionType.IsNpoEligible)
				return _nativePointerBytes;

			if (unionType.IsUnsafe)
				return GetRawUnionLayout(unionType).ByteSize;

			var maxPayload = unionType.Fields
				.Where(field => !field.IsVoidVariant)
				.Select(field => GetByteSize(field.Type))
				.DefaultIfEmpty(0)
				.Max();
			return 1 + maxPayload;
		}

		if (type is EnumTypeSymbol enumType)
			return GetByteSize(enumType.StorageType);

		return 4;
	}

	/// <summary>
	/// Returns the C-ABI layout of a raw 'unsafe union': its store size is the largest field size
	/// rounded up to the largest field alignment, and its alignment is that largest field alignment.
	/// </summary>
	/// <remarks>
	/// Uses the C natural-alignment rules (each field starts at offset 0; the union's size is
	/// rounded up to its alignment). Arrays and nested structs/raw unions are computed recursively
	/// with C padding so the backing type matches what a C compiler would emit for the union.
	/// </remarks>
	public (int ByteSize, int Alignment) GetRawUnionLayout(UnionTypeSymbol type)
	{
		if (Service is { } service)
		{
			var layout = service.GetLayout(type);
			return (checked((int)layout.Size), checked((int)layout.Alignment));
		}

		var maxFieldSize = 0;
		var maxFieldAlignment = 1;
		foreach (var field in type.Fields)
		{
			if (field.IsVoidVariant)
				continue;

			var (size, alignment) = GetNativeAggregateLayout(field.Type);
			maxFieldSize = Math.Max(maxFieldSize, size);
			maxFieldAlignment = Math.Max(maxFieldAlignment, alignment);
		}

		var roundedSize = AlignUp(maxFieldSize, maxFieldAlignment);
		return (roundedSize, maxFieldAlignment);
	}

	public (int Size, int Alignment) GetNativeLayout(TypeSymbol type)
	{
		if (Service is { } service)
		{
			var layout = service.GetLayout(type);
			return (checked((int)layout.Size), checked((int)layout.Alignment));
		}

		return GetNativeAggregateLayout(type);
	}

	private (int Size, int Alignment) GetNativeAggregateLayout(TypeSymbol type)
	{
		if (type.Equals(TypeSymbol.String) || type is PointerTypeSymbol or RawPointerTypeSymbol)
		{
			return (_nativePointerBytes, _nativePointerBytes);
		}

		if (type is SliceTypeSymbol)
		{
			var alignment = Math.Max(_nativePointerBytes, 4);
			return (AlignUp(_nativePointerBytes + 4, alignment), alignment);
		}

		if (type is DelegateTypeSymbol delegateType)
		{
			var words = delegateType.IsNative ? 1 : DelegateTypeSymbol.SafeDelegateWordCount;
			return (words * _nativePointerBytes, _nativePointerBytes);
		}

		if (type is EnumTypeSymbol enumType)
		{
			return GetNativeAggregateLayout(enumType.StorageType);
		}

		if (type is ArrayTypeSymbol arrayType)
		{
			var (elementSize, elementAlignment) = GetNativeAggregateLayout(arrayType.ElementType);
			return (elementSize * arrayType.Size, elementAlignment);
		}

		if (type is StructTypeSymbol structType)
		{
			var offset = 0;
			var alignment = 1;
			foreach (var field in structType.Fields)
			{
				var (fieldSize, fieldAlignment) = GetNativeAggregateLayout(field.Type);
				offset = AlignUp(offset, fieldAlignment) + fieldSize;
				alignment = Math.Max(alignment, fieldAlignment);
			}

			return (AlignUp(offset, alignment), alignment);
		}

		if (type is UnionTypeSymbol nestedUnion)
		{
			if (nestedUnion.IsNpoEligible)
				return (_nativePointerBytes, _nativePointerBytes);
			if (nestedUnion.IsUnsafe)
				return GetRawUnionLayout(nestedUnion);

			// Safe tagged unions are emitted as { i8 tag, [N x i8] payload }: the payload sits at
			// byte offset 1, so the object itself is byte-aligned regardless of variant alignment.
			var maxPayload = nestedUnion.Fields
				.Where(field => !field.IsVoidVariant)
				.Select(field => GetByteSize(field.Type))
				.DefaultIfEmpty(0)
				.Max();
			return (1 + maxPayload, 1);
		}

		if (type.Equals(TypeSymbol.Int) || type.Equals(TypeSymbol.UInt) || type.Equals(TypeSymbol.Float)) return (4, 4);
		if (type.Equals(TypeSymbol.Long) || type.Equals(TypeSymbol.ULong) || type.Equals(TypeSymbol.Double)) return (8, 8);
		if (type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt)) return (_nativePointerBytes, _nativePointerBytes);
		if (type.Equals(TypeSymbol.Short) || type.Equals(TypeSymbol.UShort)) return (2, 2);
		if (type.Equals(TypeSymbol.SByte) || type.Equals(TypeSymbol.Byte) || type.Equals(TypeSymbol.Bool) || type.Equals(TypeSymbol.Char)) return (1, 1);
		return (8, 8);
	}

	private static int AlignUp(int value, int alignment)
	{
		return (value + alignment - 1) / Math.Max(1, alignment) * Math.Max(1, alignment);
	}
}
