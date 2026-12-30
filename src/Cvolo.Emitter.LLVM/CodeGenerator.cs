using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM.Codegen;
using Cvolo.Emitter.LLVM.Codegen.Emitters;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM;

/// <summary>
/// Lowers an admitted verified MIR module into LLVM IR. Only the opaque
/// verified capability can enter production emission.
/// </summary>
public sealed class CodeGenerator : IEmitter, IDisposable
{
	/// <summary>
	/// Shared code-generation state for the current LLVM module.
	/// </summary>
	private readonly CodegenContext _codegen;

	/// <summary>
	/// LLVM context owning the emitted module.
	/// </summary>
	private readonly LLVMContextRef _llvmContext;

	/// <summary>
	/// Declarations emitter for runtime, aggregate, and prepared signatures.
	/// </summary>
	private readonly DeclarationEmitter _declarations;

	/// <summary>
	/// Emitter for prepared global storage definitions.
	/// </summary>
	private readonly GlobalEmitter _globalEmitter;

	/// <summary>
	/// Global names already defined by the caller.
	/// </summary>
	private readonly IReadOnlySet<string>? _definedGlobalNames;

	/// <summary>
	/// Emitter for call instructions.
	/// </summary>
	private readonly CallEmitter _calls;

	/// <summary>
	/// Optional LLVM module optimizer.
	/// </summary>
	private readonly ILLVMOptimizer? _optimizer;

	/// <summary>
	/// Optional LLVM IR verifier.
	/// </summary>
	private readonly IRVerifier? _irVerifier;

	/// <summary>
	/// Optional debug metadata builder enabled for debug information emission.
	/// </summary>
	private readonly DebugMetadata? _debug;

	/// <summary>
	/// Optional TBAA metadata builder.
	/// </summary>
	private readonly TbaaMetadata? _tbaa;

	/// <summary>
	/// Whether the verified module expects checked FFI bounds.
	/// </summary>
	private readonly bool _checkedFfiBounds;

	/// <summary>
	/// Whether verified emission completed through the detached semantic map route.
	/// </summary>
	private bool _verifiedEmissionCompleted;

	/// <summary>
	/// Cached LLVM trap function type and value for must-not-continue paths.
	/// </summary>
	private (LLVMTypeRef Type, LLVMValueRef Func)? _llvmTrap;

	/// <summary>
	/// Initializes all LLVM target registries and assembly parsers/printers.
	/// </summary>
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

	/// <summary>
	/// Creates a code generator with its own LLVM context, builder, and module.
	/// </summary>
	/// <param name="moduleName">Name assigned to the newly created LLVM module.</param>
	/// <param name="targetLayout">Target layout applied to the module.</param>
	/// <param name="optimizer">Optional optimizer run after emission.</param>
	/// <param name="irVerifier">Optional verifier run after emission.</param>
	/// <param name="enableTbaa">Whether TBAA metadata is emitted.</param>
	/// <param name="checkedFfiBounds">Whether checked FFI bounds are required.</param>
	/// <param name="definedGlobalNames">Global names already defined by the caller.</param>
	/// <param name="debugInfo">Optional debug information options.</param>
	/// <param name="targetTriple">Optional explicit target triple.</param>
	public CodeGenerator(string moduleName, TargetLayout targetLayout, ILLVMOptimizer? optimizer = null, IRVerifier? irVerifier = null,
		bool enableTbaa = true, bool checkedFfiBounds = false, IReadOnlySet<string>? definedGlobalNames = null,
		DebugInfoOptions? debugInfo = null, string? targetTriple = null)
	{
		var llvmContext = LLVMContextRef.Create();
		_llvmContext = llvmContext;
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
		_tbaa = enableTbaa ? new TbaaMetadata(llvmContext, _codegen.AggregateLayout) : null;
		_declarations = new DeclarationEmitter(_codegen, GetFFIType);
		_globalEmitter = new GlobalEmitter(_codegen);
		_definedGlobalNames = definedGlobalNames;
		_calls = new CallEmitter(_codegen);
		_checkedFfiBounds = checkedFfiBounds;
		_optimizer = optimizer;
		_irVerifier = irVerifier;
	}

	/// <summary>
	/// Gets the LLVM module owned by this code-generation run.
	/// </summary>
	public LLVMModuleRef Module
	{
		get => _codegen.Module;
	}

	/// <summary>
	/// Indicates that emission completed through the verified physical route
	/// without attaching source binding maps or prepared source wrappers.
	/// </summary>
	internal bool VerifiedSemanticMapsDetached
	{
		get => _verifiedEmissionCompleted;
	}

