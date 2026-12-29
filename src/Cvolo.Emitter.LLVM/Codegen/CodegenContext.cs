using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen;

/// <summary>
/// Owns verified physical LLVM emission state whose lifetime spans one
/// module emission session. It consumes only frozen physical contracts and
/// validated signatures; no semantic binding context is reachable here.
/// </summary>
internal sealed class CodegenContext
{
	/// <summary>
	/// Frozen physical contracts attached from the admitted module.
	/// </summary>
	private PreparedPhysicalContracts? _physicalContracts;

	/// <summary>
	/// Creates the module-lifetime context around the module's LLVM objects.
	/// Physical contracts are attached from the admitted module before use.
	/// </summary>
	/// <param name="llvmContext">LLVM context that owns the module and builder.</param>
	/// <param name="module">LLVM module being populated.</param>
	/// <param name="builder">Shared instruction builder for the emission session.</param>
	/// <param name="targetLayout">Target layout associated with the module.</param>
	/// <param name="debug">Optional debug-information helper.</param>
	public CodegenContext(LLVMContextRef llvmContext, LLVMModuleRef module, LLVMBuilderRef builder,
		TargetLayout targetLayout, DebugMetadata? debug = null)
	{
		LLVMContext = llvmContext;
		Module = module;
		Builder = builder;
		TargetLayout = targetLayout;
		Debug = debug;
		NativePointerBits = TargetLayout.ResolvePointerBits(module.DataLayout);
		Types = new LlvmTypeLowering(LlvmStructTypes, NativePointerBits, () => PhysicalContracts, llvmContext);
		AggregateLayout = new AggregateLayout(() => null, () => PhysicalContracts, () => true);
	}

	/// <summary>
	/// Attaches the frozen physical contracts from an admitted module.
	/// </summary>
	internal void AttachVerified(PreparedPhysicalContracts physicalContracts)
	{
		_physicalContracts = physicalContracts;
	}

	/// <summary>
	/// Native pointer width for the active LLVM data layout.
	/// </summary>
	public int NativePointerBits { get; }

	/// <summary>
	/// Native pointer width in bytes for the active LLVM data layout.
	/// </summary>
	public int NativePointerBytes => NativePointerBits / 8;

	/// <summary>
	/// Native LLVM context that owns the module and builder handles.
	/// </summary>
	public LLVMContextRef LLVMContext { get; }

	/// <summary>
	/// Void type owned by this emission session's LLVM context.
	/// </summary>
	public LLVMTypeRef VoidType
	{
		get => LLVMContext.VoidType;
	}

	/// <summary>
	/// One-bit integer type owned by this emission session's LLVM context.
	/// </summary>
	public LLVMTypeRef Int1Type
	{
		get => LLVMContext.Int1Type;
	}

	/// <summary>
	/// Eight-bit integer type owned by this emission session's LLVM context.
	/// </summary>
	public LLVMTypeRef Int8Type
	{
		get => LLVMContext.Int8Type;
	}

	/// <summary>
	/// Sixteen-bit integer type owned by this emission session's LLVM context.
	/// </summary>
	public LLVMTypeRef Int16Type
	{
		get => LLVMContext.Int16Type;
	}

	/// <summary>
	/// Thirty-two-bit integer type owned by this emission session's LLVM context.
	/// </summary>
	public LLVMTypeRef Int32Type
	{
		get => LLVMContext.Int32Type;
	}

	/// <summary>
	/// Sixty-four-bit integer type owned by this emission session's LLVM context.
	/// </summary>
	public LLVMTypeRef Int64Type
	{
		get => LLVMContext.Int64Type;
	}

	/// <summary>
	/// Single-precision floating-point type owned by this emission session's LLVM context.
	/// </summary>
	public LLVMTypeRef FloatType
	{
		get => LLVMContext.FloatType;
	}

	/// <summary>
	/// Double-precision floating-point type owned by this emission session's LLVM context.
	/// </summary>
	public LLVMTypeRef DoubleType
	{
		get => LLVMContext.DoubleType;
	}

	/// <summary>
	/// LLVM module currently being populated.
	/// </summary>
	public LLVMModuleRef Module { get; }

	/// <summary>
	/// Shared LLVM instruction builder for the active emission session.
	/// </summary>
	public LLVMBuilderRef Builder { get; }

	/// <summary>
	/// Computes the physical discriminator slot address of a tagged union.
	/// </summary>
	/// <param name="layout">Union storage layout.</param>
	/// <param name="address">Address of the union object.</param>
	/// <param name="name">Name assigned to the generated instruction.</param>
	/// <returns>
	/// Pointer to the union discriminator field.
	/// </returns>
	public LLVMValueRef GetUnionTagPointer(LLVMTypeRef layout, LLVMValueRef address, string name)
	{
		var indices = new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(Int32Type, 0),
			LLVMValueRef.CreateConstInt(Int32Type, 1)
		};

