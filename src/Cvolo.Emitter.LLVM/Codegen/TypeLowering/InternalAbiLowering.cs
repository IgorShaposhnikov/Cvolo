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
	/// <summary>
	/// Lowers an internal or safe-thunk signature from its semantic return and parameter types.
	/// </summary>
	/// <param name="codegen">Active code generation context.</param>
	/// <param name="returnType">Semantic return type of the callable.</param>
	/// <param name="parameters">Semantic parameter types of the callable.</param>
	/// <param name="isThunk">Whether the signature belongs to a safe delegate thunk.</param>
	/// <returns>
	/// The LLVM function type for the internal transport.
	/// </returns>
	public static LLVMTypeRef Build(CodegenContext codegen, TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, bool isThunk = false)
	{
		var kind = isThunk ? AbiSignatureKind.SafeDelegateThunk : AbiSignatureKind.Internal;
		if (!codegen.TryGetAbi(returnType, parameters, kind, null, false, out var plan))
		{
			var failureMessage = "Internal signature requires concrete semantic types.";

			throw new InvalidOperationException(failureMessage);
		}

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
		{
			var failureMessage = "Internal ABI receipt does not match the emission target or transport kind.";

			throw new InvalidOperationException(failureMessage);
		}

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
		{
			var failureMessage = "LLVM parameter count disagrees with managed internal ABI signature.";

			throw new InvalidOperationException(failureMessage);
		}

		var physicalReturn = codegen.Types.Lower(plan.Return.SemanticType);
		AbiStorageVerifier.VerifyDirectValue(codegen, plan.Return, physicalReturn);

		if (plan.Return.OwnershipState is { } returnState)
		{
			physicalReturn = ArrayTransportType(physicalReturn, returnState);
		}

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

	/// <summary>
	/// Builds the logical per-slot state vector for an owning array transport.
	/// </summary>
	/// <param name="payload">Payload array type supplying the LLVM context.</param>
	/// <param name="plan">Ownership state plan providing the extent.</param>
	/// <returns>
	/// The LLVM array type of logical ownership slots.
	/// </returns>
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

	/// <summary>
	/// Packs payload and ownership-state values into one by-value owning array transport.
	/// </summary>
	/// <param name="builder">LLVM builder used for the aggregate operations.</param>
	/// <param name="plan">Ownership state plan for the array.</param>
	/// <param name="payload">Payload storage value to embed.</param>
	/// <param name="state">Logical ownership state value to embed.</param>
	/// <returns>
	/// The packed owning array transport value.
	/// </returns>
	internal static LLVMValueRef PackArrayOwner(LLVMBuilderRef builder, OwnershipArrayStatePlan plan, LLVMValueRef payload, LLVMValueRef state)
	{
		if (!state.TypeOf.Equals(ArrayStateType(payload.TypeOf, plan)))
		{
			var failureMessage = "Owning array state has an incorrect logical slot domain.";

			throw new InvalidOperationException(failureMessage);
		}

		var transport = LLVMValueRef.CreateConstNull(ArrayTransportType(payload.TypeOf, plan));
		transport = builder.BuildInsertValue(transport, payload, 0, "owner_payload");

		return builder.BuildInsertValue(transport, state, 1, "owner_state");
	}

	/// <summary>
	/// Validates and extracts payload and ownership state from a packed owning array transport.
	/// </summary>
	/// <param name="builder">LLVM builder used for the aggregate operations.</param>
	/// <param name="payloadType">Expected payload array type.</param>
	/// <param name="plan">Ownership state plan for the array.</param>
	/// <param name="transport">Packed transport value to extract.</param>
	/// <returns>
	/// The extracted payload and ownership state values.
	/// </returns>
	internal static (LLVMValueRef Payload, LLVMValueRef State) UnpackArrayOwner(LLVMBuilderRef builder, LLVMTypeRef payloadType,
		OwnershipArrayStatePlan plan, LLVMValueRef transport)
	{
		VerifyArrayOwnerTransport(payloadType, plan, transport);

		return (builder.BuildExtractValue(transport, 0, "owner_payload"), builder.BuildExtractValue(transport, 1, "owner_state"));
	}
}
