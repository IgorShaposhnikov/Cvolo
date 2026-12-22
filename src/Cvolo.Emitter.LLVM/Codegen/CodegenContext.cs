using System.Diagnostics.CodeAnalysis;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen;

/// <summary>
/// Owns LLVM emission state whose lifetime spans one complete <see cref="CodeGenerator"/> emission
/// session for a module.
/// </summary>
/// <remarks>
/// This context is intentionally limited to compilation/module-level state: the LLVM objects,
/// semantic services, target information, module-wide symbol registries, and shared type lowering.
/// Mutable state that belongs to one emitted function remains in
/// <see cref="FunctionCodegenContext"/> so function emission cannot accidentally leak locals,
/// ownership state, unsafe depth, or control-flow targets into the next function.
/// </remarks>
internal sealed class CodegenContext
{
	/// <summary>
	/// Creates the module-lifetime code-generation context and the shared internal type-lowering
	/// service backed by this context's aggregate type registry.
	/// </summary>
	/// <param name="llvmContext">LLVM context used to create module-level LLVM objects.</param>
	/// <param name="module">LLVM module receiving generated declarations and definitions.</param>
	/// <param name="builder">Shared LLVM instruction builder used during emission.</param>
	/// <param name="targetLayout">Target layout already selected for this emission session.</param>
	/// <param name="debug">Debug-information helper for this module, or null when <c>--debug</c> was
	/// not requested. Must be created only after the module's data layout is applied.</param>
	public CodegenContext(LLVMContextRef llvmContext, LLVMModuleRef module, LLVMBuilderRef builder, TargetLayout targetLayout, DebugMetadata? debug = null)
	{
		LLVMContext = llvmContext;
		Module = module;
		Builder = builder;
		TargetLayout = targetLayout;
		Debug = debug;

		// The lowering/layout services share the active target pointer width.  Raw-union
		// size/alignment and native-delegate storage must not retain the old 64-bit-only
		// assumptions when a 32-bit target data layout is selected.
		NativePointerBits = TargetLayout.ResolvePointerBits(module.DataLayout);
		Types = new LlvmTypeLowering(LlvmStructTypes, NativePointerBits, () => IsVerifiedEmission
			? VerifiedPhysicalContracts ?? throw new InvalidOperationException("Verified emission has no physical contracts.") : null);
		AggregateLayout = new AggregateLayout(() => BindingContext?.LayoutService, () => PhysicalContracts, () => IsVerifiedEmission);
	}

	/// <summary>Native pointer width for the active LLVM data layout.</summary>
	public int NativePointerBits { get; }
	public int NativePointerBytes => NativePointerBits / 8;

	/// <summary>
	/// Native LLVM context that owns the module and builder handles used by this emission session.
	/// </summary>
	public LLVMContextRef LLVMContext { get; }
	/// <summary>
	/// LLVM module currently being populated.
	/// </summary>
	public LLVMModuleRef Module { get; }
	/// <summary>
	/// Shared LLVM instruction builder. Its insertion point changes while functions are emitted,
	/// but the builder object itself has module-emission lifetime.
	/// </summary>
	public LLVMBuilderRef Builder { get; }

