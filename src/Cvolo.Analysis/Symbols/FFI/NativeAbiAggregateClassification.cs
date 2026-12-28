using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Symbols.FFI;

/// <summary>
/// The currently supported physical transport of a native aggregate value.
/// </summary>
public enum NativeAggregatePassKind
{
	/// <summary>
	/// Passes the aggregate directly in an integer register class.
	/// </summary>
	DirectInteger,

	/// <summary>
	/// Passes the aggregate indirectly through a caller-allocated pointer.
	/// </summary>
	Indirect
}

/// <summary>
/// Target-specific native aggregate transport, independent of LLVM handles.
/// </summary>
public readonly record struct NativeAggregateAbiPlan(NativeAggregatePassKind Kind, int Size, int Alignment, int IntegerBits);

/// <summary>
/// Selects the verified native aggregate transport from the authoritative physical layout.
/// The existing unsupported 9..16-byte class and pure floating small aggregates remain rejected.
/// </summary>
public static class NativeAbiAggregateClassification
{
	/// <summary>
	/// Checks whether a type needs target-dependent aggregate classification.
	/// </summary>
	public static bool RequiresTargetClassification(TypeSymbol type)
	{
		return type is StructTypeSymbol or UnionTypeSymbol { IsUnsafe: true };
	}

	/// <summary>
	/// Compatibility entry for callers supplying an explicit width without a target triple.
	/// Production binding supplies its actual layout service instead.
	/// </summary>
	public static bool IsVerifiedForDirectBoundary(TypeSymbol type, int nativePointerBytes, bool targetSupported)
	{
		return IsVerifiedForDirectBoundary(type, new TypeLayoutService(nativePointerBytes), targetSupported);
	}

	/// <summary>
	/// Checks whether a type passes directly across the native boundary under the selected layout.
	/// </summary>
	public static bool IsVerifiedForDirectBoundary(TypeSymbol type, TypeLayoutService layout, bool targetSupported)
	{
		if (!RequiresTargetClassification(type))
			return true;

		return TryGetPlan(type, layout, targetSupported, isReturn: false, out _);
	}

	/// <summary>
	/// Produces the semantic transport plan used by both declaration admission and native lowering.
	/// Unsupported targets, layouts and aggregate classes have no executable plan.
	/// </summary>
	public static bool TryGetPlan(TypeSymbol type, TypeLayoutService layout, bool targetSupported, bool isReturn, out NativeAggregateAbiPlan plan)
	{
		plan = default;
		var key = CaptureTransport(type, layout, targetSupported, isReturn);
		if (key is null)
			return false;

		var result = layout.SemanticQueries.Get(NativeTransport, key);
		if (result is not { } transport)
			return false;

		plan = transport;

		return true;
	}

	/// <summary>
	/// Captures position-dependent aggregate evidence without retaining a type symbol.
	/// The signature query and the standalone transport consumer use the same key.
	/// </summary>
	internal static NativeTransportKey? CaptureTransport(TypeSymbol type, TypeLayoutService layout, bool targetSupported, bool isReturn)
	{
		if (!RequiresTargetClassification(type))
			return null;

		if (!targetSupported)
			return null;

		if (layout.PointerBytes != 8)
			return null;

		var family = layout.Target.NativeAggregateFamily;
		if (family == NativeAggregateAbiFamily.Unsupported)
			return null;

		var storage = layout.CaptureStorageQuery(type);
		var physical = layout.SemanticQueries.Get(TypeLayoutService.ConcreteStorage, storage);
		if (physical is not { } facts)
			return null;

		if (facts.Size <= 0 || facts.Size > int.MaxValue)
			return null;

		if (facts.Alignment > int.MaxValue)
			return null;

		var integerClass = facts.Size <= 8 && HasIntegerClass(type);

		return new NativeTransportKey(storage, family, isReturn, integerClass);
	}

	/// <summary>
	/// Cache key combining concrete storage, ABI family, return position, and aggregate class.
	/// </summary>
	internal sealed record NativeTransportKey(TypeLayoutService.StorageQueryKey Storage, NativeAggregateAbiFamily Family, bool IsReturn, bool IntegerClass);

