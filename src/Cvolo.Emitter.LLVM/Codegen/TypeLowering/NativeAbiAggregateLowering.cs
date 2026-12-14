using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Symbols.Base;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.TypeLowering;

internal enum NativeAbiValuePassKind
{
	Scalar,
	DirectIntegerAggregate,
	IndirectAggregate,
}

internal sealed record NativeAbiValuePlan(
	TypeSymbol SemanticType,
	NativeAbiValuePassKind Kind,
	LLVMTypeRef AbiType,
	int Size,
	int Alignment,
	AbiValuePlan SemanticPlan);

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
	private AbiPlanService Plans => _codegen.BindingContext?.AbiPlans ?? throw new InvalidOperationException("Native ABI emission requires semantic binding.");

	/// <summary>
	/// Materializes the managed signature. LLVM never selects aggregate transport.
	/// </summary>
	public NativeAbiFunctionPlan Build(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameterTypes, string? callingConvention = null, bool isVariadic = false)
	{
		if (!_codegen.TryGetAbi(returnType, parameterTypes, AbiSignatureKind.Native, callingConvention, isVariadic, out var semantic))
			throw new InvalidOperationException("Native signature is not in the verified lowering subset.");

		return Build(semantic);
	}

	/// <summary>
	/// Realizes an exact prepared native ABI, including indirect callable
	/// transport, without querying the source registry a second time.
	/// </summary>
	internal NativeAbiFunctionPlan Build(AbiSignaturePlan semantic)
	{
		if (semantic.Kind != AbiSignatureKind.Native || !ReferenceEquals(semantic.Target, _codegen.BindingContext?.Target))
			throw new InvalidOperationException("Native ABI receipt belongs to another transport or target.");

		var ret = Lower(semantic.Return);
		var parameters = semantic.Parameters.Select(Lower).ToArray();
		var llvmParameters = new List<LLVMTypeRef>();
		if (semantic.HasSRet)
			llvmParameters.Add(ret.AbiType);

		llvmParameters.AddRange(parameters.Select(p => p.AbiType));
		if (llvmParameters.Count != semantic.PhysicalParameterCount)
			throw new InvalidOperationException("LLVM parameter count disagrees with managed ABI signature.");

		return new NativeAbiFunctionPlan(ret, parameters, semantic.HasSRet ? LLVMTypeRef.Void : ret.AbiType, llvmParameters, semantic.HasSRet, semantic.UsesSysVByVal, semantic);
	}

	public NativeAbiValuePlan Classify(TypeSymbol type, bool isReturn)
	{
		if (!Plans.TryGetValue(type, AbiSignatureKind.Native, isReturn, out var plan))
			throw new InvalidOperationException($"Native aggregate ABI for '{type.Name}' is not in the verified lowering subset.");

		return Lower(plan);
	}

	/// <summary>
	/// Converts the selected transport to LLVM types without reclassifying the value.
	/// </summary>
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
					throw new InvalidOperationException("Invalid aggregate register coercion in managed ABI plan.");

				return new NativeAbiValuePlan(type, NativeAbiValuePassKind.DirectIntegerAggregate, _codegen.LLVMContext.GetIntType((uint)plan.IntegerBits), plan.ObjectSize, plan.RequiredAlignment, plan);
			case AbiPassingMode.IndirectAggregate:
				return new NativeAbiValuePlan(type, NativeAbiValuePassKind.IndirectAggregate, LLVMTypeRef.CreatePointer(_codegen.Types.Lower(type), 0), plan.ObjectSize, plan.RequiredAlignment, plan);
			default:
				throw new InvalidOperationException("Unknown managed ABI transport.");
		}
	}

	/// <summary>
	/// Verifies the actual LLVM allocation size and ABI alignment before using
	/// an aggregate as native argument or result storage. LLVM is a verifier,
	/// not a second producer of the semantic ABI plan.
	/// </summary>
	private void VerifyAggregateStorage(AbiValuePlan plan)
	{
		var storage = _codegen.Types.Lower(plan.SemanticType);
		AbiStorageVerifier.Verify(_codegen, plan.SemanticType.Name, storage, plan.ObjectSize, plan.RequiredAlignment);
	}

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

	public LLVMValueRef MaterializeDirectAggregate(LLVMBuilderRef builder, NativeAbiValuePlan plan, LLVMValueRef abiValue, string name, LLVMValueRef? destination = null)
	{
		var aggregateType = _codegen.Types.Lower(plan.SemanticType);
		var storage = destination ?? builder.BuildAlloca(aggregateType, name + ".agg");
		var naturalIntType = _codegen.LLVMContext.GetIntType((uint)plan.SemanticPlan.AggregateStorageBits);
		var materialized = abiValue;
		if (abiValue.TypeOf != plan.AbiType)
			throw new InvalidOperationException("Incoming aggregate register does not match the managed ABI plan.");

		if (plan.SemanticPlan.RequiresAggregateWidthConversion)
		{
			materialized = builder.BuildTrunc(materialized, naturalIntType, name + ".abi.trunc");
		}
		var intPtr = builder.BuildBitCast(storage, LLVMTypeRef.CreatePointer(naturalIntType, 0), name + ".abi.ptr");
		var store = builder.BuildStore(materialized, intPtr);
		store.Alignment = checked((uint)plan.Alignment);
		return storage;
	}

	public LLVMValueRef GetAggregateAddress(LLVMBuilderRef builder, NativeAbiValuePlan plan, LLVMValueRef value, string name)
	{
		if (value.TypeOf.Kind == LLVMTypeKind.LLVMPointerTypeKind)
			return value;

		var storage = builder.BuildAlloca(_codegen.Types.Lower(plan.SemanticType), name + ".agg.addr");
		builder.BuildStore(value, storage);
		return storage;
	}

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