		return Builder.BuildGEP2(layout, address, indices, name);
	}

	/// <summary>
	/// Computes the address of a tagged union payload, which starts at the
	/// naturally aligned object address.
	/// </summary>
	/// <param name="layout">Union storage layout.</param>
	/// <param name="address">Address of the union object.</param>
	/// <param name="name">Name assigned to the generated instruction.</param>
	/// <returns>
	/// Pointer to the union payload field.
	/// </returns>
	public LLVMValueRef GetUnionPayloadPointer(LLVMTypeRef layout, LLVMValueRef address, string name)
	{
		var indices = new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(Int32Type, 0),
			LLVMValueRef.CreateConstInt(Int32Type, 0)
		};

		return Builder.BuildGEP2(layout, address, indices, name);
	}

	/// <summary>
	/// Target data-layout information associated with the current module.
	/// </summary>
	public TargetLayout TargetLayout { get; }

	/// <summary>
	/// Debug-information helper for this module, or null when not requested.
	/// </summary>
	public DebugMetadata? Debug { get; }

	/// <summary>
	/// True when this emission session produces debug information.
	/// </summary>
	public bool DebugEnabled => Debug is not null;

	/// <summary>
	/// Converts a source span into 1-based line and column using the supplied
	/// diagnostic context, or returns false when none is available.
	/// </summary>
	/// <param name="span">Source span to convert.</param>
	/// <param name="line">One-based line number.</param>
	/// <param name="column">One-based column number.</param>
	/// <returns>
	/// True when a diagnostic context is available to resolve the span.
	/// </returns>
	public bool TryGetCoordinates(TextSpan span, out uint line, out uint column)
	{
		if (CompilationContext is null)
		{
			line = 0;
			column = 0;

			return false;
		}

		var (resolvedLine, resolvedColumn) = CompilationContext.GetCoordinates(span.Start);
		line = (uint)Math.Max(1, resolvedLine);
		column = (uint)Math.Max(1, resolvedColumn);

		return true;
	}

	/// <summary>
	/// Diagnostic context associated with the emission session, when present.
	/// </summary>
	public CompilationContext? CompilationContext { get; set; }

	/// <summary>
	/// Exact physical contracts published by the admitted module.
	/// </summary>
	internal PreparedPhysicalContracts PhysicalContracts
	{
		get
		{
			return _physicalContracts
				?? throw new InvalidOperationException("Verified emission has no physical contracts.");
		}
	}

	/// <summary>
	/// Transport target selected by the verified physical contracts.
	/// </summary>
	internal TargetContext SemanticTarget
	{
		get => PhysicalContracts.Target;
	}

	/// <summary>
	/// Reads a physical signature transport without any source fallback.
	/// </summary>
	/// <param name="returnType">Semantic return type.</param>
	/// <param name="parameters">Semantic parameter types.</param>
	/// <param name="kind">Calling convention category.</param>
	/// <param name="callingConvention">Optional explicit calling convention.</param>
	/// <param name="isVariadic">Whether the callable is variadic.</param>
	/// <param name="plan">Physical ABI plan.</param>
	/// <returns>
	/// True when a matching physical ABI plan exists.
	/// </returns>
	internal bool TryGetAbi(TypeSymbol returnType, IReadOnlyList<TypeSymbol> parameters, AbiSignatureKind kind,
		string? callingConvention, bool isVariadic, out AbiSignaturePlan plan)
	{
		return PhysicalContracts.TryGetAbi(returnType, parameters, kind, callingConvention, isVariadic, out plan);
	}

	/// <summary>
	/// Compares a native callable signature with its realized declaration.
	/// </summary>
	/// <param name="declaration">Prepared declaration ABI plan.</param>
	/// <param name="callable">Source callable symbol.</param>
	/// <returns>
	/// True when the callable's physical signature matches the declaration.
	/// </returns>
	internal bool MatchesNativeCallable(AbiSignaturePlan declaration, FunctionSymbol callable)
	{
		var parameters = callable.Parameters
			.Select(parameter => parameter.Type)
			.ToArray();
		var hasExpected = TryGetAbi(callable.ReturnType, parameters, AbiSignatureKind.Native,
			callable.CallingConvention, callable.IsVariadic, out var expected);

		return hasExpected
			&& declaration.IsCompatibleWith(expected);
	}

	/// <summary>
	/// Module-wide LLVM function/value registry keyed by resolved symbol names.
	/// </summary>
	public Dictionary<string, LLVMValueRef> Globals { get; } = [];

	/// <summary>
	/// LLVM function signatures keyed by resolved function name.
	/// </summary>
	public Dictionary<string, LLVMTypeRef> FunctionTypes { get; } = [];

	/// <summary>
	/// LLVM aggregate storage keyed by canonical semantic identity.
	/// </summary>
	public Dictionary<TypeIdentity, LLVMTypeRef> LlvmStructTypes { get; } = [];

	/// <summary>
	/// Selected semantic parameter types for emitted functions.
	/// </summary>
	public Dictionary<string, List<TypeSymbol>> FunctionParameterTypes { get; } = [];

	/// <summary>
	/// Selected semantic return type for each emitted function.
	/// </summary>
	public Dictionary<string, TypeSymbol> FunctionReturnTypes { get; } = [];

	/// <summary>
	/// Target-specific native ABI plans keyed by emitted function name.
	/// </summary>
	public Dictionary<string, NativeAbiFunctionPlan> NativeAbiFunctionPlans { get; } = [];

	/// <summary>
	/// LLVM storage for module-level Cvolo globals.
	/// </summary>
	public Dictionary<string, LLVMValueRef> GlobalVariables { get; } = [];

	/// <summary>
	/// Semantic type for each module-level Cvolo global.
	/// </summary>
	public Dictionary<string, TypeSymbol> GlobalVariableTypes { get; } = [];

	/// <summary>
	/// Shared semantic-type to internal-LLVM-type lowering service.
	/// </summary>
	public LlvmTypeLowering Types { get; }

	/// <summary>
	/// Shared aggregate layout helpers backed by physical contracts.
	/// </summary>
	public AggregateLayout AggregateLayout { get; }
}
