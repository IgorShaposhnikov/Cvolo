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
	int Alignment);

internal sealed record NativeAbiFunctionPlan(
	NativeAbiValuePlan Return,
	IReadOnlyList<NativeAbiValuePlan> Parameters,
	LLVMTypeRef FunctionReturnType,
	IReadOnlyList<LLVMTypeRef> FunctionParameterTypes,
	bool HasSRet,
	bool UsesSysVByVal,
	AbiSignaturePlan SemanticPlan);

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
		if (!Plans.TryGetSignature(returnType, parameterTypes, AbiSignatureKind.Native, callingConvention, isVariadic, out var semantic))
			throw new InvalidOperationException("Native signature is not in the verified lowering subset.");

		var ret = Lower(semantic.Return);
		var parameters = semantic.Parameters.Select(Lower).ToArray();
		var llvmParameters = new List<LLVMTypeRef>();
		if (semantic.HasSRet)
			llvmParameters.Add(ret.AbiType);

		llvmParameters.AddRange(parameters.Select(p => p.AbiType));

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
		switch (plan.PassingMode)
		{
			case AbiPassingMode.Direct:
				return new NativeAbiValuePlan(type, NativeAbiValuePassKind.Scalar, _lowerScalar(type), 0, 0);
			case AbiPassingMode.IntegerAggregate:
				return new NativeAbiValuePlan(type, NativeAbiValuePassKind.DirectIntegerAggregate, _codegen.LLVMContext.GetIntType((uint)plan.IntegerBits), plan.ObjectSize, plan.RequiredAlignment);
			case AbiPassingMode.IndirectAggregate:
				return new NativeAbiValuePlan(type, NativeAbiValuePassKind.IndirectAggregate, LLVMTypeRef.CreatePointer(_codegen.Types.Lower(type), 0), plan.ObjectSize, plan.RequiredAlignment);
			default:
				throw new InvalidOperationException("Unknown managed ABI transport.");
		}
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

		var naturalIntType = _codegen.LLVMContext.GetIntType((uint)Math.Max(8, plan.Size * 8));
		var intPtr = builder.BuildBitCast(storage, LLVMTypeRef.CreatePointer(naturalIntType, 0), name + ".abi.ptr");
		var packed = builder.BuildLoad2(naturalIntType, intPtr, name + ".abi");
		if (plan.AbiType.Kind == LLVMTypeKind.LLVMIntegerTypeKind
			&& naturalIntType.IntWidth < plan.AbiType.IntWidth)
			packed = builder.BuildZExt(packed, plan.AbiType, name + ".abi.extend");
		return packed;
	}

	public LLVMValueRef MaterializeDirectAggregate(LLVMBuilderRef builder, NativeAbiValuePlan plan, LLVMValueRef abiValue, string name)
	{
		var aggregateType = _codegen.Types.Lower(plan.SemanticType);
		var storage = builder.BuildAlloca(aggregateType, name + ".agg");
		var naturalIntType = _codegen.LLVMContext.GetIntType((uint)Math.Max(8, plan.Size * 8));
		var materialized = abiValue;
		if (materialized.TypeOf.Kind == LLVMTypeKind.LLVMIntegerTypeKind
			&& materialized.TypeOf.IntWidth > naturalIntType.IntWidth)
			materialized = builder.BuildTrunc(materialized, naturalIntType, name + ".abi.trunc");
		var intPtr = builder.BuildBitCast(storage, LLVMTypeRef.CreatePointer(naturalIntType, 0), name + ".abi.ptr");
		builder.BuildStore(materialized, intPtr);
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

	public void ApplyFunctionAggregateAttributes(LLVMValueRef function, NativeAbiFunctionPlan plan)
	{
		if (plan.HasSRet)
			NativeAbiAttributeEmitter.AddTypeFunctionAttribute(_codegen.LLVMContext, function, (LLVMAttributeIndex)1, "sret", _codegen.Types.Lower(plan.Return.SemanticType));

		if (!plan.UsesSysVByVal)
			return;

		var llvmIndex = plan.HasSRet ? 2 : 1;
		foreach (var parameter in plan.Parameters)
		{
			if (parameter.Kind == NativeAbiValuePassKind.IndirectAggregate)
				NativeAbiAttributeEmitter.AddTypeFunctionAttribute(_codegen.LLVMContext, function, (LLVMAttributeIndex)llvmIndex, "byval", _codegen.Types.Lower(parameter.SemanticType));
			llvmIndex++;
		}
	}

	public void ApplyCallSiteAggregateAttributes(LLVMValueRef call, NativeAbiFunctionPlan plan)
	{
		if (plan.HasSRet)
			NativeAbiAttributeEmitter.AddTypeCallSiteAttribute(_codegen.LLVMContext, call, (LLVMAttributeIndex)1, "sret", _codegen.Types.Lower(plan.Return.SemanticType));

		if (!plan.UsesSysVByVal)
			return;

		var llvmIndex = plan.HasSRet ? 2 : 1;
		foreach (var parameter in plan.Parameters)
		{
			if (parameter.Kind == NativeAbiValuePassKind.IndirectAggregate)
				NativeAbiAttributeEmitter.AddTypeCallSiteAttribute(_codegen.LLVMContext, call, (LLVMAttributeIndex)llvmIndex, "byval", _codegen.Types.Lower(parameter.SemanticType));
			llvmIndex++;
		}
	}
}
