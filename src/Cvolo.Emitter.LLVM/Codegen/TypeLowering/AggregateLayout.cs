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
	private TypeLayoutService Service => layoutServiceProvider() ?? throw new InvalidOperationException("Aggregate emission requires a physical layout receipt.");

	private bool VerifiedLayout => verifiedProvider?.Invoke() ?? true;

	/// <summary>
	/// Returns the physical plan only for a completed concrete struct.
	/// Missing receipts are rejected.
	/// </summary>
	public StructLayoutPlan RequireStructPlan(StructTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetStructPlan(type, out var plan))
			return plan;

		throw new InvalidOperationException($"Verified module has no struct layout receipt for '{type.Name}'.");
	}

	/// <summary>
	/// Uses the prepared union representation. Missing receipts are rejected.
	/// </summary>
	public UnionLayoutPlan RequireUnionPlan(UnionTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetUnionPlan(type, out var plan))
			return plan;

		throw new InvalidOperationException($"Verified module has no union layout receipt for '{type.Name}'.");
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
		var fields = RequireStructFields(type);
		return [.. RequireStructPlan(type).PhysicalFields.Select(field => fields[field.DeclarationIndex])];
	}

	/// <summary>
	/// Resolves a physical slot back to its semantic field.
	/// </summary>
	public StructFieldSymbol GetFieldAtPhysicalIndex(StructTypeSymbol type, int physicalIndex)
	{
		var field = RequireStructPlan(type).FieldAtPhysicalIndex(physicalIndex);
		return RequireStructFields(type)[field.DeclarationIndex];
	}

	/// <summary>
	/// Strict emission cannot reread a mutable declaration field schedule.
	/// </summary>
	private IReadOnlyList<StructFieldSymbol> RequireStructFields(StructTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetStructFields(type, out var fields))
			return fields;

		throw new InvalidOperationException($"Verified module has no field schedule for '{type.Name}'.");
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

	/// <summary>
	/// Reads the concrete layout receipt, rejecting missing receipts in verified emission.
	/// </summary>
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
