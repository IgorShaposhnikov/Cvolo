using Cvolo.Analysis;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM.Codegen;
using Cvolo.Emitter.LLVM.Codegen.Emitters;
using Cvolo.Emitter.LLVM.Codegen.Values;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM;

public sealed class CodeGenerator : IEmitter, IDisposable
{
	private readonly CodegenContext _codegen;
	private readonly DeclarationEmitter _declarations;
	private readonly GlobalEmitter _globalEmitter;
	private readonly IReadOnlySet<string>? _definedGlobalNames;
	private readonly CleanupEmitter _cleanup;
	private readonly MemoryEmitter _memory;
	private readonly AggregateEmitter _aggregates;
	private readonly CallEmitter _calls;
	private readonly DelegateEmitter _delegates;
	private readonly ValueCoercion _coercion;
	private readonly ValueLoader _values;
	private readonly ExpressionTypeResolver _expressionTypes;
	private readonly StatementEmitter _statements;
	private readonly FunctionEmitter _functions;
	private readonly ExpressionEmitter _expressions;
	private readonly ILLVMOptimizer? _optimizer;
	private readonly IRVerifier? _irVerifier;
	private readonly DebugMetadata? _debug;
	private readonly bool _checkedFfiBounds;


	private FunctionCodegenContext _function = new();
	private (LLVMTypeRef Type, LLVMValueRef Func)? _llvmTrap;

	static CodeGenerator()
	{
		LLVMSharp.Interop.LLVM.InitializeAllTargetInfos();
		LLVMSharp.Interop.LLVM.InitializeAllTargets();
		LLVMSharp.Interop.LLVM.InitializeAllTargetMCs();
		LLVMSharp.Interop.LLVM.InitializeAllAsmParsers();
		LLVMSharp.Interop.LLVM.InitializeAllAsmPrinters();
	}

	/// <summary>
	/// Forces target registration for callers that need to resolve an ABI data layout before
	/// constructing a generator.
	/// </summary>
	public static void EnsureTargetsInitialized()
	{
	}

	public CodeGenerator(string moduleName, TargetLayout targetLayout, ILLVMOptimizer? optimizer = null, IRVerifier? irVerifier = null, bool enableTbaa = true, bool checkedFfiBounds = false, IReadOnlySet<string>? definedGlobalNames = null, DebugInfoOptions? debugInfo = null, string? targetTriple = null)
	{
		var llvmContext = LLVMContextRef.Global;
		var module = llvmContext.CreateModuleWithName(moduleName);
		var builder = llvmContext.CreateBuilder();
		targetLayout.Apply(module, targetTriple ?? LLVMTargetRef.DefaultTriple);

		// Debug metadata sizes types against the active data layout, so its builder may only be
		// created once TargetLayout.Apply has stamped the module. Nothing is allocated when the
		// caller did not ask for debug information.
		_debug = debugInfo is { Enabled: true }
			? new DebugMetadata(llvmContext, module, debugInfo, TargetLayout.ResolvePointerBits(module.DataLayout))
			: null;

		_codegen = new CodegenContext(llvmContext, module, builder, targetLayout, _debug);
		_declarations = new DeclarationEmitter(_codegen, GetFFIType, definedGlobalNames);
		_globalEmitter = new GlobalEmitter(_codegen, definedGlobalNames);
		_definedGlobalNames = definedGlobalNames;
		_memory = new MemoryEmitter(_codegen);
		_cleanup = new CleanupEmitter(_codegen, _memory);
		_coercion = new ValueCoercion(_codegen);
		_expressionTypes = new ExpressionTypeResolver(_codegen, () => _function);
		_aggregates = new AggregateEmitter(
			_codegen,
			_memory,
			_coercion,
			() => _function,
			EmitExpression,
			EmitStringLiteral,
			_expressionTypes,
			EmitCallForAggregateAddress,
			enableTbaa);
		_values = new ValueLoader(_codegen, _aggregates, () => _function);
		_calls = new CallEmitter(
			_codegen,
			_cleanup,
			_memory,
			_aggregates,
			() => _function,
			EmitExpression,
			_expressionTypes,
			GetFFIType,
			_coercion,
			_values);
		_statements = new StatementEmitter(
			_codegen,
			_cleanup,
			_memory,
			_aggregates,
			_calls,
			_coercion,
			() => _function,
			EmitExpression,
			EmitHeapDeclaration,
			_expressionTypes,
			EmitEnumSwitchTrapDefault);
		_functions = new FunctionEmitter(
			_codegen,
			_cleanup,
			_memory,
			() => _function,
			function => _function = function,
			GetFFIType,
			_values,
			(call, thisPointer) => _calls.Emit(call, thisPointer),
			_statements.EmitBlock,
			EmitEnumSwitchTrapDefault,
			_declarations.ConstructorInitializers,
			checkedFfiBounds);
		_delegates = new DelegateEmitter(
			_codegen,
			() => _function,
			function => _function = function,
			EmitExpression,
			_statements.EmitBlock,
			_expressionTypes,
			_coercion,
			_values);
		_expressions = new ExpressionEmitter(
			_codegen,
			_cleanup,
			_memory,
			_aggregates,
			_calls,
			_delegates,
			_coercion,
			() => _function,
			_expressionTypes,
			_values,
			EmitEnumSwitchTrapDefault);

		_checkedFfiBounds = checkedFfiBounds;
		_optimizer = optimizer;
		_irVerifier = irVerifier;
	}

