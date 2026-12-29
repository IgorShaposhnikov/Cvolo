using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Emits module-level Cvolo data-segment globals from verified storage
/// and initializer plans.
/// </summary>
internal sealed class GlobalEmitter(CodegenContext codegen)
{
	private readonly CodegenContext _codegen = codegen;

	/// <summary>
	/// Emits every admitted module global exactly once from the verified
	/// storage and initializer schedule.
	/// </summary>
	/// <param name="storage">Prepared global storage entries to emit.</param>
	/// <param name="staticDelegate">Callback producing static function relocation values.</param>
	public void EmitGlobals(IReadOnlyList<PreparedGlobalStorage> storage, Func<PreparedGlobalStorage, LLVMValueRef> staticDelegate)
	{
		foreach (var selected in storage)
		{
			var qualifiedName = selected.QualifiedName;
			if (_codegen.GlobalVariables.ContainsKey(qualifiedName))
				continue;

			// C _Bool has one-byte object storage even though the compiler keeps ordinary
			// Cvolo bool values in the internal i1 representation. Imported foreign bool
			// globals therefore use i8 storage and are bridged on loads/stores.
			var llvmType = selected.IsForeign && selected.Type.Equals(TypeSymbol.Bool)
				? _codegen.Int8Type
				: _codegen.Types.Lower(selected.Type);

			if (!_codegen.PhysicalContracts.TryGetLayout(selected.Type, out var layout))
				throw new InvalidOperationException($"Verified global '{qualifiedName}' has no physical storage receipt.");

			AbiStorageVerifier.Verify(_codegen, qualifiedName, llvmType, layout.Size, layout.Alignment);

			var global = _codegen.Module.AddGlobal(llvmType, selected.NativeName);
			global.IsGlobalConstant = selected.IsConstant;
			global.Linkage = selected.ExternalLinkage ? LLVMLinkage.LLVMExternalLinkage : LLVMLinkage.LLVMInternalLinkage;

			if (selected.DefinesStorage)
			{
				if (selected.Initializer is not { } plan)
					throw new InvalidOperationException($"Global '{qualifiedName}' reached emission without a static initializer plan.");

				if (plan is StaticFunctionInitializer)
				{
					global.Initializer = staticDelegate(selected);
				}
				else
				{
					global.Initializer = EncodeInitializer(selected.Type, plan, llvmType);
				}
			}

			_codegen.GlobalVariables[qualifiedName] = global;
			_codegen.GlobalVariableTypes[qualifiedName] = selected.Type;
		}
	}

	/// <summary>
	/// Encodes an immutable semantic formation plan into the chosen storage.
	/// Missing or mismatched plans are compiler invariants, never zero values.
	/// </summary>
	private LLVMValueRef EncodeInitializer(TypeSymbol type, StaticInitializerPlan plan, LLVMTypeRef llvmType)
	{
		return plan switch
		{
			StaticZeroInitializer when SupportsZeroStorage(type) => LLVMValueRef.CreateConstNull(llvmType),
			StaticIntegerInitializer integer when SupportsIntegerStorage(type) => LLVMValueRef.CreateConstInt(llvmType, integer.Bits),
			StaticFloatingInitializer floating when SupportsFloatingStorage(type, floating) => LLVMValueRef.CreateConstReal(llvmType, floating.Value),
			StaticAggregateInitializer aggregate when type is StructTypeSymbol structure && structure.Identity.Equals(aggregate.Type)
				=> EncodeAggregate(structure, aggregate),
			StaticFunctionInitializer relocation when type is DelegateTypeSymbol delegateType && delegateType.Identity.Equals(relocation.DelegateType)
				=> EncodeFunctionRelocation(delegateType, relocation, null),
			StaticArrayInitializer repeated when type is ArrayTypeSymbol array && array.Identity.Equals(repeated.Type)
				=> EncodeArrayDefault(array, repeated),
			StaticTaggedInitializer tagged when type is UnionTypeSymbol union && union.Identity.Equals(tagged.Type)
				=> EncodeTaggedDefault(union, tagged, llvmType),
			_ => throw new InvalidOperationException("Static initializer plan does not match the selected storage.")
		};
	}