	/// <summary>Physical discriminator slot of a tagged union; variant tag values stay semantic.</summary>
	public LLVMValueRef GetUnionTagPointer(LLVMTypeRef layout, LLVMValueRef address, string name)
	{
		return Builder.BuildGEP2(layout, address, new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1)
		}, name);
	}

	/// <summary>All tagged-union payloads start at the naturally aligned object address.</summary>
	public LLVMValueRef GetUnionPayloadPointer(LLVMTypeRef layout, LLVMValueRef address, string name)
	{
		return Builder.BuildGEP2(layout, address, new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0)
		}, name);
	}

	/// <summary>
	/// Target data-layout information associated with the current module.
	/// </summary>
	public TargetLayout TargetLayout { get; }
	/// <summary>
	/// Debug-information helper for this module, or null when <c>--debug</c> was not requested. Every
	/// emitter must treat null as "no debug information" and skip location assignment entirely.
	/// </summary>
	public DebugMetadata? Debug { get; }
	/// <summary>True when this emission session produces debug information.</summary>
	public bool DebugEnabled => Debug is not null;
	/// <summary>
	/// Returns the <see cref="CompilationContext"/> owning the unit currently being emitted, so source
	/// spans can be resolved against the right file. Falls back to the session's primary context.
	/// </summary>
	public CompilationContext? CurrentSource()
	{
		return CurrentUnit is not null
			&& BindingContext is not null
			&& BindingContext.FileContexts.TryGetValue(CurrentUnit, out var unitContext)
			? unitContext
			: CompilationContext;
	}

	/// <summary>
	/// Converts a source span into the 1-based line and column DWARF expects. Returns false when no
	/// source context is available, in which case the caller must not attach a debug location.
	/// </summary>
	public bool TryGetCoordinates(TextSpan span, out uint line, out uint column)
	{
		var source = CurrentSource();
		if (source is null)
		{
			line = 0;
			column = 0;
			return false;
		}

		var (resolvedLine, resolvedColumn) = source.GetCoordinates(span.Start);
		line = (uint)Math.Max(1, resolvedLine);
		column = (uint)Math.Max(1, resolvedColumn);
		return true;
	}
	/// <summary>
	/// Semantic binding context for the compilation currently being emitted.
	/// It is assigned when emission is supplied with semantic analysis state.
	/// </summary>
	public BindingContext? BindingContext { get; set; }

	/// <summary>
	/// Exact prepared physical receipts, when emission entered through
	/// the common managed preparation rather than the isolated test adapter.
	/// </summary>
	public PreparedExecutableCompilation? PreparedCompilation { get; set; }

	/// <summary>
	/// Strict physical input is published by VerifiedModule. The legacy
	/// preparation is available only to the transitional source adapter.
	/// </summary>
	internal PreparedPhysicalContracts? VerifiedPhysicalContracts { get; set; }
	internal PreparedPhysicalContracts? PhysicalContracts => IsVerifiedEmission ? VerifiedPhysicalContracts : PreparedCompilation?.PhysicalContracts;

	/// <summary>
	/// Strict aggregate realization cannot recover missing receipts from
	/// the mutable layout service used by the source adapter.
	/// </summary>
	internal bool IsVerifiedEmission { get; set; }

	/// <summary>
	/// Strict transport is bound to the prepared target, not a source
	/// context installed for the legacy emitter.
	/// </summary>
	internal TargetContext SemanticTarget => IsVerifiedEmission
		? VerifiedPhysicalContracts?.Target ?? throw new InvalidOperationException("Verified emission has no prepared target.")
		: BindingContext?.Target ?? throw new InvalidOperationException("Emission has no bound target.");

	/// <summary>
	/// Physical signature realization shares the prepared transport
	/// whenever available. The transitional source adapter still has
	/// unrepresented demand, for which the original service is used.
	/// </summary>
	/// <remarks>
	/// The <c>BindingContext.AbiPlans</c> fallback is owned by transitional source-adapter
	/// emission through <c>CodeGenerator.EmitCore</c> and the isolated syntax test adapter. It
	/// retires at the 11.8 verified-module final cutover. Verified emission never invokes it and
	/// reports a missing prepared signature instead.
	/// </remarks>
	internal bool TryGetAbi(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignatureKind kind,
		string? callingConvention, bool isVariadic, out AbiSignaturePlan plan)
	{
		if (PhysicalContracts is { } physical && physical.TryGetAbi(returnType, parameters, kind, callingConvention, isVariadic, out plan))
			return true;

		if (IsVerifiedEmission)
		{
			plan = null!;
			return false;
		}

		var binding = BindingContext ?? throw new InvalidOperationException("ABI emission requires semantic binding.");
		return binding.AbiPlans.TryGetSignature(returnType, parameters, kind, callingConvention, isVariadic, out plan);
	}

	/// <summary>
	/// Compares a bound native call with its realized declaration using
	/// the same physical transport as declaration and callback lowering.
	/// The allocation runtime adapter retains its separate contract.
	/// </summary>
	internal bool MatchesNativeCallable(AbiSignaturePlan declaration, FunctionSymbol callable)
	{
		return TryGetAbi(callable.ReturnType, callable.Parameters.Select(parameter => parameter.Type).ToArray(),
			AbiSignatureKind.Native, callable.CallingConvention, callable.IsVariadic, out var expected)
			&& declaration.IsCompatibleWith(expected);
	}

	/// <summary>
	/// Resolves frozen alias attributes from the shared prepared publication whenever available.
	/// </summary>
	/// <remarks>
	/// The <c>BindingContext.AbiPlans</c> fallback is owned by the transitional source adapter and
	/// retires at the 11.8 verified-module final cutover. Verified emission never invokes it.
	/// </remarks>
	internal IReadOnlyList<AbiNoAliasPlan> GetNoAliasPlans(FunctionSymbol symbol, AbiSignaturePlan? nativeAbi, bool isDefinition)
	{
		if (PreparedCompilation is { } preparation && preparation.TryGetPreparedNoAlias(symbol, nativeAbi, isDefinition, out var prepared))
			return prepared;

		if (IsVerifiedEmission)
			return [];

		var binding = BindingContext ?? throw new InvalidOperationException("No-alias emission requires semantic binding.");
		return binding.AbiPlans.GetDefinitionNoAlias(symbol, nativeAbi, isDefinition);
	}

	/// <summary>
	/// Managed selections for closure environments and forwarding calls.
	/// </summary>
	public PreparedDelegateDemand DelegateDemand { get; set; } = null!;

	/// <summary>
	/// Verified MIR dispositions projected onto the existing syntax
	/// emitter's exact return and allocation identities for this module.
	/// </summary>
	public IReadOnlyDictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan> VerifiedHeapCleanupPlans { get; set; }
		= new Dictionary<FunctionDeclarationSyntax, VerifiedHeapCleanupPlan>(ReferenceEqualityComparer.Instance);
	/// <summary>
	/// Diagnostic/compilation context associated with the current emission session.
	/// </summary>
	public CompilationContext? CompilationContext { get; set; }
	/// <summary>
	/// Compilation unit whose declarations or bodies are currently being emitted. The unit is
	/// derived from the explicit resolution environment installed for the active emission scope,
	/// so emission never mutates ambient binder state to select debug source context.
	/// </summary>
	public CompilationUnitSyntax? CurrentUnit => BindingContext?.CurrentResolution.DeclaringUnit;
	/// <summary>
	/// Module-wide LLVM function/value registry keyed by the compiler's resolved symbol names.
	/// </summary>
	public Dictionary<string, LLVMValueRef> Globals { get; } = [];
	/// <summary>
	/// LLVM function signatures keyed by resolved function name.
	/// </summary>
	public Dictionary<string, LLVMTypeRef> FunctionTypes { get; } = [];
	/// <summary>
	/// LLVM aggregate storage keyed by canonical semantic identity. The LLVM name is only
	/// a display/linkage spelling; it cannot select a different declaration's storage.
	/// </summary>
	public Dictionary<TypeIdentity, LLVMTypeRef> LlvmStructTypes { get; } = [];
	/// <summary>
	/// Semantic parameter types for emitted functions, used by later call emission.
	/// </summary>
	public Dictionary<string, List<TypeSymbol>> FunctionParameterTypes { get; } = [];
	/// <summary>
	/// Semantic return type for each emitted function.
	/// </summary>
	public Dictionary<string, TypeSymbol> FunctionReturnTypes { get; } = [];
	/// <summary>Target-specific native ABI plans keyed by emitted function name.</summary>
	public Dictionary<string, NativeAbiFunctionPlan> NativeAbiFunctionPlans { get; } = [];
	/// <summary>
	/// LLVM storage for module-level Cvolo global variables.
	/// </summary>
	public Dictionary<string, LLVMValueRef> GlobalVariables { get; } = [];
	/// <summary>
	/// Semantic type for each module-level Cvolo global variable.
	/// </summary>
	public Dictionary<string, TypeSymbol> GlobalVariableTypes { get; } = [];
	/// <summary>Qualified names of globals whose storage is owned by a foreign native library.</summary>
	public HashSet<string> ForeignGlobalNames { get; } = [];
	/// <summary>
	/// Maps short global names to the qualified candidates visible under that short name.
	/// </summary>
	public Dictionary<string, List<string>> GlobalShortNames { get; } = [];
	/// <summary>
	/// Shared semantic-type to internal-LLVM-type lowering service for this module.
	/// </summary>
	public LlvmTypeLowering Types { get; }
	/// <summary>
	/// Shared aggregate layout helpers used by emitters for field indices and the current byte-size rules.
	/// </summary>
	public AggregateLayout AggregateLayout { get; }

	private readonly Dictionary<CallExpressionSyntax, FunctionSymbol> _synthesizedCalls = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<CallExpressionSyntax, DelegateTypeSymbol> _synthesizedDelegateCalls = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// Registers an emitter-synthesized direct call target without mutating the semantic binding context.
	/// </summary>
	public void RegisterSynthesizedCall(CallExpressionSyntax call, FunctionSymbol target)
	{
		_synthesizedCalls[call] = target;
		_synthesizedDelegateCalls.Remove(call);
	}

	/// <summary>
	/// Registers an emitter-synthesized delegate invocation target without mutating the semantic binding context.
	/// </summary>
	public void RegisterSynthesizedDelegateCall(CallExpressionSyntax call, DelegateTypeSymbol target)
	{
		_synthesizedDelegateCalls[call] = target;
		_synthesizedCalls.Remove(call);
	}

	/// <summary>
	/// Removes any synthesized invocation target registered for a temporary call node.
	/// </summary>
	public void UnregisterSynthesizedCall(CallExpressionSyntax call)
	{
		_synthesizedCalls.Remove(call);
		_synthesizedDelegateCalls.Remove(call);
	}

	/// <summary>
	/// Resolves a direct call target from the emitter overlay or the canonical published binding facts.
	/// </summary>
	public bool TryGetCallTarget(CallExpressionSyntax call, [NotNullWhen(true)] out FunctionSymbol? target)
	{
		if (_synthesizedCalls.TryGetValue(call, out var synthesized))
		{
			target = synthesized;
			return true;
		}

		if (BindingContext is not null && BindingContext.TryGetEmitterCallTarget(call, out target))
		{
			return true;
		}

		target = null;
		return false;
	}

	/// <summary>
	/// Resolves a delegate invocation target from the emitter overlay or the canonical published binding facts.
	/// </summary>
	public bool TryGetDelegateCallTarget(CallExpressionSyntax call, [NotNullWhen(true)] out DelegateTypeSymbol? target)
	{
		if (_synthesizedDelegateCalls.TryGetValue(call, out var synthesized))
		{
			target = synthesized;
			return true;
		}

		if (BindingContext is not null && BindingContext.TryGetEmitterDelegateCallTarget(call, out target))
		{
			return true;
		}

		target = null;
		return false;
	}
}
