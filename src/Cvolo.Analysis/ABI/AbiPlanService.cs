using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;

namespace Cvolo.Analysis.ABI;

/// <summary>
/// Composes concrete signature transport from the existing managed aggregate
/// classifier. No LLVM types or host-dependent layout decisions enter this service.
/// </summary>
public sealed class AbiPlanService(TypeLayoutService layout)
{
	/// <summary>
	/// Produces a signature only when every required native aggregate position is
	/// supported. The caller must resolve the callable and its substitution first.
	/// </summary>
	public bool TryGetSignature(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignatureKind kind, string? callingConvention, bool isVariadic, out AbiSignaturePlan plan)
	{
		plan = null!;
		if (!TryGetValue(returnType, kind, true, out var result))
			return false;

		var values = new List<AbiValuePlan>(parameters.Count);
		foreach (var parameter in parameters)
		{
			if (!TryGetValue(parameter, kind, false, out var value))
				return false;

			values.Add(value);
		}

		plan = new AbiSignaturePlan(layout.Target, kind, callingConvention, isVariadic, result, values);
		return true;
	}

	/// <summary>
	/// Selects the position-dependent transport without introducing new ABI families.
	/// </summary>
	public bool TryGetValue(TypeSymbol type, AbiSignatureKind kind, bool isReturn, out AbiValuePlan plan)
	{
		plan = null!;
		if (type.Identity.IsDependent || type.OpenApplication is not null)
			return false;

		if (kind != AbiSignatureKind.Native || !NativeAbiAggregateClassification.RequiresTargetClassification(type))
		{
			plan = new AbiValuePlan(type, AbiPassingMode.Direct, 0, 0, 0);
			return true;
		}

		if (!NativeAbiAggregateClassification.TryGetPlan(type, layout, layout.Target.SupportsNativeAggregateAbi, isReturn, out var aggregate))
			return false;

		var mode = aggregate.Kind == NativeAggregatePassKind.DirectInteger ? AbiPassingMode.IntegerAggregate : AbiPassingMode.IndirectAggregate;
		plan = new AbiValuePlan(type, mode, aggregate.IntegerBits, aggregate.Size, aggregate.Alignment);
		return true;
	}
}
