using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Materializes internal and safe thunk signatures from managed transport plans.
/// The hidden context is a thunk parameter, not a parameter of the original function.
/// </summary>
internal static class InternalAbiLowering
{
	public static LLVMTypeRef Build(CodegenContext codegen, TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, bool isThunk = false)
	{
		var kind = isThunk ? AbiSignatureKind.SafeDelegateThunk : AbiSignatureKind.Internal;
		if (!codegen.TryGetAbi(returnType, parameters, kind, null, false, out var plan))
			throw new InvalidOperationException("Internal signature requires concrete semantic types.");

		return Build(codegen, plan);
	}

	/// <summary>
	/// Realizes an already selected internal transport plan. Generated
	/// static forwarders can consume their managed ABI receipt directly.
	/// The physical storage checks remain independent of that receipt.
	/// </summary>
	public static LLVMTypeRef Build(CodegenContext codegen, AbiSignaturePlan plan)
	{
		if (!codegen.SemanticTarget.Equals(plan.Target)
			|| plan.Kind is not (AbiSignatureKind.Internal or AbiSignatureKind.SafeDelegateThunk))
			throw new InvalidOperationException("Internal ABI receipt does not match the emission target or transport kind.");

		var physicalParameters = new List<LLVMTypeRef>();
		if (plan.HasHiddenContext)
		{
			physicalParameters.Add(LLVMTypeRef.CreatePointer(codegen.Int8Type, 0));
		}

		foreach (var parameter in plan.Parameters)
		{
			var physicalType = codegen.Types.Lower(parameter.SemanticType);
			AbiStorageVerifier.VerifyDirectValue(codegen, parameter, physicalType);
			physicalParameters.Add(parameter.OwnershipState is { } state ? ArrayTransportType(physicalType, state) : physicalType);
		}

		if (physicalParameters.Count != plan.PhysicalParameterCount)
			throw new InvalidOperationException("LLVM parameter count disagrees with managed internal ABI signature.");

		var physicalReturn = codegen.Types.Lower(plan.Return.SemanticType);
		AbiStorageVerifier.VerifyDirectValue(codegen, plan.Return, physicalReturn);
		if (plan.Return.OwnershipState is { } returnState)
			physicalReturn = ArrayTransportType(physicalReturn, returnState);

		return LLVMTypeRef.CreateFunction(physicalReturn, physicalParameters.ToArray());
	}

	/// <summary>
	/// Internal only: payload storage and logical liveness are separate
	/// fields of one by-value transport. The source array layout is unchanged.
	/// </summary>
	private static LLVMTypeRef ArrayTransportType(LLVMTypeRef payload, OwnershipArrayStatePlan state)
	{
		if (state.Extent <= 0 || payload.Kind != LLVMTypeKind.LLVMArrayTypeKind || payload.ArrayLength != (uint)state.Extent)
			throw new InvalidOperationException("Owning array payload does not match the selected logical extent.");

		return LlvmContextTypes.Struct(payload.Context, [payload, ArrayStateType(payload, state)], false);
	}

	private static LLVMTypeRef ArrayStateType(LLVMTypeRef payload, OwnershipArrayStatePlan plan)
	{
		return LLVMTypeRef.CreateArray(payload.Context.Int1Type, checked((uint)plan.Extent));
	}

	/// <summary>
	/// Checks the complete private transport before extracting any field.
	/// The expected payload comes from the selected concrete semantic type,
	/// not from the incoming transport's own type.
	/// </summary>
	internal static void VerifyArrayOwnerTransport(LLVMTypeRef payloadType, OwnershipArrayStatePlan plan, LLVMValueRef transport)
	{
		if (!transport.TypeOf.Equals(ArrayTransportType(payloadType, plan)))
			throw new InvalidOperationException("Owning array transport disagrees with the selected internal ABI.");
	}

	internal static LLVMValueRef PackArrayOwner(LLVMBuilderRef builder, OwnershipArrayStatePlan plan, LLVMValueRef payload, LLVMValueRef state)
	{
		if (!state.TypeOf.Equals(ArrayStateType(payload.TypeOf, plan)))
			throw new InvalidOperationException("Owning array state has an incorrect logical slot domain.");

		var transport = LLVMValueRef.CreateConstNull(ArrayTransportType(payload.TypeOf, plan));
		transport = builder.BuildInsertValue(transport, payload, 0, "owner_payload");
		return builder.BuildInsertValue(transport, state, 1, "owner_state");
	}

	internal static (LLVMValueRef Payload, LLVMValueRef State) UnpackArrayOwner(LLVMBuilderRef builder, LLVMTypeRef payloadType,
		OwnershipArrayStatePlan plan, LLVMValueRef transport)
	{
		VerifyArrayOwnerTransport(payloadType, plan, transport);
		return (builder.BuildExtractValue(transport, 0, "owner_payload"), builder.BuildExtractValue(transport, 1, "owner_state"));
	}
}
