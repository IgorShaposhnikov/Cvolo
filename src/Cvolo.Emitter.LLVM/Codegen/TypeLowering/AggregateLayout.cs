using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// LLVM-facing view of the authoritative semantic layout service. No physical fact
/// can be recovered from a missing service or an unresolved representation.
/// </summary>
/// <remarks>
/// Prepared physical contracts are the only layout authority whenever a receipt exists, and
/// verified emission rejects every missing receipt. The transitional source adapter can still
/// emit an unrepresented type without contracts; those reads fall back to the mutable layout
/// service, source declaration field order, and linear union-variant lookup. That fallback is
/// owned by source-adapter emission through <c>CodeGenerator.EmitCore</c> and the isolated syntax
/// test adapter, and retires at the 11.8 verified-module final cutover.
/// </remarks>
internal sealed class AggregateLayout(Func<TypeLayoutService?> layoutServiceProvider, Func<PreparedPhysicalContracts?>? physicalProvider = null, Func<bool>? verifiedProvider = null)
{
	private TypeLayoutService Service => layoutServiceProvider() ?? throw new InvalidOperationException("Aggregate emission requires a bound layout service.");

	/// <summary>
	/// Returns the physical plan only for a completed concrete struct.
	/// </summary>
	/// <remarks>
	/// Missing receipts are rejected in verified emission. The source-adapter fallback and its
	/// 11.8 retirement gate are described on <see cref="AggregateLayout"/>.
	/// </remarks>
	public StructLayoutPlan RequireStructPlan(StructTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetStructPlan(type, out var plan))
			return plan;

		if (verifiedProvider?.Invoke() == true)
			throw new InvalidOperationException($"Verified module has no struct layout receipt for '{type.Name}'.");

		RequireLayout(type);
		return Service.GetStructPlan(type);
	}

	/// <summary>
	/// Uses the prepared union representation when the current
	/// represented demand includes it. The old source adapter still
	/// handles unrepresented types until the final module cutover.
	/// </summary>
	/// <remarks>
	/// Missing receipts are rejected in verified emission. The transitional source-adapter
	/// fallback is owned by <c>CodeGenerator.EmitCore</c> and the isolated syntax test adapter,
	/// and retires at the 11.8 verified-module final cutover.
	/// </remarks>
	public UnionLayoutPlan RequireUnionPlan(UnionTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetUnionPlan(type, out var plan))
			return plan;

		if (verifiedProvider?.Invoke() == true)
			throw new InvalidOperationException($"Verified module has no union layout receipt for '{type.Name}'.");

		return Service.GetUnionPlan(type);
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
	/// <remarks>
	/// Only the transitional source adapter may read <c>StorageFields</c>; that fallback is owned
	/// by <c>CodeGenerator.EmitCore</c> and the isolated syntax test adapter and retires at the
	/// 11.8 verified-module final cutover.
	/// </remarks>
	private IReadOnlyList<StructFieldSymbol> RequireStructFields(StructTypeSymbol type)
	{
		if (physicalProvider?.Invoke() is { } physical && physical.TryGetStructFields(type, out var fields))
			return fields;

		if (verifiedProvider?.Invoke() == true)
			throw new InvalidOperationException($"Verified module has no field schedule for '{type.Name}'.");

		return type.StorageFields;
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
