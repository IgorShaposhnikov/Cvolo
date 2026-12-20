using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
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
	private readonly Dictionary<string, ConstructorDeclarationSyntax> _constructorInitializers = [];
	private readonly HashSet<string> _exportedSymbols = [];
	private readonly NativeAbiAggregateLowering _nativeAggregates = new(codegen, lowerFfiType);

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
	public void DeclareRuntimeSupport(IReadOnlyDictionary<string, AbiSignaturePlan>? verifiedRuntime = null)
	{
		if (verifiedRuntime is not null)
		{
			foreach (var (name, abi) in verifiedRuntime.OrderBy(pair => pair.Key, StringComparer.Ordinal))
			{
				DeclareRuntimeFunction(name, abi.Return.SemanticType, abi.Parameters.Select(parameter => parameter.SemanticType).ToArray(), abi);
			}

			return;
		}

		DeclareRuntimeFunction("malloc", TypeSymbol.String, [TypeSymbol.ULong]);
		DeclareRuntimeFunction("free", TypeSymbol.Void, [TypeSymbol.String]);
		DeclareRuntimeFunction("puts", TypeSymbol.Int, [TypeSymbol.String]);
		DeclareRuntimeFunction("exit", TypeSymbol.Void, [TypeSymbol.Int]);
		DeclareRuntimeFunction("memset", TypeSymbol.String, [TypeSymbol.String, TypeSymbol.Int, TypeSymbol.ULong]);
	}

	/// <summary>
	/// Registers the existing runtime signatures through the same native ABI producer
	/// as source extern declarations. The runtime surface itself is unchanged.
	/// </summary>
	private void DeclareRuntimeFunction(string name, TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignaturePlan? receipt = null)
	{
		var plan = receipt is null ? _nativeAggregates.Build(returnType, parameters) : _nativeAggregates.Build(receipt);
		var functionType = plan.CreateFunctionType();
		var function = codegen.Module.AddFunction(name, functionType);
		_nativeAggregates.ApplyFunctionAggregateAttributes(function, plan);

		codegen.NativeAbiFunctionPlans[name] = plan;
		codegen.FunctionTypes[name] = functionType;
		codegen.Globals[name] = function;
		codegen.FunctionReturnTypes[name] = returnType;
		codegen.FunctionParameterTypes[name] = parameters.ToList();
	}

	/// <summary>
	/// Creates opaque named struct/union shells first and then assigns their bodies, preserving the
	/// existing recursive aggregate-lowering order and NPO union representation.
	/// </summary>
	public void DeclareAggregateTypes(PreparedPhysicalContracts? verifiedPhysical = null)
	{
		var structures = verifiedPhysical?.Structures.AsEnumerable() ?? BindingContext.StructTypes.Values.Where(type => !BindingContext.CompileTimeOnlyBuiltinTypes.Contains(type.Name)
			&& !BindingContext.GenericStructTemplates.ContainsKey(type.Name));
		var unions = verifiedPhysical?.Unions.AsEnumerable() ?? BindingContext.UnionTypes.Values.Where(type => !BindingContext.CompileTimeOnlyBuiltinTypes.Contains(type.Name)
			&& !BindingContext.GenericUnionTemplates.ContainsKey(type.Name));
		var structSchedule = structures.ToArray();
		var unionSchedule = unions.ToArray();
		foreach (var structType in structSchedule)
		{
			if (!codegen.LlvmStructTypes.ContainsKey(structType.Identity))
			{
				codegen.LlvmStructTypes[structType.Identity] = codegen.LLVMContext.CreateNamedStruct(structType.Name);
			}
		}

		foreach (var unionType in unionSchedule)
		{
			if (!codegen.LlvmStructTypes.ContainsKey(unionType.Identity))
			{
				codegen.LlvmStructTypes[unionType.Identity] = codegen.LLVMContext.CreateNamedStruct(unionType.Name);
			}
		}

		foreach (var structType in structSchedule)
		{
			var llvmStruct = codegen.LlvmStructTypes[structType.Identity];
			// The LLVM body uses authoritative physical order; every field GEP resolves its
			// index through the same plan, so semantic access stays source-order independent.
			// The compiler-owned formatter carrier participates in the same path through its
			// sequential storage fields rather than an independent literal representation.
			var fieldTypes = codegen.AggregateLayout.GetPhysicalFields(structType)
				.Select(f => codegen.Types.Lower(f.Type)).ToArray();
			llvmStruct.StructSetBody(fieldTypes, false);
		}

		foreach (var unionType in unionSchedule)
		{
			var plan = codegen.AggregateLayout.RequireUnionPlan(unionType);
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

		VerifyAggregateLayouts(structSchedule, unionSchedule);
	}

	/// <summary>
	/// Checks the backend's actual ABI layout after all aggregate bodies are complete.
	/// The semantic plans remain authoritative; disagreement is a compiler error, not
	/// a reason to silently change storage or omit alias metadata.
	/// </summary>
	private unsafe void VerifyAggregateLayouts(IReadOnlyList<StructTypeSymbol> structures, IReadOnlyList<UnionTypeSymbol> unions)
	{
		var targetData = LLVMTargetDataRef.FromStringRepresentation(codegen.Module.DataLayout);
		try
		{
			foreach (var structType in structures)
			{

				var plan = codegen.AggregateLayout.RequireStructPlan(structType);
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

			foreach (var unionType in unions)
			{
				var plan = codegen.AggregateLayout.RequireUnionPlan(unionType);
				var llvmType = codegen.Types.Lower(unionType);
				VerifyUnionRepresentation(targetData, unionType, llvmType, plan);
				VerifySizeAndAlignment(targetData, unionType.Name, llvmType, plan.Size, plan.Alignment);
			}
		}
		finally
		{
			LLVMSharp.Interop.LLVM.DisposeTargetData(targetData);
		}
	}

	/// <summary>
	/// Verifies that a union's lowered LLVM type matches its physical representation, payload
	/// extent, discriminator placement, alignment carrier, and full layout receipt.
	/// </summary>
	private void VerifyUnionRepresentation(LLVMTargetDataRef targetData, UnionTypeSymbol unionType, LLVMTypeRef llvmType, UnionLayoutPlan plan)
	{
		var name = unionType.Name;
		var expectedRepresentation = unionType.IsUnsafe
			? UnionRepresentation.Raw
			: unionType.IsNpoEligible
				? UnionRepresentation.NullPointer
				: UnionRepresentation.Tagged;

		if (plan.Representation != expectedRepresentation)
			throw new InvalidOperationException($"LLVM union '{name}' representation {plan.Representation} disagrees with its declared {expectedRepresentation} storage.");

		if ((plan.AlignmentCarrier is null) != (plan.AlignmentCarrierIndex is null))
			throw new InvalidOperationException($"LLVM union representation of '{name}' disagrees with its alignment-carrier receipt.");

		if (plan.Fields.Any(field => field.Size < 0 || field.Size > plan.PayloadExtent || field.Alignment <= 0))
			throw new InvalidOperationException($"LLVM union representation of '{name}' has field facts outside the payload extent {plan.PayloadExtent}.");

		if (plan.AlignmentCarrierIndex is { } carrierIndex && !plan.Fields.Any(field => field.DeclarationIndex == carrierIndex))
			throw new InvalidOperationException($"LLVM union representation of '{name}' names a carrier outside its field facts.");

		if (plan.Representation == UnionRepresentation.NullPointer)
		{
			if (llvmType.Kind != LLVMTypeKind.LLVMPointerTypeKind)
				throw new InvalidOperationException($"LLVM union '{name}' does not use the selected null-pointer representation.");

			if (plan.TagOffset is not null || plan.AlignmentCarrier is not null || plan.PayloadExtent != plan.Size)
				throw new InvalidOperationException($"LLVM null-pointer union '{name}' carries incompatible payload, tag, or carrier facts.");

			return;
		}

		if (llvmType.Kind != LLVMTypeKind.LLVMStructTypeKind)
			throw new InvalidOperationException($"LLVM union '{name}' does not use the selected {plan.Representation} struct representation.");

		var expectedFieldCount = plan.AlignmentCarrier is null
			? plan.Representation == UnionRepresentation.Raw ? 1u : 2u
			: plan.Representation == UnionRepresentation.Raw ? 2u : 3u;
		if (llvmType.StructElementTypesCount != expectedFieldCount)
			throw new InvalidOperationException($"LLVM union '{name}' has {llvmType.StructElementTypesCount} storage fields, expected {expectedFieldCount} for {plan.Representation}.");

		if (plan.PayloadExtent > plan.Size)
			throw new InvalidOperationException($"LLVM union '{name}' has a payload extent larger than its object size.");

		if (plan.Representation == UnionRepresentation.Tagged)
		{
			if (plan.TagOffset is not { } declaredTagOffset || declaredTagOffset != plan.PayloadExtent
				|| plan.Size < checked(plan.PayloadExtent + 1))
				throw new InvalidOperationException($"LLVM tagged union '{name}' has an invalid discriminator receipt.");
		}
		else if (plan.TagOffset is not null)
		{
			throw new InvalidOperationException($"LLVM raw union '{name}' unexpectedly carries a discriminator offset.");
		}

		var payloadExtent = plan.Representation == UnionRepresentation.Raw ? plan.Size : plan.PayloadExtent;
		VerifyByteArrayField(llvmType.StructGetTypeAtIndex(0), payloadExtent, name, "payload");

		if (plan.Representation == UnionRepresentation.Raw)
		{
			if (plan.AlignmentCarrier is { } rawCarrier)
				VerifyAlignmentCarrierField(llvmType.StructGetTypeAtIndex(1), codegen.Types.Lower(rawCarrier), name);

			return;
		}

		var tagField = llvmType.StructGetTypeAtIndex(1);
		if (tagField.Kind != LLVMTypeKind.LLVMIntegerTypeKind || tagField.IntWidth != 8u)
			throw new InvalidOperationException($"LLVM tagged union '{name}' does not use an i8 discriminator field.");

		var tagOffset = plan.TagOffset ?? throw new InvalidOperationException($"LLVM tagged union '{name}' has no discriminator receipt.");
		var actualTagOffset = targetData.OffsetOfElement(llvmType, 1);
		if (actualTagOffset != checked((ulong)tagOffset))
			throw new InvalidOperationException($"LLVM layout disagrees with discriminator offset of '{name}': expected {tagOffset}, actual {actualTagOffset}.");

		if (plan.AlignmentCarrier is { } taggedCarrier)
			VerifyAlignmentCarrierField(llvmType.StructGetTypeAtIndex(2), codegen.Types.Lower(taggedCarrier), name);
	}

	/// <summary>
	/// Verifies that a union payload field is the exact byte-array extent selected by its plan.
	/// </summary>
	private static void VerifyByteArrayField(LLVMTypeRef fieldType, long expectedLength, string unionName, string role)
	{
		var expected = LLVMTypeRef.CreateArray(LLVMTypeRef.Int8, checked((uint)expectedLength));
		if (fieldType.Handle != expected.Handle)
			throw new InvalidOperationException($"LLVM union '{unionName}' {role} storage does not match its planned byte extent {expectedLength}.");
	}

	/// <summary>
	/// Verifies that a zero-length carrier field lowers from the exact selected carrier type.
	/// </summary>
	private static void VerifyAlignmentCarrierField(LLVMTypeRef fieldType, LLVMTypeRef expectedCarrierType, string unionName)
	{
		var expected = LLVMTypeRef.CreateArray(expectedCarrierType, 0);
		if (fieldType.Handle != expected.Handle)
			throw new InvalidOperationException($"LLVM union '{unionName}' alignment carrier does not match its selected carrier type.");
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
	/// Realizes the managed signature schedule, including native
	/// declarations, aliases and constructor initialization receipts.
	/// The backend no longer selects top-level signature demand.
	/// </summary>
	public void DeclarePreparedSignatures(IReadOnlyList<PreparedFunctionSignature> signatures, VerifiedModuleBoundaries? boundaries = null)
	{
		if (boundaries is not null)
		{
			DeclareVerifiedSignatures(signatures, boundaries);
			return;
		}

		foreach (var signature in signatures)
		{
			BindingContext.CurrentUnit = signature.Unit;
			BindingContext.CurrentNamespace = signature.Unit?.NamespaceDeclaration?.Name;
			switch (signature.Declaration)
			{
				case ExternDeclarationSyntax external:
					DeclareExternFunction(external);
					break;

				case ExternBlockFunctionSyntax external:
					DeclareExternBlockFunction(external, signature.SelectedSymbol
						?? throw new InvalidOperationException("Native signature has no selected symbol."));
					break;

				case FunctionDeclarationSyntax function:
					DeclareFunction(function, signature.EmissionName, signature.IsExternalDeclaration, signature.ForceExternalDefinition, signature.SelectedSymbol);
					break;

				default:
					throw new InvalidOperationException("Unsupported prepared signature form.");
			}

			if (signature.Initializer is { } initializer)
				_constructorInitializers[signature.EmissionName] = initializer;

			if (signature.ExportAlias is { } alias && _exportedSymbols.Add(alias)
				&& codegen.Globals.TryGetValue(signature.EmissionName, out var target)
				&& codegen.FunctionTypes.TryGetValue(signature.EmissionName, out var functionType))
				CreateExportAlias(alias, target, functionType);
		}
	}

	/// <summary>
	/// Realizes only admitted declaration receipts. The strict path
	/// does not enter source lexical scopes, resolve types or query
	/// callable policy and alias analysis during LLVM emission.
	/// </summary>
	private void DeclareVerifiedSignatures(IReadOnlyList<PreparedFunctionSignature> signatures, VerifiedModuleBoundaries boundaries)
	{
		foreach (var signature in signatures)
		{
			if (signature.CallableIdentity is not { } identity)
				throw new InvalidOperationException("Verified declaration has no callable identity.");

			if (boundaries.ExternalDeclarations.TryGetValue(identity, out var external) && ReferenceEquals(external.Declaration, signature))
				DeclareVerifiedExternal(signature.EmissionName, external.NativeName, external.Abi);
			else if (boundaries.ImportedCallables.TryGetValue(identity, out var imported) && ReferenceEquals(imported.Declaration, signature))
				DeclareImported(signature.EmissionName, imported.Abi);
			else if (boundaries.LocalDefinitions.TryGetValue(identity, out var local) && ReferenceEquals(local.Declaration, signature))
				DeclareVerifiedDefinition(local);
			else
				throw new InvalidOperationException("Verified declaration has no exact physical receipt.");
		}

		foreach (var (alias, body) in boundaries.Exports)
		{
			if (!_exportedSymbols.Add(alias) || !codegen.Globals.TryGetValue(body.Name, out var target)
				|| !codegen.FunctionTypes.TryGetValue(body.Name, out var functionType))
				throw new InvalidOperationException("Verified export target was not declared exactly once.");

			CreateExportAlias(alias, target, functionType);
		}
	}

	/// <summary>
	/// Declares a verified body from its ABI and frozen definition-only
	/// attribute evidence, including the package visibility policy.
	/// </summary>
	private void DeclareVerifiedDefinition(VerifiedModuleBoundaries.LocalDefinition receipt)
	{
		var name = receipt.Body.Name;
		var abi = receipt.Body.Abi;
		var native = abi.Kind == AbiSignatureKind.Native ? _nativeAggregates.Build(abi) : null;
		var type = native is null ? InternalAbiLowering.Build(codegen, abi) : native.CreateFunctionType();
		var function = codegen.Module.AddFunction(name, type);
		function.Linkage = receipt.ExternalLinkage ? LLVMLinkage.LLVMExternalLinkage : LLVMLinkage.LLVMInternalLinkage;
		if (native is not null)
		{
			function.FunctionCallConv = CallingConventionResolver.Resolve(abi.CallingConvention, codegen.Module.Target);
			_nativeAggregates.ApplyFunctionAggregateAttributes(function, native);
			codegen.NativeAbiFunctionPlans.Add(name, native);
		}

		foreach (var attribute in receipt.Policy.NoAlias)
		{
			NativeAbiAttributeEmitter.AddEnumFunctionAttribute(codegen.LLVMContext, function, (LLVMAttributeIndex)attribute.Index, "noalias");
		}

		if (receipt.Policy.Inline)
			AddStringAttribute(function, (LLVMAttributeIndex)(-1), "alwaysinline");
		else if (receipt.Policy.NeverInline)
			AddStringAttribute(function, (LLVMAttributeIndex)(-1), "noinline");

		if (receipt.Policy.Exported)
			AddStringAttribute(function, (LLVMAttributeIndex)(-1), "sspstrong");

		codegen.Globals.Add(name, function);
		codegen.FunctionTypes.Add(name, type);
		codegen.FunctionReturnTypes.Add(name, abi.Return.SemanticType);
		codegen.FunctionParameterTypes.Add(name, abi.Parameters.Select(parameter => parameter.SemanticType).ToList());
	}

	/// <summary>
	/// Materializes only the authorized package ABI. The external
	/// definition is supplied by the selected artifact at link time.
	/// </summary>
	private void DeclareImported(string name, AbiSignaturePlan abi)
	{
		var type = InternalAbiLowering.Build(codegen, abi);
		var function = codegen.Module.AddFunction(name, type);
		function.Linkage = LLVMLinkage.LLVMExternalLinkage;
		codegen.Globals.Add(name, function);
		codegen.FunctionTypes.Add(name, type);
		codegen.FunctionReturnTypes.Add(name, abi.Return.SemanticType);
		codegen.FunctionParameterTypes.Add(name, abi.Parameters.Select(parameter => parameter.SemanticType).ToList());
	}

	/// <summary>
	/// Declares one legacy extern signature and records its semantic parameter and return types for
	/// subsequent call lowering.
	/// </summary>
	private void DeclareExternFunction(ExternDeclarationSyntax declaration, AbiSignaturePlan? receipt = null)
	{
		if (receipt is not null)
		{
			DeclareVerifiedExternal(declaration.Name, declaration.Name, receipt);
			return;
		}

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

		var functionType = nativePlan.CreateFunctionType();
		var function = codegen.Module.AddFunction(declaration.Name, functionType);
		_nativeAggregates.ApplyFunctionAggregateAttributes(function, nativePlan);
		codegen.Globals[declaration.Name] = function;
		codegen.FunctionTypes[declaration.Name] = functionType;
	}

	/// <summary>
	/// Declares one extern-block function under its native import name while retaining the resolved
	/// Cvolo symbol name as the module registry key used by call-site lookup.
	/// </summary>
	private void DeclareExternBlockFunction(ExternBlockFunctionSyntax declaration, FunctionSymbol symbol, AbiSignaturePlan? receipt = null)
	{
		if (receipt is not null)
		{
			DeclareVerifiedExternal(symbol.Name, symbol.ImportName ?? declaration.Name, receipt);
			return;
		}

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

		var functionType = nativePlan.CreateFunctionType();
		var nativeName = symbol.ImportName ?? declaration.Name;
		var function = codegen.Module.AddFunction(nativeName, functionType);
		function.FunctionCallConv = CallingConventionResolver.Resolve(nativePlan.SemanticPlan.CallingConvention, codegen.Module.Target);
		_nativeAggregates.ApplyFunctionAggregateAttributes(function, nativePlan);
		codegen.Globals[symbol.Name] = function;
		codegen.FunctionTypes[symbol.Name] = functionType;
	}

	/// <summary>
	/// Registers an already verified native interface without consulting
	/// the mutable source type resolver. Reserved runtime declarations
	/// were checked for compatibility before native emission began.
	/// </summary>
	private void DeclareVerifiedExternal(string name, string nativeName, AbiSignaturePlan abi)
	{
		if (codegen.Globals.ContainsKey(name))
			return;

		var plan = _nativeAggregates.Build(abi);
		var functionType = plan.CreateFunctionType();
		var function = codegen.Module.AddFunction(nativeName, functionType);
		function.FunctionCallConv = CallingConventionResolver.Resolve(abi.CallingConvention, codegen.Module.Target);
		_nativeAggregates.ApplyFunctionAggregateAttributes(function, plan);
		codegen.Globals[name] = function;
		codegen.FunctionTypes[name] = functionType;
		codegen.NativeAbiFunctionPlans[name] = plan;
		codegen.FunctionReturnTypes[name] = abi.Return.SemanticType;
		codegen.FunctionParameterTypes[name] = abi.Parameters.Select(parameter => parameter.SemanticType).ToList();
	}

	/// <summary>
	/// Declares one Cvolo function signature, attaches existing linkage/attribute policy, and records
	/// semantic signature metadata required by later function and call emission.
	/// </summary>
	private void DeclareFunction(FunctionDeclarationSyntax declaration, string emitName, bool isExternalDeclaration = false, bool forceExternalDefinition = false,
		FunctionSymbol? selectedSymbol = null, AbiSignaturePlan? verifiedAbi = null)
	{
		if (codegen.Globals.ContainsKey(emitName))
			return;

		// Generated free functions are registered by declaration identity
		// in the specialization table, not the ordinary global scope.
		var declaredSymbol = selectedSymbol ?? (emitName == "main" ? null : BindingContext.Globals.Lookup(emitName) as FunctionSymbol);
		var returnTypeSymbol = verifiedAbi?.Return.SemanticType ?? selectedSymbol?.ReturnType ?? (declaredSymbol is { IsExported: true } exportedSymbol
			? exportedSymbol.ReturnType
			: BindingContext.ResolveType(declaration.ReturnType)!);
		var isExported = declaredSymbol is FunctionSymbol { IsExported: true };
		var isNativeAbi = declaredSymbol is FunctionSymbol { IsNativeAbi: true };
		var isNativeBoundary = verifiedAbi is null ? isExported || isNativeAbi : verifiedAbi.Kind == AbiSignatureKind.Native;
		codegen.FunctionReturnTypes[emitName] = returnTypeSymbol;

		List<TypeSymbol> parameterSymbols;
		NativeAbiFunctionPlan? nativePlan = null;
		if (verifiedAbi is not null)
		{
			parameterSymbols = verifiedAbi.Parameters.Select(parameter => parameter.SemanticType).ToList();
			if (isNativeBoundary)
			{
				nativePlan = _nativeAggregates.Build(verifiedAbi);
				codegen.NativeAbiFunctionPlans[emitName] = nativePlan;
			}
		}
		else if (isNativeBoundary && declaredSymbol is FunctionSymbol nativeBoundarySymbol)
		{
			parameterSymbols = nativeBoundarySymbol.Parameters.Select(parameter => parameter.Type).ToList();
			nativePlan = _nativeAggregates.Build(returnTypeSymbol, parameterSymbols, nativeBoundarySymbol.CallingConvention, nativeBoundarySymbol.IsVariadic);
			codegen.NativeAbiFunctionPlans[emitName] = nativePlan;
		}
		else if ((declaredSymbol ?? BindingContext.Globals.Lookup(emitName) as FunctionSymbol) is { } functionSymbol)
		{
			parameterSymbols = functionSymbol.Parameters.Select(parameter => parameter.Type).ToList();
		}
		else
		{
			parameterSymbols = [.. declaration.Parameters.Select(parameter => BindingContext.ResolveType(parameter.Type)!)];
		}

		codegen.FunctionParameterTypes[emitName] = parameterSymbols;
		LLVMTypeRef functionType;
		if (nativePlan is not null)
			functionType = nativePlan.CreateFunctionType();
		else if (verifiedAbi is not null)
			functionType = InternalAbiLowering.Build(codegen, verifiedAbi);
		else
			functionType = InternalAbiLowering.Build(codegen, returnTypeSymbol, parameterSymbols);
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
				llvmFunction.FunctionCallConv = CallingConventionResolver.Resolve(nativePlan?.SemanticPlan.CallingConvention ?? symbol.CallingConvention, codegen.Module.Target);
			}

			if (isNativeBoundary)
			{
				if (nativePlan is not null)
				{
					_nativeAggregates.ApplyFunctionAggregateAttributes(llvmFunction, nativePlan);
				}
			}

			var isDefinition = !isExternalDeclaration && declaration.HasBody;
			var attributes = codegen.PreparedCompilation is { } preparation
				&& preparation.TryGetPreparedNoAlias(symbol, nativePlan?.SemanticPlan, isDefinition, out var preparedAttributes)
					? preparedAttributes
					: BindingContext.AbiPlans.GetDefinitionNoAlias(symbol, nativePlan?.SemanticPlan, isDefinition);
			foreach (var attribute in attributes)
			{
				NativeAbiAttributeEmitter.AddEnumFunctionAttribute(codegen.LLVMContext, llvmFunction, (LLVMAttributeIndex)attribute.Index, "noalias");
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
		if (codegen.SemanticTarget.IsWindows)
		{
			alias.DLLStorageClass = LLVMDLLStorageClass.LLVMDLLExportStorageClass;
		}
		else
		{
			alias.Visibility = LLVMVisibility.LLVMProtectedVisibility;
		}
	}
}