	/// <summary>
	/// Gets the LLVM module owned by this code-generation run.
	/// </summary>
	public LLVMModuleRef Module => _codegen.Module;

	/// <summary>
	/// Indicates that the last emission used the verified physical route without
	/// attaching source binding maps or prepared source wrappers.
	/// </summary>
	internal bool VerifiedSemanticMapsDetached => _codegen.IsVerifiedEmission
		&& _codegen.BindingContext is null
		&& _codegen.PreparedCompilation is null;

	/// <summary>
	/// Emits all declarations, globals, and function bodies for a bound compilation, then runs the
	/// configured optimization and verification pipeline and returns the final LLVM IR text.
	/// </summary>
	public string Emit(IReadOnlyList<CompilationUnitSyntax> units, CompilationContext context, BindingContext bindingContext)
	{
		// Retained for isolated emitter tests until the final verified
		// module cutover. Production CLI and Pack use the prepared result.
		return EmitCore(context, bindingContext, bindingContext.PrepareVerifiedHeapCleanupPlans(), bindingContext.PrepareFunctionBodies(units), bindingContext.PrepareFunctionSignatures(units), bindingContext.PrepareDelegateDemand());
	}

	/// <summary>
	/// Consumes the shared managed executable preparation without
	/// recomputing its checked heap cleanup selections in LLVM.
	/// </summary>
	public string Emit(PreparedExecutableCompilation compilation, CompilationContext context)
	{
		compilation.ValidateForEmission();
		compilation.ValidateDefinitionFilter(_definedGlobalNames);
		return EmitCore(context, compilation.Context, compilation.HeapCleanupPlans, compilation.Functions, compilation.Signatures, compilation.Delegates, compilation.Globals, compilation);
	}

	/// <summary>
	/// Consumes the exact managed executable capability without
	/// recomputing module admission or falling back to source bodies.
	/// The existing production route remains until full-domain cutover.
	/// </summary>
	public string Emit(VerifiedModule module, CompilationContext context, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(module);
		if (_checkedFfiBounds != module.CheckedFfiBounds)
			throw new InvalidOperationException("Verified module checked FFI bounds policy differs from emission policy.");

		module.ValidateForEmission(_codegen.Module.Target, _codegen.NativePointerBytes,
			_codegen.Module.DataLayout, _definedGlobalNames, cancellationToken);
		return EmitVerifiedCore(context, module);
	}