	/// <summary>
	/// Checks whether the storage type supports a zero initializer.
	/// </summary>
	/// <param name="type">Semantic type stored by the global.</param>
	/// <returns>
	/// Whether zero storage is valid for the type.
	/// </returns>
	private static bool SupportsZeroStorage(TypeSymbol type)
	{
		if (type.Equals(TypeSymbol.Void))
			return false;

		if (type is DelegateTypeSymbol { IsNative: false })
			return false;

		return type is not UnionTypeSymbol { IsCanonicalOption: true };
	}

	/// <summary>
	/// Checks whether the storage type supports an integer initializer.
	/// </summary>
	/// <param name="type">Semantic type stored by the global.</param>
	/// <returns>
	/// Whether integer storage is valid for the type.
	/// </returns>
	private static bool SupportsIntegerStorage(TypeSymbol type)
	{
		return type.Equals(TypeSymbol.Bool) || TypeSymbol.IsIntegerType(type) || type is EnumTypeSymbol;
	}

	/// <summary>
	/// Checks whether the storage type matches a floating-point initializer.
	/// </summary>
	/// <param name="type">Semantic type stored by the global.</param>
	/// <param name="floating">Floating-point initializer to validate.</param>
	/// <returns>
	/// Whether the initializer matches the storage type.
	/// </returns>
	private static bool SupportsFloatingStorage(TypeSymbol type, StaticFloatingInitializer floating)
	{
		return floating.IsSingle ? type.Equals(TypeSymbol.Float) : type.Equals(TypeSymbol.Double);
	}

	/// <summary>
	/// Maps logical field values to the authoritative physical struct order.
	/// </summary>
	private LLVMValueRef EncodeAggregate(StructTypeSymbol structure, StaticAggregateInitializer aggregate)
	{
		var physicalFields = _codegen.AggregateLayout.GetPhysicalFields(structure).ToArray();
		var physicalNames = physicalFields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);

		foreach (var key in aggregate.Fields.Keys)
		{
			if (!physicalNames.Contains(key))
				throw new InvalidOperationException($"Unexpected static field plan for '{structure.Name}.{key}'.");
		}

		var fields = new List<LLVMValueRef>();

		foreach (var field in physicalFields)
		{
			if (!aggregate.Fields.TryGetValue(field.Name, out var plan))
				throw new InvalidOperationException($"Missing static field plan for '{structure.Name}.{field.Name}'.");

			fields.Add(EncodeInitializer(field.Type, plan, _codegen.Types.Lower(field.Type)));
		}

