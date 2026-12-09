using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Emits module-level Cvolo data-segment globals and their compile-time LLVM initializers.
/// </summary>
/// <remarks>
/// This emitter intentionally handles only global storage definitions/declarations. Function and
/// type predeclarations remain in <see cref="DeclarationEmitter"/>, while runtime expression
/// lowering remains in <see cref="ExpressionEmitter"/>.
/// </remarks>
internal sealed class GlobalEmitter
{
	private readonly CodegenContext _codegen;
	private readonly IReadOnlySet<string>? _definedGlobalNames;

	/// <summary>
	/// Creates a global emitter using the existing package-definition filter that decides whether a
	/// global receives storage in the current module or remains an external declaration.
	/// </summary>
	public GlobalEmitter(CodegenContext codegen, IReadOnlySet<string>? definedGlobalNames)
	{
		_codegen = codegen;
		_definedGlobalNames = definedGlobalNames;
	}

	private BindingContext BindingContext => _codegen.BindingContext
		?? throw new InvalidOperationException("Global emission requires an active binding context.");

	/// <summary>
	/// Emits every bound module global exactly once, preserving package/public linkage rules and the
	/// short-name candidate registry used by later expression and function emission.
	/// </summary>
	public void EmitGlobals()
	{
		foreach (var (_, globalSymbol) in BindingContext.GlobalVariables)
		{
			var qualifiedName = globalSymbol.QualifiedGlobalName;
			if (_codegen.GlobalVariables.ContainsKey(qualifiedName))
				continue;

			// C _Bool has one-byte object storage even though the compiler keeps ordinary
			// Cvolo bool values in the internal i1 representation. Imported foreign bool
			// globals therefore use i8 storage and are bridged on loads/stores.
			var llvmType = globalSymbol.IsForeign && globalSymbol.Type.Equals(TypeSymbol.Bool)
				? LLVMTypeRef.Int8
				: _codegen.Types.Lower(globalSymbol.Type);
			var nativeName = globalSymbol.IsForeign ? globalSymbol.ImportName ?? globalSymbol.Name : qualifiedName;
			var global = _codegen.Module.AddGlobal(llvmType, nativeName);

			// Imported foreign globals are externally defined mutable C data: never const, never
			// defined or initialized here.
			if (globalSymbol.IsForeign)
			{
				global.IsGlobalConstant = false;
				global.Linkage = LLVMLinkage.LLVMExternalLinkage;
				_codegen.ForeignGlobalNames.Add(qualifiedName);
			}
			else
			{
				var importedPackageGlobal = globalSymbol.DeclaringUnit is not null
					&& BindingContext.ExternalPackageUnits.Contains(globalSymbol.DeclaringUnit);
				var isSdkGlobal = globalSymbol.DeclaringUnit is not null
					&& BindingContext.FileContexts.TryGetValue(globalSymbol.DeclaringUnit, out var globalContext)
					&& globalContext.Origin is Cvolo.Core.Diagnostics.SourceOrigin.BaseSdk or Cvolo.Core.Diagnostics.SourceOrigin.SystemSdk;
				var defineHere = !importedPackageGlobal
					&& (_definedGlobalNames is null || _definedGlobalNames.Contains(qualifiedName));

				global.IsGlobalConstant = !globalSymbol.IsMutable;
				if (defineHere)
				{
					global.Linkage = isSdkGlobal || (_definedGlobalNames is not null && globalSymbol.Visibility == Visibility.Public)
						? LLVMLinkage.LLVMExternalLinkage
						: LLVMLinkage.LLVMInternalLinkage;
					if (globalSymbol.StaticInitializer is { } plan)
						global.Initializer = EncodeInitializer(globalSymbol.Type, plan, llvmType);
					else
						throw new InvalidOperationException($"Global '{qualifiedName}' reached emission without a static initializer plan.");
				}
				else
				{
					global.Linkage = LLVMLinkage.LLVMExternalLinkage;
				}
			}

			_codegen.GlobalVariables[qualifiedName] = global;
			_codegen.GlobalVariableTypes[qualifiedName] = globalSymbol.Type;

			if (!_codegen.GlobalShortNames.TryGetValue(globalSymbol.Name, out var candidates))
				_codegen.GlobalShortNames[globalSymbol.Name] = candidates = [];
			candidates.Add(qualifiedName);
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
			StaticZeroInitializer => LLVMValueRef.CreateConstNull(llvmType),
			StaticIntegerInitializer integer => LLVMValueRef.CreateConstInt(llvmType, integer.Bits),
			StaticFloatingInitializer floating => LLVMValueRef.CreateConstReal(llvmType, floating.Value),
			StaticAggregateInitializer aggregate when type is StructTypeSymbol structure && structure.Identity.Equals(aggregate.Type)
				=> EncodeAggregate(structure, aggregate),
			StaticFunctionInitializer relocation when type is DelegateTypeSymbol delegateType && delegateType.Identity.Equals(relocation.DelegateType)
				=> EncodeFunctionRelocation(delegateType, relocation),
			StaticArrayInitializer repeated when type is ArrayTypeSymbol array && array.Identity.Equals(repeated.Type)
				=> EncodeArrayDefault(array, repeated),
			StaticTaggedInitializer tagged when type is UnionTypeSymbol union && union.Identity.Equals(tagged.Type)
				=> EncodeTaggedDefault(union, tagged, llvmType),
			StaticAggregateInitializer or StaticFunctionInitializer or StaticArrayInitializer or StaticTaggedInitializer or null
				=> throw new InvalidOperationException("Static initializer plan does not match the selected storage.")
		};
	}