	/// <summary>
	/// Realizes the admitted module without installing a source binding
	/// context, legacy cleanup plans or a source body schedule. Physical
	/// receipts are supplied directly by the verified module.
	/// </summary>
	private string EmitVerifiedCore(CompilationContext context, VerifiedModule module)
	{
		_codegen.BindingContext = null;
		_codegen.PreparedCompilation = null;
		_codegen.VerifiedPhysicalContracts = module.PhysicalContracts;
		_codegen.IsVerifiedEmission = true;
		_codegen.CompilationContext = context;

		_declarations.DeclareRuntimeSupport(module.Boundaries.Runtime);
		_declarations.DeclareAggregateTypes(module.PhysicalContracts);
		_declarations.DeclarePreparedSignatures(module.Demand.Signatures, module.Boundaries);

		var mirEmitter = new MirScalarBodyEmitter(_codegen, module.Plan, EmitEnumSwitchTrapDefault, _calls, module.CheckedFfiEntries);
		mirEmitter.DeclareGenerated();
		_globalEmitter.EmitGlobals(module.Demand.Globals, mirEmitter.StaticDelegate);
		mirEmitter.Emit();
		if (!VerifiedSemanticMapsDetached)
			throw new InvalidOperationException("Verified emission consulted source semantic maps.");

		return CompleteModule();
	}

	/// <summary>
	/// Isolated whole-module MIR consumer for differential verification.
	/// Admission finishes before any declaration or body emission. It
	/// never falls back to a source body; the route exists only for
	/// diagnostic parity checks and passes through verified admission.
	/// </summary>
	internal string EmitScalarMirForParity(PreparedExecutableCompilation compilation, CompilationContext context)
	{
		compilation.ValidateForEmission();
		compilation.ValidateDefinitionFilter(_definedGlobalNames);
		if (_debug is not null || _definedGlobalNames is not null)
			throw new InvalidOperationException("Scalar MIR parity emission does not yet cover debug or package export policy.");

		var module = compilation.GetVerifiedModule(_checkedFfiBounds);

		return Emit(module, context);
	}

	/// <summary>
	/// The existing source adapter realizes the prepared plans. LLVM
	/// target and module verification remain independent physical checks.
	/// </summary>
	private string EmitCore(CompilationContext context, BindingContext bindingContext,
		IReadOnlyDictionary<FunctionDeclarationSyntax, Cvolo.Analysis.Ownership.VerifiedHeapCleanupPlan> heapCleanupPlans,
		IReadOnlyList<PreparedFunctionBody> functions, IReadOnlyList<PreparedFunctionSignature> signatures, PreparedDelegateDemand delegates, IReadOnlyList<PreparedGlobalStorage>? globals = null,
		PreparedExecutableCompilation? preparation = null)
	{
		bindingContext.RequireLegacySourceResolution("Legacy source emission");
		if (bindingContext.NativePointerBytes != _codegen.NativePointerBytes)
		{
			throw new InvalidOperationException("The LLVM module pointer width differs from the bound target.");
		}

		if (!string.Equals(bindingContext.NativeTargetDisplay, "host", StringComparison.Ordinal)
			&& !string.Equals(bindingContext.NativeTargetDisplay, _codegen.Module.Target, StringComparison.Ordinal))
		{
			throw new InvalidOperationException("The LLVM module triple differs from the bound target.");
		}

		if (!string.IsNullOrEmpty(bindingContext.NativeDataLayout)
			&& !string.Equals(bindingContext.NativeDataLayout, _codegen.Module.DataLayout, StringComparison.Ordinal))
		{
			throw new InvalidOperationException("The LLVM module data layout differs from the bound target.");
		}

		_codegen.BindingContext = bindingContext;
		_codegen.PreparedCompilation = preparation;
		_codegen.VerifiedPhysicalContracts = null;
		_codegen.IsVerifiedEmission = false;
		_codegen.CompilationContext = context;
		_codegen.VerifiedHeapCleanupPlans = heapCleanupPlans;
		_codegen.DelegateDemand = delegates;

		// Preserve the existing declaration order while delegating module-level work to
		// dedicated emitters. Function definitions are still orchestrated below.
		_declarations.DeclareRuntimeSupport();
		_declarations.DeclareAggregateTypes();
		_declarations.DeclarePreparedSignatures(signatures);
		_globalEmitter.EmitGlobals(globals, null);

		// The managed definition schedule owns body selection. LLVM
		// realizes each selected definition in its original lexical context.
		foreach (var definition in functions)
		{
			using var resolution = bindingContext.EnterResolutionEnvironment(definition.Unit);
			using var sourceSubstitution = bindingContext.EnterGeneratedGenericSubstitution(definition.Source);
			using var bodySubstitution = ReferenceEquals(definition.Body, definition.Source)
				? null
				: bindingContext.EnterGeneratedGenericSubstitution(definition.Body);
			_functions.EmitBody(definition.Body, definition.EmissionName, definition.SelectedSymbol);
		}

		return CompleteModule();
	}

