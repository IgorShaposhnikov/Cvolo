using Cvolo.Analysis;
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
	private readonly CodegenContext _codegen;
	private readonly DeclarationEmitter _declarations;
	private readonly GlobalEmitter _globalEmitter;
	private readonly IReadOnlySet<string>? _definedGlobalNames;
	private readonly CallEmitter _calls;
	private readonly ILLVMOptimizer? _optimizer;
	private readonly IRVerifier? _irVerifier;
	private readonly DebugMetadata? _debug;
	private readonly TbaaMetadata? _tbaa;
	private readonly bool _checkedFfiBounds;
	private bool _verifiedEmissionCompleted;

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

	public CodeGenerator(string moduleName, TargetLayout targetLayout, ILLVMOptimizer? optimizer = null, IRVerifier? irVerifier = null,
		bool enableTbaa = true, bool checkedFfiBounds = false, IReadOnlySet<string>? definedGlobalNames = null,
		DebugInfoOptions? debugInfo = null, string? targetTriple = null)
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
		_tbaa = enableTbaa ? new TbaaMetadata(llvmContext, _codegen.AggregateLayout) : null;
		_declarations = new DeclarationEmitter(_codegen, GetFFIType, definedGlobalNames);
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
	public LLVMModuleRef Module => _codegen.Module;

	/// <summary>
	/// Indicates that emission completed through the verified physical route
	/// without attaching source binding maps or prepared source wrappers.
	/// </summary>
	internal bool VerifiedSemanticMapsDetached => _verifiedEmissionCompleted;

	/// <summary>
	/// Emits all declarations, globals, and verified function bodies, then
	/// runs the configured optimization and verification pipeline and
	/// returns the final LLVM IR text.
	/// </summary>
	public string Emit(VerifiedModule module, CompilationContext context, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(module);
		ArgumentNullException.ThrowIfNull(context);
		cancellationToken.ThrowIfCancellationRequested();
		if (_checkedFfiBounds != module.CheckedFfiBounds)
			throw new InvalidOperationException("Verified module checked-FFI policy differs from the emitter policy.");

		module.ValidateForEmission(_codegen.Module.Target, _codegen.NativePointerBytes,
			_codegen.Module.DataLayout, _definedGlobalNames, cancellationToken);
		_codegen.AttachVerified(module.PhysicalContracts);
		_codegen.CompilationContext = context;

		_declarations.DeclareRuntimeSupport(module.Boundaries.Runtime);
		_declarations.DeclareAggregateTypes(module.PhysicalContracts);
		_declarations.DeclarePreparedSignatures(module.Demand.Signatures, module.Boundaries);
		var mirEmitter = new MirScalarBodyEmitter(_codegen, module.Plan, EmitEnumSwitchTrapDefault, _calls, module.CheckedFfiEntries, _tbaa);
		mirEmitter.DeclareGenerated();
		_globalEmitter.EmitGlobals(module.Demand.Globals, mirEmitter.StaticDelegate);
		mirEmitter.Emit();
		_verifiedEmissionCompleted = true;
		return CompleteModule();
	}

	/// <summary>
	/// Finalizes debug metadata and runs optimization and verification before
	/// returning the printed module text.
	/// </summary>
	private string CompleteModule()
	{
		// Finalize debug metadata before cloning, optimizing, or verifying the module.
		_debug?.Complete();

		var noOptimizedModule = _codegen.Module.Clone();
		_optimizer?.Optimize(_codegen.Module);
		_irVerifier?.VerifyModule(_codegen.Module, noOptimizedModule);
		noOptimizedModule.Dispose();
		return _codegen.Module.PrintToString();
	}

	/// <summary>
	/// Emits the shared <c>llvm.trap</c> call followed by <c>unreachable</c> for must-not-continue paths.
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
	/// </summary>
	private LLVMTypeRef GetFFIType(TypeSymbol type)
	{
		if (type is not null && type.Equals(TypeSymbol.Bool))
			return LLVMTypeRef.Int1;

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
	}
}
