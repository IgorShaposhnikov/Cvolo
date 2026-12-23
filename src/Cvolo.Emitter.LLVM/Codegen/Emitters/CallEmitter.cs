using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using Cvolo.Emitter.LLVM.Codegen.Values;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Emits LLVM call sites for direct functions, safe delegate values, compiler-synthesized calls,
/// and LLVM intrinsics.
/// </summary>
/// <remarks>
/// This extraction intentionally preserves the existing call semantics. Binding, overload
/// resolution, delegate value construction, native ABI classification, and general expression
/// emission remain outside this class. Aggregate/member/index addressing is delegated to
/// <see cref="AggregateEmitter"/>, while semantic expression typing and named-value access are
/// shared through <see cref="ExpressionTypeResolver"/> and <see cref="ValueLoader"/>.
/// </remarks>
/// <remarks>
/// Creates a call emitter backed by module-level codegen state and the current function frame.
/// </remarks>
internal sealed class CallEmitter(
	CodegenContext codegen,
	CleanupEmitter cleanup,
	MemoryEmitter memory,
	AggregateEmitter aggregates,
	Func<FunctionCodegenContext> getFunction,
	Func<ExpressionSyntax, LLVMValueRef> emitExpression,
	ExpressionTypeResolver expressionTypes,
	Func<TypeSymbol, LLVMTypeRef> lowerFfiType,
	ValueCoercion coercion,
	ValueLoader values)
{
	private LLVMBuilderRef Builder => codegen.Builder;
	private FunctionCodegenContext Function => getFunction();
	private BindingContext BindingContext => codegen.BindingContext ?? throw new InvalidOperationException("Call emission requires an active binding context.");
	private readonly NativeAbiAggregateLowering _nativeAggregates = new(codegen, lowerFfiType);
	private readonly FormattingEmitter _formatting = new(codegen, aggregates, getFunction, emitExpression, expressionTypes);
	internal FormattingEmitter Formatting => _formatting;

	/// <summary>
	/// Emits a call expression using the currently active function frame.
	/// </summary>
	/// <param name="call">Bound call expression to lower.</param>
	/// <param name="implicitThisPtr">Optional destination/receiver pointer used by constructor calls.</param>
	public LLVMValueRef Emit(CallExpressionSyntax call, LLVMValueRef? implicitThisPtr = null)
	{
		var paramOffset = implicitThisPtr is not null ? 1 : 0;
		return EmitCore(call, implicitThisPtr, paramOffset);
	}

	/// <summary>
	/// Evaluates the selected constructor arguments before discharging the
	/// old destination owner, then invokes the constructor in that storage.
	/// Uses the ordinary argument conversions and ownership transfers.
	/// </summary>
	public LLVMValueRef EmitConstructorReplacement(CallExpressionSyntax call, LLVMValueRef destination, Action destroyOld)
	{
		return EmitCore(call, destination, 1, destroyOld);
	}

	private static string? TryGetFieldPath(ExpressionSyntax expression)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax id:
				return id.Name;
			case MemberAccessExpressionSyntax member:
				var prefix = TryGetFieldPath(member.Expression);
				return prefix is null ? null : $"{prefix}.{member.MemberName}";
			default:
				return null;
		}
	}

	private LLVMValueRef EmitIsLiveQuery(IsLiveQuery query)
	{
		if (!Function.VariableTypes.TryGetValue(query.ArrayName, out var receiverType)
			|| receiverType is not ArrayTypeSymbol arrayType)
		{
			return LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 0UL);
		}

		var flags = cleanup.GetOrCreateElementFlags(Function, query.ArrayName, arrayType.Size);
		var flagsType = LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)arrayType.Size);
		var index = emitExpression(query.Index);
		// Compare in the index's own LLVM width. A narrow comparison against i32 is invalid IR,
		// and widening before the comparison would let oversized values alias small slots.
		var size = LLVMValueRef.CreateConstInt(index.TypeOf, (ulong)arrayType.Size);
		var inBounds = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, size, "islive_in_bounds");
		var normalizedIndex = IndexNormalizer.ToI32AfterBoundsCheck(Builder, index);

		var result = memory.BuildEntryAlloca(LLVMTypeRef.Int1, "islive_result");
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 0UL), result);

		var currentFunction = Builder.InsertBlock.Parent;
		var inBoundsBlock = currentFunction.AppendBasicBlock("islive_in_bounds_block");
		var afterBlock = currentFunction.AppendBasicBlock("islive_after");
		Builder.BuildCondBr(inBounds, inBoundsBlock, afterBlock);

		Builder.PositionAtEnd(inBoundsBlock);
		var slot = Builder.BuildGEP2(flagsType, flags, new[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0UL),
			normalizedIndex
		}, "islive_slot");
		var flag = Builder.BuildLoad2(LLVMTypeRef.Int1, slot, "islive_flag");
		Builder.BuildStore(flag, result);
		Builder.BuildBr(afterBlock);

		Builder.PositionAtEnd(afterBlock);
		return Builder.BuildLoad2(LLVMTypeRef.Int1, result, "islive_value");
	}

	private LLVMValueRef EmitCore(CallExpressionSyntax call, LLVMValueRef? implicitThisPtr, int paramOffset, Action? destroyOld = null)
	{
		// Formatting-bound calls are consumed by the formatter pipeline before any ordinary call
		// machinery applies. The binding context tables are the only authority on whether a call is
		// formatting-bound; no resolution or conformance work is repeated here.
		if (_formatting.TryEmit(call))
			return default;

		// The compiler-owned IsLive query has no callable symbol. It reads the runtime
		// per-element ownership flag attached to the receiver's storage, yielding false
		// for an out-of-range index instead of reading metadata outside the flag array.
		if (BindingContext.TryGetCompatibilityIsLiveQuery(call, out var isLiveQuery) && isLiveQuery is not null)
			return EmitIsLiveQuery(isLiveQuery);

		// Safe delegates are represented as { invoke thunk, context }. Invocation is uniform
		// regardless of whether the value originated from a free function, bound method, or closure.
		if (codegen.TryGetDelegateCallTarget(call, out var delegateType))
			return EmitDelegateInvocation(call, delegateType);

		if (codegen.TryGetCallTarget(call, out var intrinsicFunc)
			&& !string.IsNullOrEmpty(intrinsicFunc.IntrinsicName))
		{
			return EmitIntrinsicCall(call, intrinsicFunc);
		}

		// Synthesized enum Name() lowers to a select chain over compile-time string constants.
		if (codegen.TryGetCallTarget(call, out var nameFunc)
			&& nameFunc.Name.StartsWith("$Name$", StringComparison.Ordinal))
		{
			var receiverName = call.FunctionName[..call.FunctionName.IndexOf('.')];
			var enumType = GetBoundEnumReceiverType(nameFunc) ?? throw new InvalidOperationException($"Name() requires an enum receiver but found '{receiverName}'.");
			var receiverValue = values.Load(receiverName);
			var storageTy = codegen.Types.Lower(enumType);
			var nameResult = Builder.BuildGlobalStringPtr("(unknown)", $"enum_name_{enumType.Name}_unknown");
			foreach (var variant in enumType.Variants)
			{
				var isMatch = Builder.BuildICmp(
					LLVMIntPredicate.LLVMIntEQ,
					receiverValue,
					LLVMValueRef.CreateConstInt(storageTy, unchecked((ulong)variant.Value)),
					"enum_name_cmp");
				nameResult = Builder.BuildSelect(
					isMatch,
					Builder.BuildGlobalStringPtr(variant.Name, $"enum_name_{enumType.Name}_{variant.Name}"),
					nameResult,
					"enum_name_result");
			}

			return nameResult;
		}

		// Synthesized [Flags] HasFlag lowers inline to (value & flag) == flag.
		if (codegen.TryGetCallTarget(call, out var hasFlagFunc)
			&& hasFlagFunc.Name.StartsWith("$HasFlag$", StringComparison.Ordinal))
		{
			var receiverName = call.FunctionName[..call.FunctionName.IndexOf('.')];
			LLVMValueRef receiverValue;
			if (Function.Locals.ContainsKey(receiverName))
				receiverValue = values.Load(receiverName);
			else
				receiverValue = emitExpression(call.Arguments[0]);

			var flagValue = emitExpression(call.Arguments[0]);
			var andVal = Builder.BuildAnd(receiverValue, flagValue, "hasflag_and");
			return Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, andVal, flagValue, "hasflag_result");
		}

		string emitName;
		if (codegen.TryGetCallTarget(call, out var resolvedFunc))
		{
			emitName = resolvedFunc.Name;
		}
		else
		{
			var currentUnit = codegen.CurrentUnit
				?? throw new InvalidOperationException("Call emission requires an active compilation unit.");
			emitName = ResolveFunctionName(call.FunctionName, currentUnit);
			if (call.TypeArguments.Count > 0)
				emitName = $"{emitName}<{string.Join(", ", call.TypeArguments)}>";
		}

		var callee = codegen.Globals[emitName];
		var funcType = codegen.FunctionTypes[emitName];
		var args = new List<LLVMValueRef>();
		codegen.NativeAbiFunctionPlans.TryGetValue(emitName, out var nativePlan);
		if (nativePlan is null && resolvedFunc is not null && (resolvedFunc.IsExtern || resolvedFunc.IsExported || resolvedFunc.IsNativeAbi))
			throw new InvalidOperationException($"Native call '{emitName}' has no declared ABI plan.");

		if (nativePlan is not null && resolvedFunc is not null
			&& !codegen.MatchesNativeCallable(nativePlan.SemanticPlan, resolvedFunc)
			&& !BindingContext.AbiPlans.MatchesRuntimeAllocationCall(nativePlan.SemanticPlan, resolvedFunc))
		{
			throw new InvalidOperationException($"Bound native call '{emitName}' disagrees with the declared ABI signature.");
		}

		LLVMValueRef? nativeSRetStorage = null;
		if (nativePlan?.HasSRet == true)
		{
			nativeSRetStorage = Builder.BuildAlloca(codegen.Types.Lower(nativePlan.Return.SemanticType), "native_call_sret");
			args.Add(nativeSRetStorage.Value);
		}

		codegen.TryGetCallTarget(call, out var resolvedExt);
		var receiverCount = BindingContext.GetSelectedCallReceiverCount(call);
		var isExtensionCall = receiverCount is not null ? receiverCount == 1
			: resolvedExt is not null && resolvedExt.DeclaredParameterStart == 1;
		// Set when a struct constructor is called from a position that supplies no destination
		// storage, so the constructed value is materialized into a temporary slot.
		LLVMValueRef? constructorDestination = null;

		if (isExtensionCall && call.FunctionName.Contains('.'))
		{
			var lastDot = call.FunctionName.LastIndexOf('.');
			var receiverName = BindingContext.GetSelectedExplicitReceiverPath(call) ?? call.FunctionName[..lastDot];

			LLVMValueRef receiverPtr = default;
			TypeSymbol receiverType = null!;
			var found = false;

			if (Function.Locals.TryGetValue(receiverName, out var localPtr))
			{
				receiverPtr = localPtr;
				receiverType = Function.VariableTypes[receiverName];
				found = true;
			}
			else if ((codegen.GlobalVariables.ContainsKey(receiverName) ? receiverName : values.ResolveGlobalKey(receiverName)) is { } recvKey
				&& codegen.GlobalVariables.TryGetValue(recvKey, out var globalPtr))
			{
				receiverPtr = globalPtr;
				receiverType = codegen.GlobalVariableTypes[recvKey];
				found = true;
			}
			else if (Function.Locals.TryGetValue("this", out var thisPtr))
			{
				var thisType = Function.VariableTypes["this"] as PointerTypeSymbol;
				var structType = thisType?.ReferencedType as StructTypeSymbol;
				var field = structType?.FindField(receiverName);
				if (field is not null)
				{
					var actualThisPtr = Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), thisPtr, "loaded_this_ptr");
					var fieldIndex = codegen.AggregateLayout.GetFieldIndex(structType!, receiverName);
					var structLayoutTy = codegen.Types.Lower(structType!);
					var zero = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0);
					var index = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (uint)fieldIndex);

					receiverPtr = Builder.BuildGEP2(structLayoutTy, actualThisPtr, new LLVMValueRef[] { zero, index }, "this_field_ptr");
					receiverType = field.Type;
					found = true;
				}
			}

			if (!found)
				throw new InvalidOperationException($"Cannot resolve receiver '{receiverName}' for method call '{call.FunctionName}'.");

			// A heap object has the same logical receiver type as a stack
			// object, but its local slot contains the allocation address.
			// Slice descriptors remain inline and must not be loaded as pointers.
			var isHeapReceiver = Function.HeapAllocatedVars.Contains(receiverName)
				&& Function.Locals.ContainsKey(receiverName) && receiverType is not SliceTypeSymbol;
			if (receiverType is PointerTypeSymbol || isHeapReceiver)
				args.Add(Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), receiverPtr, "receiver_loaded_ptr"));
			else
				args.Add(receiverPtr);
		}
		else if (implicitThisPtr is not null)
		{
			args.Add(implicitThisPtr.Value);
		}
		else if (isExtensionCall)
		{
			if (Function.Locals.TryGetValue("this", out var thisSlot))
			{
				args.Add(Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), thisSlot, "loaded_this_ptr"));
			}
			else if (IsDestinationConstructor(resolvedExt!))
			{
				// A struct constructor receives its destination storage as the implicit 'this'
				// parameter. Inside a function that has no receiver (notably an associated
				// function) nothing supplies that storage, so materialize a temporary slot and
				// return the value constructed into it.
				constructorDestination = Builder.BuildAlloca(codegen.Types.Lower(resolvedExt!.ReturnType), "ctor_destination");
				args.Add(constructorDestination.Value);
			}
			else
			{
				throw new InvalidOperationException($"Cannot resolve implicit receiver 'this' for method call '{call.FunctionName}'.");
			}
		}

		// A supplied destination and the selected receiver describe the same
		// parameter slot for constructor calls, not two independent parameters.
		var actualParamOffset = receiverCount ?? (isExtensionCall ? 1 : paramOffset);
		var selectedParameters = BindingContext.GetSelectedCallParameterTypes(call);
		var effectiveArguments = BindingContext.GetEffectiveCallArguments(call);

		for (var i = 0; i < effectiveArguments.Count; i++)
		{
			var argExpr = effectiveArguments[i];
			LLVMValueRef val;
			var valTy = expressionTypes.Resolve(argExpr);
			var paramTy = selectedParameters is null ? GetParamType(emitName, i + actualParamOffset)
				: i < selectedParameters.Count ? selectedParameters[i] : null;

			if (nativePlan is null && paramTy is ArrayTypeSymbol ownerArray && BindingContext.AbiPlans.GetOwnershipArrayState(ownerArray) is not null)
			{
				args.Add(cleanup.StageArrayTransport(Function, ownerArray, argExpr, emitExpression));
				continue;
			}

			var targetSlice = paramTy is SliceTypeSymbol sl
				? sl
				: (paramTy is PointerTypeSymbol pPtr && pPtr.ReferencedType is SliceTypeSymbol sRef ? sRef : null);

			var isArgArray = valTy is ArrayTypeSymbol
				|| (valTy is PointerTypeSymbol aPtr && aPtr.ReferencedType is ArrayTypeSymbol);

			// A dynamic index into a local owned fixed array transfers only the selected slot.
			// Keep the emitted index value so the slot's live flag is cleared with that exact
			// value; evaluating the index expression twice would violate single evaluation.
			LLVMValueRef? dynamicMoveIndex = null;
			string? dynamicMoveArrayName = null;
			ArrayTypeSymbol? dynamicMoveArrayType = null;

			if (targetSlice is not null && isArgArray)
			{
				LLVMValueRef arrayPtr;
				if (argExpr is IdentifierExpressionSyntax id)
					arrayPtr = Function.Locals[id.Name];
				else
					(arrayPtr, _, _, _) = aggregates.GetFieldPointer(argExpr);

				val = coercion.CoerceArrayToSlice(arrayPtr, valTy, targetSlice);
			}
			else if (argExpr is IndexExpressionSyntax dynamicElemArg
				&& dynamicElemArg.Left is IdentifierExpressionSyntax dynamicElemArrId
				&& expressionTypes.Resolve(dynamicElemArrId) is ArrayTypeSymbol dynamicElemArrTy
				&& paramTy is not PointerTypeSymbol
				&& !Cvolo.Analysis.Ownership.MovePathBuilder.TryGetConstantIndex(dynamicElemArg.Index, out _)
				&& cleanup.TypeRequiresDestruction(dynamicElemArrTy.ElementType))
			{
				dynamicMoveIndex = emitExpression(dynamicElemArg.Index);
				var (dynamicElemPtr, dynamicElemTy, _, dynamicElemTbaa) =
					aggregates.GetFieldPointer(dynamicElemArg, dynamicMoveIndex.Value);
				val = Builder.BuildLoad2(codegen.Types.Lower(dynamicElemTy), dynamicElemPtr, "index_val");
				aggregates.ApplyTbaa(dynamicElemTbaa, val);
				dynamicMoveArrayName = dynamicElemArrId.Name;
				dynamicMoveArrayType = dynamicElemArrTy;
			}
			else
			{
				val = emitExpression(argExpr);
			}

			// Borrowing an existing local reference already returns its
			// referent address from GetFieldPointer. The selected semantic
			// dereference of the nested reference must not load it again.
			if (argExpr is BorrowExpressionSyntax { Expression: IdentifierExpressionSyntax borrowed }
				&& Function.VariableTypes.TryGetValue(borrowed.Name, out var borrowedType)
				&& borrowedType is PointerTypeSymbol && paramTy is PointerTypeSymbol
				&& valTy is PointerTypeSymbol nested && paramTy.Equals(nested.ReferencedType)
				&& borrowedType.Equals(paramTy)
				&& BindingContext.GetSelectedCallConversion(call, i, valTy, paramTy) == CallArgumentConversionKind.Dereference)
			{
				valTy = paramTy;
			}

			// Ownership transfers are recorded immediately after the payload is loaded and before
			// native ABI packing. Native aggregate packing paths `continue` below; clearing the flag
			// after that point would leave the moved-from slot live and destroy it twice.
			if (paramTy is not null
				&& valTy is PointerTypeSymbol ptrTy
				&& val.TypeOf.Kind == LLVMTypeKind.LLVMPointerTypeKind
				&& !paramTy.Equals(valTy)
				&& paramTy is not PointerTypeSymbol)
			{
				val = Builder.BuildLoad2(codegen.Types.Lower(ptrTy.ReferencedType), val, "deref_arg");
				valTy = ptrTy.ReferencedType;
			}

			if (paramTy is not null
				&& argExpr is IdentifierExpressionSyntax moveArg
				&& !Function.DisposedVars.Contains(moveArg.Name)
				&& Function.VariableTypes.TryGetValue(moveArg.Name, out var srcTy)
				&& srcTy is UnionTypeSymbol srcUnion
				&& cleanup.UnionNeedsTagCheckedCleanup(srcUnion)
				&& paramTy is UnionTypeSymbol paramUnion
				&& paramUnion.Identity.Equals(srcUnion.Identity))
			{
				Function.MovedVars.Add(moveArg.Name);
				cleanup.SetLiveFlag(Function, moveArg.Name, false);
			}

			if (paramTy is not null
				&& paramTy is not PointerTypeSymbol
				&& argExpr is MemberAccessExpressionSyntax
				&& TryGetFieldPath(argExpr) is { } movedFieldPath
				&& expressionTypes.Resolve(argExpr) is StructTypeSymbol or UnionTypeSymbol or ArrayTypeSymbol)
			{
				Function.MovedFieldPaths.Add(movedFieldPath);
				cleanup.SetLiveFlag(Function, movedFieldPath, false);
			}

			if (paramTy is not null
				&& paramTy is not PointerTypeSymbol
				&& argExpr is IndexExpressionSyntax elemArg
				&& elemArg.Left is IdentifierExpressionSyntax elemArrId
				&& expressionTypes.Resolve(elemArrId) is ArrayTypeSymbol elemArrTy
				&& MovePathBuilder.TryGetConstantIndex(elemArg.Index, out var elemMoveIndex))
			{
				cleanup.SetElementFlag(Function, elemArrId.Name, elemArrTy.Size, elemMoveIndex, false);
			}

			if (dynamicMoveIndex is not null && dynamicMoveArrayName is not null && dynamicMoveArrayType is not null)
			{
				cleanup.SetElementFlagByValue(
					Function, dynamicMoveArrayName, dynamicMoveArrayType.Size, dynamicMoveIndex.Value, false);
			}

			if (paramTy is not null
				&& paramTy is not PointerTypeSymbol
				&& argExpr is IdentifierExpressionSyntax wholeMoveArg
				&& Function.VariableTypes.TryGetValue(wholeMoveArg.Name, out var wholeMoveTy)
				&& cleanup.TypeRequiresDestruction(wholeMoveTy))
			{
				cleanup.SetLiveFlag(Function, wholeMoveArg.Name, false);
			}

			// Contextual null for a native delegate is the zero function-pointer value, not
			// a generic data-pointer null. Materialize it directly in the expected LLVM type.
			if (argExpr is NullLiteralExpressionSyntax && paramTy is DelegateTypeSymbol { IsNative: true })
			{
				val = LLVMValueRef.CreateConstPointerNull(codegen.Types.Lower(paramTy));
				valTy = paramTy;
			}

			var semanticParamIndex = i + actualParamOffset;
			var nativeValuePlan = nativePlan is not null && semanticParamIndex < nativePlan.Parameters.Count
				? nativePlan.Parameters[semanticParamIndex]
				: null;
			if (nativeValuePlan is { Kind: NativeAbiValuePassKind.DirectIntegerAggregate })
			{
				args.Add(_nativeAggregates.PackDirectAggregate(Builder, nativeValuePlan, val, "native_arg" + semanticParamIndex));
				continue;
			}

			if (nativeValuePlan is { Kind: NativeAbiValuePassKind.IndirectAggregate })
			{
				args.Add(_nativeAggregates.PrepareIndirectArgument(Builder, nativeValuePlan, val, "native_arg" + semanticParamIndex));
				continue;
			}

			var isVariadic = nativePlan?.SemanticPlan.IsVariadic == true;
			var declaredParamCount = nativePlan?.SemanticPlan.Parameters.Count
				?? (codegen.FunctionParameterTypes.TryGetValue(emitName, out var fpt) ? fpt.Count : 0);
			var isVariadicArg = isVariadic && (i + actualParamOffset >= declaredParamCount);

			if (isVariadicArg)
			{
				val = AbiPlanService.GetVariadicScalarConversion(valTy) switch
				{
					AbiScalarConversion.ZeroExtendToInt32 => Builder.BuildZExt(val, LLVMTypeRef.Int32, "prom_unsigned"),
					AbiScalarConversion.SignExtendToInt32 => Builder.BuildSExt(val, LLVMTypeRef.Int32, "prom_signed"),
					AbiScalarConversion.FloatToDouble => coercion.CoerceFloatWidth(val, valTy, TypeSymbol.Double),
					_ => val
				};
			}
			else if (paramTy is not null)
			{
				var conversion = BindingContext.GetSelectedCallConversion(call, i, valTy, paramTy);
				var legacyConversion = conversion is null;
				if (conversion == CallArgumentConversionKind.IntegerToFloating
					|| (legacyConversion && TypeSymbol.IsFloatingPointType(paramTy) && TypeSymbol.IsIntegerType(valTy)))
				{
					val = TypeSymbol.IsSignedIntegerType(valTy)
						? Builder.BuildSIToFP(val, codegen.Types.Lower(paramTy), "call_sitofp")
						: Builder.BuildUIToFP(val, codegen.Types.Lower(paramTy), "call_uitofp");
					valTy = paramTy;
				}
				else if (conversion == CallArgumentConversionKind.IntegerWidth
					|| (legacyConversion && TypeSymbol.IsIntegerType(valTy) && TypeSymbol.IsIntegerType(paramTy)))
				{
					val = coercion.CoerceIntegerWidth(val, valTy, paramTy);
					valTy = paramTy;
				}

				else if (conversion == CallArgumentConversionKind.FloatToDouble
					|| (legacyConversion && valTy.Equals(TypeSymbol.Float) && paramTy.Equals(TypeSymbol.Double)))
				{
					val = coercion.CoerceFloatWidth(val, valTy, paramTy);
					valTy = paramTy;
				}

				var actualParamIndex = (uint)(i + actualParamOffset + (nativePlan?.HasSRet == true ? 1 : 0));
				if (actualParamIndex < callee.ParamsCount)
				{
					var expectedLlvmTy = callee.GetParam(actualParamIndex).TypeOf;
					if (expectedLlvmTy.Kind == LLVMTypeKind.LLVMIntegerTypeKind
						&& val.TypeOf.Kind == LLVMTypeKind.LLVMIntegerTypeKind)
					{
						if (val.TypeOf.IntWidth < expectedLlvmTy.IntWidth)
						{
							val = TypeSymbol.IsSignedIntegerType(valTy)
								? Builder.BuildSExt(val, expectedLlvmTy, "call_sext")
								: Builder.BuildZExt(val, expectedLlvmTy, "call_zext");
						}
						else if (val.TypeOf.IntWidth > expectedLlvmTy.IntWidth)
						{
							val = Builder.BuildTrunc(val, expectedLlvmTy, "call_trunc");
						}
					}
				}
			}

			if (paramTy is not null && paramTy.Equals(TypeSymbol.String) && valTy is ArrayTypeSymbol)
			{
				LLVMValueRef arrayPtr;
				if (argExpr is IdentifierExpressionSyntax id)
					arrayPtr = Function.Locals[id.Name];
				else
					(arrayPtr, _, _, _) = aggregates.GetFieldPointer(argExpr);

				val = Builder.BuildBitCast(arrayPtr, codegen.Types.Lower(TypeSymbol.String), "array_to_string_cast");
			}
			else if (paramTy is not null && paramTy.Equals(TypeSymbol.String) && valTy is SliceTypeSymbol)
			{
				LLVMValueRef slicePtr;
				if (argExpr is IdentifierExpressionSyntax id)
					slicePtr = Function.Locals[id.Name];
				else
					(slicePtr, _, _, _) = aggregates.GetFieldPointer(argExpr);

				var sliceLayout = codegen.Types.Lower(valTy);
				var ptrField = Builder.BuildGEP2(
					sliceLayout,
					slicePtr,
					new LLVMValueRef[] {
						LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
						LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0)
					},
					"slice_ptr_field");
				val = Builder.BuildLoad2(codegen.Types.Lower(TypeSymbol.String), ptrField, "slice_to_string_cast");
			}

			args.Add(val);
		}

		var retTypeSymbol = codegen.FunctionReturnTypes.TryGetValue(emitName, out var ret)
			? ret
			: resolvedFunc is { ReturnType: not null } resolvedFn
				? resolvedFn.ReturnType
				: throw new InvalidOperationException(
					$"Call '{call.FunctionName}' reached emission without a canonical return type.");
		var instName = (nativePlan?.HasSRet == true || retTypeSymbol.Equals(TypeSymbol.Void)) ? "" : "call_val";

		// Constructor replacement enters the destructive interval only after
		// all effective arguments have been evaluated and converted.
		destroyOld?.Invoke();
		var directCall = Builder.BuildCall2(funcType, callee, args.ToArray(), instName);
		var callingConvention = nativePlan?.SemanticPlan.CallingConvention ?? resolvedFunc?.CallingConvention;
		if (callingConvention is not null)
			directCall.FunctionCallConv = CallingConventionResolver.Resolve(callingConvention, codegen.Module.Target);

		if (nativePlan is not null)
			_nativeAggregates.ApplyCallSiteAggregateAttributes(directCall, nativePlan);

		if (nativePlan is not null)
		{
			if (nativePlan.Return.Kind == NativeAbiValuePassKind.IndirectAggregate)
				return nativeSRetStorage ?? throw new InvalidOperationException("Native ABI sret call did not allocate result storage.");
			if (nativePlan.Return.Kind == NativeAbiValuePassKind.DirectIntegerAggregate)
				return _nativeAggregates.MaterializeDirectAggregate(Builder, nativePlan.Return, directCall, "native_call_ret");
		}

		if (resolvedFunc is not null
			&& (resolvedFunc.IsExtern || resolvedFunc.IsExported || resolvedFunc.IsNativeAbi)
			&& (nativePlan?.SemanticPlan.Return.IsBooleanValue ?? retTypeSymbol.Equals(TypeSymbol.Bool))
			&& directCall.TypeOf.Kind == LLVMTypeKind.LLVMIntegerTypeKind
			&& directCall.TypeOf.IntWidth > 1)
		{
			return Builder.BuildTrunc(directCall, LLVMTypeRef.Int1, "bool.from_abi");
		}

		if (constructorDestination is not null)
			return Builder.BuildLoad2(codegen.Types.Lower(resolvedExt!.ReturnType), constructorDestination.Value, "ctor_value");

		return directCall;
	}

	/// <summary>
	/// Reports whether a bound symbol is a struct or union constructor, whose implicit 'this'
	/// parameter is destination storage rather than a receiver of the enclosing function.
	/// </summary>
	private static bool IsDestinationConstructor(FunctionSymbol symbol)
		=> symbol.ReturnType is StructTypeSymbol or UnionTypeSymbol
			&& symbol.Parameters.Count > 0
			&& symbol.Parameters[0].Type is PointerTypeSymbol destination
			&& destination.ReferencedType == symbol.ReturnType;

	/// <summary>
	/// Loads a two-word safe delegate value and emits the uniform thunk call
	/// <c>invoke(context, arguments...)</c>.
	/// </summary>
	private LLVMValueRef EmitDelegateInvocation(CallExpressionSyntax call, DelegateTypeSymbol delegateType)
	{
		var i8PtrTy = LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);
		var zero = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0);
		var one = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1);

		LLVMValueRef delegatePtr;
		// Prefer the semantic value path resolved for this call. It differs from the written callee
		// whenever the synthesized `Delegate.Invoke` member was bound (`handler.Invoke(42)` stores the
		// delegate at `handler`), and it also gives nested paths (`state.Dispatch.Callback`) a single
		// recursive walk instead of a last-segment split.
		var storagePath = BindingContext?.ResolvedDelegateTargets.GetValueOrDefault(call) ?? call.FunctionName;
		var qualifiedGlobalKey = values.ResolveGlobalKey(storagePath);
		if (qualifiedGlobalKey is { } exactGlobalKey
			&& codegen.GlobalVariables.TryGetValue(exactGlobalKey, out var exactGlobalSlot)
			&& codegen.GlobalVariableTypes.TryGetValue(exactGlobalKey, out var exactGlobalType)
			&& exactGlobalType is DelegateTypeSymbol)
		{
			delegatePtr = exactGlobalSlot;
		}
		else if (storagePath.Contains('.'))
		{
			delegatePtr = ResolveDelegateStoragePointer(storagePath);
		}
		else
		{
			var calleeName = values.ResolveGlobalKey(storagePath);
			if (Function.Locals.TryGetValue(storagePath, out var localSlot))
			{
				delegatePtr = localSlot;
			}
			else if (calleeName is { } key && codegen.GlobalVariables.TryGetValue(key, out var globalSlot))
			{
				delegatePtr = globalSlot;
			}
			else if (Function.Locals.TryGetValue("this", out var thisPtr)
				&& Function.VariableTypes["this"] is PointerTypeSymbol thisPtrTy
				&& thisPtrTy.ReferencedType is StructTypeSymbol thisStruct
				&& thisStruct.FindField(storagePath) is { } thisField
				&& thisField.Type is DelegateTypeSymbol)
			{
				var actualThisPtr = Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), thisPtr, "loaded_this_ptr");
				var fieldIdx = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (uint)codegen.AggregateLayout.GetFieldIndex(thisStruct, storagePath));
				delegatePtr = Builder.BuildGEP2(codegen.Types.Lower(thisStruct), actualThisPtr, new LLVMValueRef[] { zero, fieldIdx }, "delegate_field_ptr");
			}
			else
			{
				throw new InvalidOperationException($"Cannot resolve delegate variable '{storagePath}'.");
			}
		}

		// Native delegates hold a single function pointer: a direct call bypasses the safe
		// two-word thunk/context machinery and uses the declared calling convention.
		if (delegateType.IsNative)
		{
			var semanticParamTypes = delegateType.Parameters.Select(p => p.Type).ToArray();
			var nativePlan = _nativeAggregates.Build(delegateType.ReturnType, semanticParamTypes, delegateType.CallingConvention);
			var nativeFnTy = nativePlan.CreateFunctionType();
			var nativeDelegateTy = codegen.Types.Lower(delegateType);
			var nativeFnPtr = Builder.BuildLoad2(nativeDelegateTy, delegatePtr, "native_del_fn");

			var nativeArgs = new List<LLVMValueRef>();
			LLVMValueRef? nativeSRetStorage = null;
			if (nativePlan.HasSRet)
			{
				nativeSRetStorage = Builder.BuildAlloca(codegen.Types.Lower(delegateType.ReturnType), "native_del_sret");
				nativeArgs.Add(nativeSRetStorage.Value);
			}

			for (var i = 0; i < call.Arguments.Count; i++)
			{
				var argument = call.Arguments[i];
				var argVal = emitExpression(argument);
				if (i < delegateType.Parameters.Count)
				{
					var parameterType = delegateType.Parameters[i].Type;
					var valuePlan = nativePlan.Parameters[i];
					if (valuePlan.Kind == NativeAbiValuePassKind.DirectIntegerAggregate)
					{
						argVal = _nativeAggregates.PackDirectAggregate(Builder, valuePlan, argVal, "native_del_arg" + i);
					}
					else if (valuePlan.Kind == NativeAbiValuePassKind.IndirectAggregate)
					{
						argVal = _nativeAggregates.PrepareIndirectArgument(Builder, valuePlan, argVal, "native_del_arg" + i);
					}
					else if (argument is NullLiteralExpressionSyntax && parameterType is DelegateTypeSymbol { IsNative: true })
					{
						argVal = LLVMValueRef.CreateConstPointerNull(codegen.Types.Lower(parameterType));
					}
					else
					{
						var argumentType = expressionTypes.Resolve(argument);
						argVal = coercion.CoerceIntegerWidth(argVal, argumentType, parameterType);
					}
				}

				nativeArgs.Add(argVal);
			}

			var nativeCall = Builder.BuildCall2(
				nativeFnTy,
				nativeFnPtr,
				nativeArgs.ToArray(),
				nativePlan.HasSRet || nativePlan.FunctionReturnType.Kind == LLVMTypeKind.LLVMVoidTypeKind ? "" : "$native_del_call");
			nativeCall.FunctionCallConv = CallingConventionResolver.Resolve(nativePlan.SemanticPlan.CallingConvention, codegen.Module.Target);
			_nativeAggregates.ApplyCallSiteAggregateAttributes(nativeCall, nativePlan);

			if (nativePlan.Return.Kind == NativeAbiValuePassKind.IndirectAggregate)
				return nativeSRetStorage ?? throw new InvalidOperationException("Native delegate sret call did not allocate result storage.");
			if (nativePlan.Return.Kind == NativeAbiValuePassKind.DirectIntegerAggregate)
				return _nativeAggregates.MaterializeDirectAggregate(Builder, nativePlan.Return, nativeCall, "native_del_ret");

			if (nativePlan.SemanticPlan.Return.IsBooleanValue
				&& nativeCall.TypeOf.Kind == LLVMTypeKind.LLVMIntegerTypeKind
				&& nativeCall.TypeOf.IntWidth > 1)
			{
				return Builder.BuildTrunc(nativeCall, LLVMTypeRef.Int1, "bool.from_native_delegate_abi");
			}

			return nativeCall;
		}

		var wordTy = codegen.Types.Lower(delegateType);
		var tmp = Builder.BuildAlloca(wordTy, "$del_tmp");
		Builder.BuildStore(Builder.BuildLoad2(wordTy, delegatePtr, "del_val"), tmp);

		var invokeSlot = Builder.BuildGEP2(wordTy, tmp, new LLVMValueRef[] { zero, zero }, "invoke_slot");
		var ctxSlot = Builder.BuildGEP2(wordTy, tmp, new LLVMValueRef[] { zero, one }, "ctx_slot");
		var invokeWord = Builder.BuildLoad2(i8PtrTy, invokeSlot, "invoke_word");
		var contextWord = Builder.BuildLoad2(i8PtrTy, ctxSlot, "ctx_word");

		var thunkTy = InternalAbiLowering.Build(codegen, delegateType.ReturnType, delegateType.Parameters.Select(parameter => parameter.Type).ToArray(), isThunk: true);
		var invokeFn = Builder.BuildPointerCast(invokeWord, LLVMTypeRef.CreatePointer(thunkTy, 0), "invoke_fn");

		var args = new List<LLVMValueRef> { contextWord };
		for (var i = 0; i < call.Arguments.Count; i++)
		{
			var argExpr = call.Arguments[i];
			var argVal = emitExpression(argExpr);
			if (i < delegateType.Parameters.Count)
			{
				var parameterType = delegateType.Parameters[i].Type;
				if (argExpr is NullLiteralExpressionSyntax && parameterType is DelegateTypeSymbol { IsNative: true })
					argVal = LLVMValueRef.CreateConstPointerNull(codegen.Types.Lower(parameterType));
				else
					argVal = coercion.CoerceIntegerWidth(argVal, expressionTypes.Resolve(argExpr), parameterType);
			}

			args.Add(argVal);
		}

		return Builder.BuildCall2(
			thunkTy,
			invokeFn,
			args.ToArray(),
			delegateType.ReturnType.Equals(TypeSymbol.Void) ? "" : "$del_call");
	}

	/// <summary>
	/// Lowers a function decorated with <c>Intrinsic</c> to the corresponding LLVM intrinsic,
	/// including the hidden operands required by selected LLVM intrinsic signatures.
	/// </summary>
	private LLVMValueRef EmitIntrinsicCall(CallExpressionSyntax call, FunctionSymbol func)
	{
		var args = call.Arguments.Select(emitExpression).ToList();

		if (args.Count == func.Parameters.Count)
		{
			for (var i = 0; i < args.Count; i++)
			{
				var paramTy = func.Parameters[i].Type;
				var argTy = expressionTypes.Resolve(call.Arguments[i]);
				if (TypeSymbol.IsIntegerType(argTy) && TypeSymbol.IsIntegerType(paramTy))
				{
					args[i] = coercion.CoerceIntegerWidth(args[i], argTy, paramTy);
				}
				else if (TypeSymbol.IsIntegerType(argTy) && TypeSymbol.IsFloatingPointType(paramTy))
				{
					args[i] = TypeSymbol.IsSignedIntegerType(argTy)
						? Builder.BuildSIToFP(args[i], codegen.Types.Lower(paramTy), "intr_sitofp")
						: Builder.BuildUIToFP(args[i], codegen.Types.Lower(paramTy), "intr_uitofp");
				}
			}
		}

		return EmitSelectedIntrinsic(func.IntrinsicName!, codegen.Types.Lower(func.ReturnType), args);
	}

	/// <summary>
	/// Emits the selected intrinsic from already typed physical operands.
	/// Neither call adapter resolves source types in this operation.
	/// </summary>
	internal LLVMValueRef EmitSelectedIntrinsic(string baseName, LLVMTypeRef retTy, List<LLVMValueRef> args)
	{
		var injected = new List<LLVMValueRef>();
		switch (baseName)
		{
			case "abs":
				injected.Add(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 0));
				break;
			case "ctlz":
			case "cttz":
				injected.Add(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 0));
				break;
			case "rotl":
			case "rotr":
				{
					var rotateAmount = args[^1];
					var valueType = args[0].TypeOf;
					var shiftType = rotateAmount.TypeOf;
					if (shiftType.Kind != LLVMTypeKind.LLVMIntegerTypeKind || shiftType.IntWidth != valueType.IntWidth)
					{
						rotateAmount = valueType.IntWidth > shiftType.IntWidth
							? Builder.BuildZExt(rotateAmount, valueType, "rot_zext")
							: Builder.BuildTrunc(rotateAmount, valueType, "rot_trunc");
					}

					var widthMask = LLVMValueRef.CreateConstInt(valueType, (ulong)valueType.IntWidth - 1);
					rotateAmount = Builder.BuildAnd(rotateAmount, widthMask, "rot_mask");
					args = [args[0], args[0], rotateAmount];
					baseName = baseName == "rotl" ? "fshl" : "fshr";
					break;
				}
			case "fpc.nan":
			case "fpc.inf":
			case "fpc.finite":
			case "fpc.normal":
			case "fpc.subnormal":
			case "fpc.zero":
			case "fpc.negzero":
			case "fpc.neg":
				injected.Add(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, FpClassMask(baseName)));
				baseName = "is.fpclass";
				break;
		}

		string targetName;
		if (baseName.StartsWith("llvm.", StringComparison.Ordinal))
		{
			targetName = baseName;
		}
		else
		{
			var typeSuffix = args.Count > 0 ? GetTypeSuffix(args[0].TypeOf) : "";
			targetName = string.IsNullOrEmpty(typeSuffix)
				? $"llvm.{baseName}"
				: $"llvm.{baseName}.{typeSuffix}";
		}

		var emittedArgs = args.Concat(injected).ToArray();
		var callee = GetOrDeclareIntrinsic(targetName, emittedArgs, retTy);
		var funcType = codegen.FunctionTypes[targetName];
		var callName = retTy.Kind == LLVMTypeKind.LLVMVoidTypeKind ? "" : "intrinsic_call";
		return Builder.BuildCall2(funcType, callee, emittedArgs, callName);
	}

	/// <summary>
	/// Resolves method/delegate receiver storage using the same local, global, and implicit-this
	/// lookup order used by the pre-refactor call path.
	/// </summary>
	private bool TryResolveReceiverPointer(string receiverName, out LLVMValueRef receiverPtr, out TypeSymbol receiverType)
	{
		receiverPtr = default;
		if (Function.Locals.TryGetValue(receiverName, out var localPtr))
		{
			receiverPtr = localPtr;
			receiverType = Function.VariableTypes[receiverName];
			return true;
		}

		if ((codegen.GlobalVariables.ContainsKey(receiverName) ? receiverName : values.ResolveGlobalKey(receiverName)) is { } recvKey
			&& codegen.GlobalVariables.TryGetValue(recvKey, out var globalPtr))
		{
			receiverPtr = globalPtr;
			receiverType = codegen.GlobalVariableTypes[recvKey];
			return true;
		}

		if (Function.Locals.TryGetValue("this", out var thisPtr)
			&& Function.VariableTypes["this"] is PointerTypeSymbol thisTy
			&& thisTy.ReferencedType is StructTypeSymbol selfStruct
			&& selfStruct.FindField(receiverName) is { } field)
		{
			var actualThisPtr = Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), thisPtr, "loaded_this_ptr");
			var zero = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0);
			var index = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (uint)codegen.AggregateLayout.GetFieldIndex(selfStruct, receiverName));
			receiverPtr = Builder.BuildGEP2(codegen.Types.Lower(selfStruct), actualThisPtr, new LLVMValueRef[] { zero, index }, "this_field_ptr");
			receiverType = field.Type;
			return true;
		}

		receiverType = null!;
		return false;
	}

	/// <summary>
	/// Resolves the address of a delegate stored at an arbitrarily nested value path such as
	/// <c>state.Dispatch.Callback</c>.
	/// </summary>
	/// <remarks>
	/// The path is rebuilt as a <see cref="MemberAccessExpressionSyntax"/> chain and handed to
	/// <see cref="AggregateEmitter.GetFieldPointer"/>, so the same recursion, provenance, and receiver
	/// handling that ordinary member reads use also applies to a delegate target.
	/// </remarks>
	private LLVMValueRef ResolveDelegateStoragePointer(string storagePath)
	{
		var segments = storagePath.Split('.');
		ExpressionSyntax path = new IdentifierExpressionSyntax(default, segments[0]);
		for (var i = 1; i < segments.Length; i++)
			path = new MemberAccessExpressionSyntax(default, path, segments[i]);

		var (ptr, _, _, _) = aggregates.GetFieldPointer(path);

		// A root held by pointer is itself stored indirectly, so the aggregate base is one load away.
		return Function.VariableTypes.GetValueOrDefault(segments[0]) is PointerTypeSymbol
			? Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), ptr, "delegate_path_root")
			: ptr;
	}

	private TypeSymbol? GetParamType(string mangledFuncName, int index)
	{
		return codegen.FunctionParameterTypes.TryGetValue(mangledFuncName, out var paramTypes) && index < paramTypes.Count
			? paramTypes[index]
			: null;
	}

	/// <summary>
	/// Resolves an unqualified source function name to the module registry key visible from the
	/// active compilation unit.
	/// </summary>
	private string ResolveFunctionName(string name, CompilationUnitSyntax activeUnit)
	{
		if (name == "main" || name == "Main")
			return "main";

		if (codegen.Globals.ContainsKey(name) || BindingContext.GenericFunctionTemplates.ContainsKey(name))
			return name;

		var ns = activeUnit.NamespaceDeclaration?.Name;
		var localMangled = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
		if (codegen.Globals.ContainsKey(localMangled) || BindingContext.GenericFunctionTemplates.ContainsKey(localMangled))
			return localMangled;

		foreach (var importNs in BindingContext.GetActiveUsings(activeUnit))
		{
			var candidateMangled = $"{importNs}.{name}";
			if (codegen.Globals.ContainsKey(candidateMangled) || BindingContext.GenericFunctionTemplates.ContainsKey(candidateMangled))
				return candidateMangled;
		}

		return name;
	}

	/// <summary>
	/// Reuses an already declared LLVM intrinsic or declares the exact signature required by the
	/// emitted operands.
	/// </summary>
	private LLVMValueRef GetOrDeclareIntrinsic(string intrinsicBaseName, IReadOnlyList<LLVMValueRef> args, LLVMTypeRef returnType)
	{
		var fullIntrinsicName = intrinsicBaseName;
		if (args.Count > 0 && !intrinsicBaseName.EndsWith(".f64") && !intrinsicBaseName.EndsWith(".f32"))
		{
			if (args[0].TypeOf.Kind == LLVMTypeKind.LLVMDoubleTypeKind)
				fullIntrinsicName = $"{intrinsicBaseName}.f64";
			else if (args[0].TypeOf.Kind == LLVMTypeKind.LLVMFloatTypeKind)
				fullIntrinsicName = $"{intrinsicBaseName}.f32";
		}

		if (codegen.Globals.TryGetValue(fullIntrinsicName, out var existing))
			return existing;

		var paramTypes = args.Select(arg => arg.TypeOf).ToArray();
		var funcType = LLVMTypeRef.CreateFunction(returnType, paramTypes);
		var func = codegen.Module.AddFunction(fullIntrinsicName, funcType);
		codegen.Globals[fullIntrinsicName] = func;
		codegen.FunctionTypes[fullIntrinsicName] = funcType;
		return func;
	}

	/// <summary>
	/// Returns the enum type carried by a binder-synthesized instance-call receiver parameter.
	/// Synthetic enum methods bind their <c>this</c> parameter as a pointer to the exact
	/// <see cref="EnumTypeSymbol"/>, which is more authoritative than reconstructing the type from
	/// the function-local storage table during LLVM emission.
	/// </summary>
	private static EnumTypeSymbol? GetBoundEnumReceiverType(FunctionSymbol function)
	{
		if (function.Parameters.Count == 0)
			return null;

		var receiverType = function.Parameters[0].Type;
		if (receiverType is PointerTypeSymbol pointerType)
			receiverType = pointerType.ReferencedType;

		return receiverType as EnumTypeSymbol;
	}

	/// <summary>
	/// Maps a floating-point classification intrinsic name to the LLVM is.fpclass bit mask
	/// expected by the synthesized intrinsic call.
	/// </summary>
	private static ulong FpClassMask(string baseName) => baseName switch
	{
		"fpc.nan" => 1 | 2,
		"fpc.inf" => 4 | 512,
		"fpc.finite" => 32 | 64 | 16 | 128 | 8 | 256,
		"fpc.normal" => 8 | 256,
		"fpc.subnormal" => 16 | 128,
		"fpc.zero" => 32 | 64,
		"fpc.negzero" => 32,
		"fpc.neg" => 4 | 8 | 16 | 32,
		_ => 0,
	};

	/// <summary>
	/// Returns the LLVM intrinsic suffix for the scalar type used by the current intrinsic call.
	/// Unsupported types intentionally produce an empty suffix to preserve the existing lowering behavior.
	/// </summary>
	private static string GetTypeSuffix(LLVMTypeRef type) => type.Kind switch
	{
		LLVMTypeKind.LLVMDoubleTypeKind => "f64",
		LLVMTypeKind.LLVMFloatTypeKind => "f32",
		LLVMTypeKind.LLVMIntegerTypeKind when type.IntWidth == 64 => "i64",
		LLVMTypeKind.LLVMIntegerTypeKind when type.IntWidth == 32 => "i32",
		LLVMTypeKind.LLVMIntegerTypeKind when type.IntWidth == 16 => "i16",
		LLVMTypeKind.LLVMIntegerTypeKind when type.IntWidth == 8 => "i8",
		_ => "",
	};

}
