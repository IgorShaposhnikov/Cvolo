using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// LLVM-facing view of the authoritative semantic layout service. No physical fact
/// can be recovered from a missing service or an unresolved representation.
/// </summary>
internal sealed class AggregateLayout(Func<TypeLayoutService?> layoutServiceProvider)
{
	private TypeLayoutService Service => layoutServiceProvider() ?? throw new InvalidOperationException("Aggregate emission requires a bound layout service.");

	/// <summary>
	/// Returns the physical plan only for a completed concrete struct.
	/// </summary>
	private StructLayoutPlan RequireStructPlan(StructTypeSymbol type)
	{
		RequireLayout(type);
		return Service.GetStructPlan(type);
	}

	/// <summary>
	/// Returns the authoritative physical slot of a semantic field.
	/// </summary>
	public int GetFieldIndex(StructTypeSymbol type, string name)
	{
		return RequireStructPlan(type).PhysicalIndex(name);
	}

	/// <summary>
	/// Returns semantic fields in physical order, without changing the declaration's logical order.
	/// </summary>
	public IReadOnlyList<StructFieldSymbol> GetPhysicalFields(StructTypeSymbol type)
	{
		return [.. RequireStructPlan(type).PhysicalFields.Select(field => type.StorageFields[field.DeclarationIndex])];
	}

	/// <summary>
	/// Resolves a physical slot back to its semantic field.
	/// </summary>
	public StructFieldSymbol GetFieldAtPhysicalIndex(StructTypeSymbol type, int physicalIndex)
	{
		var field = RequireStructPlan(type).FieldAtPhysicalIndex(physicalIndex);
		return type.StorageFields[field.DeclarationIndex];
	}

	/// <summary>
	/// Reads the field offset for physical access metadata from the same selected struct plan.
	/// </summary>
	public long GetFieldOffset(StructTypeSymbol type, int physicalIndex)
	{
		return RequireStructPlan(type).FieldAtPhysicalIndex(physicalIndex).Offset;
	}

	/// <summary>
	/// Returns the semantic tag value of a union variant, not a physical slot.
	/// </summary>
	public int GetFieldIndex(UnionTypeSymbol type, string name)
	{
		for (var index = 0; index < type.Fields.Count; index++)
		{
			if (type.Fields[index].Name == name)
				return index;
		}

		throw new KeyNotFoundException($"Variant {name} not found in union {type.Name}");
	}

	/// <summary>
	/// Reads the complete physical size. Missing or invalid layouts cannot reach code generation.
	/// </summary>
	public int GetByteSize(TypeSymbol type)
	{
		return checked((int)RequireLayout(type).Size);
	}

	/// <summary>
	/// Reads the selected raw-union representation.
	/// </summary>
	public (int ByteSize, int Alignment) GetRawUnionLayout(UnionTypeSymbol type)
	{
		return GetNativeLayout(type);
	}

	public (int Size, int Alignment) GetNativeLayout(TypeSymbol type)
	{
		var layout = RequireLayout(type);
		return (checked((int)layout.Size), checked((int)layout.Alignment));
	}

	private TypeLayout RequireLayout(TypeSymbol type)
	{
		if (!Service.TryGetLayout(type, out var layout))
		{
			throw new InvalidOperationException($"No concrete layout for '{type.Name}' is available for emission.");
		}

		return layout;
	}
}
