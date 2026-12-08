using Cvolo.Analysis.Layout;
using Cvolo.Analysis;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Predeclares module-level LLVM entities before function bodies are emitted.
/// </summary>
/// <remarks>
/// This emitter owns declaration-time work only: runtime support declarations, named aggregate
/// shells/bodies, extern signatures, Cvolo function signatures, exported aliases, and generic
/// specialization declarations. Function bodies remain the responsibility of
/// <see cref="FunctionEmitter"/>, while data-segment globals are emitted by
/// <see cref="GlobalEmitter"/>.
/// </remarks>
/// <remarks>
/// Creates a declaration emitter over the shared module context while preserving the existing
/// FFI type-lowering behavior through the existing migration callback and shared layout service.
/// </remarks>
internal sealed class DeclarationEmitter(
	CodegenContext codegen,
	Func<TypeSymbol, LLVMTypeRef> lowerFfiType,
	IReadOnlySet<string>? definedGlobalNames)
{
	private readonly Dictionary<string, ExternDeclarationSyntax> _externDeclarations = [];
	private readonly Dictionary<string, ExternBlockFunctionSyntax> _externBlockFunctions = [];
	private readonly Dictionary<string, ConstructorDeclarationSyntax> _constructorInitializers = [];
	private readonly HashSet<string> _exportedSymbols = [];
	private readonly NativeAbiAggregateLowering _nativeAggregates = new(codegen, lowerFfiType);

	/// <summary>
	/// Source extern declarations keyed by the Cvolo call-site name used by <see cref="CallEmitter"/>.
	/// </summary>
	public IReadOnlyDictionary<string, ExternDeclarationSyntax> ExternDeclarations => _externDeclarations;
	/// <summary>
	/// Source extern-block declarations keyed by their resolved Cvolo function name.
	/// </summary>
	public IReadOnlyDictionary<string, ExternBlockFunctionSyntax> ExternBlockFunctions => _externBlockFunctions;
	/// <summary>
	/// Constructor declarations that carry constructor-initializer syntax and must be consulted when
	/// the corresponding function body is emitted.
	/// </summary>
	public IReadOnlyDictionary<string, ConstructorDeclarationSyntax> ConstructorInitializers => _constructorInitializers;

	private BindingContext BindingContext => codegen.BindingContext ?? throw new InvalidOperationException("Declaration emission requires an active binding context.");

	/// <summary>
	/// Declares the small runtime support surface that generated code calls directly and registers
	/// the matching semantic parameter/return types used by call emission.
	/// </summary>
	public void DeclareRuntimeSupport()
	{
		var mallocType = LLVMTypeRef.CreateFunction(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), [LLVMTypeRef.Int64]);
		codegen.FunctionTypes["malloc"] = mallocType;
		codegen.Globals["malloc"] = codegen.Module.AddFunction("malloc", mallocType);

		var freeType = LLVMTypeRef.CreateFunction(LLVMTypeRef.Void, [LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0)]);
		codegen.FunctionTypes["free"] = freeType;
		codegen.Globals["free"] = codegen.Module.AddFunction("free", freeType);

		var putsType = LLVMTypeRef.CreateFunction(LLVMTypeRef.Int32, [LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0)]);
		codegen.FunctionTypes["puts"] = putsType;
		codegen.Globals["puts"] = codegen.Module.AddFunction("puts", putsType);

		var exitType = LLVMTypeRef.CreateFunction(LLVMTypeRef.Void, [LLVMTypeRef.Int32]);
		codegen.FunctionTypes["exit"] = exitType;
		codegen.Globals["exit"] = codegen.Module.AddFunction("exit", exitType);

		codegen.FunctionReturnTypes["malloc"] = TypeSymbol.String;
		codegen.FunctionReturnTypes["free"] = TypeSymbol.Void;
		codegen.FunctionReturnTypes["puts"] = TypeSymbol.Int;
		codegen.FunctionReturnTypes["exit"] = TypeSymbol.Void;
		codegen.FunctionReturnTypes["memset"] = TypeSymbol.String;

		codegen.FunctionParameterTypes["malloc"] = [TypeSymbol.ULong];
		codegen.FunctionParameterTypes["free"] = [TypeSymbol.String];
		codegen.FunctionParameterTypes["puts"] = [TypeSymbol.String];
		codegen.FunctionParameterTypes["exit"] = [TypeSymbol.Int];
		codegen.FunctionParameterTypes["memset"] = [TypeSymbol.String, TypeSymbol.Int, TypeSymbol.ULong];

		var memsetType = LLVMTypeRef.CreateFunction(
			LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0),
			[LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), LLVMTypeRef.Int32, LLVMTypeRef.Int64]);
		codegen.FunctionTypes["memset"] = memsetType;
		codegen.Globals["memset"] = codegen.Module.AddFunction("memset", memsetType);
	}

	/// <summary>
	/// Creates opaque named struct/union shells first and then assigns their bodies, preserving the
	/// existing recursive aggregate-lowering order and NPO union representation.
	/// </summary>
	public void DeclareAggregateTypes()
	{
		foreach (var structType in BindingContext.StructTypes.Values)
		{
			if (BindingContext.CompileTimeOnlyBuiltinTypes.Contains(structType.Name) || BindingContext.GenericStructTemplates.ContainsKey(structType.Name))
				continue;
			if (!codegen.LlvmStructTypes.ContainsKey(structType.Identity))
			{
				codegen.LlvmStructTypes[structType.Identity] = codegen.LLVMContext.CreateNamedStruct(structType.Name);
			}
		}

		foreach (var unionType in BindingContext.UnionTypes.Values)
		{
			if (BindingContext.CompileTimeOnlyBuiltinTypes.Contains(unionType.Name) || BindingContext.GenericUnionTemplates.ContainsKey(unionType.Name))
				continue;
			if (!codegen.LlvmStructTypes.ContainsKey(unionType.Identity))
			{
				codegen.LlvmStructTypes[unionType.Identity] = codegen.LLVMContext.CreateNamedStruct(unionType.Name);
			}
		}

		foreach (var structType in BindingContext.StructTypes.Values)
		{
			if (BindingContext.CompileTimeOnlyBuiltinTypes.Contains(structType.Name) || BindingContext.GenericStructTemplates.ContainsKey(structType.Name))
				continue;
			var llvmStruct = codegen.LlvmStructTypes[structType.Identity];
			// The LLVM body uses authoritative physical order; every field GEP resolves its
			// index through the same plan, so semantic access stays source-order independent.
			var fieldTypes = codegen.AggregateLayout.GetPhysicalFields(structType)
				.Select(f => codegen.Types.Lower(f.Type)).ToArray();
			llvmStruct.StructSetBody(fieldTypes, false);
		}

		foreach (var unionType in BindingContext.UnionTypes.Values)
		{
			if (BindingContext.CompileTimeOnlyBuiltinTypes.Contains(unionType.Name) || BindingContext.GenericUnionTemplates.ContainsKey(unionType.Name))
				continue;
			var plan = BindingContext.LayoutService.GetUnionPlan(unionType);
			if (plan.Representation == UnionRepresentation.NullPointer)
				continue;

			var llvmUnion = codegen.LlvmStructTypes[unionType.Identity];
			if (plan.Representation == UnionRepresentation.Raw)
			{
				// Raw storage must preserve the alignment chosen by the semantic plan.
				// An actual variant is a better alignment carrier than guessing an integer
				// from the byte alignment (which can differ on 32-bit targets).
				var payload = LLVMTypeRef.CreateArray(LLVMTypeRef.Int8, checked((uint)plan.Size));
				if (plan.AlignmentCarrier is { } rawCarrier)
				{
					var carrier = LLVMTypeRef.CreateArray(codegen.Types.Lower(rawCarrier), 0);
					llvmUnion.StructSetBody([payload, carrier], false);
				}
				else
				{
					llvmUnion.StructSetBody([payload], false);
				}
				continue;
			}

			var taggedPayload = LLVMTypeRef.CreateArray(LLVMTypeRef.Int8, checked((uint)plan.PayloadExtent));
			if (plan.AlignmentCarrier is { } taggedCarrier)
			{
				// The zero-length final field imposes the required alignment without
				// rounding the payload before the discriminator.
				var carrier = LLVMTypeRef.CreateArray(codegen.Types.Lower(taggedCarrier), 0);
				llvmUnion.StructSetBody([taggedPayload, LLVMTypeRef.Int8, carrier], false);
			}
			else
			{
				llvmUnion.StructSetBody([taggedPayload, LLVMTypeRef.Int8], false);
			}
		}

		VerifyAggregateLayouts();
	}

	/// <summary>
	/// Checks the backend's actual ABI layout after all aggregate bodies are complete.
	/// The semantic plans remain authoritative; disagreement is a compiler error, not
	/// a reason to silently change storage or omit alias metadata.
	/// </summary>
	private unsafe void VerifyAggregateLayouts()
	{
		var targetData = LLVMTargetDataRef.FromStringRepresentation(codegen.Module.DataLayout);
		try
		{
			foreach (var structType in BindingContext.StructTypes.Values)
			{
				if (BindingContext.CompileTimeOnlyBuiltinTypes.Contains(structType.Name) || BindingContext.GenericStructTemplates.ContainsKey(structType.Name))
					continue;

				var plan = BindingContext.LayoutService.GetStructPlan(structType);
				var llvmType = codegen.LlvmStructTypes[structType.Identity];
				VerifySizeAndAlignment(targetData, structType.Name, llvmType, plan.Size, plan.Alignment);

				foreach (var field in plan.Fields)
				{
					var offset = targetData.OffsetOfElement(llvmType, checked((uint)field.PhysicalIndex));
					if (offset != checked((ulong)field.Offset))
					{
						throw new InvalidOperationException($"LLVM layout disagrees with '{structType.Name}.{field.Name}': expected offset {field.Offset}, actual {offset}.");
					}
				}
			}

			foreach (var unionType in BindingContext.UnionTypes.Values)
			{
				if (BindingContext.CompileTimeOnlyBuiltinTypes.Contains(unionType.Name) || BindingContext.GenericUnionTemplates.ContainsKey(unionType.Name))
					continue;

				var plan = BindingContext.LayoutService.GetUnionPlan(unionType);
				var llvmType = codegen.Types.Lower(unionType);
				VerifySizeAndAlignment(targetData, unionType.Name, llvmType, plan.Size, plan.Alignment);
				if (plan.TagOffset is { } tagOffset && targetData.OffsetOfElement(llvmType, 1) != checked((ulong)tagOffset))
				{
					throw new InvalidOperationException($"LLVM layout disagrees with discriminator offset of '{unionType.Name}': expected {tagOffset}.");
				}
			}
		}
		finally
		{
			LLVMSharp.Interop.LLVM.DisposeTargetData(targetData);
		}
	}

	/// <summary>
	/// Rejects opaque or mismatched backend storage before code generation can use it.
	/// </summary>
	private static void VerifySizeAndAlignment(LLVMTargetDataRef targetData, string name, LLVMTypeRef llvmType, long size, long alignment)
	{
		if (!llvmType.IsSized)
			throw new InvalidOperationException($"LLVM type '{name}' has no complete storage representation.");

		var actualSize = targetData.ABISizeOfType(llvmType);
		var actualAlignment = targetData.ABIAlignmentOfType(llvmType);
		if (actualSize != checked((ulong)size) || actualAlignment != checked((uint)alignment))
		{
			throw new InvalidOperationException($"LLVM layout disagrees with '{name}': expected size/alignment {size}/{alignment}, actual {actualSize}/{actualAlignment}.");
		}
	}

	/// <summary>
	/// Declares externs, ordinary functions, exposed functions, extension methods, and constructors
	/// from source units plus declaration-only external package units.
	/// </summary>
	public void DeclareSourceSignatures(IReadOnlyList<CompilationUnitSyntax> units)
	{
		var declarationUnits = units.Concat(BindingContext.ExternalPackageUnits.Where(unit => !units.Contains(unit)));
		foreach (var unit in declarationUnits)
		{
			var ns = unit.NamespaceDeclaration?.Name;
			BindingContext.CurrentUnit = unit;
			BindingContext.CurrentNamespace = ns;
			var isExternalPackageUnit = BindingContext.ExternalPackageUnits.Contains(unit);
			var isSdkUnit = BindingContext.FileContexts.TryGetValue(unit, out var unitContext)
				&& unitContext.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
			var members = ns != null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				switch (member)
				{
					case ExternDeclarationSyntax ext:
						_externDeclarations[ext.Name] = ext;
						DeclareExternFunction(ext);
						break;
					case ExternBlockSyntax extBlock:
						foreach (var fn in extBlock.Functions)
						{
							var sourceName = BindingContext.GetMangledName(fn.Name, ns);
							if (BindingContext.Globals.Lookup(sourceName) is not FunctionSymbol funcSym)
							{
								continue;
							}

							_externBlockFunctions[sourceName] = fn;
							DeclareExternBlockFunction(fn, funcSym);
						}

						break;
					case FunctionDeclarationSyntax func when func.GenericParameters.Count == 0 && !func.Name.Contains('<'):
						var ifaceTemplateName = BindingContext.GetMangledName(func.Name, ns);
						if (BindingContext.InterfaceFunctionTemplates.ContainsKey(ifaceTemplateName)
							|| BindingContext.ProtocolFunctionTemplates.ContainsKey(ifaceTemplateName)
							|| (!func.HasBody && !isExternalPackageUnit)
							|| func.Attributes.Any(a => a.Name is "Intrinsic" or "System.Intrinsic" or "IntrinsicAttribute"))
						{
							continue;
						}

						var mangledName = func.Name is "main" or "Main"
							? "main"
							: BindingContext.GetMangledName(func.Name, ns);
						var paramTypes = func.Parameters.Select(p => BindingContext.ResolveType(p.Type)!).ToList();
						DeclareFunction(func, BindingContext.GetOverloadedMangledName(mangledName, paramTypes), isExternalPackageUnit, isSdkUnit);
						break;
					case ExposeExternBlockSyntax exportBlock:
						DeclareExportBlock(exportBlock, ns);
						break;
					case ExtensionDeclarationSyntax extDecl:
						DeclareExtension(extDecl, ns, isExternalPackageUnit, isSdkUnit);
						break;
				}
			}
		}
	}

	/// <summary>
	/// Declares monomorphized generic functions, extension methods, and constructors after ordinary
	/// source signatures have been registered.
	/// </summary>
	public void DeclareGenericSpecializations(IReadOnlyList<CompilationUnitSyntax> units)
	{
		foreach (var instDecl in BindingContext.MonomorphizedFunctionDecls)
		{
			// Pending and failed bodies are skipped. Explicit specializations and protocol
			// defaults still use their existing validation path.
			var symbol = BindingContext.GetGeneratedFunctionSymbol(instDecl);
			var state = BindingContext.GetMonomorphizationState(symbol);
			if (state is not (MonomorphizationState.Absent or MonomorphizationState.Ready))
				continue;

			var originalUnit = symbol.DeclaringUnit
				?? throw new InvalidOperationException($"Specialization '{instDecl.Name}' has no declaring unit.");
			BindingContext.CurrentUnit = originalUnit;
			BindingContext.CurrentNamespace = originalUnit?.NamespaceDeclaration?.Name;
			var isExternalUnit = originalUnit is not null && BindingContext.ExternalPackageUnits.Contains(originalUnit);
			var isSdkUnit = originalUnit is not null
				&& BindingContext.FileContexts.TryGetValue(originalUnit, out var originalContext)
				&& originalContext.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
			DeclareFunction(instDecl, instDecl.Name, isExternalUnit, isSdkUnit);
		}

		foreach (var decl in BindingContext.MonomorphizedExtensionDecls)
		{
			var emitName = BindingContext.MonomorphizedExtensionNames[decl];
			var originalUnit = BindingContext.SymbolUnits.TryGetValue(emitName, out var declarationUnit) ? declarationUnit : null;
			var isExternalUnit = originalUnit is not null && BindingContext.ExternalPackageUnits.Contains(originalUnit);
			var isSdkUnit = originalUnit is not null
				&& BindingContext.FileContexts.TryGetValue(originalUnit, out var originalContext)
				&& originalContext.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk;
			if (decl is FunctionDeclarationSyntax function)
			{
				DeclareFunction(function, emitName, isExternalUnit, isSdkUnit);
			}
			else if (decl is ConstructorDeclarationSyntax constructor)
			{
				DeclareFunction(constructor.ToFunctionDeclaration(), emitName, isExternalUnit, isSdkUnit);
				if (constructor.HasConstructorInitializer)
				{
					_constructorInitializers[emitName] = constructor;
				}
			}
		}
	}

	/// <summary>
	/// Maps a resolved constructor overload back to the matching source declaration by comparing
	/// explicit parameter types and ignoring an implicit pointer receiver when present.
	/// </summary>
	public ConstructorDeclarationSyntax? FindConstructorDeclaration(IReadOnlyList<ConstructorDeclarationSyntax> constructors, FunctionSymbol candidate)
	{
		var candidateParameters = candidate.Parameters[0].Type is PointerTypeSymbol
			? [.. candidate.Parameters.Skip(1).Select(p => p.Type.Name)]
			: candidate.Parameters.Select(p => p.Type.Name).ToList();

		foreach (var constructor in constructors)
		{
			if (constructor.Parameters.Count != candidateParameters.Count)
			{
				continue;
			}

			var matches = true;
			for (var i = 0; i < candidateParameters.Count; i++)
			{
				var resolved = BindingContext.ResolveType(constructor.Parameters[i].Type)?.Name;
				if ((resolved ?? constructor.Parameters[i].Type) != candidateParameters[i])
				{
					matches = false;
					break;
				}
			}

			if (matches)
			{
				return constructor;
			}
		}

		return null;
	}

	/// <summary>
	/// Declares one legacy extern signature and records its semantic parameter and return types for
	/// subsequent call lowering.
	/// </summary>
	private void DeclareExternFunction(ExternDeclarationSyntax declaration)
	{
		if (codegen.Globals.ContainsKey(declaration.Name))
		{
			if (!codegen.FunctionParameterTypes.ContainsKey(declaration.Name))
			{
				codegen.FunctionParameterTypes[declaration.Name] = [.. declaration.Parameters.Select(parameter => BindingContext.ResolveType(parameter.Type)!)];
			}

			if (!codegen.FunctionReturnTypes.ContainsKey(declaration.Name))
			{
				codegen.FunctionReturnTypes[declaration.Name] = BindingContext.ResolveType(declaration.ReturnType)!;
			}

			return;
		}

		var returnTypeSymbol = BindingContext.ResolveType(declaration.ReturnType)!;
		codegen.FunctionReturnTypes[declaration.Name] = returnTypeSymbol;

		var parameterSymbols = declaration.Parameters
			.Select(parameter => BindingContext.ResolveType(parameter.Type)!)
			.ToList();
		codegen.FunctionParameterTypes[declaration.Name] = parameterSymbols;
		var nativePlan = _nativeAggregates.Build(returnTypeSymbol, parameterSymbols, isVariadic: declaration.IsVariadic);
		codegen.NativeAbiFunctionPlans[declaration.Name] = nativePlan;

		var functionType = declaration.IsVariadic
			? LLVMTypeRef.CreateFunction(nativePlan.FunctionReturnType, nativePlan.FunctionParameterTypes.ToArray(), IsVarArg: true)
			: LLVMTypeRef.CreateFunction(nativePlan.FunctionReturnType, nativePlan.FunctionParameterTypes.ToArray());
		var function = codegen.Module.AddFunction(declaration.Name, functionType);
		_nativeAggregates.ApplyFunctionAggregateAttributes(function, nativePlan);
		NativeAbiAttributeEmitter.ApplyBoolFunctionAttributes(
			codegen.LLVMContext,
			function,
			codegen.Module.Target,
			returnTypeSymbol,
			parameterSymbols,
			nativePlan.HasSRet ? 1 : 0);
		codegen.Globals[declaration.Name] = function;
		codegen.FunctionTypes[declaration.Name] = functionType;
	}

	/// <summary>
	/// Declares one extern-block function under its native import name while retaining the resolved
	/// Cvolo symbol name as the module registry key used by call-site lookup.
	/// </summary>
	private void DeclareExternBlockFunction(ExternBlockFunctionSyntax declaration, FunctionSymbol symbol)
	{
		if (codegen.Globals.ContainsKey(symbol.Name))
			return;

		var returnTypeSymbol = BindingContext.ResolveType(declaration.ReturnType)!;
		codegen.FunctionReturnTypes[symbol.Name] = returnTypeSymbol;

		var parameterSymbols = declaration.Parameters
			.Select(parameter => BindingContext.ResolveType(parameter.Type)!)
			.ToList();
		codegen.FunctionParameterTypes[symbol.Name] = parameterSymbols;
		var nativePlan = _nativeAggregates.Build(returnTypeSymbol, parameterSymbols, symbol.CallingConvention, declaration.IsVariadic);
		codegen.NativeAbiFunctionPlans[symbol.Name] = nativePlan;

		var functionType = declaration.IsVariadic
			? LLVMTypeRef.CreateFunction(nativePlan.FunctionReturnType, nativePlan.FunctionParameterTypes.ToArray(), IsVarArg: true)
			: LLVMTypeRef.CreateFunction(nativePlan.FunctionReturnType, nativePlan.FunctionParameterTypes.ToArray());
		var nativeName = symbol.ImportName ?? declaration.Name;
		var function = codegen.Module.AddFunction(nativeName, functionType);
		function.FunctionCallConv = CallingConventionResolver.Resolve(symbol.CallingConvention, codegen.Module.Target);
		_nativeAggregates.ApplyFunctionAggregateAttributes(function, nativePlan);
		NativeAbiAttributeEmitter.ApplyBoolFunctionAttributes(
			codegen.LLVMContext,
			function,
			codegen.Module.Target,
			returnTypeSymbol,
			parameterSymbols,
			nativePlan.HasSRet ? 1 : 0);
		codegen.Globals[symbol.Name] = function;
		codegen.FunctionTypes[symbol.Name] = functionType;
	}

	/// <summary>
	/// Declares one Cvolo function signature, attaches existing linkage/attribute policy, and records
	/// semantic signature metadata required by later function and call emission.
	/// </summary>
	private void DeclareFunction(FunctionDeclarationSyntax declaration, string emitName, bool isExternalDeclaration = false, bool forceExternalDefinition = false)
	{
		if (codegen.Globals.ContainsKey(emitName))
			return;

		var returnTypeSymbol = BindingContext.ResolveType(declaration.ReturnType)!;
		var declaredSymbol = emitName == "main" ? null : BindingContext.Globals.Lookup(emitName);
		var isExported = declaredSymbol is FunctionSymbol { IsExported: true };
		var isNativeAbi = declaredSymbol is FunctionSymbol { IsNativeAbi: true };
		var isNativeBoundary = isExported || isNativeAbi;
		codegen.FunctionReturnTypes[emitName] = returnTypeSymbol;

		List<TypeSymbol> parameterSymbols;
		List<LLVMTypeRef> parameterTypes = [];
		NativeAbiFunctionPlan? nativePlan = null;
		LLVMTypeRef returnType;
		if (isNativeBoundary && declaredSymbol is FunctionSymbol nativeBoundarySymbol)
		{
			parameterSymbols = nativeBoundarySymbol.Parameters.Select(parameter => parameter.Type).ToList();
			nativePlan = _nativeAggregates.Build(returnTypeSymbol, parameterSymbols, nativeBoundarySymbol.CallingConvention, nativeBoundarySymbol.IsVariadic);
			codegen.NativeAbiFunctionPlans[emitName] = nativePlan;
			returnType = nativePlan.FunctionReturnType;
			parameterTypes.AddRange(nativePlan.FunctionParameterTypes);
		}
		else if (BindingContext.Globals.Lookup(emitName) is FunctionSymbol functionSymbol)
		{
			parameterSymbols = functionSymbol.Parameters.Select(parameter => parameter.Type).ToList();
			parameterTypes.AddRange(parameterSymbols.Select(codegen.Types.Lower));
			returnType = codegen.Types.Lower(returnTypeSymbol);
		}
		else
		{
			parameterSymbols = [.. declaration.Parameters.Select(parameter => BindingContext.ResolveType(parameter.Type)!)];
			parameterTypes.AddRange(parameterSymbols.Select(codegen.Types.Lower));
			returnType = codegen.Types.Lower(returnTypeSymbol);
		}

		codegen.FunctionParameterTypes[emitName] = parameterSymbols;
		var functionType = nativePlan is null
			? InternalAbiLowering.Build(codegen, returnTypeSymbol, parameterSymbols)
			: LLVMTypeRef.CreateFunction(returnType, [.. parameterTypes]);
		var llvmFunction = codegen.Module.AddFunction(emitName, functionType);

		if (emitName != "main" && (isExternalDeclaration || !declaration.HasBody))
		{
			llvmFunction.Linkage = LLVMLinkage.LLVMExternalLinkage;
		}
		else if (emitName != "main" && forceExternalDefinition)
		{
			llvmFunction.Linkage = LLVMLinkage.LLVMExternalLinkage;
		}
		else if (emitName != "main" && definedGlobalNames is not null && declaration.Visibility == Visibility.Public)
		{
			llvmFunction.Linkage = LLVMLinkage.LLVMExternalLinkage;
		}
		else if (emitName != "main" && declaredSymbol is FunctionSymbol { IsNeverInline: true })
		{
			llvmFunction.Linkage = LLVMLinkage.LLVMExternalLinkage;
		}
		else if (emitName != "main")
		{
			llvmFunction.Linkage = LLVMLinkage.LLVMInternalLinkage;
		}

		if (declaredSymbol is FunctionSymbol symbol)
		{
			// Native-ABI functions are defined C-side functions: their signature and calls follow
			// the declared Cvolo calling convention on the concrete target.
			if (symbol.IsNativeAbi)
			{
				llvmFunction.FunctionCallConv = CallingConventionResolver.Resolve(symbol.CallingConvention, codegen.Module.Target);
			}

			if (isNativeBoundary)
			{
				if (nativePlan is not null)
					_nativeAggregates.ApplyFunctionAggregateAttributes(llvmFunction, nativePlan);
				NativeAbiAttributeEmitter.ApplyBoolFunctionAttributes(
					codegen.LLVMContext,
					llvmFunction,
					codegen.Module.Target,
					returnTypeSymbol,
					parameterSymbols,
					nativePlan?.HasSRet == true ? 1 : 0);
			}

			for (var i = 0; i < symbol.Parameters.Count; i++)
			{
				// An explicit unsafe assertion and a verified definition proof remain separate
				// facts. LLVM consumes the real enum attribute, not a string with the same name.
				var evidence = symbol.GetNoAliasEvidence(symbol.Parameters[i]);
				if (evidence != NoAliasEvidence.None)
				{
					var index = (LLVMAttributeIndex)(i + 1 + (nativePlan?.HasSRet == true ? 1 : 0));
					NativeAbiAttributeEmitter.AddEnumFunctionAttribute(codegen.LLVMContext, llvmFunction, index, "noalias");
				}
			}

			if (symbol.IsInline)
			{
				AddStringAttribute(llvmFunction, (LLVMAttributeIndex)(-1), "alwaysinline");
			}
			else if (symbol.IsNeverInline)
			{
				AddStringAttribute(llvmFunction, (LLVMAttributeIndex)(-1), "noinline");
			}

			if (symbol.IsExported)
			{
				AddStringAttribute(llvmFunction, (LLVMAttributeIndex)(-1), "sspstrong");
			}
		}

		codegen.Globals[emitName] = llvmFunction;
		codegen.FunctionTypes[emitName] = functionType;
	}

	/// <summary>
	/// Declares functions inside one expose-extern block and creates each exported host-visible alias
	/// exactly once when the bound function symbol is marked for export.
	/// </summary>
	private void DeclareExportBlock(ExposeExternBlockSyntax exportBlock, string? currentNamespace)
	{
		foreach (var exportFunction in exportBlock.Functions)
		{
			var templateName = BindingContext.GetMangledName(exportFunction.Name, currentNamespace);
			if (BindingContext.InterfaceFunctionTemplates.ContainsKey(templateName)
				|| BindingContext.ProtocolFunctionTemplates.ContainsKey(templateName)
				|| !exportFunction.HasBody
				|| exportFunction.Attributes.Any(a => a.Name is "Intrinsic" or "System.Intrinsic" or "IntrinsicAttribute"))
			{
				continue;
			}

			var mangledName = exportFunction.Name is "main" or "Main"
				? "main"
				: BindingContext.GetMangledName(exportFunction.Name, currentNamespace);
			var parameterTypes = exportFunction.Parameters.Select(p => BindingContext.ResolveType(p.Type)!).ToList();
			var overloadedName = BindingContext.GetOverloadedMangledName(mangledName, parameterTypes);
			DeclareFunction(exportFunction, overloadedName);

			if (BindingContext.Globals.Lookup(overloadedName) is FunctionSymbol symbol
				&& symbol.IsExported
				&& _exportedSymbols.Add(symbol.ExposeName ?? exportFunction.Name)
				&& codegen.Globals.TryGetValue(overloadedName, out var target)
				&& codegen.FunctionTypes.TryGetValue(overloadedName, out var functionType))
			{
				CreateExportAlias(symbol.ExposeName ?? exportFunction.Name, target, functionType);
			}
		}
	}

	/// <summary>
	/// Declares concrete extension methods, destructors, and constructors while skipping protocol
	/// default implementations that are materialized only after substitution onto conforming types.
	/// </summary>
	private void DeclareExtension(ExtensionDeclarationSyntax extension, string? currentNamespace, bool isExternalDeclaration, bool forceExternalDefinition)
	{
		if (BindingContext.ResolveType(extension.ExtendedTypeName) is ProtocolTypeSymbol)
			return;

		foreach (var method in extension.Methods
			.Concat(extension.Destructors.Select(static d => d.ToFunctionDeclaration()))
			.Concat(extension.Operators.Select(static o => o.ToFunctionDeclaration()))
			.Where(m => m.GenericParameters.Count == 0 || m.GenericParameters.All(p => BindingContext.ResolveType(p) is not null)))
		{
			var baseName = BindingContext.GetMangledName($"{extension.ExtendedTypeName}.{method.Name}", currentNamespace);
			// Instance and associated overload sets are disjoint but may share a source name, so the
			// candidate table is selected by the declared callable form. Consulting both tables would
			// declare this signature's prototype under a candidate of the other form.
			var candidatesByForm = method.IsAssociated
				? BindingContext.AssociatedFunctions
				: BindingContext.OverloadedFunctions;

			if (candidatesByForm.TryGetValue(baseName, out var candidates))
			{
				foreach (var candidate in candidates)
				{
					if (method.IsAssociated != (candidate.CallableKind == CallableKind.Associated))
						continue;

					DeclareFunction(method, candidate.Name, isExternalDeclaration, forceExternalDefinition);
				}
			}
		}

		foreach (var constructor in extension.Constructors)
		{
			var baseName = BindingContext.GetMangledName(extension.ExtendedTypeName, currentNamespace);
			if (!BindingContext.OverloadedFunctions.TryGetValue(baseName, out var candidates))
			{
				continue;
			}

			foreach (var candidate in candidates)
			{
				var matchingDeclaration = FindConstructorDeclaration(extension.Constructors, candidate) ?? constructor;
				DeclareFunction(matchingDeclaration.ToFunctionDeclaration(), candidate.Name, isExternalDeclaration, forceExternalDefinition);
				if (matchingDeclaration.HasConstructorInitializer)
					_constructorInitializers[candidate.Name] = matchingDeclaration;
			}
		}
	}

	/// <summary>
	/// Attaches one LLVM string/enum-compatible attribute at the requested function or parameter
	/// index using the same string-attribute representation as the previous inline implementation.
	/// </summary>
	private void AddStringAttribute(LLVMValueRef llvmFunction, LLVMAttributeIndex index, string name)
	{
		var nameBytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
		var emptyBytes = System.Text.Encoding.UTF8.GetBytes("\0");
		unsafe
		{
			fixed (byte* namePtr = nameBytes)
			fixed (byte* valuePtr = emptyBytes)
			{
				var attribute = LLVMSharp.Interop.LLVM.CreateStringAttribute(
					codegen.LLVMContext,
					(sbyte*)namePtr,
					(uint)name.Length,
					(sbyte*)valuePtr,
					0);
				llvmFunction.AddAttributeAtIndex(index, attribute);
			}
		}
	}

	/// <summary>
	/// Creates the host-visible alias for an exposed function while preserving the platform-specific
	/// DLL export/protected-visibility behavior.
	/// </summary>
	private void CreateExportAlias(string exportName, LLVMValueRef target, LLVMTypeRef functionType)
	{
		var alias = codegen.Module.AddAlias2(functionType, 0, target, exportName);
		if (OperatingSystem.IsWindows())
		{
			alias.DLLStorageClass = LLVMDLLStorageClass.LLVMDLLExportStorageClass;
		}
		else
		{
			alias.Visibility = LLVMVisibility.LLVMProtectedVisibility;
		}
	}
}
