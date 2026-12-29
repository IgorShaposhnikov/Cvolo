using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Symbols.Base;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

/// <summary>
/// Physical LLVM value transport selected for a managed native ABI value.
/// </summary>
internal enum NativeAbiValuePassKind
{
	/// <summary>
	/// Value is passed directly as a scalar LLVM type.
	/// </summary>
	Scalar,

	/// <summary>
	/// Small integer-like aggregate is coerced into one integer register.
	/// </summary>
	DirectIntegerAggregate,

	/// <summary>
	/// Aggregate is passed indirectly through an address.
	/// </summary>
	IndirectAggregate,
}

/// <summary>
/// Verified LLVM lowering of one native ABI value plan.
/// </summary>
/// <param name="SemanticType">Semantic type of the value.</param>
/// <param name="Kind">Selected physical transport kind.</param>
/// <param name="AbiType">LLVM type used for the physical ABI representation.</param>
/// <param name="Size">Storage size in bytes for aggregate transports.</param>
/// <param name="Alignment">Required storage alignment in bytes for aggregate transports.</param>
/// <param name="SemanticPlan">Managed semantic ABI plan that produced this value plan.</param>
internal sealed record NativeAbiValuePlan(
	TypeSymbol SemanticType,
	NativeAbiValuePassKind Kind,
	LLVMTypeRef AbiType,
	int Size,
	int Alignment,
	AbiValuePlan SemanticPlan);

/// <summary>
/// Verified LLVM lowering of a complete native ABI function signature.
/// </summary>
/// <param name="Return">Lowered return-value transport.</param>
/// <param name="Parameters">Lowered parameter transports in declaration order.</param>
/// <param name="FunctionReturnType">LLVM return type of the physical function.</param>
/// <param name="FunctionParameterTypes">LLVM parameter types of the physical function.</param>
/// <param name="HasSRet">Whether the return value uses hidden result storage.</param>
/// <param name="UsesSysVByVal">Whether the signature relies on System V <c>byval</c> attributes.</param>
/// <param name="SemanticPlan">Managed semantic ABI plan that produced this function plan.</param>
internal sealed record NativeAbiFunctionPlan(
	NativeAbiValuePlan Return,
	IReadOnlyList<NativeAbiValuePlan> Parameters,
	LLVMTypeRef FunctionReturnType,
	IReadOnlyList<LLVMTypeRef> FunctionParameterTypes,
	bool HasSRet,
	bool UsesSysVByVal,
	AbiSignaturePlan SemanticPlan)
{
	/// <summary>
	/// Materializes the physical callable type, including hidden result storage
	/// and the variadic policy selected by the semantic producer.
	/// </summary>
	public LLVMTypeRef CreateFunctionType()
	{
		return LLVMTypeRef.CreateFunction(FunctionReturnType, FunctionParameterTypes.ToArray(), SemanticPlan.IsVariadic);
	}
}

/// <summary>
/// Verified x64 aggregate ABI lowering for the conservative aggregate shapes admitted by
/// NativeAbiAggregateClassification. Small integer-class aggregates (one eightbyte) are coerced
/// to an integer register; large aggregates use indirect parameter storage and an sret result.
/// 9..16-byte split-register aggregates remain fail-closed in analysis.
/// </summary>
internal sealed class NativeAbiAggregateLowering(CodegenContext codegen, Func<TypeSymbol, LLVMTypeRef> lowerScalar)
{
	private readonly CodegenContext _codegen = codegen;
	private readonly Func<TypeSymbol, LLVMTypeRef> _lowerScalar = lowerScalar;

	/// <summary>
	/// Materializes the managed signature. LLVM never selects aggregate transport.
	/// </summary>
	/// <param name="returnType">Semantic return type of the callable.</param>
	/// <param name="parameterTypes">Semantic parameter types of the callable.</param>
	/// <param name="callingConvention">Optional native calling convention selected by source attributes.</param>
	/// <param name="isVariadic">Whether the callable is variadic.</param>
	/// <returns>
	/// The lowered native function plan.
	/// </returns>
	public NativeAbiFunctionPlan Build(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameterTypes, string? callingConvention = null, bool isVariadic = false)
	{
		if (!_codegen.TryGetAbi(returnType, parameterTypes, AbiSignatureKind.Native, callingConvention, isVariadic, out var semantic))
		{
			var failureMessage = "Native signature is not in the verified lowering subset.";

			throw new InvalidOperationException(failureMessage);
		}

		return Build(semantic);
	}

