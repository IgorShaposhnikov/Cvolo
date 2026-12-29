using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// LLVM-facing view of admitted physical layout plans. No physical fact
/// can be recovered from a missing receipt or source fallback.
/// </summary>
/// <remarks>
/// Prepared physical contracts are the only layout authority. Every
/// missing struct, union or field receipt is rejected before emission.
/// The legacy layout-service callbacks remain only for isolated tests.
/// </remarks>
internal sealed class AggregateLayout(Func<TypeLayoutService?> layoutServiceProvider, Func<PreparedPhysicalContracts?>? physicalProvider = null, Func<bool>? verifiedProvider = null)
{
	/// <summary>
	/// Legacy layout service used only by isolated adapters.
	/// </summary>
	private TypeLayoutService Service
	{
		get
		{
			var service = layoutServiceProvider();
			if (service is not null)
				return service;

			throw new InvalidOperationException("Aggregate emission requires a physical layout receipt.");
		}
	}

	/// <summary>
	/// Indicates whether verified layout receipts are required.
	/// </summary>
	private bool VerifiedLayout
	{
		get
		{
			return verifiedProvider?.Invoke() ?? true;
		}
	}

	/// <summary>
	/// Returns the physical plan only for a completed concrete struct.
	/// Missing receipts are rejected.
	/// </summary>
	/// <param name="type">Concrete struct type whose plan is requested.</param>
	/// <returns>
	/// Prepared physical struct layout plan.
	/// </returns>
	public StructLayoutPlan RequireStructPlan(StructTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetStructPlan(type, out var plan))
			return plan;

		throw new InvalidOperationException($"Verified module has no struct layout receipt for '{type.Name}'.");
	}

	/// <summary>
	/// Uses the prepared union representation. Missing receipts are rejected.
	/// </summary>
	/// <param name="type">Union type whose plan is requested.</param>
	/// <returns>
	/// Prepared physical union layout plan.
	/// </returns>
	public UnionLayoutPlan RequireUnionPlan(UnionTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetUnionPlan(type, out var plan))
			return plan;

		throw new InvalidOperationException($"Verified module has no union layout receipt for '{type.Name}'.");
	}

	/// <summary>
	/// Returns the authoritative physical slot of a semantic field.
	/// </summary>
	/// <param name="type">Struct type declaring the field.</param>
	/// <param name="name">Semantic field name.</param>
	/// <returns>
	/// Physical slot assigned to the field.
	/// </returns>
	public int GetFieldIndex(StructTypeSymbol type, string name)
	{
		return RequireStructPlan(type).PhysicalIndex(name);
	}

	/// <summary>
	/// Returns semantic fields in physical order, without changing the declaration's logical order.
	/// </summary>
	/// <param name="type">Struct type whose fields are requested.</param>
	/// <returns>
	/// Semantic fields ordered by physical slot.
	/// </returns>
	public IReadOnlyList<StructFieldSymbol> GetPhysicalFields(StructTypeSymbol type)
	{
		var fields = RequireStructFields(type);
		var plan = RequireStructPlan(type);

		return [.. plan.PhysicalFields.Select(field => fields[field.DeclarationIndex])];
	}

	/// <summary>
	/// Resolves a physical slot back to its semantic field.
	/// </summary>
	/// <param name="type">Struct type declaring the field.</param>
	/// <param name="physicalIndex">Physical field slot index.</param>
	/// <returns>
	/// Semantic field stored in the physical slot.
	/// </returns>
	public StructFieldSymbol GetFieldAtPhysicalIndex(StructTypeSymbol type, int physicalIndex)
	{
		var field = RequireStructPlan(type).FieldAtPhysicalIndex(physicalIndex);

		return RequireStructFields(type)[field.DeclarationIndex];
	}

	/// <summary>
	/// Strict emission cannot reread a mutable declaration field schedule.
	/// </summary>
	/// <param name="type">Struct type whose field schedule is requested.</param>
	/// <returns>
	/// Semantic fields in declaration order.
	/// </returns>
	private IReadOnlyList<StructFieldSymbol> RequireStructFields(StructTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetStructFields(type, out var fields))
			return fields;

		throw new InvalidOperationException($"Verified module has no field schedule for '{type.Name}'.");
	}

	/// <summary>
	/// Reads the field offset for physical access metadata from the same selected struct plan.
	/// </summary>
	/// <param name="type">Struct type declaring the field.</param>
	/// <param name="physicalIndex">Physical field slot index.</param>
	/// <returns>
	/// Byte offset of the physical field.</returns>
	public long GetFieldOffset(StructTypeSymbol type, int physicalIndex)
	{
		return RequireStructPlan(type).FieldAtPhysicalIndex(physicalIndex).Offset;
	}

	/// <summary>
	/// Returns the semantic tag value of a union variant, not a physical slot.
	/// </summary>
	/// <param name="type">Union type declaring the variant.</param>
	/// <param name="name">Variant name.</param>
	/// <returns>
	/// Semantic tag ordinal of the variant.
	/// </returns>
	/// <remarks>
	/// Linear name lookup over mutable declaration fields is retained only for the transitional
	/// source adapter and retires at the 11.8 verified-module final cutover.
	/// </remarks>
	public int GetFieldIndex(UnionTypeSymbol type, string name)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetUnionVariantOrdinal(type, name, out var ordinal))
			return ordinal;

		if (verifiedProvider?.Invoke() == true)
			throw new InvalidOperationException($"Verified module has no variant receipt for '{type.Name}.{name}'.");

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
	/// <param name="type">Type whose byte size is requested.</param>
	/// <returns>
	/// Storage size in bytes.
	/// </returns>
	public int GetByteSize(TypeSymbol type)
	{
		return checked((int)RequireLayout(type).Size);
	}

	/// <summary>
	/// Reads the selected raw-union representation.
	/// </summary>
	/// <param name="type">Union type whose raw layout is requested.</param>
	/// <returns>
	/// Raw union byte size and alignment.
	/// </returns>
	public (int ByteSize, int Alignment) GetRawUnionLayout(UnionTypeSymbol type)
	{
		return GetNativeLayout(type);
	}

	/// <summary>
	/// Reads the native storage size and alignment for a type.
	/// </summary>
	/// <param name="type">Type whose native layout is requested.</param>
	/// <returns>
	/// Native size and alignment in bytes.
	/// </returns>
	public (int Size, int Alignment) GetNativeLayout(TypeSymbol type)
	{
		var layout = RequireLayout(type);

		return (checked((int)layout.Size), checked((int)layout.Alignment));
	}

	/// <summary>
	/// Reads the concrete layout receipt, rejecting missing receipts in verified emission.
	/// </summary>
	/// <param name="type">Type whose layout receipt is requested.</param>
	/// <returns>
	/// Concrete layout for the type.
	/// </returns>
	/// <remarks>
	/// The mutable layout-service fallback belongs only to transitional source-adapter emission
	/// and the isolated syntax test adapter; it retires at the 11.8 verified-module final cutover.
	/// </remarks>
	private TypeLayout RequireLayout(TypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetLayout(type, out var prepared))
			return prepared;

		if (verifiedProvider?.Invoke() == true)
			throw new InvalidOperationException($"Verified module has no storage layout receipt for '{type.Name}'.");

		if (!Service.TryGetLayout(type, out var layout))
		{
			throw new InvalidOperationException($"No concrete layout for '{type.Name}' is available for emission.");
		}

		return layout;
	}
}