	/// <summary>
	/// Maps logical field values to the authoritative physical struct order.
	/// </summary>
	private LLVMValueRef EncodeAggregate(StructTypeSymbol structure, StaticAggregateInitializer aggregate)
	{
		var fields = new List<LLVMValueRef>();
		foreach (var field in _codegen.AggregateLayout.GetPhysicalFields(structure))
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
		var layout = BindingContext.LayoutService.GetUnionPlan(union);
		var payload = LLVMTypeRef.CreateArray(LLVMTypeRef.Int8, checked((uint)layout.PayloadExtent));
		var discriminator = _codegen.AggregateLayout.GetFieldIndex(union, tagged.Variant);
		var fields = new List<LLVMValueRef>
		{
			LLVMValueRef.CreateConstNull(payload),
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, checked((ulong)discriminator))
		};

		if (layout.AlignmentCarrier is { } carrier)
			fields.Add(LLVMValueRef.CreateConstNull(LLVMTypeRef.CreateArray(_codegen.Types.Lower(carrier), 0)));

		return LLVMValueRef.CreateConstNamedStruct(llvmType, fields.ToArray());
	}

	/// <summary>
	/// Creates an internal, context-free adapter to the already declared
	/// callable and encodes its address in the two-word delegate constant.
	/// A separate builder avoids changing the enclosing emission state.
	/// </summary>
	private LLVMValueRef EncodeFunctionRelocation(DelegateTypeSymbol type, StaticFunctionInitializer relocation)
	{
		if (type.IsNative || !_codegen.Globals.TryGetValue(relocation.FunctionName, out var target)
			|| !_codegen.FunctionTypes.TryGetValue(relocation.FunctionName, out var targetType))
		{
			throw new InvalidOperationException($"Static delegate target '{relocation.FunctionName}' has no compatible declaration.");
		}

		var thunkType = InternalAbiLowering.Build(_codegen, type.ReturnType, type.Parameters.Select(parameter => parameter.Type).ToArray(), isThunk: true);
		var thunkName = $"$static.group.{relocation.FunctionName}";
		var thunk = _codegen.Module.GetNamedFunction(thunkName);
		if (thunk.Handle == IntPtr.Zero)
		{
			thunk = _codegen.Module.AddFunction(thunkName, thunkType);
			thunk.Linkage = LLVMLinkage.LLVMInternalLinkage;
			var builder = _codegen.LLVMContext.CreateBuilder();
			try
			{
				builder.PositionAtEnd(thunk.AppendBasicBlock("entry"));
				var arguments = Enumerable.Range(1, type.Parameters.Count).Select(index => thunk.GetParam((uint)index)).ToArray();
				var isVoid = type.ReturnType.Equals(TypeSymbol.Void);
				var result = builder.BuildCall2(targetType, target, arguments, isVoid ? "" : "static_group_call");
				if (isVoid)
					builder.BuildRetVoid();
				else
					builder.BuildRet(result);
			}
			finally
			{
				builder.Dispose();
			}
		}

		var pointerType = LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);
		return LLVMValueRef.CreateConstStruct([thunk, LLVMValueRef.CreateConstPointerNull(pointerType)], false);
	}

}