	/// <summary>
	/// Realizes an exact prepared native ABI, including indirect callable
	/// transport, without querying the source registry a second time.
	/// </summary>
	/// <param name="semantic">Verified native ABI signature plan.</param>
	/// <returns>
	/// The lowered native function plan for the exact receipt.
	/// </returns>
	internal NativeAbiFunctionPlan Build(AbiSignaturePlan semantic)
	{
		if (semantic.Kind != AbiSignatureKind.Native || !semantic.Target.Equals(_codegen.SemanticTarget))
		{
			var failureMessage = "Native ABI receipt belongs to another transport or target.";

			throw new InvalidOperationException(failureMessage);
		}

		var ret = Lower(semantic.Return);
		var parameters = semantic.Parameters.Select(Lower).ToArray();
		var llvmParameters = new List<LLVMTypeRef>();

		if (semantic.HasSRet)
		{
			llvmParameters.Add(ret.AbiType);
		}

		llvmParameters.AddRange(parameters.Select(parameter => parameter.AbiType));

		if (llvmParameters.Count != semantic.PhysicalParameterCount)
		{
			var failureMessage = "LLVM parameter count disagrees with managed ABI signature.";

			throw new InvalidOperationException(failureMessage);
		}

		return new NativeAbiFunctionPlan(ret, parameters, semantic.HasSRet ? _codegen.VoidType : ret.AbiType, llvmParameters, semantic.HasSRet, semantic.UsesSysVByVal, semantic);
	}

	/// <summary>
	/// Converts the selected transport to LLVM types without reclassifying the value.
	/// </summary>
	/// <param name="plan">Managed ABI value plan to lower.</param>
	/// <returns>
	/// The physical LLVM value plan.
	/// </returns>
	private NativeAbiValuePlan Lower(AbiValuePlan plan)
	{
		var type = plan.SemanticType;

		if (plan.PassingMode != AbiPassingMode.Direct)
		{
			VerifyAggregateStorage(plan);
		}

		switch (plan.PassingMode)
		{
			case AbiPassingMode.Direct:
				var scalar = _lowerScalar(type);
				AbiStorageVerifier.VerifyDirectValue(_codegen, plan, scalar);

				return new NativeAbiValuePlan(type, NativeAbiValuePassKind.Scalar, scalar, 0, 0, plan);
			case AbiPassingMode.IntegerAggregate:
				if (plan.AggregateStorageBits <= 0 || plan.IntegerBits < plan.AggregateStorageBits)
				{
					var failureMessage = "Invalid aggregate register coercion in managed ABI plan.";

					throw new InvalidOperationException(failureMessage);
				}

				return new NativeAbiValuePlan(type, NativeAbiValuePassKind.DirectIntegerAggregate, _codegen.LLVMContext.GetIntType((uint)plan.IntegerBits), plan.ObjectSize, plan.RequiredAlignment, plan);
			case AbiPassingMode.IndirectAggregate:
				return new NativeAbiValuePlan(type, NativeAbiValuePassKind.IndirectAggregate, LLVMTypeRef.CreatePointer(_codegen.Types.Lower(type), 0), plan.ObjectSize, plan.RequiredAlignment, plan);
			default:
				var unknownTransportMessage = "Unknown managed ABI transport.";

				throw new InvalidOperationException(unknownTransportMessage);
		}
	}

	/// <summary>
	/// Verifies the actual LLVM allocation size and ABI alignment before using
	/// an aggregate as native argument or result storage. LLVM is a verifier,
	/// not a second producer of the semantic ABI plan.
	/// </summary>
	/// <param name="plan">Managed ABI value plan whose aggregate storage is verified.</param>
	private void VerifyAggregateStorage(AbiValuePlan plan)
	{
		var storage = _codegen.Types.Lower(plan.SemanticType);
		AbiStorageVerifier.Verify(_codegen, plan.SemanticType.Name, storage, plan.ObjectSize, plan.RequiredAlignment);
	}

	/// <summary>
	/// Packs a direct integer aggregate value into its register coercion representation.
	/// </summary>
	/// <param name="builder">LLVM builder used for the coercion operations.</param>
	/// <param name="plan">Native value plan describing the aggregate transport.</param>
	/// <param name="value">Aggregate value or address to pack.</param>
	/// <param name="name">LLVM name prefix for generated temporaries.</param>
	/// <returns>
	/// The coerced register value, or the original value for non-aggregate transports.
	/// </returns>
	public LLVMValueRef PackDirectAggregate(LLVMBuilderRef builder, NativeAbiValuePlan plan, LLVMValueRef value, string name)
	{
		if (plan.Kind != NativeAbiValuePassKind.DirectIntegerAggregate)
			return value;

		LLVMValueRef storage;

		if (value.TypeOf.Kind == LLVMTypeKind.LLVMPointerTypeKind)
		{
			storage = value;
		}
		else
		{
			storage = builder.BuildAlloca(_codegen.Types.Lower(plan.SemanticType), name + ".agg.tmp");
			builder.BuildStore(value, storage);
		}

		var naturalIntType = _codegen.LLVMContext.GetIntType((uint)plan.SemanticPlan.AggregateStorageBits);
		var intPtr = builder.BuildBitCast(storage, LLVMTypeRef.CreatePointer(naturalIntType, 0), name + ".abi.ptr");
		var packed = builder.BuildLoad2(naturalIntType, intPtr, name + ".abi");
		// Integer coercion does not increase the alignment of the underlying object.
		packed.Alignment = checked((uint)plan.Alignment);

		if (plan.SemanticPlan.RequiresAggregateWidthConversion)
		{
			packed = builder.BuildZExt(packed, plan.AbiType, name + ".abi.extend");
		}

		return packed;
	}