		return LLVMValueRef.CreateConstNamedStruct(_codegen.LlvmStructTypes[structure.Identity], [.. fields]);
	}

	/// <summary>
	/// Encodes the one repeated element recipe into the fixed array storage.
	/// </summary>
	private LLVMValueRef EncodeArrayDefault(ArrayTypeSymbol array, StaticArrayInitializer repeated)
	{
		var elementType = _codegen.Types.Lower(array.ElementType);
		var element = EncodeInitializer(array.ElementType, repeated.Element, elementType);

		return LLVMValueRef.CreateConstArray(elementType, Enumerable.Repeat(element, array.Size).ToArray());
	}

	/// <summary>
	/// Encodes the selected empty variant in the authoritative tagged-union
	/// representation. The inactive payload and alignment carrier stay zero.
	/// </summary>
	private LLVMValueRef EncodeTaggedDefault(UnionTypeSymbol union, StaticTaggedInitializer tagged, LLVMTypeRef llvmType)
	{
		if (!union.IsCanonicalOption || union.IsNpoEligible || union.NoneVariant is not { } none || tagged.Variant != none.Name)
			throw new InvalidOperationException("Static tagged initializer requires the canonical Option None variant.");

		var layout = _codegen.AggregateLayout.RequireUnionPlan(union);
		var payload = LLVMTypeRef.CreateArray(_codegen.Int8Type, checked((uint)layout.PayloadExtent));
		var discriminator = _codegen.AggregateLayout.GetFieldIndex(union, tagged.Variant);
		var fields = new List<LLVMValueRef>
		{
			LLVMValueRef.CreateConstNull(payload),
			LLVMValueRef.CreateConstInt(_codegen.Int8Type, checked((ulong)discriminator))
		};

		if (layout.AlignmentCarrier is { } carrier)
		{
			fields.Add(LLVMValueRef.CreateConstNull(LLVMTypeRef.CreateArray(_codegen.Types.Lower(carrier), 0)));
		}

		return LLVMValueRef.CreateConstNamedStruct(llvmType, fields.ToArray());
	}

	/// <summary>
	/// Creates an internal, context-free adapter to the already declared
	/// callable and encodes its address in the two-word delegate constant.
	/// A separate builder avoids changing the enclosing emission state.
	/// </summary>
	private LLVMValueRef EncodeFunctionRelocation(DelegateTypeSymbol type, StaticFunctionInitializer relocation, AbiSignaturePlan? forwardingAbi)
	{
		if (type.IsNative || !_codegen.Globals.TryGetValue(relocation.FunctionName, out var target)
			|| !_codegen.FunctionTypes.TryGetValue(relocation.FunctionName, out var targetType))
		{
			var missingTargetMessage = $"Static delegate target '{relocation.FunctionName}' has no compatible declaration.";

			throw new InvalidOperationException(missingTargetMessage);
		}

		if (forwardingAbi is not null && (!forwardingAbi.HasHiddenContext || !forwardingAbi.Return.SemanticType.Identity.Equals(type.ReturnType.Identity)
			|| !forwardingAbi.Parameters.Select(parameter => parameter.SemanticType.Identity).SequenceEqual(type.Parameters.Select(parameter => parameter.Type.Identity))))
		{
			var forwardingFailureMessage = "Prepared static forwarding ABI disagrees with its delegate storage.";

			throw new InvalidOperationException(forwardingFailureMessage);
		}

		var thunkType = forwardingAbi is null
			? InternalAbiLowering.Build(_codegen, type.ReturnType, type.Parameters.Select(parameter => parameter.Type).ToArray(), isThunk: true)
			: InternalAbiLowering.Build(_codegen, forwardingAbi);
		var parameterCount = forwardingAbi?.Parameters.Count ?? type.Parameters.Count;
		var returnType = forwardingAbi?.Return.SemanticType ?? type.ReturnType;
		var thunkName = $"$static.group.{relocation.FunctionName}";
		var thunk = _codegen.Module.GetNamedFunction(thunkName);
		if (thunk.Handle == IntPtr.Zero)
		{
			thunk = _codegen.Module.AddFunction(thunkName, thunkType);
			thunk.Linkage = LLVMLinkage.LLVMInternalLinkage;
			var builder = _codegen.LLVMContext.CreateBuilder();

			try
			{
				builder.PositionAtEnd(_codegen.LLVMContext.AppendBasicBlock(thunk, "entry"));
				var arguments = Enumerable.Range(1, parameterCount).Select(index => thunk.GetParam((uint)index)).ToArray();
				var isVoid = returnType.Equals(TypeSymbol.Void);
				var result = builder.BuildCall2(targetType, target, arguments, isVoid ? "" : "static_group_call");

				if (isVoid)
				{
					builder.BuildRetVoid();
				}
				else
				{
					builder.BuildRet(result);
				}
			}
			finally
			{
				builder.Dispose();
			}
		}

		var pointerType = LLVMTypeRef.CreatePointer(_codegen.Int8Type, 0);

		return LlvmContextTypes.ConstStruct(_codegen.LLVMContext, [thunk, LLVMValueRef.CreateConstPointerNull(pointerType)], false);
	}

}