	/// <summary>
	/// Emits all declarations, globals, and verified function bodies, then
	/// runs the configured optimization and verification pipeline and
	/// returns the final LLVM IR text.
	/// </summary>
	/// <param name="module">Verified module to lower into LLVM IR.</param>
	/// <param name="context">Compilation context supplying diagnostics and policy.</param>
	/// <param name="cancellationToken">Token that cancels emission.</param>
	/// <returns>
	/// The final textual LLVM module.
	/// </returns>
	public string Emit(VerifiedModule module, CompilationContext context, CancellationToken cancellationToken = default)
	{
		return Emit(module, context, runtimePlan: null, runtimeInputs: null, cancellationToken);
	}

	/// <summary>
	/// Registers an externally supplied native provider declaration with the
	/// current emission so final-link adapter binding can validate its ABI.
	/// </summary>
	/// <param name="name">Native provider declaration name.</param>
	/// <param name="type">LLVM function type of the native provider declaration.</param>
	/// <returns>
	/// The declared LLVM function value.
	/// </returns>
	internal LLVMValueRef RegisterNativeProvider(string name, LLVMTypeRef type)
	{
		var function = Module.AddFunction(name, type);
		_codegen.Globals[name] = function;
		_codegen.FunctionTypes[name] = type;

		return function;
	}

	/// <summary>
	/// Emits the verified module against already resolved final runtime
	/// inputs. The panic binding selects hosted diagnostics, a target trap
	/// or an explicit provider and controls which hosted declarations enter
	/// the final module.
	/// </summary>
	/// <param name="module">Verified module to emit.</param>
	/// <param name="context">Compilation context supplying diagnostics and policy.</param>
	/// <param name="runtimePlan">Optional resolved runtime plan overriding direct resolution.</param>
	/// <param name="runtimeInputs">Optional final runtime inputs overriding hosted defaults.</param>
	/// <param name="cancellationToken">Token that cancels emission.</param>
	/// <returns>
	/// The final textual LLVM module.
	/// </returns>
	internal string Emit(VerifiedModule module, CompilationContext context, RuntimePlanResolution? runtimePlan,
		FinalRuntimeInputs? runtimeInputs, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(module);
		ArgumentNullException.ThrowIfNull(context);
		cancellationToken.ThrowIfCancellationRequested();

		if (_checkedFfiBounds != module.CheckedFfiBounds)
		{
			throw new InvalidOperationException("Verified module checked-FFI policy differs from the emitter policy.");
		}

		module.ValidateForEmission(_codegen.Module.Target, _codegen.NativePointerBytes,
			_codegen.Module.DataLayout, _definedGlobalNames, cancellationToken);
		var resolvedInputs = runtimeInputs ?? ResolveDefaultRuntimeInputs(module);
		var resolvedPlan = runtimePlan ?? RuntimePlanResolver.Resolve(module.RuntimeRequirements, resolvedInputs);
		resolvedPlan.RequireValid();
		_codegen.AttachVerified(module.PhysicalContracts);
		_codegen.CompilationContext = context;

		var runtime = FilterRuntimeDeclarations(module.Boundaries.Runtime, resolvedInputs, resolvedPlan);
		_declarations.DeclareRuntimeSupport(runtime);
		_declarations.DeclareAggregateTypes(module.PhysicalContracts);
		_declarations.DeclarePreparedSignatures(module.Demand.Signatures, module.Boundaries);
		var mirEmitter = new MirScalarBodyEmitter(_codegen, module.Plan, EmitEnumSwitchTrapDefault, _calls,
			module.CheckedFfiEntries, _tbaa, resolvedPlan, module.PackageDependencies.Length > 0);
		mirEmitter.DeclareGenerated();
		_globalEmitter.EmitGlobals(module.Demand.Globals, mirEmitter.StaticDelegate);
		mirEmitter.Emit();
		_verifiedEmissionCompleted = true;

		return CompleteModule();
	}

	/// <summary>
	/// Resolves hosted absent defaults for direct emitter callers that do not
	/// supply final-link runtime inputs. Compile paths pass the resolved
	/// final plan and inputs from the verified link plan.
	/// </summary>
	/// <param name="module">Verified module whose target facts are resolved.</param>
	/// <returns>
	/// Default hosted runtime inputs for direct emission.
	/// </returns>
	private static FinalRuntimeInputs ResolveDefaultRuntimeInputs(VerifiedModule module)
	{
		if (!RuntimeTargetFacts.TryCreate(module.Target, module.Target.PointerBytes is 4 or 8, out var facts))
		{
			throw new InvalidOperationException("Verified module target facts are unavailable for final emission.");
		}

		return new FinalRuntimeInputs(RuntimeArtifactKind.Executable, RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Absent, PanicSelection.Absent, facts);
	}