	/// <summary>
	/// Materializes an incoming aggregate register value into aggregate storage.
	/// </summary>
	/// <param name="builder">LLVM builder used for the coercion operations.</param>
	/// <param name="plan">Native value plan describing the aggregate transport.</param>
	/// <param name="abiValue">Incoming physical register value.</param>
	/// <param name="name">LLVM name prefix for generated temporaries.</param>
	/// <param name="destination">Optional existing aggregate storage address to reuse.</param>
	/// <returns>
	/// The address of the materialized aggregate storage.
	/// </returns>
	public LLVMValueRef MaterializeDirectAggregate(LLVMBuilderRef builder, NativeAbiValuePlan plan, LLVMValueRef abiValue, string name, LLVMValueRef? destination = null)
	{
		var aggregateType = _codegen.Types.Lower(plan.SemanticType);
		var storage = destination ?? builder.BuildAlloca(aggregateType, name + ".agg");
		var naturalIntType = _codegen.LLVMContext.GetIntType((uint)plan.SemanticPlan.AggregateStorageBits);
		var materialized = abiValue;

		if (abiValue.TypeOf != plan.AbiType)
		{
			var failureMessage = "Incoming aggregate register does not match the managed ABI plan.";

			throw new InvalidOperationException(failureMessage);
		}

		if (plan.SemanticPlan.RequiresAggregateWidthConversion)
		{
			materialized = builder.BuildTrunc(materialized, naturalIntType, name + ".abi.trunc");
		}

		var intPtr = builder.BuildBitCast(storage, LLVMTypeRef.CreatePointer(naturalIntType, 0), name + ".abi.ptr");
		var store = builder.BuildStore(materialized, intPtr);
		store.Alignment = checked((uint)plan.Alignment);

		return storage;
	}

	/// <summary>
	/// Returns an aggregate address, spilling the value to local storage when needed.
	/// </summary>
	/// <param name="builder">LLVM builder used for the spill operations.</param>
	/// <param name="plan">Native value plan describing the aggregate type.</param>
	/// <param name="value">Aggregate value or existing address.</param>
	/// <param name="name">LLVM name prefix for generated temporaries.</param>
	/// <returns>
	/// An address pointing to the aggregate value.</returns>
	public LLVMValueRef GetAggregateAddress(LLVMBuilderRef builder, NativeAbiValuePlan plan, LLVMValueRef value, string name)
	{
		if (value.TypeOf.Kind == LLVMTypeKind.LLVMPointerTypeKind)
			return value;

		var storage = builder.BuildAlloca(_codegen.Types.Lower(plan.SemanticType), name + ".agg.addr");
		builder.BuildStore(value, storage);

		return storage;
	}

	/// <summary>
	/// Prepares a defensive by-value copy of an indirect native aggregate argument.
	/// </summary>
	/// <param name="builder">LLVM builder used for the copy operations.</param>
	/// <param name="plan">Native value plan describing the aggregate transport.</param>
	/// <param name="value">Aggregate value or address to copy.</param>
	/// <param name="name">LLVM name prefix for generated temporaries.</param>
	/// <returns>
	/// The address of the by-value argument copy.
	/// </returns>
	public LLVMValueRef PrepareIndirectArgument(LLVMBuilderRef builder, NativeAbiValuePlan plan, LLVMValueRef value, string name)
	{
		var source = GetAggregateAddress(builder, plan, value, name + ".src");
		var aggregateType = _codegen.Types.Lower(plan.SemanticType);
		var copy = builder.BuildAlloca(aggregateType, name + ".byval");
		var loaded = builder.BuildLoad2(aggregateType, source, name + ".copy.value");
		builder.BuildStore(loaded, copy);

		return copy;
	}

	/// <summary>
	/// Applies all managed native ABI attributes to the function declaration.
	/// </summary>
	public void ApplyFunctionAggregateAttributes(LLVMValueRef function, NativeAbiFunctionPlan plan)
	{
		NativeAbiAttributeEmitter.ApplyPlanAttributes(_codegen, function, plan.SemanticPlan, isCallSite: false);
	}

	/// <summary>
	/// Applies the same managed ABI attributes at a native call boundary.
	/// </summary>
	public void ApplyCallSiteAggregateAttributes(LLVMValueRef call, NativeAbiFunctionPlan plan)
	{
		NativeAbiAttributeEmitter.ApplyPlanAttributes(_codegen, call, plan.SemanticPlan, isCallSite: true);
	}
}
