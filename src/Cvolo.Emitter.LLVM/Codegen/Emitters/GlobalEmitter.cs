using Cvolo.Analysis;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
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
		foreach (var (globalNode, globalSymbol) in BindingContext.GlobalVariables)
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
					// Legacy callable relocation is not a numeric formation plan.
					// This is the only retained compatibility path.
					if (globalSymbol.Type is DelegateTypeSymbol && globalNode.Initializer is IdentifierExpressionSyntax)
						global.Initializer = LLVMValueRef.CreateConstNull(llvmType);
					else if (globalSymbol.StaticInitializer is { } plan)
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
			StaticAggregateInitializer or null => throw new InvalidOperationException("Static initializer plan does not match the selected storage.")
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
}