	/// <summary>
	/// Shared physical finalization; neither route selects source semantics
	/// during debug completion, optimization or LLVM verification.
	/// </summary>
	private string CompleteModule()
	{
		// 0. Finalize debug metadata before the module is cloned, optimized, or verified: finalize
		// completes every DISubprogram and must not observe a module the optimizer has rewritten.
		_debug?.Complete();

		// 1. Create a deep clone of the unoptimized module state for diagnostic fallback
		var noOptimizedModule = _codegen.Module.Clone();

		// 2. Run the optimization pipeline
		_optimizer?.Optimize(_codegen.Module);

		// 3. Verify the resulting module, providing the unoptimized fallback
		_irVerifier?.VerifyModule(_codegen.Module, noOptimizedModule);

		// 4. Dispose of the unoptimized clone if verification passes to prevent native leaks
		noOptimizedModule.Dispose();

		return _codegen.Module.PrintToString();
	}


	/// <summary>
	/// Routes expression lowering through the extracted expression emitter.
	/// </summary>
	private LLVMValueRef EmitExpression(ExpressionSyntax expr) => _expressions.Emit(expr);

	/// <summary>
	/// Routes the declaration's exact acquisition event without changing
	/// ordinary nested expression emission or its allocation contract.
	/// </summary>
	private void EmitHeapDeclaration(ExpressionSyntax expr, LLVMValueRef destination, Action reserved)
	{
		_expressions.EmitHeapDeclaration(expr, destination, reserved);
	}

	/// <summary>
	/// Emits calls requested by aggregate address materialization after the call emitter has been wired.
	/// </summary>
	private LLVMValueRef EmitCallForAggregateAddress(CallExpressionSyntax call) => _calls.Emit(call);

	/// <summary>
	/// Emits a global string literal through the expression emitter for runtime diagnostics.
	/// </summary>
	private LLVMValueRef EmitStringLiteral(string value) => _expressions.EmitStringLiteral(value);


	/// <summary>
	/// Emits the shared <c>llvm.trap</c> call followed by <c>unreachable</c> for code paths that must
	/// terminate immediately after a failed runtime guard.
	/// </summary>
	private void EmitEnumSwitchTrapDefault()
	{
		if (_llvmTrap is null)
		{
			var trapFnType = LLVMTypeRef.CreateFunction(LLVMTypeRef.Void, []);
			_llvmTrap = (trapFnType, _codegen.Module.AddFunction("llvm.trap", trapFnType));
		}

		_codegen.Builder.BuildCall2(_llvmTrap.Value.Type, _llvmTrap.Value.Func, Array.Empty<LLVMValueRef>(), "");
		_codegen.Builder.BuildUnreachable();
	}


	/// <summary>
	/// Returns the LLVM value type used for scalar native function parameters/returns.
	/// C <c>_Bool</c> has one-byte object storage, but Clang/LLVM C ABIs model the scalar
	/// value as <c>i1</c> (with target extension attributes where required). Object-storage
	/// positions are handled separately by the storage emitters.
	/// </summary>
	private LLVMTypeRef GetFFIType(TypeSymbol t)
	{
		if (t is not null && t.Equals(TypeSymbol.Bool))
			return LLVMTypeRef.Int1;
		return _codegen.Types.Lower(t);
	}


	/// <summary>
	/// Releases the debug builder, LLVM builder, and module owned by this code generator. The debug
	/// builder is released first: finalizing debug metadata while the module it describes is already
	/// freed would read torn-down metadata nodes.
	/// </summary>
	public void Dispose()
	{
		_debug?.Dispose();
		_codegen.Builder.Dispose();
		_codegen.Module.Dispose();
	}
}
