using Cvolo.Analysis;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using Cvolo.Emitter.LLVM.Codegen.Values;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Emits the body of one already-declared LLVM function and establishes the function-local
/// code-generation state used by statement, expression, call, and cleanup emitters.
/// </summary>
/// <remarks>
/// Declaration/linkage decisions remain module-level concerns in <see cref="CodeGenerator"/>.
/// This emitter owns only definition-time work: entry block creation, function-frame setup,
/// parameter binding, checked-FFI prologues, delegating-constructor calls, body emission, and the
/// implicit void return path. Native ABI classification is intentionally not introduced here;
/// existing FFI lowering is supplied through a migration callback so behavior stays unchanged.
/// </remarks>
/// <remarks>
/// Creates a function-body emitter over the shared module state and the existing specialized
/// emitters used while a function definition is being generated.
/// </remarks>
internal sealed class FunctionEmitter(
	CodegenContext codegen,
	CleanupEmitter cleanup,
	MemoryEmitter memory,
	Func<FunctionCodegenContext> getFunction,
	Action<FunctionCodegenContext> setFunction,
	Func<TypeSymbol, LLVMTypeRef> lowerFfiType,
	ValueLoader values,
	Func<CallExpressionSyntax, LLVMValueRef?, LLVMValueRef> emitCall,
	Action<BlockStatementSyntax> emitBlock,
	Action emitTrap,
	IReadOnlyDictionary<string, ConstructorDeclarationSyntax> constructorInitializers,
	bool checkedFfiBounds)
{
	private LLVMBuilderRef Builder => codegen.Builder;
	private FunctionCodegenContext Function => getFunction();
	private BindingContext BindingContext => codegen.BindingContext
		?? throw new InvalidOperationException("Function emission requires an active binding context.");
	private readonly NativeAbiAggregateLowering _nativeAggregates = new(codegen, lowerFfiType);

	/// <summary>
	/// Emits one function definition using the LLVM declaration previously registered under
	/// <paramref name="mangledName"/>. Bodyless declarations are intentionally ignored.
	/// </summary>
	public void EmitBody(FunctionDeclarationSyntax function, string mangledName, FunctionSymbol? selectedSymbol = null)
	{
		if (!function.HasBody)
			return;

		if (!codegen.Globals.TryGetValue(mangledName, out var llvmFunction))
			return;

		var entry = llvmFunction.AppendBasicBlock("entry");
		Builder.PositionAtEnd(entry);

		setFunction(CreateFunctionContext(mangledName, selectedSymbol));
		var verifiedHeapCleanup = codegen.VerifiedHeapCleanupPlans.GetValueOrDefault(function);
		Function.HasVerifiedCleanupProjection = verifiedHeapCleanup is not null;
		Function.StructuralIterators = verifiedHeapCleanup?.StructuralIterators;
		Function.PartialHeapReturnReleases = verifiedHeapCleanup?.PartialTerminalReleases;
		Function.PartialHeapReturnUnresolved = verifiedHeapCleanup?.PartialTerminalUnresolved;
		Function.PartialSplitConditionalReturns = verifiedHeapCleanup?.PartialSplitConditionalReturns;
		Function.PartialSplitPredecessorReturns = verifiedHeapCleanup?.PartialSplitPredecessorReturns;
		Function.DirectHeapReturnPlan = Function.PartialHeapReturnReleases is null ? verifiedHeapCleanup?.Returns : null;
		Function.DirectHeapJumpReleases = verifiedHeapCleanup?.DirectJumpReleases;
		Function.DirectHeapJumpUnresolved = verifiedHeapCleanup?.PartialDirectJumpUnresolved;
		Function.NormalHeapScopeReleases = verifiedHeapCleanup?.NormalScopeReleases;
		Function.RoutedHeapReleases = verifiedHeapCleanup?.RoutedReleases;

		BeginDebugScope(function, mangledName, llvmFunction);
		SeedVisibleGlobals();

		// The same concrete generated symbol that declared the ABI must
		// bind the incoming parameters. Falling back to syntax storage
		// would store a packed owning array as an ordinary payload.
		var functionSymbol = selectedSymbol ?? BindingContext.Globals.Lookup(mangledName) as FunctionSymbol;
		if (functionSymbol is not null)
		{
			if (codegen.NativeAbiFunctionPlans.TryGetValue(mangledName, out var nativePlan))
			{
				Function.NativeAbiPlan = nativePlan;
				if (nativePlan.HasSRet)
					Function.NativeSRetPointer = llvmFunction.GetParam(0);
			}

			if (functionSymbol.IsExported && checkedFfiBounds && functionSymbol.Parameters.Count > 0)
				EmitCheckedFfiBoundsGuard(llvmFunction, functionSymbol);

			if (functionSymbol.SafetyTier == SafetyTier.Unbound
				&& codegen.FunctionReturnTypes.TryGetValue(mangledName, out var declaredReturnType)
				&& FunctionCodegenContext.CarriesHeapReference(declaredReturnType))
			{
				foreach (var pair in FindEscapingReturnOwners(function.Body))
				{
					Function.EscapingReturnOwners[pair.Key] = pair.Value;
					Function.EscapingHeapOwners.UnionWith(pair.Value);
				}
			}

			BindResolvedParameters(llvmFunction, functionSymbol);
		}
		else
		{
			BindFallbackParameters(llvmFunction, function);
		}

		StructTypeSymbol? destructorOwner = null;
		IReadOnlyList<(int Ordinal, TypeIdentity Type)>? destructorChildren = null;
		if (functionSymbol is not null && BindingContext.HasAutomaticDestructorChildren(functionSymbol)
			&& functionSymbol.Parameters.Count == 1
			&& functionSymbol.Parameters[0].Type is PointerTypeSymbol { ReferencedType: StructTypeSymbol owner })
		{
			destructorOwner = owner;
			destructorChildren = BindingContext.GetDestructorChildPlan(functionSymbol);
			// Only the checked empty-source compatibility path may lack
			// a representable MIR child plan.
			if (destructorChildren is null && !BindingContext.IsEmptyLocalDestructorForEmission(functionSymbol))
				throw new InvalidOperationException("Missing verified destructor child cleanup plan.");

			Function.DestructorEpilogue = llvmFunction.AppendBasicBlock("destructor_children");
		}

		EmitDelegatingConstructorCall(mangledName);
		emitBlock(function.Body);

		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			if (function.ReturnType == "void")
			{
				if (verifiedHeapCleanup?.HasVerifiedVoidFallthrough == false)
				{
					// Source lowering may leave an empty merge after all
					// arms return. The checked graph has no implicit exit.
					Builder.BuildUnreachable();
				}
				else
				{
					// A checked implicit terminal already selected root
					// heap cleanup in EmitBlock. Only ordinary remaining
					// value owners (including parameters) need the epilogue.
					var owners = verifiedHeapCleanup?.HasVerifiedVoidFallthrough == true
						? Function.Locals.Keys.Where(name => !Function.HeapAllocatedVars.Contains(name))
						: Function.Locals.Keys;
					cleanup.EmitScopeCleanup(Function, owners);
					if (Function.DestructorEpilogue is { } target)
						Builder.BuildBr(target);
					else
						Builder.BuildRetVoid();
				}
			}
			else
			{
				// Return-path validation has already rejected reachable non-void
				// fallthrough. The legacy labeled/conditional emitter can leave
				// an empty, unreachable merge after all arms have returned.
				Builder.BuildUnreachable();
			}
		}

		// The definition owns the P02 epilogue. Every normal exit reaches
		// it after lexical cleanup; traps and nonreturning paths do not.
		if (Function.DestructorEpilogue is { } epilogue && destructorOwner is not null)
		{
			Builder.PositionAtEnd(epilogue);
			cleanup.EmitDestructorChildren(llvmFunction.GetParam(0), destructorOwner, destructorChildren);
			Builder.BuildRetVoid();
		}

		Function.UnsafeDepth = 0;
		EndDebugScope();
	}

	/// <summary>
	/// Establishes the function's debug scope before any instruction is emitted: creates the
	/// <c>DISubprogram</c> for this definition from the declaration's source position and semantic
	/// signature, attaches it to the LLVM function, and points the instruction builder at the
	/// declaration line so prologue instructions carry a location as well.
	/// </summary>
	/// <remarks>
	/// A null subprogram means this function must not carry <c>!dbg</c>: either debug emission is
	/// disabled, or the function is compiler-generated and has no source-callable provenance. In both
	/// cases the builder's location is cleared so no instruction can inherit an unrelated one.
	/// </remarks>
	private void BeginDebugScope(FunctionDeclarationSyntax function, string mangledName, LLVMValueRef llvmFunction)
	{
		var debug = codegen.Debug;
		if (debug is null)
			return;

		var subprogram = CreateDebugSubprogram(debug, function, mangledName, llvmFunction);
		Function.DebugSubprogram = subprogram;

		if (subprogram is null
			|| !codegen.TryGetCoordinates(function.NameSpan, out var line, out var column))
		{
			debug.ClearLocation(Builder);
			return;
		}

		debug.SetLocation(Builder, line, column, subprogram.Value);
	}

	/// <summary>
	/// Creates and attaches the <c>DISubprogram</c> for one function definition, or returns null when
	/// no source context can be resolved for the enclosing unit.
	/// </summary>
	private IntPtr? CreateDebugSubprogram(
		DebugMetadata debug,
		FunctionDeclarationSyntax function,
		string mangledName,
		LLVMValueRef llvmFunction)
	{
		var source = codegen.CurrentSource();
		if (source is null)
			return null;

		codegen.FunctionReturnTypes.TryGetValue(mangledName, out var returnType);
		codegen.FunctionParameterTypes.TryGetValue(mangledName, out var parameterTypes);

		var file = debug.GetOrCreateFile(source.FilePath);
		var subroutineType = debug.GetOrCreateSubroutineType(file, returnType, parameterTypes);
		var line = codegen.TryGetCoordinates(function.NameSpan, out var declarationLine, out _)
			? declarationLine
			: 1u;

		var subprogram = debug.CreateFunction(
			function.Name,
			mangledName,
			file,
			line,
			subroutineType,
			llvmFunction.Linkage is LLVMLinkage.LLVMInternalLinkage or LLVMLinkage.LLVMPrivateLinkage);
		debug.AttachSubprogram(llvmFunction, subprogram);
		return subprogram;
	}

	/// <summary>
	/// Drops the function's debug scope so later module emission cannot keep extending it.
	/// </summary>
	private void EndDebugScope()
	{
		codegen.Debug?.ClearLocation(Builder);
		Function.DebugSubprogram = null;
	}

	/// <summary>
	/// Creates fresh function-local state and initializes safety/ownership flags from the resolved
	/// semantic function symbol and return type.
	/// </summary>
	private FunctionCodegenContext CreateFunctionContext(string mangledName, FunctionSymbol? selectedSymbol)
	{
		var context = new FunctionCodegenContext();
		var functionSymbol = selectedSymbol ?? BindingContext.Globals.Lookup(mangledName) as FunctionSymbol
			?? (BindingContext.MonomorphizedFunctions.TryGetValue(mangledName, out var monomorphized)
				? monomorphized
				: null);

		context.UnsafeDepth = functionSymbol is not null
			&& (functionSymbol.SafetyTier == SafetyTier.Unsafe || functionSymbol.IsUnsafeBody)
			? 1
			: 0;

		return context;
	}

	/// <summary>
	/// Seeds module globals and unambiguous short-name aliases into the fresh function frame so
	/// normal local load/store/addressing machinery can resolve them without special cases.
	/// </summary>
	private void SeedVisibleGlobals()
	{
		foreach (var (globalName, globalRef) in codegen.GlobalVariables)
		{
			if (!Function.Locals.ContainsKey(globalName))
				Function.Locals[globalName] = globalRef;
		}

		foreach (var (globalName, globalType) in codegen.GlobalVariableTypes)
		{
			if (!Function.VariableTypes.ContainsKey(globalName))
				Function.VariableTypes[globalName] = globalType;
		}

		foreach (var (shortName, _) in codegen.GlobalShortNames)
		{
			if (Function.Locals.ContainsKey(shortName))
				continue;

			var resolvedKey = values.ResolveGlobalKey(shortName);
			if (resolvedKey is null)
				continue;

			Function.Locals[shortName] = codegen.GlobalVariables[resolvedKey];
			Function.VariableTypes[shortName] = codegen.GlobalVariableTypes[resolvedKey];
		}
	}

	/// <summary>
	/// Emits the existing checked-FFI null-pointer prologue for exported pointer parameters and
	/// branches to the shared trap path when any checked argument is null.
	/// </summary>
	private void EmitCheckedFfiBoundsGuard(LLVMValueRef llvmFunction, FunctionSymbol functionSymbol)
	{
		var bodyBlock = llvmFunction.AppendBasicBlock("ffi.body");
		LLVMValueRef? anyNull = null;

		for (var i = 0; i < functionSymbol.Parameters.Count; i++)
		{
			if (functionSymbol.Parameters[i].Type is not (PointerTypeSymbol or RawPointerTypeSymbol))
				continue;

			var parameterOffset = Function.NativeAbiPlan?.HasSRet == true ? 1u : 0u;
			var parameter = llvmFunction.GetParam((uint)i + parameterOffset);
			var isNull = Builder.BuildICmp(
				LLVMIntPredicate.LLVMIntEQ,
				parameter,
				LLVMValueRef.CreateConstPointerNull(parameter.TypeOf),
				$"null.{functionSymbol.Parameters[i].Name}");
			anyNull = anyNull is null ? isNull : Builder.BuildOr(anyNull.Value, isNull, "any_null");
		}

		if (anyNull is not null)
		{
			var trapBlock = llvmFunction.AppendBasicBlock("ffi.trap");
			Builder.BuildCondBr(anyNull.Value, trapBlock, bodyBlock);
			Builder.PositionAtEnd(trapBlock);
			emitTrap();
		}
		else
		{
			Builder.BuildBr(bodyBlock);
		}

		Builder.PositionAtEnd(bodyBlock);
	}

	/// <summary>
	/// Binds parameters from the resolved semantic function symbol into addressable local storage,
	/// preserving the current exported-bool ABI conversion behavior.
	/// </summary>
	private void BindResolvedParameters(LLVMValueRef llvmFunction, FunctionSymbol functionSymbol)
	{
		var isNativeBoundary = functionSymbol.IsExported || functionSymbol.IsNativeAbi;
		var nativePlan = Function.NativeAbiPlan;
		var llvmParameterIndex = nativePlan?.HasSRet == true ? 1 : 0;

		for (var i = 0; i < functionSymbol.Parameters.Count; i++, llvmParameterIndex++)
		{
			var parameter = llvmFunction.GetParam((uint)llvmParameterIndex);
			var parameterName = functionSymbol.Parameters[i].Name;
			parameter.Name = parameterName;
			var typeSymbol = functionSymbol.Parameters[i].Type;
			var valuePlan = nativePlan is not null ? nativePlan.Parameters[i] : null;
			if (!isNativeBoundary && typeSymbol is ArrayTypeSymbol array && BindingContext.AbiPlans.GetOwnershipArrayState(array) is { } arrayPlan)
			{
				var (payload, state) = InternalAbiLowering.UnpackArrayOwner(Builder, codegen.Types.Lower(array), arrayPlan, parameter);
				Function.Locals[parameterName] = memory.BuildEntryAlloca(codegen.Types.Lower(array), parameterName);
				Function.VariableTypes[parameterName] = array;
				cleanup.InstallArrayOwner(Function, parameterName, array, payload, state);
				continue;
			}

			if (valuePlan is { Kind: NativeAbiValuePassKind.IndirectAggregate })
			{
				Function.Locals[parameterName] = parameter;
				Function.VariableTypes[parameterName] = typeSymbol;
				continue;
			}

			if (valuePlan is { Kind: NativeAbiValuePassKind.DirectIntegerAggregate })
			{
				var aggregateStorage = _nativeAggregates.MaterializeDirectAggregate(
					Builder, valuePlan, parameter, parameterName + ".from_abi");
				Function.Locals[parameterName] = aggregateStorage;
				Function.VariableTypes[parameterName] = typeSymbol;
				continue;
			}

			// Locals always use the internal Cvolo representation. Native-boundary scalar
			// parameters are converted once at entry before being stored.
			var llvmType = codegen.Types.Lower(typeSymbol);
			var alloca = memory.BuildEntryAlloca(llvmType, parameterName);

			if (isNativeBoundary && typeSymbol.Name == "bool"
				&& parameter.TypeOf.Kind == LLVMTypeKind.LLVMIntegerTypeKind
				&& parameter.TypeOf.IntWidth > 1)
			{
				parameter = Builder.BuildTrunc(parameter, LLVMTypeRef.Int1, "bool.from_abi");
			}

			Builder.BuildStore(parameter, alloca);
			Function.Locals[parameterName] = alloca;
			Function.VariableTypes[parameterName] = typeSymbol;
			cleanup.InitializeFieldOwnership(Function, parameterName, typeSymbol);
		}
	}

	/// <summary>
	/// Binds parameters directly from syntax when no resolved function symbol is available, matching
	/// the legacy fallback used by code generation before this extraction.
	/// </summary>
	private void BindFallbackParameters(LLVMValueRef llvmFunction, FunctionDeclarationSyntax function)
	{
		for (var i = 0; i < function.Parameters.Count; i++)
		{
			var parameter = llvmFunction.GetParam((uint)i);
			var parameterName = function.Parameters[i].Name;
			parameter.Name = parameterName;

			var typeSymbol = BindingContext.ResolveType(function.Parameters[i].Type)!;
			if (BindingContext.AbiPlans.GetOwnershipArrayState(typeSymbol) is not null)
				throw new InvalidOperationException("Owning array parameter requires a selected concrete callable.");

			var llvmType = codegen.Types.Lower(typeSymbol);
			var ffiType = function.CallingConvention is not null ? lowerFfiType(typeSymbol) : llvmType;
			var alloca = memory.BuildEntryAlloca(llvmType, parameterName);

			if (function.CallingConvention is not null
				&& typeSymbol.Equals(TypeSymbol.Bool)
				&& parameter.TypeOf.Kind == LLVMTypeKind.LLVMIntegerTypeKind
				&& ffiType.Kind == LLVMTypeKind.LLVMIntegerTypeKind
				&& parameter.TypeOf.IntWidth > llvmType.IntWidth)
			{
				// Fallback declarations still keep locals in Cvolo's internal i1 representation.
				parameter = Builder.BuildTrunc(parameter, LLVMTypeRef.Int1, "bool.from_abi");
			}

			Builder.BuildStore(parameter, alloca);

			Function.Locals[parameterName] = alloca;
			Function.VariableTypes[parameterName] = typeSymbol;
		}
	}

	/// <summary>
	/// Emits a delegating constructor initializer against the current <c>this</c> destination before
	/// the constructor body executes.
	/// </summary>
	private void EmitDelegatingConstructorCall(string mangledName)
	{
		if (!constructorInitializers.ContainsKey(mangledName)
			|| !Function.Locals.TryGetValue("this", out var thisStorage)
			|| BindingContext.GetConstructorDelegationCall(mangledName) is not { } chainCall)
		{
			return;
		}

		var thisPointer = Builder.BuildLoad2(
			LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0),
			thisStorage,
			"chained_this");

		emitCall(chainCall, thisPointer);
	}

	/// <summary>
	/// Computes the heap-owned locals reachable from each return expression
	/// of an unbound callable. Reference aliases and stored reference fields
	/// are followed to a fixed point so only owners reachable from that
	/// return edge transfer to the caller.
	/// </summary>
	private static Dictionary<ExpressionSyntax, HashSet<string>> FindEscapingReturnOwners(BlockStatementSyntax body)
	{
		var declarations = new List<VariableDeclarationSyntax>();
		var assignments = new List<BinaryExpressionSyntax>();
		var returns = new List<ReturnStatementSyntax>();
		CollectHeapFlowNodes(body, declarations, assignments, returns);

		var heapOwners = declarations
			.Where(declaration => declaration.Initializer is HeapAllocationExpressionSyntax or HeapArrayAllocationExpressionSyntax)
			.Select(declaration => declaration.Name)
			.ToHashSet(StringComparer.Ordinal);
		var aliases = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
		foreach (var owner in heapOwners)
		{
			aliases[owner] = new HashSet<string>(StringComparer.Ordinal) { owner };
		}

		foreach (var declaration in declarations)
		{
			if (!aliases.ContainsKey(declaration.Name))
			{
				aliases[declaration.Name] = new HashSet<string>(StringComparer.Ordinal);
			}
		}

		var referenceEdges = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
		var changed = true;
		while (changed)
		{
			changed = false;
			foreach (var declaration in declarations)
			{
				if (declaration.Initializer is null)
				{
					continue;
				}

				var rightRoots = ResolveHeapAliasRoots(declaration.Initializer, aliases);
				changed |= MergeRoots(aliases[declaration.Name], rightRoots);
			}

			foreach (var assignment in assignments)
			{
				var rightRoots = ResolveHeapAliasRoots(assignment.Right, aliases);
				if (assignment.Left is IdentifierExpressionSyntax identifier)
				{
					if (!aliases.TryGetValue(identifier.Name, out var identifierRoots))
					{
						identifierRoots = new HashSet<string>(StringComparer.Ordinal);
						aliases[identifier.Name] = identifierRoots;
					}

					changed |= MergeRoots(identifierRoots, rightRoots);
					continue;
				}

				if (assignment.Left is not MemberAccessExpressionSyntax member)
				{
					continue;
				}

				if (rightRoots.Count == 0)
				{
					continue;
				}

				var targetRoots = ResolveHeapAliasRoots(member.Expression, aliases);
				foreach (var targetRoot in targetRoots)
				{
					if (!referenceEdges.TryGetValue(targetRoot, out var storedRoots))
					{
						storedRoots = new HashSet<string>(StringComparer.Ordinal);
						referenceEdges[targetRoot] = storedRoots;
					}

					changed |= MergeRoots(storedRoots, rightRoots);
				}
			}
		}

		var escaping = new Dictionary<ExpressionSyntax, HashSet<string>>(ReferenceEqualityComparer.Instance);
		foreach (var returned in returns)
		{
			if (returned.Expression is null)
			{
				continue;
			}

			CollectReturnEscapeOwners(returned.Expression, aliases, referenceEdges, escaping);
		}

		return escaping;
	}

	/// <summary>
	/// Records the heap owners reachable from one return expression and
	/// from both arms of a conditional return expression so each emitted
	/// terminal edge transfers only the values it actually exposes.
	/// </summary>
	private static void CollectReturnEscapeOwners(ExpressionSyntax expression,
		IReadOnlyDictionary<string, HashSet<string>> aliases,
		IReadOnlyDictionary<string, HashSet<string>> referenceEdges,
		Dictionary<ExpressionSyntax, HashSet<string>> escaping)
	{
		var owners = new HashSet<string>(StringComparer.Ordinal);
		foreach (var root in ResolveHeapAliasRoots(expression, aliases))
		{
			AddEscapingRoot(root, referenceEdges, owners);
		}

		escaping[expression] = owners;
		if (expression is not TernaryExpressionSyntax conditional)
		{
			return;
		}

		CollectReturnEscapeOwners(conditional.ThenExpression, aliases, referenceEdges, escaping);
		CollectReturnEscapeOwners(conditional.ElseExpression, aliases, referenceEdges, escaping);
	}

	/// <summary>
	/// Collects declarations, assignments, and returns from every nested
	/// statement so escape analysis sees loop and branch allocations.
	/// </summary>
	private static void CollectHeapFlowNodes(SyntaxNode node, List<VariableDeclarationSyntax> declarations,
		List<BinaryExpressionSyntax> assignments, List<ReturnStatementSyntax> returns)
	{
		if (node is VariableDeclarationSyntax declaration)
		{
			declarations.Add(declaration);
		}
		else if (node is BinaryExpressionSyntax { Operator: "=" } assignment)
		{
			assignments.Add(assignment);
		}
		else if (node is ReturnStatementSyntax returned)
		{
			returns.Add(returned);
		}

		foreach (var child in node.GetChildren())
		{
			CollectHeapFlowNodes(child, declarations, assignments, returns);
		}
	}

	/// <summary>
	/// Resolves all heap-owner roots an expression may reference through
	/// direct identifiers, aliases, and aggregate initializers.
	/// </summary>
	private static HashSet<string> ResolveHeapAliasRoots(SyntaxNode node, IReadOnlyDictionary<string, HashSet<string>> aliases)
	{
		var roots = new HashSet<string>(StringComparer.Ordinal);
		CollectHeapAliasRoots(node, aliases, roots);
		return roots;
	}

	/// <summary>
	/// Accumulates resolved heap aliases from one syntax subtree.
	/// </summary>
	private static void CollectHeapAliasRoots(SyntaxNode node, IReadOnlyDictionary<string, HashSet<string>> aliases,
		HashSet<string> roots)
	{
		if (node is IdentifierExpressionSyntax identifier)
		{
			if (aliases.TryGetValue(identifier.Name, out var mapped))
			{
				MergeRoots(roots, mapped);
			}

			return;
		}

		foreach (var child in node.GetChildren())
		{
			CollectHeapAliasRoots(child, aliases, roots);
		}
	}

	/// <summary>
	/// Adds each source root to the destination set and reports whether the
	/// set changed.
	/// </summary>
	private static bool MergeRoots(HashSet<string> destination, IEnumerable<string> source)
	{
		var changed = false;
		foreach (var root in source)
		{
			changed |= destination.Add(root);
		}

		return changed;
	}

	/// <summary>
	/// Follows stored reference edges from one escaping root to every heap
	/// owner reachable through returned heap objects.
	/// </summary>
	private static void AddEscapingRoot(string root, IReadOnlyDictionary<string, HashSet<string>> referenceEdges,
		HashSet<string> escaping)
	{
		if (!escaping.Add(root))
		{
			return;
		}

		if (!referenceEdges.TryGetValue(root, out var storedRoots))
		{
			return;
		}

		foreach (var storedRoot in storedRoots)
		{
			AddEscapingRoot(storedRoot, referenceEdges, escaping);
		}
	}
}