	/// <summary>
	/// Keeps only runtime declarations compatible with the selected panic
	/// and allocator policy. Freestanding and non-hosted panic selections
	/// never declare hosted diagnostic or allocation fallbacks.
	/// </summary>
	/// <param name="runtime">Prepared runtime declarations.</param>
	/// <param name="inputs">Final runtime inputs.</param>
	/// <param name="plan">Runtime plan selecting panic and allocator bindings.</param>
	/// <returns>
	/// The filtered runtime declaration map.
	/// </returns>
	private static ImmutableDictionary<string, AbiSignaturePlan> FilterRuntimeDeclarations(
		ImmutableDictionary<string, AbiSignaturePlan> runtime, FinalRuntimeInputs inputs, RuntimePlanResolution plan)
	{
		var panic = plan.Bindings.FirstOrDefault(binding => binding.Family == RuntimeHookFamily.PanicHandler);
		var hostedPanic = panic is null || (panic.IsDefault && panic.Provider.HostedRuntime);
		var runtimeView = runtime;

		if (!hostedPanic)
		{
			runtimeView = runtimeView.RemoveRange(["puts", "exit"]);
		}

		var producerDeferred = plan.HasDeferredFinalLinkDemands && plan.Bindings.Length == 0;
		if (inputs.Environment == RuntimeEnvironmentKind.Freestanding || producerDeferred)
		{
			runtimeView = runtimeView.RemoveRange(["puts", "exit", "malloc", "free", "memset"]);
		}

		return runtimeView;
	}

	/// <summary>
	/// Finalizes debug metadata and runs optimization and verification before
	/// returning the printed module text.
	/// </summary>
	/// <returns>
	/// The textual LLVM module.
	/// </returns>
	private string CompleteModule()
	{
		// Finalize debug metadata before cloning, optimizing, or verifying the module.
		_debug?.Complete();

		var noOptimizedModule = _codegen.Module.Clone();
		_optimizer?.Optimize(_codegen.Module);
		_irVerifier?.VerifyModule(_codegen.Module, noOptimizedModule);
		noOptimizedModule.Dispose();

		return NormalizePrintedIr(_codegen.Module.PrintToString());
	}

	/// <summary>
	/// Removes LLVM 21-only parameter attributes that older external clang linkers
	/// cannot parse when they read the emitted textual IR.
	/// </summary>
	private static string NormalizePrintedIr(string ir)
	{
		return Regex.Replace(ir, @"\s+initializes\(\([^)]*\)(?:,\s*\([^)]*\))*\)", string.Empty);
	}

	/// <summary>
	/// Emits the shared <c>llvm.trap</c> call followed by <c>unreachable</c> for must-not-continue paths.
	/// </summary>
	private void EmitEnumSwitchTrapDefault()
	{
		if (_llvmTrap is null)
		{
			var trapFnType = LLVMTypeRef.CreateFunction(_llvmContext.VoidType, []);
			var existing = _codegen.Module.GetNamedFunction("llvm.trap");
			var trapFunction = existing.Handle == IntPtr.Zero
				? _codegen.Module.AddFunction("llvm.trap", trapFnType)
				: existing;
			_llvmTrap = (trapFnType, trapFunction);
		}

		_codegen.Builder.BuildCall2(_llvmTrap.Value.Type, _llvmTrap.Value.Func, Array.Empty<LLVMValueRef>(), "");
		_codegen.Builder.BuildUnreachable();
	}

	/// <summary>
	/// Returns the LLVM value type used for scalar native function parameters/returns.
	/// </summary>
	/// <param name="type">Cvolo semantic type to lower for FFI.</param>
	/// <returns>
	/// The LLVM value type used for the FFI parameter or return.
	/// </returns>
	private LLVMTypeRef GetFFIType(TypeSymbol type)
	{
		if (type.Equals(TypeSymbol.Bool))
		{
			return _llvmContext.Int1Type;
		}

		return _codegen.Types.Lower(type);
	}

	/// <summary>
	/// Releases the debug builder, LLVM builder, and module owned by this generator.
	/// </summary>
	public void Dispose()
	{
		_debug?.Dispose();
		_codegen.Builder.Dispose();
		_codegen.Module.Dispose();
		_llvmContext.Dispose();
	}
}