	/// <summary>
	/// Native transport depends on authoritative concrete storage, the selected target
	/// ABI family, return position and current aggregate classification evidence.
	/// The result carries no compiler symbols or backend handles.
	/// </summary>
	internal static readonly QueryDefinition<NativeTransportKey, NativeAggregateAbiPlan?> NativeTransport = new("abi.native.aggregate", EvaluateNativeTransport, revisionIndependent: true);

	/// <summary>
	/// Evaluates the target transport plan from cached concrete storage and aggregate classification.
	/// </summary>
	private static NativeAggregateAbiPlan? EvaluateNativeTransport(QueryContext query, NativeTransportKey key)
	{
		var storage = query.Require(TypeLayoutService.ConcreteStorage, key.Storage);
		if (storage is not { } physical)
			return null;

		if (physical.Size <= 0 || physical.Size > int.MaxValue)
			return null;

		if (physical.Alignment > int.MaxValue)
			return null;

		var size = (int)physical.Size;
		var alignment = (int)physical.Alignment;

		if (size <= 8)
		{
			if (!key.IntegerClass)
				return null;

			if (key.Family == NativeAggregateAbiFamily.WindowsX64
				&& size is not (1 or 2 or 4 or 8))
			{
				return new NativeAggregateAbiPlan(NativeAggregatePassKind.Indirect, size, alignment, 0);
			}

			var bits = key.Family == NativeAggregateAbiFamily.AArch64 && !key.IsReturn ? 64 : size * 8;

			return new NativeAggregateAbiPlan(NativeAggregatePassKind.DirectInteger, size, alignment, bits);
		}

		if (size <= 16)
			return null;

		return new NativeAggregateAbiPlan(NativeAggregatePassKind.Indirect, size, alignment, 0);
	}

	/// <summary>
	/// The verified SysV x64 indirect parameter transport requires LLVM byval.
	/// </summary>
	public static bool UsesSysVByVal(TypeLayoutService layout)
	{
		return layout.Target.NativeAggregateFamily == NativeAggregateAbiFamily.SysVX64;
	}

	/// <summary>
	/// Creates the reference-identity cycle guard used to classify one aggregate's integer class.
	/// </summary>
	private static bool HasIntegerClass(TypeSymbol type)
	{
		return IsIntegerClassAggregate(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance));
	}

	/// <summary>
	/// Classifies one aggregate as INTEGER for target ABI transport with cycle tracking.
	/// </summary>
	private static bool IsIntegerClassAggregate(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (type is EnumTypeSymbol enumType)
			return IsIntegerClassAggregate(enumType.StorageType, active);

		if (type is PointerTypeSymbol or RawPointerTypeSymbol)
			return true;

		if (type is DelegateTypeSymbol delegateType)
			return delegateType.IsNative;

		if (type is ArrayTypeSymbol array)
			return IsIntegerClassAggregate(array.ElementType, active);

		if (type is UnionTypeSymbol { IsUnsafe: true } union)
		{
			if (!active.Add(type))
				return false;

			try
			{
				// An INTEGER member dominates the SysV eightbyte class. Pure FP raw unions are left
				// unverified rather than guessing their SSE class.
				return union.Fields.Any(field => !field.IsVoidVariant && IsIntegerClassAggregate(field.Type, active));
			}
			finally
			{
				active.Remove(type);
			}
		}

		if (type is StructTypeSymbol structure)
		{
			if (!active.Add(type))
				return false;

			try
			{
				// Within one eightbyte, the presence of any integer/pointer class member makes the
				// aggregate INTEGER under SysV; Windows x64 also transports 1/2/4/8-byte structs in
				// an integer register. Pure floating aggregates remain fail-closed here.
				return structure.Fields.Any(field => IsIntegerClassAggregate(field.Type, active));
			}
			finally
			{
				active.Remove(type);
			}
		}

		return type.Identity.Primitive is PrimitiveKind.SByte
			or PrimitiveKind.Byte
			or PrimitiveKind.Short
			or PrimitiveKind.UShort
			or PrimitiveKind.Int
			or PrimitiveKind.UInt
			or PrimitiveKind.Long
			or PrimitiveKind.ULong
			or PrimitiveKind.NInt
			or PrimitiveKind.NUInt
			or PrimitiveKind.Char
			or PrimitiveKind.NChar
			or PrimitiveKind.Bool;
	}
}
