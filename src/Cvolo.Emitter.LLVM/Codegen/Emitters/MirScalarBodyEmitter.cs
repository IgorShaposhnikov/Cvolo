using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Realizes admitted scalar, detached aggregate and borrowed MIR operations. No source
/// expression, name lookup, overload lookup or AST control-flow lowering is used. All branches,
/// operands and phi incoming values are taken from the exact strict graph; source spellings reach
/// emission only through frozen presentation labels on admitted locals and blocks.
/// </summary>
internal sealed class MirScalarBodyEmitter(CodegenContext codegen, MirScalarModulePlan plan, Action emitTrap, CallEmitter calls,
	IReadOnlyDictionary<MirBody, ImmutableArray<int>>? checkedFfiEntries = null, TbaaMetadata? tbaa = null,
	RuntimePlanResolution? runtimePlan = null, bool forcePlanAdapters = false)
{
	/// <summary>
	/// The active LLVM IR builder used to append instructions to the current block.
	/// </summary>
	private LLVMBuilderRef Builder
	{
		get => codegen.Builder;
	}

	/// <summary>
	/// Lowers native ABI aggregate transports for parameters, results, and call sites.
	/// </summary>
	private readonly NativeAbiAggregateLowering _nativeAggregates = new(codegen, type => codegen.Types.Lower(type));

	/// <summary>
	/// The resolved runtime hook plan, or <see langword="null"/> when runtime hooks are unresolved.
	/// </summary>
	private readonly RuntimePlanResolution? _runtimePlan = runtimePlan;

	/// <summary>
	/// The cached aligned sentinel backing zero-sized owners and dynamic zero-sized arrays.
	/// </summary>
	private LLVMValueRef? _zstSentinel;

	/// <summary>
	/// The cached module-level allocator adapter function, or <see langword="null"/> until materialized.
	/// </summary>
	private LLVMValueRef? _allocatorAdapter;

	/// <summary>
	/// The cached module-level deallocator adapter function, or <see langword="null"/> until materialized.
	/// </summary>
	private LLVMValueRef? _deallocatorAdapter;

	/// <summary>
	/// The cached panic adapter entry type and function, or <see langword="null"/> until materialized.
	/// </summary>
	private (LLVMTypeRef Type, LLVMValueRef Func)? _panicEntry;

	/// <summary>
	/// The cached growable string interpolation sink function, or <see langword="null"/> until materialized.
	/// </summary>
	private LLVMValueRef? _interpolationSink;

	/// <summary>
	/// The cached static empty string literal, or <see langword="null"/> until materialized.
	/// </summary>
	private LLVMValueRef? _emptyStringLiteral;

	/// <summary>
	/// The next ordinal used to name static string literals emitted into the module.
	/// </summary>
	private int _stringLiteralOrdinal;

	/// <summary>
	/// Declares all verified generated callables before encoding any
	/// static relocation or emitting a body that forms a delegate.
	/// </summary>
	internal void DeclareGenerated()
	{
		foreach (var body in plan.Bodies.Where(body => body.Abi.HasHiddenContext))
		{
			var type = InternalAbiLowering.Build(codegen, body.Abi);
			var function = codegen.Module.AddFunction(body.Name, type);
			function.Linkage = LLVMLinkage.LLVMInternalLinkage;
			codegen.Globals.Add(body.Name, function);
			codegen.FunctionTypes.Add(body.Name, type);
		}
	}

	/// <summary>
	/// Builds the static delegate value that forwards to the selected static target.
	/// </summary>
	internal LLVMValueRef StaticDelegate(PreparedGlobalStorage global)
	{
		var target = plan.StaticForwarders[global.QualifiedName];
		var pointer = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);

		return LlvmContextTypes.ConstStruct(codegen.LLVMContext, [codegen.Globals[target.Name], LLVMValueRef.CreateConstNull(pointer)], false);
	}

	/// <summary>
	/// Reports whether any admitted body contains a trap or a heap or formatting fail-stop edge.
	/// </summary>
	private bool NeedsSharedPanicEntry()
	{
		if (checkedFfiEntries is { Count: > 0 })
			return true;

		foreach (var body in plan.Bodies)
		{
			foreach (var block in body.Graph.Blocks)
			{
				if (block.Terminator is MirTrap)
					return true;

				if (block.Instructions.Any(instruction => instruction is MirHeapReserve or MirFormatStringFinish))
				{
					return true;
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Forces every resolved runtime plan adapter to be emitted even when the default provider omits it.
	/// </summary>
	private readonly bool _forcePlanAdapters = forcePlanAdapters;

	/// <summary>
	/// Reports whether the resolved runtime plan defers final link demands until its bindings are supplied.
	/// </summary>
	private bool RuntimeDeferred
	{
		get
		{
			if (_runtimePlan is not { HasDeferredFinalLinkDemands: true } deferred)
			{
				return false;
			}

			return deferred.Bindings.Length == 0;
		}
	}

	/// <summary>
	/// Looks up the resolved binding for the requested runtime hook family.
	/// </summary>
	private RuntimeProviderBinding? BindingFor(RuntimeHookFamily family)
	{
		return _runtimePlan?.Bindings.FirstOrDefault(candidate => candidate.Family == family);
	}

	/// <summary>
	/// Emits the single allocation-free panic adapter entry selected by the
	/// final runtime plan. Hosted defaults retain diagnostics and exit;
	/// freestanding target traps emit only llvm.trap and unreachable; an
	/// explicit handler is called with a verified fail-stop trap after it
	/// and is never annotated noreturn when it can return.
	/// </summary>
	private void EnsureSharedPanicEntry()
	{
		if (_panicEntry is not null)
			return;

		var pointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
		var usizeType = codegen.LLVMContext.GetIntType((uint)codegen.NativePointerBits);
		var functionType = LLVMTypeRef.CreateFunction(codegen.VoidType,
			[codegen.Int32Type, pointerType, usizeType, pointerType, usizeType], false);
		var symbol = RuntimeRequirementCollector.PanicAdapterSymbol;
		var existing = codegen.Module.GetNamedFunction(symbol);
		var function = existing.Handle == IntPtr.Zero
			? codegen.Module.AddFunction(symbol, functionType)
			: existing;

		if (codegen.Module.GetNamedFunction(symbol).Handle == IntPtr.Zero)
			throw new InvalidOperationException("Shared panic entry could not be materialized.");

		if (!codegen.Globals.ContainsKey(symbol))
		{
			codegen.Globals[symbol] = function;
		}

		if (!codegen.FunctionTypes.ContainsKey(symbol))
		{
			codegen.FunctionTypes[symbol] = functionType;
		}

		_panicEntry = (functionType, function);

		if (RuntimeDeferred)
			return;

		var panicBuilder = LLVMBuilderRef.Create(codegen.LLVMContext);
		var entry = codegen.LLVMContext.AppendBasicBlock(function, "panic.v1.entry");
		panicBuilder.PositionAtEnd(entry);
		var binding = BindingFor(RuntimeHookFamily.PanicHandler);
		var isHostedDefault = binding is null;

		if (binding is not null)
		{
			isHostedDefault = binding.IsDefault
				&& binding.Provider.HostedRuntime;
		}

		if (isHostedDefault)
		{
			if (codegen.Globals.TryGetValue("puts", out var putsFunction))
			{
				if (codegen.FunctionTypes.TryGetValue("puts", out var putsType))
				{
					var blank = panicBuilder.BuildGlobalStringPtr("", "panic_diag_blank");
					var header = panicBuilder.BuildGlobalStringPtr("\u001b[33m[Runtime Error]:\u001b[0m", "panic_diag_header");
					var lines = new[] { blank, header, function.GetParam(1), blank };

					foreach (var line in lines)
					{
						panicBuilder.BuildCall2(putsType, putsFunction, new[] { line }, "mir_panic_puts");
					}
				}
			}

			if (codegen.Globals.TryGetValue("exit", out var exitFunction))
			{
				if (codegen.FunctionTypes.TryGetValue("exit", out var exitType))
				{
					panicBuilder.BuildCall2(exitType, exitFunction,
						new[] { LLVMValueRef.CreateConstInt(codegen.Int32Type, 1) }, "");
				}
			}
		}
		else if (!binding!.IsTargetTrap)
		{
			var provider = LocateExplicitProvider(binding.Provider, RuntimeHookFamily.PanicHandler);
			panicBuilder.BuildCall2(provider.Type, provider.Function,
				new LLVMValueRef[]
				{
					function.GetParam(0), function.GetParam(1), function.GetParam(2),
					function.GetParam(3), function.GetParam(4)
				}, "");
		}

		var trapType = LLVMTypeRef.CreateFunction(codegen.VoidType, [], false);
		var trapExisting = codegen.Module.GetNamedFunction("llvm.trap");
		var trapFunction = trapExisting.Handle == IntPtr.Zero
			? codegen.Module.AddFunction("llvm.trap", trapType)
			: trapExisting;
		panicBuilder.BuildCall2(trapType, trapFunction, Array.Empty<LLVMValueRef>(), "");
		panicBuilder.BuildUnreachable();
	}

	/// <summary>
	/// Resolves the explicit runtime provider function from its identity, definition identity, or simple name.
	/// </summary>
	private (LLVMTypeRef Type, LLVMValueRef Function) LocateExplicitProvider(RuntimeProviderReference provider,
		RuntimeHookFamily family)
	{
		var candidates = new List<string> { provider.ProviderIdentity };

		if (!string.IsNullOrWhiteSpace(provider.Definition?.ProviderIdentity))
		{
			candidates.Add(provider.Definition.ProviderIdentity);
		}

		var simpleName = provider.ProviderIdentity.Split(['.', ':', '/'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
		if (!string.IsNullOrWhiteSpace(simpleName))
		{
			candidates.Add(simpleName);
		}

		foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
		{
			if (!codegen.Globals.TryGetValue(candidate, out var function))
				continue;

			if (!codegen.FunctionTypes.TryGetValue(candidate, out var type))
				continue;

			ValidateProviderAbi(provider, family, type);

			return (type, function);
		}

		var message = $"Explicit {family} provider '{provider.ProviderIdentity}' has no linked definition at emission.";

		throw new InvalidOperationException(message);
	}

	/// <summary>
	/// Verifies that the resolved explicit provider has the versioned hook return and parameter shape.
	/// </summary>
	private unsafe void ValidateProviderAbi(RuntimeProviderReference provider, RuntimeHookFamily family, LLVMTypeRef type)
	{
		if (type.Kind != LLVMTypeKind.LLVMFunctionTypeKind)
		{
			var message = $"Explicit {family} provider '{provider.ProviderIdentity}' has an ABI mismatch: symbol is not a function.";

			throw new InvalidOperationException(message);
		}

		var pointerKind = LLVMTypeKind.LLVMPointerTypeKind;
		var integerKind = LLVMTypeKind.LLVMIntegerTypeKind;
		var voidKind = LLVMTypeKind.LLVMVoidTypeKind;
		var integerWidth = (uint)codegen.NativePointerBits;
		var returnType = type.ReturnType;
		var expectedCount = family switch
		{
			RuntimeHookFamily.DefaultAllocator => 2,
			RuntimeHookFamily.DefaultDeallocator => 3,
			RuntimeHookFamily.PanicHandler => 5,
			_ => -1
		};
		var returnValid = family switch
		{
			RuntimeHookFamily.DefaultAllocator => returnType.Kind == pointerKind,
			RuntimeHookFamily.DefaultDeallocator => returnType.Kind == voidKind,
			RuntimeHookFamily.PanicHandler => returnType.Kind == voidKind,
			_ => false
		};
		var parameterCount = type.ParamTypesCount;
		var parametersValid = parameterCount == (uint)expectedCount;
		if (!returnValid || !parametersValid)
		{
			var message = $"Explicit {family} provider '{provider.ProviderIdentity}' has an ABI mismatch with the versioned hook signature.";

			throw new InvalidOperationException(message);
		}
	}

	/// <summary>
	/// Checks whether the panic adapter parameter at the supplied index matches the versioned hook signature.
	/// </summary>
	private static bool IsPanicParameter(LLVMTypeRef parameter, int index, LLVMTypeKind pointerKind,
		LLVMTypeKind integerKind, uint integerWidth)
	{
		return index switch
		{
			0 => parameter.Kind == integerKind && parameter.IntWidth == 32,
			1 => parameter.Kind == pointerKind,
			2 => parameter.Kind == integerKind && parameter.IntWidth == integerWidth,
			3 => parameter.Kind == pointerKind,
			4 => parameter.Kind == integerKind && parameter.IntWidth == integerWidth,
			_ => false
		};
	}

	/// <summary>
	/// Emits the module-level allocator adapter required by the resolved plan when it is missing.
	/// </summary>
	private void EnsurePlanAllocatorAdapter()
	{
		if (_allocatorAdapter is not null || RuntimeDeferred)
			return;

		var binding = BindingFor(RuntimeHookFamily.DefaultAllocator);
		if (binding is null)
			return;

		var pointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
		var usizeInteger = codegen.Int64Type;
		var functionType = LLVMTypeRef.CreateFunction(pointerType, [usizeInteger, usizeInteger], false);
		var adapter = codegen.Module.AddFunction(RuntimeRequirementCollector.AllocatorAdapterSymbol, functionType);
		codegen.Globals[RuntimeRequirementCollector.AllocatorAdapterSymbol] = adapter;
		codegen.FunctionTypes[RuntimeRequirementCollector.AllocatorAdapterSymbol] = functionType;
		_allocatorAdapter = adapter;
		var builder = LLVMBuilderRef.Create(codegen.LLVMContext);
		var entry = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.v1.entry");
		builder.PositionAtEnd(entry);

		if (!binding.IsDefault && !binding.Provider.HostedRuntime)
		{
			var provider = LocateExplicitProvider(binding.Provider, RuntimeHookFamily.DefaultAllocator);
			var forwarded = builder.BuildCall2(provider.Type, provider.Function,
				new[] { adapter.GetParam(0), adapter.GetParam(1) }, "allocator.provider_call");
			builder.BuildRet(forwarded);

			return;
		}

		var size = adapter.GetParam(0);
		var alignment = adapter.GetParam(1);
		var zero = LLVMValueRef.CreateConstInt(usizeInteger, 0);
		var nullValue = LLVMValueRef.CreateConstNull(pointerType);
		var directMax = (ulong)(codegen.NativePointerBytes == 8 ? 16 : 8);
		var alignmentIsZero = builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, alignment, zero, "allocator.alignment_zero");
		var alignmentMinusOne = builder.BuildSub(alignment, LLVMValueRef.CreateConstInt(usizeInteger, 1), "allocator.alignment_minus_one");
		var alignmentBits = builder.BuildAnd(alignment, alignmentMinusOne, "allocator.alignment_mask");
		var alignmentInvalid = builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, alignmentBits, zero, "allocator.alignment_invalid");
		var alignmentTooLarge = builder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, alignment,
			LLVMValueRef.CreateConstInt(usizeInteger, 1UL << 28), "allocator.alignment_overflow");
		var rejectAlignment = builder.BuildOr(builder.BuildOr(alignmentIsZero, alignmentInvalid, "allocator.alignment_bad"),
			alignmentTooLarge, "allocator.alignment_rejected");
		var rejectSize = builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, size, zero, "allocator.size_zero");
		var reject = builder.BuildOr(rejectAlignment, rejectSize, "allocator.rejected");
		var invalidBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.invalid");
		var validBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.valid");
		builder.BuildCondBr(reject, invalidBlock, validBlock);
		builder.PositionAtEnd(invalidBlock);
		builder.BuildRet(nullValue);
		builder.PositionAtEnd(validBlock);
		var direct = builder.BuildICmp(LLVMIntPredicate.LLVMIntULE, alignment,
			LLVMValueRef.CreateConstInt(usizeInteger, directMax), "allocator.alignment_direct");
		var directBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.direct");
		var alignedBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned");
		builder.BuildCondBr(direct, directBlock, alignedBlock);
		var pointerSize = LLVMValueRef.CreateConstInt(usizeInteger, (ulong)codegen.NativePointerBytes);
		var uintMax = LLVMValueRef.CreateConstInt(usizeInteger, uint.MaxValue);
		var mallocParameter = codegen.Types.Lower(codegen.FunctionParameterTypes["malloc"].Single());

		// <summary>
		// Calls malloc for the requested byte count, trapping through a checked truncation when the platform accepts 32-bit sizes.
		// </summary>
		LLVMValueRef CallMalloc(LLVMBuilderRef target, LLVMValueRef requested)
		{
			if (mallocParameter == codegen.Int32Type)
			{
				var tooBig = target.BuildICmp(LLVMIntPredicate.LLVMIntUGT, requested, uintMax, "allocator.malloc_size_overflow");
				var fitsBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.malloc_fits");
				var overflowBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.malloc_overflow");
				target.BuildCondBr(tooBig, overflowBlock, fitsBlock);
				target.PositionAtEnd(overflowBlock);
				target.BuildRet(nullValue);
				target.PositionAtEnd(fitsBlock);
				requested = target.BuildTrunc(requested, codegen.Int32Type, "allocator.malloc_size_native");
			}

			return target.BuildCall2(codegen.FunctionTypes["malloc"], codegen.Globals["malloc"],
				new[] { requested }, "allocator.malloc_call");
		}

		builder.PositionAtEnd(directBlock);
		builder.BuildRet(CallMalloc(builder, size));
		builder.PositionAtEnd(alignedBlock);
		var headerExtra = builder.BuildAdd(alignment, pointerSize, "allocator.header_extra");
		var maxSize = builder.BuildSub(LLVMValueRef.CreateConstInt(usizeInteger, ulong.MaxValue), headerExtra, "allocator.max_size");
		var sizeOverflow = builder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, size, maxSize, "allocator.aligned_size_overflow");
		var overflowAlignedBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned_overflow");
		var totalBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned_total");
		builder.BuildCondBr(sizeOverflow, overflowAlignedBlock, totalBlock);
		builder.PositionAtEnd(overflowAlignedBlock);
		builder.BuildRet(nullValue);
		builder.PositionAtEnd(totalBlock);
		var total = builder.BuildAdd(size, headerExtra, "allocator.aligned_bytes");
		var raw = CallMalloc(builder, total);
		var rawIsNull = builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, raw, nullValue, "allocator.raw_null");
		var failedBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned_failed");
		var storeBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned_store");
		builder.BuildCondBr(rawIsNull, failedBlock, storeBlock);
		builder.PositionAtEnd(failedBlock);
		builder.BuildRet(nullValue);
		builder.PositionAtEnd(storeBlock);
		var rawInt = builder.BuildPtrToInt(raw, usizeInteger, "allocator.raw_integer");
		var offset = builder.BuildAdd(rawInt, pointerSize, "allocator.align_offset");
		var roundedOffset = builder.BuildAdd(offset, alignmentMinusOne, "allocator.align_round_add");
		var invertedMask = builder.BuildNot(alignmentMinusOne, "allocator.align_inverse_mask");
		var alignedInt = builder.BuildAnd(roundedOffset, invertedMask, "allocator.aligned_integer");
		var alignedPointer = builder.BuildIntToPtr(alignedInt, pointerType, "allocator.aligned_pointer");
		var headerPointer = builder.BuildGEP2(codegen.Int8Type, alignedPointer,
			new[] { builder.BuildSub(zero, pointerSize, "allocator.header_offset") }, "allocator.header_pointer");
		var pointerSlotType = LLVMTypeRef.CreatePointer(pointerType, 0);
		builder.BuildStore(raw, builder.BuildBitCast(headerPointer, pointerSlotType, "allocator.header_slot"));
		builder.BuildRet(alignedPointer);
	}

	/// <summary>
	/// Emits the module-level deallocator adapter required by the resolved plan when it is missing.
	/// </summary>
	private void EnsurePlanDeallocatorAdapter()
	{
		if (_deallocatorAdapter is not null || RuntimeDeferred)
			return;

		var binding = BindingFor(RuntimeHookFamily.DefaultDeallocator);
		if (binding is null)
			return;

		var pointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
		var usizeInteger = codegen.Int64Type;
		var functionType = LLVMTypeRef.CreateFunction(codegen.VoidType, [pointerType, usizeInteger, usizeInteger], false);
		var adapter = codegen.Module.AddFunction(RuntimeRequirementCollector.DeallocatorAdapterSymbol, functionType);
		codegen.Globals[RuntimeRequirementCollector.DeallocatorAdapterSymbol] = adapter;
		codegen.FunctionTypes[RuntimeRequirementCollector.DeallocatorAdapterSymbol] = functionType;
		_deallocatorAdapter = adapter;
		var builder = LLVMBuilderRef.Create(codegen.LLVMContext);
		var entry = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.v1.entry");
		builder.PositionAtEnd(entry);

		if (!binding.IsDefault && !binding.Provider.HostedRuntime)
		{
			var provider = LocateExplicitProvider(binding.Provider, RuntimeHookFamily.DefaultDeallocator);
			builder.BuildCall2(provider.Type, provider.Function,
				new[] { adapter.GetParam(0), adapter.GetParam(1), adapter.GetParam(2) }, "");
			builder.BuildRetVoid();

			return;
		}

		var address = adapter.GetParam(0);
		var alignment = adapter.GetParam(2);
		var nullValue = LLVMValueRef.CreateConstNull(pointerType);
		var isNull = builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, address, nullValue, "deallocator.null");
		var done = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.done");
		var release = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.release");
		builder.BuildCondBr(isNull, done, release);
		builder.PositionAtEnd(done);
		builder.BuildRetVoid();
		builder.PositionAtEnd(release);
		var directMax = (ulong)(codegen.NativePointerBytes == 8 ? 16 : 8);
		var direct = builder.BuildICmp(LLVMIntPredicate.LLVMIntULE, alignment,
			LLVMValueRef.CreateConstInt(usizeInteger, directMax), "deallocator.direct_alignment");
		var directBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.direct");
		var alignedBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.aligned");
		builder.BuildCondBr(direct, directBlock, alignedBlock);
		builder.PositionAtEnd(directBlock);
		builder.BuildCall2(codegen.FunctionTypes["free"], codegen.Globals["free"], new[] { address }, "");
		builder.BuildRetVoid();
		builder.PositionAtEnd(alignedBlock);
		var pointerSize = LLVMValueRef.CreateConstInt(usizeInteger, (ulong)codegen.NativePointerBytes);
		var headerPointer = builder.BuildGEP2(codegen.Int8Type, address,
			new[] { builder.BuildSub(LLVMValueRef.CreateConstInt(usizeInteger, 0), pointerSize, "deallocator.header_offset") }, "deallocator.header_pointer");
		var pointerSlotType = LLVMTypeRef.CreatePointer(pointerType, 0);
		var raw = builder.BuildLoad2(pointerType,
			builder.BuildBitCast(headerPointer, pointerSlotType, "deallocator.header_slot"), "deallocator.raw");
		builder.BuildCall2(codegen.FunctionTypes["free"], codegen.Globals["free"], new[] { raw }, "");
		builder.BuildRetVoid();
	}

	/// <summary>
	/// Calls the shared panic adapter with an optional source location and static diagnostic text.
	/// </summary>
	private void EmitSharedPanicEntryCall(MirPanicPayload payload, uint line, uint column)
	{
		var entry = EnsurePanicEntryValue();
		var reason = LLVMValueRef.CreateConstInt(codegen.Int32Type, (ulong)(int)payload.Reason);
		var pointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
		var usizeType = codegen.LLVMContext.GetIntType((uint)codegen.NativePointerBits);
		var diagnostic = payload.StaticDiagnostic is { Length: > 0 } text
			? $"\u001b[90m  1. [Line {line}, Col {column}]: {text}\u001b[0m"
			: string.Empty;
		LLVMValueRef message;
		ulong messageLength;

		if (diagnostic.Length > 0)
		{
			message = Builder.BuildGlobalStringPtr(diagnostic, "mir_panic_payload");
			messageLength = (ulong)Encoding.UTF8.GetByteCount(diagnostic);
		}
		else
		{
			message = LLVMValueRef.CreateConstNull(pointerType);
			messageLength = 0;
		}

		var location = LLVMValueRef.CreateConstNull(pointerType);
		var args = new[]
		{
			reason, message, LLVMValueRef.CreateConstInt(usizeType, messageLength),
			location, LLVMValueRef.CreateConstInt(usizeType, 0)
		};
		Builder.BuildCall2(entry.Type, entry.Func, args, "");
	}

	/// <summary>
	/// Returns the shared panic adapter entry, materializing it on first use.
	/// </summary>
	private (LLVMTypeRef Type, LLVMValueRef Func) EnsurePanicEntryValue()
	{
		if (_panicEntry is null)
		{
			EnsureSharedPanicEntry();
		}

		return _panicEntry!.Value;
	}

	/// <summary>
	/// Calls the shared panic adapter with the debug location of the originating MIR instruction.
	/// </summary>
	private void EmitSharedPanicEntryCall(MirPanicPayload payload, HirOrigin origin, MirScalarModulePlan.Body body)
	{
		uint line = 0;
		uint column = 0;

		if (body.Debug.Locations.TryGetValue(origin, out var location))
		{
			line = location.Line;
			column = location.Column;
		}

		EmitSharedPanicEntryCall(payload, line, column);
	}

	/// <summary>
	/// Emits every admitted MIR body after validating effect revisions, native transports, and declared signatures.
	/// </summary>
	internal void Emit()
	{
		foreach (var body in plan.Bodies)
		{
			if (!MatchesEffectRevision(body))
			{
				var message = "MIR body cleanup plan does not match the admitted effect revision; the emitter cannot override it.";

				throw new InvalidOperationException(message);
			}
		}

		if (plan.Formatter is { } formatter)
		{
			calls.Formatting.UsePreparedFormatter(formatter);
		}

		foreach (var target in plan.NativeTargets.Values)
		{
			if (!MatchesNativeTransport(target))
			{
				throw new InvalidOperationException("Declared native transport differs from the prepared MIR ABI.");
			}
		}

		// Check every declared physical signature before creating a body.
		foreach (var body in plan.Bodies)
		{
			var native = codegen.NativeAbiFunctionPlans.GetValueOrDefault(body.Name);
			var isExpectedAbiKind = native is null;

			if (body.Abi.Kind == AbiSignatureKind.Native)
			{
				isExpectedAbiKind = native is not null
					&& body.Abi.IsCompatibleWith(native.SemanticPlan);
			}

			if (!isExpectedAbiKind)
			{
				throw new InvalidOperationException("Declared body ABI kind differs from the exact prepared callable.");
			}

			var hasDeclaredTransport = codegen.Globals.ContainsKey(body.Name);
			if (hasDeclaredTransport)
			{
				hasDeclaredTransport = codegen.FunctionTypes.TryGetValue(body.Name, out var actual)
					&& actual.Equals(native is not null ? native.CreateFunctionType() : InternalAbiLowering.Build(codegen, body.Abi));
			}

			if (!hasDeclaredTransport)
			{
				throw new InvalidOperationException("Declared LLVM transport differs from the admitted MIR signature.");
			}
		}

		if (!RuntimeDeferred && _runtimePlan is { } resolvedPlan)
		{
			foreach (var binding in resolvedPlan.Bindings)
			{
				var emitUnused = _forcePlanAdapters || !binding.IsDefault;

				switch (binding.Family)
				{
					case RuntimeHookFamily.DefaultAllocator when emitUnused:
						EnsurePlanAllocatorAdapter();

						break;
					case RuntimeHookFamily.DefaultDeallocator when emitUnused:
						EnsurePlanDeallocatorAdapter();

						break;
					case RuntimeHookFamily.PanicHandler:
						EnsureSharedPanicEntry();

						break;
				}
			}
		}

		if (NeedsSharedPanicEntry())
		{
			EnsureSharedPanicEntry();
		}

		foreach (var body in plan.Bodies)
		{
			EmitBody(body);
		}

		// <summary>
		// Checks that the body's admitted effect revision still matches its graph and cleanup contract.
		// </summary>
		bool MatchesEffectRevision(MirScalarModulePlan.Body body)
		{
			if (body.EffectRevision is not { } effect)
			{
				return false;
			}

			if (!effect.Matches(body.Graph))
			{
				return false;
			}

			return MirEffectRevisionBoundary.MatchesCleanupContract(body.Graph, body.Effects, effect);
		}

		// <summary>
		// Checks that a native target's physical plan and declared function type match the prepared transport.
		// </summary>
		bool MatchesNativeTransport(MirScalarModulePlan.NativeTarget target)
		{
			if (!codegen.NativeAbiFunctionPlans.TryGetValue(target.Name, out var physical))
			{
				return false;
			}

			if (!target.Abi.IsCompatibleWith(physical.SemanticPlan))
			{
				return false;
			}

			if (!codegen.FunctionTypes.TryGetValue(target.Name, out var actual))
			{
				return false;
			}

			return actual.Equals(physical.CreateFunctionType());
		}
	}

	/// <summary>
	/// Realizes the verified entry checks before any local storage,
	/// ownership acquisition or user operation. Null fails immediately
	/// without introducing a normal MIR successor or cleanup obligation.
	/// </summary>
	private void EmitCheckedFfiEntry(LLVMValueRef function, ImmutableArray<int> slots)
	{
		LLVMValueRef? anyNull = null;

		foreach (var slot in slots)
		{
			var parameter = function.GetParam((uint)slot);
			if (parameter.TypeOf.Kind != LLVMTypeKind.LLVMPointerTypeKind)
				throw new InvalidOperationException("Verified FFI entry slot is not a physical pointer.");

			var isNull = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, parameter,
				LLVMValueRef.CreateConstPointerNull(parameter.TypeOf), "mir_ffi_trap_check");
			anyNull = anyNull is { } previous ? Builder.BuildOr(previous, isNull, "mir_ffi_any_null") : isNull;
		}

		if (anyNull is not { } condition)
			throw new InvalidOperationException("Verified FFI entry has no checked arguments.");

		var trap = codegen.LLVMContext.AppendBasicBlock(function, "ffi.trap");
		var body = codegen.LLVMContext.AppendBasicBlock(function, "mir_ffi_body");
		Builder.BuildCondBr(condition, trap, body);
		Builder.PositionAtEnd(trap);
		EmitSharedPanicEntryCall(MirPanicPayload.ForReason(MirPanicReasonCode.AllocationFailure), 0, 0);
		emitTrap();
		Builder.PositionAtEnd(body);
	}

	/// <summary>
	/// Lowers the planned type symbol for the given identity into its LLVM type.
	/// </summary>
	private LLVMTypeRef Lower(TypeIdentity identity)
	{
		return codegen.Types.Lower(plan.Types[identity]);
	}

	/// <summary>
	/// Emits the LLVM function for one admitted MIR body, including storage, phi nodes, edges, and cleanup.
	/// </summary>
	private void EmitBody(MirScalarModulePlan.Body selected)
	{
		var graph = selected.Graph;
		var function = codegen.Globals[selected.Name];
		var debug = codegen.Debug;
		var subprogram = IntPtr.Zero;
		var declarationFile = IntPtr.Zero;

		if (debug is not null)
		{
			debug.ClearLocation(Builder);
			declarationFile = debug.GetOrCreateFile(selected.Debug.Declaration.FilePath);
			var signature = debug.GetOrCreateSubroutineType(declarationFile, selected.Abi.Return.SemanticType,
				selected.Abi.Parameters
					.Select(parameter => parameter.SemanticType)
					.ToArray());
			subprogram = debug.CreateFunction(selected.Debug.DisplayName, selected.Name, declarationFile,
				selected.Debug.Declaration.Line, signature, function.Linkage == LLVMLinkage.LLVMInternalLinkage);
			debug.AttachSubprogram(function, subprogram);
		}

		var prologue = codegen.LLVMContext.AppendBasicBlock(function, "mir_prologue");
		var blocks = graph.Blocks.ToDictionary(block => block.Id, block => codegen.LLVMContext.AppendBasicBlock(function, block.DisplayName ?? $"mir_{block.Id.Ordinal}"));
		var scopesById = graph.Scopes.ToDictionary(scope => scope.Id);
		var unsafeBlocks = graph.Blocks
			.Where(block => IsUnsafe(block.Scope))
			.Select(block => block.Id)
			.ToHashSet();
		var values = new Dictionary<MirValueId, LLVMValueRef>();
		var places = new Dictionary<MirPlaceId, LLVMValueRef>();
		var placeTbaa = new Dictionary<MirPlaceId, LLVMValueRef>();
		var locals = new Dictionary<HirLocalId, LLVMValueRef>();
		var taggedScratch = new Dictionary<TypeIdentity, LLVMValueRef>();
		var formatSinks = new Dictionary<MirFormatSinkId, LLVMValueRef>();
		var stringBuilders = new Dictionary<MirFormatSinkId, LLVMValueRef>();
		var formatValues = new Dictionary<TypeIdentity, LLVMValueRef>();
		var ownerStates = new Dictionary<HirLocalId, LLVMValueRef>();
		var placeStates = new Dictionary<MirPlaceId, LLVMValueRef>();
		var valueStates = new Dictionary<MirValueId, LLVMValueRef>();
		var stagedStates = new Dictionary<MirBlockId, LLVMValueRef>();
		var discardedOwners = new Dictionary<TypeIdentity, (LLVMValueRef Payload, LLVMValueRef State)>();
		var moveScratch = new Dictionary<TypeIdentity, LLVMValueRef>();
		var constructionSlots = new Dictionary<MirPlaceId, LLVMValueRef>();
		var optionalSlots = new Dictionary<MirOptionalInvoke, LLVMValueRef>(ReferenceEqualityComparer.Instance);
		var nativeArguments = new Dictionary<(MirValueInstruction, int), LLVMValueRef>();
		var nativeResults = new Dictionary<MirValueInstruction, LLVMValueRef>(ReferenceEqualityComparer.Instance);
		var nativeDelegatePlans = new Dictionary<TypeIdentity, NativeAbiFunctionPlan>();
		var physicalExits = new Dictionary<MirBlockId, LLVMBasicBlockRef>();
		var backing = new Dictionary<HirLocalId, LLVMValueRef>();
		var allocationSizeSlots = new Dictionary<HirLocalId, LLVMValueRef>();
		var cleanupRoutes = new Dictionary<HirRegionId, LLVMValueRef>();
		var cleanupCounts = new Dictionary<HirRegionId, LLVMValueRef>();
		var stagedSlots = new Dictionary<MirBlockId, LLVMValueRef>();
		var snapshots = new Dictionary<(HirRegionId, HirLocalId), LLVMValueRef>();
		var snapshotStates = new Dictionary<(HirRegionId, HirLocalId), LLVMValueRef>();
		var stackHeads = new Dictionary<HirRegionId, LLVMValueRef>();
		var registrations = graph.Blocks
			.SelectMany(block => block.Instructions)
			.OfType<MirDeferRegister>()
			.ToDictionary(register => register.Action);
		var actionOwners = graph.CleanupActions
			.Where(action => action.IsStacked)
			.ToDictionary(
				action => action.Scope,
				action => graph.Scopes.Single(scope => scope.Id == action.Scope).Parent!.Value);
		var capturedMoves = registrations.Values
			.SelectMany(register => register.Snapshots)
			.Where(snapshot => snapshot.Destination is not null)
			.Select(snapshot => snapshot.Value)
			.ToHashSet();
		var edgeEntries = new Dictionary<(MirBlockId, MirBlockId), LLVMBasicBlockRef>();
		var edgeExits = new Dictionary<(MirBlockId, MirBlockId), LLVMBasicBlockRef>();
		var pointer = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
		var nullPointer = LLVMValueRef.CreateConstNull(pointer);
		var zero = LLVMValueRef.CreateConstInt(codegen.Int32Type, 0);

		Builder.PositionAtEnd(prologue);
		SetDebugLocation(null);

		if (checkedFfiEntries is not null && checkedFfiEntries.TryGetValue(graph, out var checkedSlots))
		{
			EmitCheckedFfiEntry(function, checkedSlots);
		}

		var nativeBody = selected.Abi.Kind == AbiSignatureKind.Native ? codegen.NativeAbiFunctionPlans[selected.Name] : null;
		LLVMValueRef? nativeReturnSlot = nativeBody?.Return.Kind == NativeAbiValuePassKind.DirectIntegerAggregate
			? Builder.BuildAlloca(Lower(graph.Signature.ReturnType), "mir_native_body_return") : (LLVMValueRef?)null;

		foreach (var local in graph.Locals)
		{
			var type = Lower(local.Type);
			var symbol = plan.Types[local.Type];
			if (codegen.PhysicalContracts is not { } physical || !physical.TryGetLayout(symbol, out var layout))
			{
				throw new InvalidOperationException("MIR local lacks prepared physical storage.");
			}

			AbiStorageVerifier.Verify(codegen, symbol.Name, type, layout.Size, layout.Alignment);

			if (IsOwner(local.Type))
			{
				var state = Builder.BuildAlloca(StateType(local.Type), "mir_owner_state");
				Builder.BuildStore(LLVMValueRef.CreateConstNull(StateType(local.Type)), state);
				ownerStates.Add(local.Id, state);
			}

			if (local.IsHeapAllocated)
			{
				var slot = Builder.BuildAlloca(pointer, $"mir_backing_{local.Id.Ordinal}");
				Builder.BuildStore(nullPointer, slot);
				backing.Add(local.Id, slot);

				if (graph.StorageShapes[local.Type] is HirStructShape)
					continue;
			}

			var captureIndex = -1;

			for (var index = 0; index < graph.CaptureSlots.Length; index++)
			{
				if (graph.CaptureSlots[index].Local == local.Id)
				{
					captureIndex = index;

					break;
				}
			}

			if (captureIndex >= 0)
			{
				var environment = EnvironmentType(graph);
				var field = Builder.BuildGEP2(environment, function.GetParam(0),
					new LLVMValueRef[] { zero, LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)captureIndex) }, "mir_capture_field");
				var captureAddress = graph.CaptureSlots[captureIndex].Mode == LambdaCaptureMode.Ref
					? Builder.BuildLoad2(pointer, field, "mir_capture_reference") : field;
				locals.Add(local.Id, captureAddress);

				continue;
			}

			var name = string.IsNullOrWhiteSpace(local.Name) ? $"mir_local_{local.Id.Ordinal}" : local.Name;
			var address = Builder.BuildAlloca(type, name);
			locals.Add(local.Id, address);

			if (graph.ForwardingThunk?.ContextReceiver == local.Id)
			{
				Builder.BuildStore(function.GetParam(0), address);

				continue;
			}

			if (local.IsParameter)
			{
				var parameter = function.GetParam((uint)(local.Id.Ordinal + (selected.Abi.HasSRet ? 1 : 0) + (selected.Abi.HasHiddenContext ? 1 : 0)));
				var nativeParameter = nativeBody?.Parameters[local.Id.Ordinal];
				if (nativeParameter is { Kind: NativeAbiValuePassKind.DirectIntegerAggregate })
				{
					_nativeAggregates.MaterializeDirectAggregate(Builder, nativeParameter, parameter, "mir_native_parameter", address);
				}
				else if (nativeParameter is { Kind: NativeAbiValuePassKind.IndirectAggregate })
				{
					Builder.BuildStore(Builder.BuildLoad2(type, parameter, "mir_native_parameter_value"), address);
				}
				else if (selected.Abi.Parameters[local.Id.Ordinal].OwnershipState is { } arrayState)
				{
					var unpacked = InternalAbiLowering.UnpackArrayOwner(Builder, type, arrayState, parameter);
					Builder.BuildStore(unpacked.Payload, address);
					Builder.BuildStore(unpacked.State, ownerStates[local.Id]);
				}
				else
				{
					if (selected.Abi.Kind == AbiSignatureKind.Native)
					{
						if (local.Type.Equals(TypeSymbol.Bool.Identity) && parameter.TypeOf.IntWidth > 1)
						{
							parameter = Builder.BuildTrunc(parameter, codegen.Int1Type, "mir_bool_from_abi");
						}
					}

					Builder.BuildStore(parameter, address);

					if (ownerStates.TryGetValue(local.Id, out var state))
					{
						Builder.BuildStore(FullState(local.Type), state);
					}
				}
			}
		}

		// Every invocation has its own staged return slot. The action
		// itself is shared; a route token selects the verified continuation.
		foreach (var owner in actionOwners.Values.Distinct())
		{
			var head = Builder.BuildAlloca(pointer, "mir_defer_head");
			Builder.BuildStore(nullPointer, head);
			stackHeads.Add(owner, head);
		}

		foreach (var action in graph.CleanupActions)
		{
			cleanupRoutes.Add(action.Scope, Builder.BuildAlloca(codegen.Int32Type, "mir_cleanup_route"));

			if (action.IsCounted)
			{
				var count = Builder.BuildAlloca(codegen.Int64Type, "mir_defer_count");
				Builder.BuildStore(LLVMValueRef.CreateConstNull(codegen.Int64Type), count);
				cleanupCounts.Add(action.Scope, count);
			}
		}

		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is MirEnterCleanup { Staged: { } staged })
			{
				var type = ValueType(staged);
				stagedSlots.Add(block.Id, Builder.BuildAlloca(Lower(type), "mir_cleanup_staged"));

				if (CarriesIndependentState(type))
				{
					stagedStates.Add(block.Id, Builder.BuildAlloca(StateType(type), "mir_cleanup_owner_state"));
				}
			}

			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				switch (block.Instructions[ordinal])
				{
					case MirFormatPart part:
						if (!formatValues.ContainsKey(part.Selection.Type))
						{
							formatValues.Add(part.Selection.Type, Builder.BuildAlloca(Lower(part.Selection.Type), "mir_format_value"));
						}

						break;

					case MirConstructionAddress destination:
						constructionSlots.Add(new MirPlaceId(block.Id, ordinal), Builder.BuildAlloca(Lower(destination.Type), "mir_construction"));

						break;

					case MirOptionalInvoke optional when graph.StorageShapes.GetValueOrDefault(ValueType(optional.Receiver)) is not HirReferenceShape:
						optionalSlots.Add(optional, Builder.BuildAlloca(Lower(ValueType(optional.Receiver)), "mir_optional_receiver"));

						break;

					case MirNativeInvoke native:
						ReserveNativeScratch(native, codegen.NativeAbiFunctionPlans[plan.NativeTargets[native.Selection.Signature.Callable].Name]);

						break;

					case MirDelegateInvoke { NativeAbi: not null } call:
						var identity = call.Selection.Signature.Callable;
						if (!nativeDelegatePlans.TryGetValue(identity, out var transport))
						{
							transport = _nativeAggregates.Build(plan.DelegateAbi[identity]);
							nativeDelegatePlans.Add(identity, transport);
						}

						ReserveNativeScratch(call, transport);

						break;
				}
			}

			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				if (block.Instructions[ordinal] is not MirStageMove move)
					continue;

				var requiresMoveScratch = CarriesIndependentState(move.Type)
					|| capturedMoves.Contains(new MirValueId(block.Id, ordinal));
				if (requiresMoveScratch && !moveScratch.ContainsKey(move.Type))
				{
					moveScratch.Add(move.Type, Builder.BuildAlloca(Lower(move.Type), "mir_move_payload"));
				}
			}

			foreach (var discard in block.Instructions.OfType<MirDiscardOwner>())
			{
				var type = ValueType(discard.Value);
				if (!discardedOwners.ContainsKey(type))
				{
					discardedOwners.Add(type, (Builder.BuildAlloca(Lower(type), "mir_discard_payload"), Builder.BuildAlloca(StateType(type), "mir_discard_state")));
				}
			}

			foreach (var register in block.Instructions.OfType<MirDeferRegister>())
			{
				foreach (var snapshot in register.Snapshots)
				{
					var type = ValueType(snapshot.Value);
					snapshots.Add((register.Action, snapshot.Local), Builder.BuildAlloca(Lower(type), "mir_defer_snapshot"));

					if (snapshot.Destination is not null)
					{
						snapshotStates.Add((register.Action, snapshot.Local), Builder.BuildAlloca(StateType(type), "mir_defer_snapshot_state"));
					}
				}
			}
		}

		foreach (var route in selected.Control.Edges)
		{
			if (route.RequiresBlock)
			{
				edgeEntries.Add((route.Source, route.Edge.Target), codegen.LLVMContext.AppendBasicBlock(function,
					route.Edge.CleanupOperations.IsEmpty ? "mir_dispatch_edge" : "mir_edge_cleanup"));
			}
		}

		// Payloads are byte carriers with a target-selected alignment. A
		// reusable slot per concrete tagged type suffices for immediate
		// stores/loads: no address of this scratch escapes to source MIR.
		foreach (var instruction in graph.Blocks.SelectMany(block => block.Instructions))
		{
			var type = instruction switch
			{
				MirRawUnionValue raw => raw.Type,
				MirTaggedValue tagged => tagged.Type,
				MirResultValue result => result.Type,
				MirStringTryAsCString result => result.Type,
				MirResultPayload result => ValueType(result.Result),
				MirOptionPayload option => ValueType(option.Option),
				MirPatternPayload pattern => ValueType(pattern.Subject),
				MirEnumUnary { Kind: EnumUnaryKind.CheckedIntegerToEnum } unary => unary.Type,
				_ => null
			};
			if (type is null)
				continue;

			var shape = graph.StorageShapes.GetValueOrDefault(type);
			if (shape is not (HirOptionShape { IsNpo: false }
				or HirResultShape
				or HirUnionShape
				or HirRawUnionShape))
			{
				continue;
			}

			if (taggedScratch.ContainsKey(type))
				continue;

			taggedScratch.Add(type, Builder.BuildAlloca(Lower(type), "mir_tagged_scratch"));
		}

		Builder.BuildBr(blocks[graph.Entry]);

		// Phi nodes must precede all other instructions. Their incoming
		// values are installed after all dominating definitions exist,
		// including definitions on a later-emitted loop backedge.
		foreach (var block in graph.Blocks)
		{
			Builder.PositionAtEnd(blocks[block.Id]);

			for (var ordinal = 0; ordinal < block.Instructions.Length && block.Instructions[ordinal] is MirBlockParameter parameter; ordinal++)
			{
				SetDebugLocation(parameter.Origin);
				var id = new MirValueId(block.Id, ordinal);
				values.Add(id, Builder.BuildPhi(Lower(parameter.Type), $"mir_phi_{ordinal}"));

				if (CarriesIndependentState(parameter.Type))
				{
					valueStates.Add(id, Builder.BuildPhi(StateType(parameter.Type), "mir_owner_phi"));
				}
			}
		}

		// The block storage order is not an SSA emission order. A strict
		// dominator always has fewer dominators than the block it dominates.
		var flowMessage = "Admitted MIR control flow is invalid.";
		var flow = MirControlFlow.Create(graph) ?? throw new InvalidOperationException(flowMessage);

		foreach (var block in graph.Blocks.OrderBy(block => graph.Blocks.Count(candidate => flow.Dominates(candidate.Id, block.Id))))
		{
			Builder.PositionAtEnd(blocks[block.Id]);

			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				SetDebugLocation(instruction.Origin);
				var id = new MirValueId(block.Id, ordinal);

				switch (instruction)
				{
					case MirBlockParameter or MirFinallyActivate or MirBeginReplacement or MirBeginConstructorReplacement:
						break;

					case MirFormatSink sink:
						var sinkId = new MirFormatSinkId(block.Id, ordinal);

						if (sink.Context == FormattingContextKind.StringInterpolation)
						{
							var builderType = LlvmContextTypes.Struct(codegen.LLVMContext, [pointer, codegen.Int64Type, codegen.Int64Type], false);
							var builderSlot = Builder.BuildAlloca(builderType, "string_builder");
							Builder.BuildStore(LLVMValueRef.CreateConstNull(pointer),
								Builder.BuildGEP2(builderType, builderSlot, new LLVMValueRef[] { zero }, "string_builder_data"));
							Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int64Type, 0),
								Builder.BuildGEP2(builderType, builderSlot, new LLVMValueRef[] { LLVMValueRef.CreateConstInt(codegen.Int32Type, 1) }, "string_builder_length"));
							Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int64Type, 0),
								Builder.BuildGEP2(builderType, builderSlot, new LLVMValueRef[] { LLVMValueRef.CreateConstInt(codegen.Int32Type, 2) }, "string_builder_capacity"));
							var builderSink = EnsureInterpolationSink();
							stringBuilders.Add(sinkId, builderSlot);
							formatSinks.Add(sinkId, calls.Formatting.CreateSinkFormatter(builderSlot, builderSink));

							break;
						}

						LLVMValueRef formatterAddress;

						if (sink.Receiver is { } receiverId)
						{
							var isReference = graph.StorageShapes[graph.Locals[receiverId.Ordinal].Type] is HirReferenceShape;
							formatterAddress = isReference
								? Builder.BuildLoad2(pointer, locals[receiverId], "mir_formatter_ref")
								: locals[receiverId];
						}
						else
						{
							formatterAddress = calls.Formatting.CreateConsoleFormatter();
						}

						formatSinks.Add(sinkId, formatterAddress);

						break;

					case MirFormatText text:
						calls.Formatting.EmitSinkWrite(formatSinks[text.Sink], text.Text);

						break;

					case MirFormatPart part:
						EmitFormatPart(part);

						break;

					case MirStorageBegin begin:
						if (graph.StorageShapes.GetValueOrDefault(graph.Locals[begin.Local.Ordinal].Type) is HirFormatterShape)
						{
							Builder.BuildStore(LLVMValueRef.CreateConstNull(Lower(graph.Locals[begin.Local.Ordinal].Type)), locals[begin.Local]);
						}

						if (ownerStates.TryGetValue(begin.Local, out var stateSlot))
						{
							Builder.BuildStore(LLVMValueRef.CreateConstNull(StateType(graph.Locals[begin.Local.Ordinal].Type)), stateSlot);
						}

						break;

					case MirDeferRegister register:
						if (actionOwners.ContainsKey(register.Action))
						{
							PushDefer(register);

							break;
						}

						foreach (var snapshot in register.Snapshots)
						{
							Builder.BuildStore(Value(snapshot.Value), snapshots[(register.Action, snapshot.Local)]);
						}

						if (cleanupCounts.TryGetValue(register.Action, out var countSlot))
						{
							var count = Builder.BuildLoad2(codegen.Int64Type, countSlot);
							Builder.BuildStore(Builder.BuildAdd(count, LLVMValueRef.CreateConstInt(codegen.Int64Type, 1)), countSlot);
						}

						break;

					case MirDeferCaptureAddress capture:
						places.Add(new MirPlaceId(block.Id, ordinal), snapshots[(capture.Action, capture.Local)]);

						break;

					case MirLocalAddress address:
						var localAddress = locals.TryGetValue(address.Local, out var localSlot)
							? localSlot : Builder.BuildLoad2(pointer, backing[address.Local], "mir_heap_object");
						var localPlace = new MirPlaceId(block.Id, ordinal);
						places.Add(localPlace, localAddress);

						if (ownerStates.TryGetValue(address.Local, out var ownerState))
						{
							placeStates.Add(localPlace, ownerState);
						}

						break;

					case MirGlobalAddress global:
						places.Add(new MirPlaceId(block.Id, ordinal), codegen.GlobalVariables[graph.GlobalStorage[global.Global].QualifiedName]);

						break;

					case MirHeapReserve reserve:
						var reservePlace = new MirPlaceId(block.Id, ordinal);
						var allocation = ReserveHeap(reserve, reservePlace);
						places.Add(reservePlace, allocation);

						break;

					case MirHeapInitializeField fieldInit:
						var reservation = (MirHeapReserve)graph.Blocks[fieldInit.Allocation.Block.Ordinal].Instructions[fieldInit.Allocation.Ordinal];
						var physicalIndex = plan.Structures[reservation.Type].Fields[fieldInit.FieldOrdinal].PhysicalIndex;
						var fieldAddress = Builder.BuildGEP2(Lower(reservation.Type), places[fieldInit.Allocation],
							new LLVMValueRef[] { zero, LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)physicalIndex) }, "mir_heap_field");
						Builder.BuildStore(Value(fieldInit.Value), fieldAddress);

						break;

					case MirHeapInitializeElements elements:
						InitializeHeapElements(elements);

						break;

					case MirHeapPublish publish:
						PublishHeap(publish);
						var published = (MirHeapReserve)graph.Blocks[publish.Allocation.Block.Ordinal].Instructions[publish.Allocation.Ordinal];
						if (ownerStates.TryGetValue(published.Local, out var publishedState))
						{
							Builder.BuildStore(FullState(published.Type), publishedState);
						}

						break;

					case MirAllocationSucceeded succeeded:
						values.Add(id, EmitAllocationSucceeded(succeeded));

						break;

					case MirAllocationErrorCode error:
						values.Add(id, EmitAllocationErrorCode(error));

						break;

					case MirConstructionAddress:
						var constructionId = new MirPlaceId(block.Id, ordinal);
						places.Add(constructionId, constructionSlots[constructionId]);

						break;

					case MirConstructInto construct:
						EmitInternalCall(construct.Selection.Signature.Callable, places[construct.Destination], construct.Arguments);
						var constructedType = ((MirPlaceInstruction)graph.Blocks[construct.Destination.Block.Ordinal].Instructions[construct.Destination.Ordinal]).Type;

						if (!selected.WholeLiveReplacements.ContainsKey(construct))
						{
							Builder.BuildStore(IsWholeElementPlace(construct.Destination) ? Live() : FullState(constructedType), placeStates[construct.Destination]);
						}

						break;

					case MirRawDereference raw:
						places.Add(new MirPlaceId(block.Id, ordinal), Value(raw.Pointer));

						break;

					case MirRawIndex rawIndex:
						places.Add(new MirPlaceId(block.Id, ordinal), Builder.BuildGEP2(Lower(rawIndex.Type), Value(rawIndex.Pointer), new LLVMValueRef[] { Value(rawIndex.Index) }, "mir_raw_index"));

						break;

					case MirRawUnionAddress rawUnion:
						places.Add(new MirPlaceId(block.Id, ordinal), places[rawUnion.Receiver]);

						break;

					case MirDereferenceAddress dereference:
						places.Add(new MirPlaceId(block.Id, ordinal), Value(dereference.Reference));

						break;

					case MirSliceAddress sliceAddress:
						var data = Builder.BuildExtractValue(Value(sliceAddress.Slice), 0, "mir_slice_data");
						var checkedIndex = IndexNormalizer.ToI32AfterBoundsCheck(Builder, Value(sliceAddress.Index));
						var sliceElement = Builder.BuildGEP2(Lower(sliceAddress.Type), data, new LLVMValueRef[] { checkedIndex }, "mir_slice_element");
						places.Add(new MirPlaceId(block.Id, ordinal), sliceElement);

						break;

					case MirFieldAddress field:
						var receiver = (MirPlaceInstruction)graph.Blocks[field.Receiver.Block.Ordinal].Instructions[field.Receiver.Ordinal];
						var physical = plan.Structures[receiver.Type].Fields[field.FieldOrdinal].PhysicalIndex;
						var projection = Builder.BuildGEP2(Lower(receiver.Type), places[field.Receiver],
							new LLVMValueRef[] { LLVMValueRef.CreateConstInt(codegen.Int32Type, 0), LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)physical) }, "mir_field");
						var fieldPlace = new MirPlaceId(block.Id, ordinal);
						places.Add(fieldPlace, projection);

						if (tbaa is not null && !graph.AllowsUnsafe && !unsafeBlocks.Contains(block.Id))
						{
							if (plan.Types[receiver.Type] is StructTypeSymbol fieldStruct)
							{
								if (tbaa!.GetFieldTag(fieldStruct, physical) is { } fieldTag)
								{
									placeTbaa.Add(fieldPlace, fieldTag);
								}
							}
						}

						if (IsOwner(field.Type) && graph.StorageShapes[receiver.Type] is HirStructShape { Destructor: null })
						{
							if (!IsWholeElementPlace(field.Receiver) && placeStates.TryGetValue(field.Receiver, out var receiverState))
							{
								placeStates.Add(fieldPlace, FieldState(receiver.Type, receiverState, field.FieldOrdinal));
							}
						}

						break;

					case MirPayloadAddress payload:
						var container = (MirPlaceInstruction)graph.Blocks[payload.Receiver.Block.Ordinal].Instructions[payload.Receiver.Ordinal];
						var payloadAddress = codegen.GetUnionPayloadPointer(Lower(container.Type), places[payload.Receiver], "mir_payload_address");
						places.Add(new MirPlaceId(block.Id, ordinal), payloadAddress);

						break;

					case MirIndexAddress index:
						var array = (MirPlaceInstruction)graph.Blocks[index.Receiver.Block.Ordinal].Instructions[index.Receiver.Ordinal];
						var subscript = IndexNormalizer.ToI32AfterBoundsCheck(Builder, Value(index.Index));
						var element = Builder.BuildGEP2(Lower(array.Type), places[index.Receiver],
							new LLVMValueRef[] { LLVMValueRef.CreateConstInt(codegen.Int32Type, 0), subscript }, "mir_element");
						var indexedPlace = new MirPlaceId(block.Id, ordinal);
						places.Add(indexedPlace, element);

						if (IsOwner(index.Type) && array is MirLocalAddress)
						{
							if (placeStates.TryGetValue(index.Receiver, out var arrayState))
							{
								placeStates.Add(indexedPlace, SlotState(array.Type, arrayState, subscript));
							}
						}

						break;

					case MirInitialize initialize:
						Builder.BuildStore(Value(initialize.Value), locals[initialize.Local]);

						if (ownerStates.TryGetValue(initialize.Local, out var initialState))
						{
							Builder.BuildStore(TransferredState(initialize.Value), initialState);
						}

						break;

					case MirStageMove move:
						var sourceState = placeStates[move.Source];
						var sourceAddress = places[move.Source];

						if (IsWholeElementPlace(move.Source))
						{
							// The direct array ABI stores one bit per complete
							// element, not the child's recursive state type.
							// The verified selection grants whole-live authority.
							var name = CarriesIndependentState(move.Type) ? "mir_moved_whole_element"
								: capturedMoves.Contains(id) ? "mir_defer_moved_payload" : "mir_moved_payload";
							values.Add(id, Builder.BuildLoad2(Lower(move.Type), sourceAddress, name));

							if (CarriesIndependentState(move.Type) || capturedMoves.Contains(id))
							{
								valueStates.Add(id, FullState(move.Type));
							}

							Builder.BuildStore(LLVMValueRef.CreateConstNull(codegen.Int1Type), sourceState);

							break;
						}

						if (ArrayState(move.Type) is { } movedArray)
						{
							valueStates.Add(id, Builder.BuildLoad2(StateType(move.Type), sourceState, "mir_moved_state"));
							values.Add(id, MoveArrayPayload(movedArray, sourceAddress, sourceState));
						}
						else if (HasIndependentFields(move.Type) || capturedMoves.Contains(id))
						{
							valueStates.Add(id, Builder.BuildLoad2(StateType(move.Type), sourceState, capturedMoves.Contains(id) ? "mir_defer_moved_state" : "mir_moved_field_state"));
							var scratch = moveScratch[move.Type];
							Builder.BuildStore(LLVMValueRef.CreateConstNull(Lower(move.Type)), scratch);
							CopyLiveOwner(move.Type, sourceAddress, scratch, sourceState);
							values.Add(id, Builder.BuildLoad2(Lower(move.Type), scratch, capturedMoves.Contains(id) ? "mir_defer_moved_payload" : "mir_moved_field_payload"));
						}
						else
						{
							values.Add(id, Builder.BuildLoad2(Lower(move.Type), sourceAddress, "mir_moved_payload"));
						}

						Builder.BuildStore(LLVMValueRef.CreateConstNull(StateType(move.Type)), sourceState);

						break;

					case MirTakeDeferOwner take:
						var key = (take.Action, take.Source);
						values.Add(id, Builder.BuildLoad2(Lower(take.Type), snapshots[key], "mir_defer_taken_payload"));
						valueStates.Add(id, Builder.BuildLoad2(StateType(take.Type), snapshotStates[key], "mir_defer_taken_state"));
						Builder.BuildStore(LLVMValueRef.CreateConstNull(StateType(take.Type)), snapshotStates[key]);

						break;

					case MirDestroyOld destroy:
						// Whole-live borrowed storage is already authorized by the
						// exact transaction. Its original owner's state is not copied
						// into an invented state slot for this address.
						if (selected.WholeLiveReplacements.TryGetValue(destroy, out var wholeLivePlace))
						{
							var destination = (MirPlaceInstruction)graph.Blocks[wholeLivePlace.Block.Ordinal].Instructions[wholeLivePlace.Ordinal];
							DropWhole(destination.Type, places[wholeLivePlace]);
						}
						else
						{
							EmitCleanup(destroy.Operations);
						}

						break;

					case MirInstallReplacement install:
						Builder.BuildStore(Value(install.Staged), places[install.Destination]);

						if (!selected.WholeLiveReplacements.ContainsKey(install))
						{
							Builder.BuildStore(IsWholeElementPlace(install.Destination) ? Live() : TransferredState(install.Staged), placeStates[install.Destination]);
						}

						break;

					case MirPublishReplacement:
						break;

					case MirDiscardOwner discard:
						var temporary = discardedOwners[ValueType(discard.Value)];
						Builder.BuildStore(Value(discard.Value), temporary.Payload);
						Builder.BuildStore(TransferredState(discard.Value), temporary.State);
						EmitCleanup(discard.Operations);

						break;

					case MirRebindReference rebind:
						Builder.BuildStore(Value(rebind.Value), places[rebind.Slot]);

						break;

					case MirStore store:
						var stored = Value(store.Value);

						if (IsForeignBoolean(store.Place))
						{
							var slot = Builder.BuildAlloca(codegen.Int1Type, "mir_foreign_bool_store_slot");
							Builder.BuildStore(stored, slot);
							var loaded = Builder.BuildLoad2(codegen.Int1Type, slot, "mir_foreign_bool_store_value");
							stored = Builder.BuildZExt(loaded, codegen.Int8Type, "mir_foreign_bool_store");
						}

						var storeInstruction = Builder.BuildStore(stored, places[store.Place]);
						ApplyTbaa(store.Place, storeInstruction);

						if (placeStates.TryGetValue(store.Place, out var storedState))
						{
							Builder.BuildStore(TransferredState(store.Value), storedState);
						}

						break;

					case MirOwnedExternalStore externalStore:
						Builder.BuildStore(Value(externalStore.Value), places[externalStore.Place]);

						break;

					case MirValueInstruction value:
						var emitted = EmitValue(value);

						if (ArrayState(value.Type) is not null)
						{
							switch (value)
							{
								case MirInvoke call:
									var unpacked = InternalAbiLowering.UnpackArrayOwner(Builder, Lower(value.Type), plan.ByCallable[call.Selection.Signature.Callable].Abi.Return.OwnershipState!, emitted);
									emitted = unpacked.Payload;
									valueStates.Add(id, unpacked.State);

									break;

								case MirCleanupValue cleanup:
									valueStates.Add(id, Builder.BuildLoad2(StateType(value.Type), stagedStates[cleanup.Invocation]));

									break;

								case MirArrayValue or MirOptionPayload or MirResultPayload or MirFormDefault:
									valueStates.Add(id, FullArrayState(value.Type));

									break;

								default:
									throw new InvalidOperationException("Unsupported owning array value transport.");
							}
						}
						else if (HasIndependentFields(value.Type))
						{
							var state = value switch
							{
								MirStructValue structure => FormFieldState(structure),
								MirCleanupValue cleanup => Builder.BuildLoad2(StateType(value.Type), stagedStates[cleanup.Invocation]),
								_ => FullState(value.Type)
							};
							valueStates.Add(id, state);
						}

						if (!value.Type.Equals(TypeSymbol.Void.Identity))
						{
							values.Add(id, emitted);
						}

						break;

					default:
						throw new InvalidOperationException("Unsupported MIR instruction escaped module admission.");
				}
			}

			physicalExits.Add(block.Id, Builder.InsertBlock);
			SetDebugLocation(block.Terminator.Origin);

			switch (block.Terminator)
			{
				case MirLiveBranch live:
					var available = Builder.BuildLoad2(codegen.Int1Type, placeStates[live.Place], "mir_owner_available");
					Builder.BuildCondBr(available, EdgeTarget(block.Id, live.Live), EdgeTarget(block.Id, live.Unavailable));

					break;

				case MirDeferPending pending:
					var pendingCount = Builder.BuildLoad2(codegen.Int64Type, cleanupCounts[pending.Action]);
					var hasPending = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, pendingCount, LLVMValueRef.CreateConstNull(codegen.Int64Type));
					Builder.BuildCondBr(hasPending, EdgeTarget(block.Id, pending.Pending), EdgeTarget(block.Id, pending.Empty));

					break;

				case MirDeferDispatch dispatch:
					var head = Builder.BuildLoad2(pointer, stackHeads[dispatch.Owner], "mir_defer_top");
					var inspect = codegen.LLVMContext.AppendBasicBlock(function, "mir_defer_inspect");
					var select = codegen.LLVMContext.AppendBasicBlock(function, "mir_defer_select");
					var entry = Builder.InsertBlock;
					Builder.BuildCondBr(Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, head, nullPointer), inspect, select);
					Builder.PositionAtEnd(inspect);
					var tag = Builder.BuildLoad2(codegen.Int32Type, NodeField(DeferHeader(), head, 1), "mir_defer_tag");
					Builder.BuildBr(select);
					Builder.PositionAtEnd(select);
					var selectedTag = Builder.BuildPhi(codegen.Int32Type, "mir_defer_selected");
					selectedTag.AddIncoming([zero, tag], [entry, inspect], 2);
					physicalExits[block.Id] = select;
					var invalidTag = codegen.LLVMContext.AppendBasicBlock(function, "mir_invalid_defer_tag");
					var dispatchSwitch = Builder.BuildSwitch(selectedTag, invalidTag, (uint)dispatch.Arms.Length + 1);
					dispatchSwitch.AddCase(zero, EdgeTarget(block.Id, dispatch.Empty));

					foreach (var arm in dispatch.Arms)
					{
						dispatchSwitch.AddCase(ActionTag(arm.Action), EdgeTarget(block.Id, arm.Edge));
					}

					Builder.PositionAtEnd(invalidTag);
					Builder.BuildUnreachable();

					break;

				case MirIndexConflictBranch conflict:
					var index = LogicalIndex(conflict.Place);
					var disjoint = Live();

					foreach (var loan in conflict.ConflictingLoans)
					{
						var previous = (MirBorrow)graph.Blocks[loan.Block.Ordinal].Instructions[loan.Ordinal];
						disjoint = Builder.BuildAnd(disjoint, Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, index, LogicalIndex(previous.Place)), "mir_index_disjoint");
					}

					Builder.BuildCondBr(disjoint, EdgeTarget(block.Id, conflict.Disjoint), EdgeTarget(block.Id, conflict.Conflict));

					break;

				case MirEnterCleanup enter:
					if (actionOwners.ContainsKey(enter.Action))
					{
						PopDefer(enter.Action);
					}

					if (cleanupCounts.TryGetValue(enter.Action, out var countAddress))
					{
						var count = Builder.BuildLoad2(codegen.Int64Type, countAddress);
						Builder.BuildStore(Builder.BuildSub(count, LLVMValueRef.CreateConstInt(codegen.Int64Type, 1)), countAddress);
					}

					Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)block.Id.Ordinal), cleanupRoutes[enter.Action]);

					if (enter.Staged is { } staged)
					{
						Builder.BuildStore(Value(staged), stagedSlots[block.Id]);

						if (stagedStates.TryGetValue(block.Id, out var stagedState))
						{
							Builder.BuildStore(TransferredState(staged), stagedState);
						}
					}

					Builder.BuildBr(EdgeTarget(block.Id, enter.Entry));

					break;

				case MirResumeCleanup resume:
					var invalid = codegen.LLVMContext.AppendBasicBlock(function, "mir_invalid_cleanup_route");
					var routeToken = Builder.BuildLoad2(codegen.Int32Type, cleanupRoutes[resume.Action]);
					var routeSwitch = Builder.BuildSwitch(routeToken, invalid, (uint)resume.Routes.Length);

					foreach (var route in resume.Routes)
					{
						routeSwitch.AddCase(LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)route.Invocation.Ordinal),
							EdgeTarget(block.Id, route.Continuation));
					}

					Builder.PositionAtEnd(invalid);
					Builder.BuildUnreachable();

					break;

				case MirGoto jump:
					Builder.BuildBr(EdgeTarget(block.Id, jump.Edge));

					break;

				case MirBranch branch:
					Builder.BuildCondBr(Value(branch.Condition), EdgeTarget(block.Id, branch.WhenTrue), EdgeTarget(block.Id, branch.WhenFalse));

					break;

				case MirIntegerBranch guard:
					Builder.BuildCondBr(EmitIntegerGuard(guard, Value(guard.Left), Value(guard.Right)), EdgeTarget(block.Id, guard.Valid), EdgeTarget(block.Id, guard.Invalid));

					break;

				case MirFloatCastBranch guard:
					Builder.BuildCondBr(EmitFloatingGuard(graph, guard, Value(guard.Operand)), EdgeTarget(block.Id, guard.Valid), EdgeTarget(block.Id, guard.Invalid));

					break;

				case MirBoundsBranch bounds:
					Builder.BuildCondBr(InBounds(Value(bounds.Index), bounds.Extent), EdgeTarget(block.Id, bounds.Valid), EdgeTarget(block.Id, bounds.Invalid));

					break;

				case MirArrayIterationBranch iteration:
					Builder.BuildCondBr(InBounds(Value(iteration.Index), iteration.Extent), EdgeTarget(block.Id, iteration.InRange), EdgeTarget(block.Id, iteration.Exhausted));

					break;

				case MirSliceBoundsBranch sliceBounds:
					Builder.BuildCondBr(SliceInBounds(sliceBounds.Index, sliceBounds.Length), EdgeTarget(block.Id, sliceBounds.Valid), EdgeTarget(block.Id, sliceBounds.Invalid));

					break;

				case MirSliceIterationBranch sliceIteration:
					Builder.BuildCondBr(SliceInBounds(sliceIteration.Index, sliceIteration.Length), EdgeTarget(block.Id, sliceIteration.InRange), EdgeTarget(block.Id, sliceIteration.Exhausted));

					break;

				case MirOptionBranch optional:
					var optionShape = (HirOptionShape)graph.StorageShapes[ValueType(optional.Option)];
					Builder.BuildCondBr(TestVariant(optional.Option, optionShape.SomeOrdinal), EdgeTarget(block.Id, optional.Some), EdgeTarget(block.Id, optional.None));

					break;

				case MirResultBranch resultBranch:
					var resultShape = (HirResultShape)graph.StorageShapes[ValueType(resultBranch.Result)];
					Builder.BuildCondBr(TestVariant(resultBranch.Result, resultShape.Ok.Ordinal), EdgeTarget(block.Id, resultBranch.Ok), EdgeTarget(block.Id, resultBranch.Err));

					break;

				case MirSwitch dispatch:
					EmitSwitch(block.Id, selected.Control.Switches[dispatch]);

					break;

				case MirReturn returned:
					LLVMValueRef? returnValue = returned.Value is { } result ? Value(result) : (LLVMValueRef?)null;

					if (returned.Value is { } ownerResult && selected.Abi.Return.OwnershipState is { } returnState)
					{
						returnValue = InternalAbiLowering.PackArrayOwner(Builder, returnState, Value(ownerResult), TransferredState(ownerResult));
					}

					foreach (var transferred in returned.TransferredBackings)
					{
						var reservation = (MirHeapReserve)graph.Blocks[transferred.Block.Ordinal].Instructions[transferred.Ordinal];
						Builder.BuildStore(nullPointer, backing[reservation.Local]);
					}

					EmitCleanup(returned.CleanupOperations);

					if (returnValue is { } actualReturn)
					{
						if (nativeBody is { HasSRet: true })
						{
							Builder.BuildStore(actualReturn, function.GetParam(0));
							Builder.BuildRetVoid();

							break;
						}

						if (nativeBody?.Return.Kind == NativeAbiValuePassKind.DirectIntegerAggregate)
						{
							Builder.BuildStore(actualReturn, nativeReturnSlot!.Value);
							actualReturn = _nativeAggregates.PackDirectAggregate(Builder, nativeBody.Return, nativeReturnSlot.Value, "mir_native_body_return");
						}

						if (selected.Abi.Kind == AbiSignatureKind.Native && graph.Signature.ReturnType.Equals(TypeSymbol.Bool.Identity))
						{
							var physical = codegen.NativeAbiFunctionPlans[selected.Name].FunctionReturnType;
							if (physical.IntWidth > actualReturn.TypeOf.IntWidth)
							{
								actualReturn = Builder.BuildZExt(actualReturn, physical, "mir_bool_to_abi");
							}
						}

						Builder.BuildRet(actualReturn);
					}
					else
					{
						Builder.BuildRetVoid();
					}

					break;

				case MirTrap trap:
					var panicPlan = selected.Graph.PanicPlans.FirstOrDefault(plan => plan is not null
						&& plan.PanicBlock.Ordinal == block.Id.Ordinal
						&& ReferenceEquals(plan.PanicBlock.Revision, selected.Graph.Revision));
					var hasValidPanicPlan = panicPlan is not null;
					if (hasValidPanicPlan)
					{
						hasValidPanicPlan = MirPanicPlanValidator.IsValid(selected.Graph, panicPlan!);
					}

					if (hasValidPanicPlan)
					{
						hasValidPanicPlan = panicPlan!.Payload.Reason != MirPanicReasonCode.None;
					}

					if (!hasValidPanicPlan)
					{
						var message = "Admitted MIR trap has no verified panic plan; emitting an implicit fallback is forbidden.";

						throw new InvalidOperationException(message);
					}

					EmitSharedPanicEntryCall(panicPlan!.Payload, trap.Origin, selected);

					// Retain a fatal terminator even if the selected handler unexpectedly returns.
					emitTrap();

					break;

				default:
					throw new InvalidOperationException("Unsupported MIR terminator escaped module admission.");
			}
		}

		// Edge programs run only after their source terminator selects
		// that successor. Phi inputs must name the physical final block.
		foreach (var route in selected.Control.Edges)
		{
			var edge = route.Edge;

			if (!route.RequiresBlock)
				continue;

			Builder.PositionAtEnd(edgeEntries[(route.Source, edge.Target)]);
			SetDebugLocation(null);
			EmitCleanup(edge.CleanupOperations);
			edgeExits.Add((route.Source, edge.Target), Builder.InsertBlock);
			Builder.BuildBr(blocks[edge.Target]);
		}

		foreach (var route in selected.Control.Edges)
		{
			var edge = route.Edge;
			var predecessor = route.RequiresBlock ? edgeExits[(route.Source, edge.Target)] : physicalExits[route.Source];

			for (var ordinal = 0; ordinal < edge.Arguments.Length; ordinal++)
			{
				var phi = Value(new MirValueId(edge.Target, ordinal));
				phi.AddIncoming(new[] { Value(edge.Arguments[ordinal]) }, new[] { predecessor }, 1);

				if (valueStates.TryGetValue(new MirValueId(edge.Target, ordinal), out var statePhi))
				{
					statePhi.AddIncoming(new[] { valueStates[edge.Arguments[ordinal]] }, new[] { predecessor }, 1);
				}
			}
		}

		debug?.ClearLocation(Builder);

		// <summary>
		// Sets the debug location for emitted instructions, using line zero for generated code.
		// Keeps generated instructions in the correct subprogram without attributing them to a source line.
		// </summary>
		void SetDebugLocation(HirOrigin? origin)
		{
			if (debug is null)
				return;

			if (origin is null || !selected.Debug.Locations.TryGetValue(origin, out var location))
			{
				debug.SetLocation(Builder, 0, 0, subprogram);

				return;
			}

			var file = debug.GetOrCreateFile(location.FilePath);
			var scope = file == declarationFile ? subprogram : debug.GetOrCreateFileScope(subprogram, file);
			debug.SetLocation(Builder, location.Line, location.Column, scope);
		}

		// <summary>
		// Resolves the physical block that receives control for the given MIR edge.
		// </summary>
		LLVMBasicBlockRef EdgeTarget(MirBlockId source, MirEdge edge)
		{
			return edgeEntries.GetValueOrDefault((source, edge.Target), blocks[edge.Target]);
		}

		// <summary>
		// Emits switch dispatch for a physical switch, comparing aliases in source order.
		// Preserves the original discriminator and routes every edge through its admitted block.
		// </summary>
		void EmitSwitch(MirBlockId source, MirPhysicalSwitch dispatch)
		{
			var subject = dispatch.Source.Subject;
			LLVMValueRef discriminator;

			if (dispatch.Kind == MirPhysicalDiscriminatorKind.Enum)
			{
				discriminator = dispatch.Borrowed
					? Builder.BuildLoad2(Lower(dispatch.Source.Owner), Value(subject), "mir_enum_ref_value")
					: Value(subject);
			}
			else
			{
				discriminator = Tag(subject);
			}

			var otherwise = EdgeTarget(source, dispatch.Source.Otherwise);

			if (!dispatch.RequiresOrderedComparison)
			{
				var selection = Builder.BuildSwitch(discriminator, otherwise, (uint)dispatch.Arms.Length);

				foreach (var arm in dispatch.Arms)
				{
					var constant = LLVMValueRef.CreateConstInt(discriminator.TypeOf, arm.Bits);
					selection.AddCase(constant, EdgeTarget(source, arm.Case.Edge));
				}

				return;
			}

			for (var index = 0; index < dispatch.Arms.Length; index++)
			{
				var arm = dispatch.Arms[index];
				var next = index + 1 == dispatch.Arms.Length ? otherwise : codegen.LLVMContext.AppendBasicBlock(function, "mir_enum_alias_next");
				var constant = LLVMValueRef.CreateConstInt(discriminator.TypeOf, arm.Bits);
				var matches = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, discriminator, constant, "mir_enum_alias_match");
				Builder.BuildCondBr(matches, EdgeTarget(source, arm.Case.Edge), next);

				if (index + 1 < dispatch.Arms.Length)
				{
					Builder.PositionAtEnd(next);
				}
			}
		}

		// <summary>
		// Realizes the admitted allocator ABI without silently truncating the byte count.
		// Both heap reservations and generated cleanup registrations use this physical adapter.
		// </summary>
		LLVMValueRef AllocateBacking(LLVMValueRef size, string name, long alignment = 0)
		{
			var adapter = EnsureAllocatorAdapter();
			var effectiveAlignment = alignment > 0 ? alignment : codegen.NativePointerBytes;
			var alignedSize = size.TypeOf.IntWidth < 64
				? Builder.BuildZExtOrBitCast(size, codegen.Int64Type, "mir_allocation_size_u64") : size;

			if (codegen.NativePointerBytes < 8)
			{
				var tooLarge = Builder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, alignedSize,
					LLVMValueRef.CreateConstInt(codegen.Int64Type, uint.MaxValue), "mir_allocation_size_overflow");
				var trap = codegen.LLVMContext.AppendBasicBlock(function, "mir_allocation_size_trap");
				var valid = codegen.LLVMContext.AppendBasicBlock(function, "mir_allocation_size_valid");
				Builder.BuildCondBr(tooLarge, trap, valid);
				Builder.PositionAtEnd(trap);
				EmitSharedPanicEntryCall(MirPanicPayload.ForReason(MirPanicReasonCode.AllocationFailure), 0, 0);
				emitTrap();
				Builder.PositionAtEnd(valid);
			}

			return Builder.BuildCall2(codegen.FunctionTypes[RuntimeRequirementCollector.AllocatorAdapterSymbol], adapter,
				new LLVMValueRef[] { alignedSize, LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)effectiveAlignment) }, name);
		}

		// <summary>
		// Traps through the shared panic adapter when the allocator returns a null pointer.
		// </summary>
		LLVMValueRef EnsureNonNullAllocation(LLVMValueRef allocated)
		{
			var nonNull = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, allocated, nullPointer, "mir_allocation_non_null");
			var failed = codegen.LLVMContext.AppendBasicBlock(function, "mir_allocation_failed");
			var succeeded = codegen.LLVMContext.AppendBasicBlock(function, "mir_allocation_succeeded");
			Builder.BuildCondBr(nonNull, succeeded, failed);
			Builder.PositionAtEnd(failed);
			EmitSharedPanicEntryCall(MirPanicPayload.ForReason(MirPanicReasonCode.AllocationFailure), 0, 0);
			emitTrap();
			Builder.PositionAtEnd(succeeded);

			return allocated;
		}

		// <summary>
		// Emits the module-level hosted allocator adapter once, preserving malloc as the default hosted provider.
		// Exposes the accepted runtime hook signature while forwarding explicit providers when configured.
		// </summary>
		LLVMValueRef EnsureAllocatorAdapter()
		{
			if (_allocatorAdapter is { } existing)
				return existing;

			var pointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
			var functionType = LLVMTypeRef.CreateFunction(pointerType,
				[codegen.Int64Type, codegen.Int64Type], false);
			var adapter = codegen.Module.AddFunction(RuntimeRequirementCollector.AllocatorAdapterSymbol, functionType);
			codegen.Globals[RuntimeRequirementCollector.AllocatorAdapterSymbol] = adapter;
			codegen.FunctionTypes[RuntimeRequirementCollector.AllocatorAdapterSymbol] = functionType;
			_allocatorAdapter = adapter;

			if (RuntimeDeferred)
				return adapter;

			var binding = BindingFor(RuntimeHookFamily.DefaultAllocator);
			if (binding is { IsDefault: false, Provider.HostedRuntime: false })
			{
				var provider = LocateExplicitProvider(binding.Provider, RuntimeHookFamily.DefaultAllocator);
				var explicitBuilder = LLVMBuilderRef.Create(codegen.LLVMContext);
				var explicitEntry = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.v1.entry");
				explicitBuilder.PositionAtEnd(explicitEntry);
				var forwarded = explicitBuilder.BuildCall2(provider.Type, provider.Function,
					new[] { adapter.GetParam(0), adapter.GetParam(1) }, "allocator.provider_call");
				explicitBuilder.BuildRet(forwarded);

				return adapter;
			}

			var adapterBuilder = LLVMBuilderRef.Create(codegen.LLVMContext);
			var entry = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.v1.entry");
			adapterBuilder.PositionAtEnd(entry);
			var size = adapter.GetParam(0);
			var alignment = adapter.GetParam(1);
			var i64 = codegen.Int64Type;
			var zero64 = LLVMValueRef.CreateConstInt(i64, 0);
			var nullValue = LLVMValueRef.CreateConstNull(pointerType);
			var directMax = (ulong)(codegen.NativePointerBytes == 8 ? 16 : 8);
			var alignmentIsZero = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, alignment, zero64, "allocator.alignment_zero");
			var alignmentPower = adapterBuilder.BuildSub(alignment, LLVMValueRef.CreateConstInt(i64, 1), "allocator.alignment_minus_one");
			var alignmentBits = adapterBuilder.BuildAnd(alignment, alignmentPower, "allocator.alignment_mask");
			var alignmentInvalid = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntNE, alignmentBits, zero64, "allocator.alignment_invalid");
			var alignmentTooLarge = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, alignment,
				LLVMValueRef.CreateConstInt(i64, 1UL << 28), "allocator.alignment_overflow");
			var rejectAlignment = adapterBuilder.BuildOr(adapterBuilder.BuildOr(alignmentIsZero, alignmentInvalid, "allocator.alignment_bad"),
				alignmentTooLarge, "allocator.alignment_rejected");
			var rejectSize = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, size, zero64, "allocator.size_zero");
			var reject = adapterBuilder.BuildOr(rejectAlignment, rejectSize, "allocator.rejected");
			var invalidBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.invalid");
			var validBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.valid");
			adapterBuilder.BuildCondBr(reject, invalidBlock, validBlock);
			adapterBuilder.PositionAtEnd(invalidBlock);
			adapterBuilder.BuildRet(nullValue);
			adapterBuilder.PositionAtEnd(validBlock);
			var direct = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntULE, alignment,
				LLVMValueRef.CreateConstInt(i64, directMax), "allocator.alignment_direct");
			var directBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.direct");
			var alignedBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned");
			adapterBuilder.BuildCondBr(direct, directBlock, alignedBlock);
			var pointerSize = LLVMValueRef.CreateConstInt(i64, (ulong)codegen.NativePointerBytes);
			var uintMax = LLVMValueRef.CreateConstInt(i64, uint.MaxValue);
			var mallocParameter = codegen.Types.Lower(codegen.FunctionParameterTypes["malloc"].Single());

			// <summary>
			// Calls the hosted allocator through an overflow-checked 32-bit truncation when required.
			// </summary>
			LLVMValueRef CallMalloc(LLVMBuilderRef target, LLVMValueRef requested)
			{
				if (mallocParameter == codegen.Int32Type)
				{
					var tooBig = target.BuildICmp(LLVMIntPredicate.LLVMIntUGT, requested, uintMax, "allocator.malloc_size_overflow");
					var fitsBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.malloc_fits");
					var overflowBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.malloc_overflow");
					target.BuildCondBr(tooBig, overflowBlock, fitsBlock);
					target.PositionAtEnd(overflowBlock);
					target.BuildRet(nullValue);
					target.PositionAtEnd(fitsBlock);
					requested = target.BuildTrunc(requested, codegen.Int32Type, "allocator.malloc_size_native");
				}

				return target.BuildCall2(codegen.FunctionTypes["malloc"], codegen.Globals["malloc"],
					new LLVMValueRef[] { requested }, "allocator.malloc_call");
			}

			adapterBuilder.PositionAtEnd(directBlock);
			var directResult = CallMalloc(adapterBuilder, size);
			adapterBuilder.BuildRet(directResult);
			adapterBuilder.PositionAtEnd(alignedBlock);
			var headerExtra = adapterBuilder.BuildAdd(alignment, pointerSize, "allocator.header_extra");
			var maxSize = adapterBuilder.BuildSub(LLVMValueRef.CreateConstInt(i64, ulong.MaxValue), headerExtra, "allocator.max_size");
			var sizeOverflow = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, size, maxSize, "allocator.aligned_size_overflow");
			var overflowAlignedBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned_overflow");
			var totalBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned_total");
			adapterBuilder.BuildCondBr(sizeOverflow, overflowAlignedBlock, totalBlock);
			adapterBuilder.PositionAtEnd(overflowAlignedBlock);
			adapterBuilder.BuildRet(nullValue);
			adapterBuilder.PositionAtEnd(totalBlock);
			var total = adapterBuilder.BuildAdd(size, headerExtra, "allocator.aligned_bytes");
			var raw = CallMalloc(adapterBuilder, total);
			var rawBlock = adapterBuilder.InsertBlock;
			var rawIsNull = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, raw, nullValue, "allocator.raw_null");
			var failedBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned_failed");
			var storeBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "allocator.aligned_store");
			adapterBuilder.BuildCondBr(rawIsNull, failedBlock, storeBlock);
			adapterBuilder.PositionAtEnd(failedBlock);
			adapterBuilder.BuildRet(nullValue);
			adapterBuilder.PositionAtEnd(storeBlock);
			var rawInt = adapterBuilder.BuildPtrToInt(raw, i64, "allocator.raw_integer");
			var offset = adapterBuilder.BuildAdd(rawInt, pointerSize, "allocator.align_offset");
			var alignMinusOne = adapterBuilder.BuildSub(alignment, LLVMValueRef.CreateConstInt(i64, 1), "allocator.align_mask");
			var roundedOffset = adapterBuilder.BuildAdd(offset, alignMinusOne, "allocator.align_round_add");
			var invertedMask = adapterBuilder.BuildNot(alignMinusOne, "allocator.align_inverse_mask");
			var alignedInt = adapterBuilder.BuildAnd(roundedOffset, invertedMask, "allocator.aligned_integer");
			var alignedPointer = adapterBuilder.BuildIntToPtr(alignedInt, pointerType, "allocator.aligned_pointer");
			var headerPointer = adapterBuilder.BuildGEP2(codegen.Int8Type, alignedPointer,
				new LLVMValueRef[] { adapterBuilder.BuildSub(zero64, pointerSize, "allocator.header_offset") }, "allocator.header_pointer");
			var pointerSlotType = LLVMTypeRef.CreatePointer(pointerType, 0);
			adapterBuilder.BuildStore(raw, adapterBuilder.BuildBitCast(headerPointer, pointerSlotType, "allocator.header_slot"));
			adapterBuilder.BuildRet(alignedPointer);

			return adapter;
		}

		// <summary>
		// Emits the module-level deallocator adapter once.
		// The original alignment selects the matching direct or aligned free path.
		// </summary>
		LLVMValueRef EnsureDeallocatorAdapter()
		{
			if (_deallocatorAdapter is { } existing)
				return existing;

			var pointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
			var voidType = codegen.VoidType;
			var pointerSlotType = LLVMTypeRef.CreatePointer(pointerType, 0);
			var functionType = LLVMTypeRef.CreateFunction(voidType,
				[pointerType, codegen.Int64Type, codegen.Int64Type], false);
			var adapter = codegen.Module.AddFunction(RuntimeRequirementCollector.DeallocatorAdapterSymbol, functionType);
			codegen.Globals[RuntimeRequirementCollector.DeallocatorAdapterSymbol] = adapter;
			codegen.FunctionTypes[RuntimeRequirementCollector.DeallocatorAdapterSymbol] = functionType;
			_deallocatorAdapter = adapter;

			if (RuntimeDeferred)
				return adapter;

			var binding = BindingFor(RuntimeHookFamily.DefaultDeallocator);
			if (binding is { IsDefault: false, Provider.HostedRuntime: false })
			{
				var provider = LocateExplicitProvider(binding.Provider, RuntimeHookFamily.DefaultDeallocator);
				var explicitBuilder = LLVMBuilderRef.Create(codegen.LLVMContext);
				var explicitEntry = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.v1.entry");
				explicitBuilder.PositionAtEnd(explicitEntry);
				explicitBuilder.BuildCall2(provider.Type, provider.Function,
					new[] { adapter.GetParam(0), adapter.GetParam(1), adapter.GetParam(2) }, "");
				explicitBuilder.BuildRetVoid();

				return adapter;
			}

			if (!codegen.Globals.ContainsKey("free"))
			{
				var noopBuilder = LLVMBuilderRef.Create(codegen.LLVMContext);
				var noopEntry = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.v1.entry");
				noopBuilder.PositionAtEnd(noopEntry);
				noopBuilder.BuildRetVoid();

				return adapter;
			}

			var adapterBuilder = LLVMBuilderRef.Create(codegen.LLVMContext);
			var entry = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.v1.entry");
			adapterBuilder.PositionAtEnd(entry);
			var address = adapter.GetParam(0);
			var alignment = adapter.GetParam(2);
			var i64 = codegen.Int64Type;
			var nullValue = LLVMValueRef.CreateConstNull(pointerType);
			var isNull = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, address, nullValue, "deallocator.null");
			var done = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.done");
			var release = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.release");
			adapterBuilder.BuildCondBr(isNull, done, release);
			adapterBuilder.PositionAtEnd(done);
			adapterBuilder.BuildRetVoid();
			adapterBuilder.PositionAtEnd(release);
			var directMax = (ulong)(codegen.NativePointerBytes == 8 ? 16 : 8);
			var direct = adapterBuilder.BuildICmp(LLVMIntPredicate.LLVMIntULE, alignment,
				LLVMValueRef.CreateConstInt(i64, directMax), "deallocator.direct_alignment");
			var directBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.direct");
			var alignedBlock = codegen.LLVMContext.AppendBasicBlock(adapter, "deallocator.aligned");
			adapterBuilder.BuildCondBr(direct, directBlock, alignedBlock);
			adapterBuilder.PositionAtEnd(directBlock);
			adapterBuilder.BuildCall2(codegen.FunctionTypes["free"], codegen.Globals["free"], new LLVMValueRef[] { address }, "");
			adapterBuilder.BuildRetVoid();
			adapterBuilder.PositionAtEnd(alignedBlock);
			var pointerSize = LLVMValueRef.CreateConstInt(i64, (ulong)codegen.NativePointerBytes);
			var headerPointer = adapterBuilder.BuildGEP2(codegen.Int8Type, address,
				new LLVMValueRef[] { adapterBuilder.BuildSub(LLVMValueRef.CreateConstInt(i64, 0), pointerSize, "deallocator.header_offset") }, "deallocator.header_pointer");
			var raw = adapterBuilder.BuildLoad2(pointerType,
				adapterBuilder.BuildBitCast(headerPointer, pointerSlotType, "deallocator.header_slot"), "deallocator.raw");
			adapterBuilder.BuildCall2(codegen.FunctionTypes["free"], codegen.Globals["free"], new LLVMValueRef[] { raw }, "");
			adapterBuilder.BuildRetVoid();

			return adapter;
		}

		// <summary>
		// Returns the shared aligned, non-null sentinel used by zero-sized owners and dynamic zero-sized arrays.
		// It is never allocated through a provider and is never passed to deallocation.
		// </summary>
		LLVMValueRef ZstSentinelPointer()
		{
			if (_zstSentinel is { } existing)
				return existing;

			var storage = LLVMTypeRef.CreateArray(codegen.Int8Type, 16);
			var global = codegen.Module.AddGlobal(storage, "cvolo_zst_sentinel");
			global.Linkage = LLVMLinkage.LLVMInternalLinkage;
			global.IsGlobalConstant = true;
			global.Initializer = LLVMValueRef.CreateConstNull(storage);
			global.Alignment = 16;
			var pointer = LLVMValueRef.CreateConstBitCast(global, LLVMTypeRef.CreatePointer(codegen.Int8Type, 0));
			_zstSentinel = pointer;

			return pointer;
		}

		// <summary>
		// Allocates exactly once at reservation using the authoritative element stride and checked arithmetic.
		// Zero-sized sentinel backing performs no provider call; a runtime zero count uses an empty null backing.
		// </summary>
		LLVMValueRef ReserveHeap(MirHeapReserve reserve, MirPlaceId reservePlace)
		{
			var selectedPlan = graph.AllocationPlans.FirstOrDefault(candidate => candidate.Reservation == reservePlace)
				?? throw new InvalidOperationException("MIR heap reservation has no selected allocation plan.");
			var hasOwnReservation = selectedPlan.Mode != MirAllocationMode.Synthetic
				&& selectedPlan.Allocate == reservePlace.Block
				&& reserve.Descriptor is not null
				&& Equals(selectedPlan.Descriptor, reserve.Descriptor);
			if (!hasOwnReservation)
			{
				throw new InvalidOperationException("MIR allocation plan does not own its heap reservation.");
			}

			var symbol = plan.Types[reserve.AllocatedType];
			if (codegen.PhysicalContracts is not { } physical || !physical.TryGetLayout(symbol, out var layout))
			{
				throw new InvalidOperationException("MIR reservation lacks a prepared allocation layout.");
			}

			var descriptor = selectedPlan.Descriptor;
			var hasValidDescriptor = descriptor.IsValid()
				&& descriptor.MatchesLayout(layout, codegen.SemanticTarget.LayoutProvenance);
			if (!hasValidDescriptor)
			{
				var message = "MIR reservation descriptor differs from its authoritative physical layout.";

				throw new InvalidOperationException(message);
			}

			if (descriptor.Provider == MirAllocationProvider.Sentinel)
			{
				var sentinel = ZstSentinelPointer();
				Builder.BuildStore(sentinel, backing[reserve.Local]);

				return sentinel;
			}

			if (descriptor.Provider != MirAllocationProvider.Hosted)
			{
				throw new InvalidOperationException("Real heap reservation requires a hosted or sentinel descriptor.");
			}

			if (string.IsNullOrWhiteSpace(descriptor.ProviderIdentity))
			{
				throw new InvalidOperationException("Hosted allocation requires an explicit provider identity.");
			}

			var sizeSlot = Builder.BuildAlloca(codegen.Int64Type, $"mir_allocation_bytes_{reserve.Local.Ordinal}");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int64Type, 0), sizeSlot);
			allocationSizeSlots[reserve.Local] = sizeSlot;

			if (reserve.Count is null)
			{
				var byteLength = descriptor.ByteLength;
				if (byteLength <= 0)
					throw new InvalidOperationException("Non-sentinel heap reservation has zero byte length.");

				var objectSize = LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)byteLength);
				Builder.BuildStore(objectSize, sizeSlot);
				var objectAddress = EnsureNonNullAllocation(AllocateBacking(objectSize, "mir_heap_reserve", descriptor.ElementAlignment));
				Builder.BuildStore(objectAddress, backing[reserve.Local]);

				return objectAddress;
			}

			var stride = descriptor.ElementStride;
			if (stride <= 0)
			{
				throw new InvalidOperationException("Dynamic heap reservation has no positive authoritative stride.");
			}

			var countId = reserve.Count.Value;
			var countInstruction = graph.Blocks[countId.Block.Ordinal].Instructions[countId.Ordinal];
			if (countInstruction is MirIntegerConstant { Value: 0 })
			{
				Builder.BuildStore(nullPointer, backing[reserve.Local]);

				return nullPointer;
			}

			var countRaw = Value(countId);
			var count = countRaw.TypeOf.IntWidth < 64
				? Builder.BuildSExt(countRaw, codegen.Int64Type, "mir_allocation_count")
				: countRaw;
			var maxByteLength = codegen.SemanticTarget.PointerBytes == 4 ? (ulong)uint.MaxValue : (ulong)long.MaxValue;
			var maxCount = (int)Math.Min((ulong)int.MaxValue, maxByteLength / (ulong)stride);
			var maxCountValue = LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)maxCount);
			var negative = Builder.BuildICmp(LLVMIntPredicate.LLVMIntSLT, count, LLVMValueRef.CreateConstInt(codegen.Int64Type, 0), "mir_allocation_negative");
			var tooLarge = Builder.BuildICmp(LLVMIntPredicate.LLVMIntSGT, count, maxCountValue, "mir_allocation_count_overflow");
			var invalid = Builder.BuildOr(negative, tooLarge, "mir_allocation_count_invalid");
			var trap = codegen.LLVMContext.AppendBasicBlock(function, "mir_allocation_count_trap");
			var valid = codegen.LLVMContext.AppendBasicBlock(function, "mir_allocation_count_valid");
			Builder.BuildCondBr(invalid, trap, valid);
			Builder.PositionAtEnd(trap);
			EmitSharedPanicEntryCall(MirPanicPayload.ForReason(MirPanicReasonCode.AllocationFailure), 0, 0);
			emitTrap();
			Builder.PositionAtEnd(valid);

			var isEmpty = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, count, LLVMValueRef.CreateConstInt(codegen.Int64Type, 0), "mir_allocation_empty");
			var emptyBlock = codegen.LLVMContext.AppendBasicBlock(function, "mir_heap_empty");
			var allocateBlock = codegen.LLVMContext.AppendBasicBlock(function, "mir_heap_allocate");
			var continuation = codegen.LLVMContext.AppendBasicBlock(function, "mir_heap_reserve_done");
			Builder.BuildCondBr(isEmpty, emptyBlock, allocateBlock);
			Builder.PositionAtEnd(emptyBlock);
			Builder.BuildStore(nullPointer, backing[reserve.Local]);
			Builder.BuildBr(continuation);
			Builder.PositionAtEnd(allocateBlock);
			var byteSize = Builder.BuildMul(count, LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)stride), "mir_allocation_size");
			Builder.BuildStore(byteSize, sizeSlot);
			var allocated = EnsureNonNullAllocation(AllocateBacking(byteSize, "mir_heap_reserve", descriptor.ElementAlignment));
			var allocatedBlock = Builder.InsertBlock;
			Builder.BuildStore(allocated, backing[reserve.Local]);
			Builder.BuildBr(continuation);
			Builder.PositionAtEnd(continuation);
			var address = Builder.BuildPhi(pointer, "mir_heap_reserve_address");
			address.AddIncoming([nullPointer, allocated], [emptyBlock, allocatedBlock], 2);

			return address;
		}

		// <summary>
		// Initializes every allocated array element directly in the acquired backing in logical order.
		// Zero-byte sentinel backing performs no physical store and resource-bearing non-defaultable elements are rejected before admission.
		// </summary>
		void InitializeHeapElements(MirHeapInitializeElements elements)
		{
			var allocation = elements.Allocation;
			var reserve = (MirHeapReserve)graph.Blocks[allocation.Block.Ordinal].Instructions[allocation.Ordinal];
			if (reserve.Descriptor is not { } descriptor || descriptor.Provider == MirAllocationProvider.Sentinel)
			{
				return;
			}

			if (descriptor.ElementSize == 0 || descriptor.ElementStride <= 0)
				return;

			if (reserve.Count is not { } countId)
				return;

			var countInstruction = graph.Blocks[countId.Block.Ordinal].Instructions[countId.Ordinal];
			if (countInstruction is MirIntegerConstant { Value: 0 })
				return;

			var countRaw = Value(countId);
			var count = countRaw.TypeOf.IntWidth < 64
				? Builder.BuildSExt(countRaw, codegen.Int64Type, "mir_element_init_count")
				: countRaw;
			var baseAddress = places[allocation];
			var header = codegen.LLVMContext.AppendBasicBlock(function, "mir_heap_init_elements_loop");
			var bodyBlock = codegen.LLVMContext.AppendBasicBlock(function, "mir_heap_init_element");
			var done = codegen.LLVMContext.AppendBasicBlock(function, "mir_heap_init_elements_done");
			var initPredecessor = Builder.InsertBlock;
			Builder.BuildBr(header);
			Builder.PositionAtEnd(header);
			var index = Builder.BuildPhi(codegen.Int64Type, "mir_heap_element_index");
			var inRange = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, count, "mir_heap_element_in_range");
			Builder.BuildCondBr(inRange, bodyBlock, done);
			Builder.PositionAtEnd(bodyBlock);
			var byteOffset = Builder.BuildMul(index, LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)descriptor.ElementStride), "mir_heap_element_offset");
			var elementAddress = Builder.BuildGEP2(codegen.Int8Type, baseAddress, new LLVMValueRef[] { byteOffset }, "mir_heap_element_address");
			var elementType = Lower(elements.ElementType);
			var elementPointer = Builder.BuildBitCast(elementAddress, LLVMTypeRef.CreatePointer(elementType, 0), "mir_heap_element_pointer");
			Builder.BuildStore(FormDefault(elements.ElementType), elementPointer);
			var next = Builder.BuildAdd(index, LLVMValueRef.CreateConstInt(codegen.Int64Type, 1), "mir_heap_element_next");
			Builder.BuildBr(header);
			index.AddIncoming(new LLVMValueRef[] { LLVMValueRef.CreateConstInt(codegen.Int64Type, 0), next },
				new LLVMBasicBlockRef[] { initPredecessor, bodyBlock }, 2);
			Builder.PositionAtEnd(done);
		}

		// <summary>
		// Builds the published array descriptor from the reservation backing and dynamic count.
		// </summary>
		void PublishHeap(MirHeapPublish publish)
		{
			var reserve = (MirHeapReserve)graph.Blocks[publish.Allocation.Block.Ordinal].Instructions[publish.Allocation.Ordinal];
			if (reserve.Count is not { } count)
				return;

			var descriptor = LLVMValueRef.CreateConstNull(Lower(reserve.Type));
			descriptor = Builder.BuildInsertValue(descriptor, places[publish.Allocation], 0, "mir_heap_data");
			descriptor = Builder.BuildInsertValue(descriptor, Value(count), 1, "mir_heap_length");
			Builder.BuildStore(descriptor, locals[reserve.Local]);
		}

		// <summary>
		// Checks whether the type owns destructible resources under the graph's storage shapes.
		// </summary>
		bool IsOwner(TypeIdentity type)
		{
			return MirTypeContracts.IsOwned(type, graph.StorageShapes);
		}

		// <summary>
		// Resolves the array state plan when the type is an owned array.
		// </summary>
		OwnershipArrayStatePlan? ArrayState(TypeIdentity type)
		{
			if (graph.StorageShapes.GetValueOrDefault(type) is not HirArrayShape array)
			{
				return null;
			}

			if (!IsOwner(type))
			{
				return null;
			}

			return new OwnershipArrayStatePlan(type, array.Element, array.Extent);
		}

		// <summary>
		// Checks whether the type is a destructor-free owned struct with independent child state.
		// Independent logical child state is transported with local SSA values, not as a callable ABI.
		// </summary>
		bool HasIndependentFields(TypeIdentity type)
		{
			if (!IsOwner(type))
			{
				return false;
			}

			return graph.StorageShapes.GetValueOrDefault(type) is HirStructShape { Destructor: null };
		}

		// <summary>
		// Reports whether the type transports independent child state through arrays or struct fields.
		// </summary>
		bool CarriesIndependentState(TypeIdentity type)
		{
			if (ArrayState(type) is not null)
			{
				return true;
			}

			return HasIndependentFields(type);
		}

		// <summary>
		// Computes the state type for a type.
		// A destructor-free struct uses declaration order for owning fields; whole custom-destructor and tagged owners retain a single bit.
		// </summary>
		LLVMTypeRef StateType(TypeIdentity type)
		{
			if (ArrayState(type) is { } array)
				return LLVMTypeRef.CreateArray(codegen.Int1Type, (uint)array.Extent);

			if (graph.StorageShapes.GetValueOrDefault(type) is HirStructShape { Destructor: null } structure)
			{
				return LlvmContextTypes.Struct(
					codegen.LLVMContext,
					structure.Fields
						.Where(field => IsOwner(field.Type))
						.Select(field => StateType(field.Type))
						.ToArray(),
					false);
			}

			return codegen.Int1Type;
		}

		// <summary>
		// Returns the state slot ordinal for the given field among owned fields in declaration order.
		// </summary>
		int FieldStateIndex(TypeIdentity owner, int ordinal)
		{
			var structure = (HirStructShape)graph.StorageShapes[owner];

			return structure.Fields
				.Take(ordinal)
				.Count(field => IsOwner(field.Type));
		}

		// <summary>
		// Addresses the state slot for a field of an owner.
		// </summary>
		LLVMValueRef FieldState(TypeIdentity owner, LLVMValueRef state, int ordinal)
		{
			return Builder.BuildGEP2(StateType(owner), state,
				new LLVMValueRef[] { zero, LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)FieldStateIndex(owner, ordinal)) }, "mir_field_state");
		}

		// <summary>
		// Addresses the payload field of an owner using the planned physical field index.
		// </summary>
		LLVMValueRef FieldPayload(TypeIdentity owner, LLVMValueRef address, int ordinal)
		{
			return Builder.BuildGEP2(Lower(owner), address,
				new LLVMValueRef[] { zero, LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)plan.Structures[owner].Fields[ordinal].PhysicalIndex) }, "mir_drop_field");
		}

		// <summary>
		// Returns the live bit constant used for available owner state.
		// </summary>
		LLVMValueRef Live()
		{
			return LLVMValueRef.CreateConstInt(codegen.Int1Type, 1);
		}

		// <summary>
		// Builds a fully live state mask for every element of an owned array.
		// </summary>
		LLVMValueRef FullArrayState(TypeIdentity type)
		{
			var state = LLVMValueRef.CreateConstNull(StateType(type));
			var extent = ArrayState(type)!.Extent;

			for (var index = 0; index < extent; index++)
			{
				state = Builder.BuildInsertValue(state, Live(), (uint)index, "mir_owner_live_slot");
			}

			return state;
		}

		// <summary>
		// Builds the full live state for a type.
		// Whole struct and tagged transfers are verified complete by the producer; only direct arrays may transfer holes through the ABI.
		// </summary>
		LLVMValueRef FullState(TypeIdentity type)
		{
			if (ArrayState(type) is not null)
				return FullArrayState(type);

			if (graph.StorageShapes.GetValueOrDefault(type) is not HirStructShape { Destructor: null } structure)
			{
				return Live();
			}

			var state = LLVMValueRef.CreateConstNull(StateType(type));
			var slot = 0u;

			foreach (var field in structure.Fields.Where(field => IsOwner(field.Type)))
			{
				state = Builder.BuildInsertValue(state, FullState(field.Type), slot++, "mir_full_field_state");
			}

			return state;
		}

		// <summary>
		// Builds the state of a struct value from the actual state of each staged owning child.
		// Includes holes in a nested structure.
		// </summary>
		LLVMValueRef FormFieldState(MirStructValue structure)
		{
			var shape = (HirStructShape)graph.StorageShapes[structure.Type];
			var state = LLVMValueRef.CreateConstNull(StateType(structure.Type));

			for (var ordinal = 0; ordinal < shape.Fields.Length; ordinal++)
			{
				if (!IsOwner(shape.Fields[ordinal].Type))
					continue;

				var operand = structure.Fields.Single(field => field.FieldOrdinal == ordinal).Value;
				state = Builder.BuildInsertValue(state, TransferredState(operand), (uint)FieldStateIndex(structure.Type, ordinal), "mir_formed_field_state");
			}

			return state;
		}

		// <summary>
		// Returns the recorded state for a value, or its full state when no explicit state was recorded.
		// </summary>
		LLVMValueRef TransferredState(MirValueId value)
		{
			var type = ValueType(value);

			return valueStates.TryGetValue(value, out var state) ? state : FullState(type);
		}

		// <summary>
		// Checks whether the place is an immediate direct array element.
		// Its state is always the element availability bit even for recursively owned types; nested projections do not inherit a fabricated mask.
		// </summary>
		bool IsWholeElementPlace(MirPlaceId place)
		{
			if (graph.Blocks[place.Block.Ordinal].Instructions[place.Ordinal] is not MirIndexAddress index)
			{
				return false;
			}

			return graph.Blocks[index.Receiver.Block.Ordinal].Instructions[index.Receiver.Ordinal] is MirLocalAddress;
		}

		// <summary>
		// Addresses the state slot for an element of an owned array.
		// </summary>
		LLVMValueRef SlotState(TypeIdentity array, LLVMValueRef state, LLVMValueRef index)
		{
			return Builder.BuildGEP2(StateType(array), state, new LLVMValueRef[] { zero, index }, "mir_owner_slot");
		}

		// <summary>
		// Compares the original index before choosing a safe address.
		// Invalid queries return false without reading payload.
		// </summary>
		LLVMValueRef QueryLive(MirIsLive query)
		{
			var index = Value(query.Index);
			if (index.TypeOf.IntWidth < 64)
			{
				index = ScalarPrimitiveFacts.IsSignedInteger(ValueType(query.Index))
					? Builder.BuildSExt(index, codegen.Int64Type) : Builder.BuildZExt(index, codegen.Int64Type);
			}

			var valid = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)query.Extent));
			var safe = Builder.BuildSelect(valid, index, LLVMValueRef.CreateConstNull(codegen.Int64Type));
			var slot = SlotState(((MirPlaceInstruction)graph.Blocks[query.Array.Block.Ordinal].Instructions[query.Array.Ordinal]).Type,
				placeStates[query.Array], Builder.BuildTrunc(safe, codegen.Int32Type));

			return Builder.BuildAnd(valid, Builder.BuildLoad2(codegen.Int1Type, slot), "mir_is_live");
		}

		// <summary>
		// Executes the admitted canonical cleanup recipes in their supplied order.
		// State is cleared at the selected destruction, not at the end of the surrounding lexical scope; backing ownership is independent.
		// </summary>
		void EmitCleanup(ImmutableArray<MirBoundCleanupStep> operations)
		{
			for (var index = 0; index < operations.Length;)
			{
				var root = operations[index];
				if (root.Step.Kind == MirDropStepKind.GuardBacking)
				{
					var backingLocal = root.Local;
					var hasGuardedShape = backingLocal is not null
						&& root.Allocation is not null
						&& root.ByteLength >= 0
						&& index + 2 < operations.Length;
					if (!hasGuardedShape)
					{
						throw new InvalidOperationException("Backing release lacks an exact guarded discharge triple.");
					}

					var backingLocalId = backingLocal!.Value;
					var release = operations[index + 1];
					var discharge = operations[index + 2];
					if (!MatchesBackingTriple(root, release, discharge, backingLocalId, index))
					{
						throw new InvalidOperationException("Backing release triple differs from its exact allocation obligation.");
					}

					ReleaseBacking(root);
					index += 3;

					continue;
				}

				if (root.Step.Kind == MirDropStepKind.SelectDestructorChild)
				{
					var receiver = Builder.BuildLoad2(pointer, locals[root.Receiver!.Value]);
					var child = FieldPayload(graph.DestructorOwner!, receiver, root.Step.Slot!.Value);
					DropWhole(root.Step.Type, child);
					index += 1 + graph.DropRecipes[root.Step.Type].Length;

					continue;
				}

				LLVMValueRef address;
				LLVMValueRef state;

				if (root.Local is { } local)
				{
					address = locals.TryGetValue(local, out var slot) ? slot : Builder.BuildLoad2(pointer, backing[local]);
					state = ownerStates[local];
				}
				else if (root.Place is { } place)
				{
					address = places[place];
					state = placeStates[place];
				}
				else
				{
					(address, state) = discardedOwners[root.Step.Type];
				}

				if (root.Place is { } selected && IsWholeElementPlace(selected))
				{
					GuardOwner(state, () => DropWhole(root.Step.Type, address));
				}
				else
				{
					DropOwner(root.Step.Type, address, state);
				}

				index += graph.DropRecipes[root.Step.Type].Length;
			}

			// <summary>
			// Checks that the release and discharge steps belong to the same guarded backing obligation as the root.
			// </summary>
			bool MatchesBackingTriple(MirBoundCleanupStep root, MirBoundCleanupStep release, MirBoundCleanupStep discharge, HirLocalId backingLocal, int index)
			{
				if (release.Step.Kind != MirDropStepKind.ReleaseBacking || release.Step.Parent != index)
				{
					return false;
				}

				if (discharge.Step.Kind != MirDropStepKind.DischargeBacking || discharge.Step.Parent != index)
				{
					return false;
				}

				if (release.Local != backingLocal || discharge.Local != backingLocal)
				{
					return false;
				}

				if (release.Reservation != root.Reservation || discharge.Reservation != root.Reservation)
				{
					return false;
				}

				if (release.Allocation != root.Allocation || discharge.Allocation != root.Allocation)
				{
					return false;
				}

				if (!string.Equals(release.AllocatorIdentity, root.AllocatorIdentity, StringComparison.Ordinal))
				{
					return false;
				}

				if (!string.Equals(discharge.AllocatorIdentity, root.AllocatorIdentity, StringComparison.Ordinal))
				{
					return false;
				}

				if (!string.Equals(release.AllocatorInstanceIdentity, root.AllocatorInstanceIdentity, StringComparison.Ordinal))
				{
					return false;
				}

				if (!string.Equals(discharge.AllocatorInstanceIdentity, root.AllocatorInstanceIdentity, StringComparison.Ordinal))
				{
					return false;
				}

				if (!string.Equals(release.PlanIdentity, root.PlanIdentity, StringComparison.Ordinal))
				{
					return false;
				}

				if (!string.Equals(discharge.PlanIdentity, root.PlanIdentity, StringComparison.Ordinal))
				{
					return false;
				}

				if (release.ByteLength != root.ByteLength || discharge.ByteLength != root.ByteLength)
				{
					return false;
				}

				if (release.AllocationProvider != root.AllocationProvider || discharge.AllocationProvider != root.AllocationProvider)
				{
					return false;
				}

				return release.InitializedExtent == root.InitializedExtent
					&& discharge.InitializedExtent == root.InitializedExtent;
			}
		}

		// <summary>
		// Releases the backing storage for one verified cleanup obligation through the selected allocator.
		// </summary>
		void ReleaseBacking(MirBoundCleanupStep obligation)
		{
			var local = obligation.Local!.Value;
			var reservation = obligation.Reservation
				?? throw new InvalidOperationException("Backing release lacks an exact reservation identity.");
			var plan = graph.AllocationPlans.FirstOrDefault(candidate => candidate is not null
				&& candidate.Local == local && candidate.Reservation == reservation
				&& candidate.Mode != MirAllocationMode.Synthetic
				&& MirAllocationPlanValidator.IsValid(graph, candidate))
				?? throw new InvalidOperationException("Release lacks an exact selected allocation plan.");
			var matchesPlan = string.Equals(obligation.PlanIdentity, MirAllocationContract.PlanIdentity(plan), StringComparison.Ordinal)
				&& obligation.AllocationProvider == plan.Descriptor.Provider
				&& string.Equals(obligation.AllocatorIdentity, plan.Descriptor.ProviderIdentity, StringComparison.Ordinal)
				&& string.Equals(obligation.AllocatorInstanceIdentity, plan.AllocatorInstanceIdentity, StringComparison.Ordinal);
			if (!matchesPlan)
			{
				var message = "Backing release provider or allocator instance differs from the selected plan.";

				throw new InvalidOperationException(message);
			}

			var slot = backing[local];
			var address = Builder.BuildLoad2(pointer, slot, "mir_backing_address");

			if (plan.Descriptor.Provider is MirAllocationProvider.Sentinel or MirAllocationProvider.Static or MirAllocationProvider.Borrowed)
			{
				Builder.BuildStore(nullPointer, slot);

				return;
			}

			var hostedMessage = "Hosted release lacks an exact hosted provider and allocator instance identity.";

			if (plan.Descriptor is not { Provider: MirAllocationProvider.Hosted } hosted)
			{
				throw new InvalidOperationException(hostedMessage);
			}

			var hasValidIdentity = !string.IsNullOrWhiteSpace(hosted.ProviderIdentity)
				&& !string.IsNullOrWhiteSpace(plan.AllocatorInstanceIdentity)
				&& !string.Equals(plan.AllocatorInstanceIdentity, "heap.allocator", StringComparison.Ordinal)
				&& (hosted.ByteLength > 0 || hosted.DynamicElementCount);
			if (!hasValidIdentity)
			{
				throw new InvalidOperationException(hostedMessage);
			}

			if (plan.Reservation is { } reservationPlace)
			{
				var reserveInstruction = graph.Blocks[reservationPlace.Block.Ordinal].Instructions[reservationPlace.Ordinal];
				if (reserveInstruction is MirHeapReserve { Count: { } countId })
				{
					if (graph.Blocks[countId.Block.Ordinal].Instructions[countId.Ordinal] is MirIntegerConstant { Value: 0 })
					{
						Builder.BuildStore(nullPointer, slot);

						return;
					}
				}
			}

			var acquired = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, address, nullPointer);

			if (_zstSentinel is { } sentinel)
			{
				var notSentinel = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, address, sentinel, "mir_backing_not_zst_sentinel");
				acquired = Builder.BuildAnd(acquired, notSentinel, "mir_backing_releasable");
			}

			var release = codegen.LLVMContext.AppendBasicBlock(function, "mir_release_backing");
			var done = codegen.LLVMContext.AppendBasicBlock(function, "mir_backing_discharged");
			Builder.BuildCondBr(acquired, release, done);
			Builder.PositionAtEnd(release);
			var adapter = EnsureDeallocatorAdapter();
			var releaseSize = allocationSizeSlots.TryGetValue(local, out var sizeSlot)
				? Builder.BuildLoad2(codegen.Int64Type, sizeSlot, "mir_release_size")
				: LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)(hosted.DynamicElementCount
					? hosted.ElementStride : hosted.ByteLength));
			Builder.BuildCall2(codegen.FunctionTypes[RuntimeRequirementCollector.DeallocatorAdapterSymbol], adapter,
				new LLVMValueRef[] { address, releaseSize, LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)hosted.ElementAlignment) }, "");
			Builder.BuildStore(nullPointer, slot);
			Builder.BuildBr(done);
			Builder.PositionAtEnd(done);
		}

		// <summary>
		// Drops one owner according to its recipe.
		// Partial structs visit independent child states in recipe order; a whole owner is guarded before inspecting any active payload.
		// </summary>
		void DropOwner(TypeIdentity type, LLVMValueRef address, LLVMValueRef state)
		{
			if (type.Equals(TypeSymbol.String.Identity))
			{
				GuardOwner(state, () => DropString(address));

				return;
			}

			var recipe = graph.DropRecipes[type];

			if (ArrayState(type) is { } array)
			{
				DropArray(array, address, state);

				return;
			}

			if (graph.StorageShapes[type] is HirStructShape { Destructor: null })
			{
				foreach (var child in recipe.Where(step => step.Parent == 0 && step.Kind == MirDropStepKind.SelectField))
				{
					var ordinal = child.Slot!.Value;
					DropOwner(child.Type, FieldPayload(type, address, ordinal), FieldState(type, state, ordinal));
				}

				return;
			}

			GuardOwner(state, () => DropWhole(type, address));
		}

		// <summary>
		// Releases one owned string payload when the owner is live.
		// Whole-live authority is established by the guarded caller, active variant, or explicit destructor-child entry.
		// </summary>
		void DropString(LLVMValueRef address)
		{
			var text = Builder.BuildLoad2(Lower(TypeSymbol.String.Identity), address, "mir_string_release_value");
			var isNull = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, text, nullPointer, "mir_string_release_null");
			var inspectBlock = codegen.LLVMContext.AppendBasicBlock(function, "mir_string_release_inspect");
			var releaseBlock = codegen.LLVMContext.AppendBasicBlock(function, "mir_string_release_owned");
			var doneBlock = codegen.LLVMContext.AppendBasicBlock(function, "mir_string_release_done");
			Builder.BuildCondBr(isNull, doneBlock, inspectBlock);

			Builder.PositionAtEnd(inspectBlock);
			var flags = NativeStringLayout.LoadFlags(codegen, text, "mir_string_release_flags");
			var owned = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, flags,
				LLVMValueRef.CreateConstInt(codegen.Int64Type, 1), "mir_string_release_is_owned");
			Builder.BuildCondBr(owned, releaseBlock, doneBlock);

			Builder.PositionAtEnd(releaseBlock);
			var headerSize = (ulong)NativeStringLayout.HeaderSize(codegen);
			var headerIndex = LLVMValueRef.CreateConstInt(codegen.Int64Type, unchecked((ulong)-(long)headerSize), true);
			var basePointer = Builder.BuildGEP2(codegen.Int8Type, text, new[] { headerIndex }, "mir_string_release_base");
			var byteLength = NativeStringLayout.LoadByteLength(codegen, text, "mir_string_release_bytes");
			var totalBytes = Builder.BuildAdd(byteLength,
				LLVMValueRef.CreateConstInt(codegen.Int64Type, headerSize + 1), "mir_string_release_total");
			var adapter = EnsureDeallocatorAdapter();
			var alignment = LLVMValueRef.CreateConstInt(codegen.Int64Type, (ulong)codegen.NativePointerBytes);
			Builder.BuildCall2(codegen.FunctionTypes[RuntimeRequirementCollector.DeallocatorAdapterSymbol], adapter,
				new[] { basePointer, totalBytes, alignment }, "");
			Builder.BuildBr(doneBlock);
			Builder.PositionAtEnd(doneBlock);
		}

		// <summary>
		// Drops a whole owner by executing its top-level recipe steps in order.
		// </summary>
		void DropWhole(TypeIdentity type, LLVMValueRef address)
		{
			if (type.Equals(TypeSymbol.String.Identity))
			{
				DropString(address);

				return;
			}

			var recipe = graph.DropRecipes[type];

			if (ArrayState(type) is { } array)
			{
				// The enclosing owner already proved this complete array
				// live. No independent state ABI is present in its payload.
				DropArraySlots(array, address, null);

				return;
			}

			var tagged = graph.StorageShapes[type] is HirOptionShape or HirResultShape or HirUnionShape;
			var tag = tagged ? Builder.BuildLoad2(codegen.Int8Type, codegen.GetUnionTagPointer(Lower(type), address, "mir_drop_tag_address")) : default;

			foreach (var step in recipe.Where(step => step.Parent == 0))
			{
				switch (step.Kind)
				{
					case MirDropStepKind.InvokeDestructor:
						InvokeDestructor(step.Callable!, address);

						break;

					case MirDropStepKind.SelectField:
						DropWhole(step.Type, FieldPayload(type, address, step.Slot!.Value));

						break;

					case MirDropStepKind.ReleaseStringPayload:
						DropString(address);

						break;

					case MirDropStepKind.SelectActiveVariant:
						var active = codegen.LLVMContext.AppendBasicBlock(function, "mir_drop_active_variant");
						var next = codegen.LLVMContext.AppendBasicBlock(function, "mir_drop_variant_done");
						Builder.BuildCondBr(Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, tag, TagConstant(step.Slot!.Value)), active, next);
						Builder.PositionAtEnd(active);
						DropWhole(step.Type, codegen.GetUnionPayloadPointer(Lower(type), address, "mir_drop_payload"));
						Builder.BuildBr(next);
						Builder.PositionAtEnd(next);

						break;
				}
			}
		}

		// <summary>
		// Runs the destruction action only when the owner's live state bit is set, clearing the bit first.
		// </summary>
		void GuardOwner(LLVMValueRef state, Action destroyOwner)
		{
			var destroy = codegen.LLVMContext.AppendBasicBlock(function, "mir_destroy_owner");
			var done = codegen.LLVMContext.AppendBasicBlock(function, "mir_owner_discharged");
			Builder.BuildCondBr(Builder.BuildLoad2(codegen.Int1Type, state), destroy, done);
			Builder.PositionAtEnd(destroy);
			Builder.BuildStore(LLVMValueRef.CreateConstNull(codegen.Int1Type), state);
			destroyOwner();
			Builder.BuildBr(done);
			Builder.PositionAtEnd(done);
		}

		// <summary>
		// Calls the selected destructor for an owner address.
		// </summary>
		void InvokeDestructor(TypeIdentity destructor, LLVMValueRef address)
		{
			var target = plan.ByCallable[destructor];
			Builder.BuildCall2(codegen.FunctionTypes[target.Name], codegen.Globals[target.Name], new LLVMValueRef[] { address }, "");
		}

		// <summary>
		// Materializes only live elements of a partially available array into the move scratch slot.
		// Inactive transport bytes are neutral; their availability is preserved separately and they are never loaded from the owner.
		// </summary>
		LLVMValueRef MoveArrayPayload(OwnershipArrayStatePlan array, LLVMValueRef source, LLVMValueRef state)
		{
			var type = Lower(array.Type);
			var scratch = moveScratch[array.Type];
			Builder.BuildStore(LLVMValueRef.CreateConstNull(type), scratch);
			CopyLiveArray(array, source, scratch, state);

			return Builder.BuildLoad2(type, scratch, "mir_moved_payload");
		}

		// <summary>
		// Copies direct array owners and array fields of a staged struct into their actual destination.
		// The same live-only loop inspects each element's availability before copying payload bytes.
		// </summary>
		void CopyLiveArray(OwnershipArrayStatePlan array, LLVMValueRef source, LLVMValueRef target, LLVMValueRef state)
		{
			var type = Lower(array.Type);
			var entry = Builder.InsertBlock;
			var check = codegen.LLVMContext.AppendBasicBlock(function, "mir_move_array_check");
			var inspect = codegen.LLVMContext.AppendBasicBlock(function, "mir_move_array_inspect");
			var copy = codegen.LLVMContext.AppendBasicBlock(function, "mir_move_live_slot");
			var next = codegen.LLVMContext.AppendBasicBlock(function, "mir_move_array_next");
			var done = codegen.LLVMContext.AppendBasicBlock(function, "mir_move_array_done");
			Builder.BuildBr(check);

			Builder.PositionAtEnd(check);
			var index = Builder.BuildPhi(codegen.Int32Type, "mir_move_index");
			index.AddIncoming([zero], [entry], 1);
			Builder.BuildCondBr(Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index,
				LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)array.Extent)), inspect, done);

			Builder.PositionAtEnd(inspect);
			var available = Builder.BuildLoad2(codegen.Int1Type, SlotState(array.Type, state, index));
			Builder.BuildCondBr(available, copy, next);

			Builder.PositionAtEnd(copy);
			var original = Builder.BuildGEP2(type, source, new LLVMValueRef[] { zero, index }, "mir_move_source_slot");
			var destination = Builder.BuildGEP2(type, target, new LLVMValueRef[] { zero, index }, "mir_move_destination_slot");
			Builder.BuildStore(Builder.BuildLoad2(Lower(array.Element), original), destination);
			Builder.BuildBr(next);

			Builder.PositionAtEnd(next);
			var increment = Builder.BuildAdd(index, LLVMValueRef.CreateConstInt(codegen.Int32Type, 1));
			Builder.BuildBr(check);
			index.AddIncoming([increment], [next], 1);

			Builder.PositionAtEnd(done);
		}

		// <summary>
		// Drops every slot of an owned array through the bounded reverse slot loop.
		// A live element uses its verified whole-owner recipe, including active variant selection rather than an assumed single destructor.
		// </summary>
		void DropArray(OwnershipArrayStatePlan array, LLVMValueRef address, LLVMValueRef state)
		{
			DropArraySlots(array, address, state);
		}

		// <summary>
		// Runs one reverse logical loop for direct array masks and complete nested payloads.
		// A null mask is permitted only by the whole-owner recipe, never by an unknown direct array.
		// </summary>
		void DropArraySlots(OwnershipArrayStatePlan array, LLVMValueRef address, LLVMValueRef? state)
		{
			var entry = Builder.InsertBlock;
			var check = codegen.LLVMContext.AppendBasicBlock(function, "mir_drop_array_check");
			var body = codegen.LLVMContext.AppendBasicBlock(function, "mir_drop_array_slot");
			var done = codegen.LLVMContext.AppendBasicBlock(function, "mir_drop_array_done");
			Builder.BuildBr(check);
			Builder.PositionAtEnd(check);
			var remaining = Builder.BuildPhi(codegen.Int32Type, "mir_drop_remaining");
			remaining.AddIncoming([LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)array.Extent)], [entry], 1);
			Builder.BuildCondBr(Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, remaining, zero), body, done);
			Builder.PositionAtEnd(body);
			var index = Builder.BuildSub(remaining, LLVMValueRef.CreateConstInt(codegen.Int32Type, 1));
			var element = Builder.BuildGEP2(Lower(array.Type), address, new LLVMValueRef[] { zero, index }, "mir_drop_element");

			if (state is { } mask)
			{
				GuardOwner(SlotState(array.Type, mask, index), () => DropWhole(array.Element, element));
			}
			else
			{
				DropWhole(array.Element, element);
			}

			var repeat = Builder.InsertBlock;
			Builder.BuildBr(check);
			remaining.AddIncoming([index], [repeat], 1);
			Builder.PositionAtEnd(done);
		}

		// <summary>
		// Returns the common defer owner stack header type.
		// The header is shared by all actions while each registration has independent evaluated snapshots.
		// </summary>
		LLVMTypeRef DeferHeader()
		{
			return LlvmContextTypes.Struct(codegen.LLVMContext, [pointer, codegen.Int32Type], false);
		}

		// <summary>
		// Returns the non-zero tag constant associated with a cleanup action region.
		// </summary>
		LLVMValueRef ActionTag(HirRegionId action)
		{
			return LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)action.Ordinal + 1);
		}

		// <summary>
		// Builds the defer node type with the common header and one snapshot payload per captured local.
		// </summary>
		LLVMTypeRef DeferNode(MirDeferRegister register)
		{
			var fields = new List<LLVMTypeRef> { pointer, codegen.Int32Type };

			foreach (var snapshot in register.Snapshots)
			{
				var type = ValueType(snapshot.Value);
				fields.Add(Lower(type));

				if (snapshot.Destination is not null)
				{
					fields.Add(StateType(type));
				}
			}

			return LlvmContextTypes.Struct(codegen.LLVMContext, fields.ToArray(), false);
		}

		// <summary>
		// Addresses one field of a defer node by ordinal.
		// </summary>
		LLVMValueRef NodeField(LLVMTypeRef type, LLVMValueRef node, uint ordinal)
		{
			return Builder.BuildGEP2(type, node, new LLVMValueRef[] { zero, LLVMValueRef.CreateConstInt(codegen.Int32Type, ordinal) }, "mir_defer_field");
		}

		// <summary>
		// Pushes one defer registration node onto the action's owner stack and stores its snapshots.
		// </summary>
		void PushDefer(MirDeferRegister register)
		{
			var type = DeferNode(register);
			var head = stackHeads[actionOwners[register.Action]];
			var previous = Builder.BuildLoad2(pointer, head);
			var size = LLVMValueRef.CreateConstInt(codegen.Int64Type, AllocationSize(type));
			var node = EnsureNonNullAllocation(AllocateBacking(size, "mir_defer_push", 16));
			Builder.BuildStore(previous, NodeField(type, node, 0));
			Builder.BuildStore(ActionTag(register.Action), NodeField(type, node, 1));
			var ordinal = 2u;

			foreach (var snapshot in register.Snapshots)
			{
				Builder.BuildStore(Value(snapshot.Value), NodeField(type, node, ordinal++));

				if (snapshot.Destination is not null)
				{
					Builder.BuildStore(TransferredState(snapshot.Value), NodeField(type, node, ordinal++));
				}
			}

			Builder.BuildStore(node, head);
		}

		// <summary>
		// Unlinks and copies exactly the selected activation before entering its cleanup body.
		// The invocation owns its snapshots after free.
		// </summary>
		void PopDefer(HirRegionId action)
		{
			var register = registrations[action];
			var type = DeferNode(register);
			var head = stackHeads[actionOwners[action]];
			var node = Builder.BuildLoad2(pointer, head, "mir_defer_pop");
			var previous = Builder.BuildLoad2(pointer, NodeField(type, node, 0));
			Builder.BuildStore(previous, head);
			var ordinal = 2u;

			foreach (var snapshot in register.Snapshots)
			{
				var key = (action, snapshot.Local);
				var storage = ValueType(snapshot.Value);
				Builder.BuildStore(Builder.BuildLoad2(Lower(storage), NodeField(type, node, ordinal++)), snapshots[key]);

				if (snapshot.Destination is not null)
				{
					Builder.BuildStore(Builder.BuildLoad2(StateType(storage), NodeField(type, node, ordinal++)), snapshotStates[key]);
				}
			}

			var adapter = EnsureDeallocatorAdapter();
			var size = LLVMValueRef.CreateConstInt(codegen.Int64Type, AllocationSize(type));
			Builder.BuildCall2(codegen.FunctionTypes[RuntimeRequirementCollector.DeallocatorAdapterSymbol], adapter,
				new LLVMValueRef[] { node, size, LLVMValueRef.CreateConstInt(codegen.Int64Type, 16) }, "");
		}

		// <summary>
		// Copies a moved nested owner into a new destination using its exact state.
		// Detached children are copied normally; owned children are guarded without reading unavailable payload bytes.
		// </summary>
		void CopyLiveOwner(TypeIdentity type, LLVMValueRef source, LLVMValueRef destination, LLVMValueRef state)
		{
			if (type.Equals(TypeSymbol.String.Identity))
			{
				var stringCopy = codegen.LLVMContext.AppendBasicBlock(function, "mir_defer_copy_string_live");
				var stringDone = codegen.LLVMContext.AppendBasicBlock(function, "mir_defer_copy_string_done");
				Builder.BuildCondBr(Builder.BuildLoad2(codegen.Int1Type, state), stringCopy, stringDone);
				Builder.PositionAtEnd(stringCopy);
				Builder.BuildStore(Builder.BuildLoad2(Lower(type), source), destination);
				Builder.BuildBr(stringDone);
				Builder.PositionAtEnd(stringDone);

				return;
			}

			if (ArrayState(type) is { } array)
			{
				CopyLiveArray(array, source, destination, state);

				return;
			}

			if (graph.StorageShapes[type] is HirStructShape { Destructor: null } structure)
			{
				for (var ordinal = 0; ordinal < structure.Fields.Length; ordinal++)
				{
					var field = structure.Fields[ordinal];
					var from = FieldPayload(type, source, ordinal);
					var to = FieldPayload(type, destination, ordinal);

					if (IsOwner(field.Type))
					{
						CopyLiveOwner(field.Type, from, to, FieldState(type, state, ordinal));
					}
					else
					{
						Builder.BuildStore(Builder.BuildLoad2(Lower(field.Type), from), to);
					}
				}

				return;
			}

			var copy = codegen.LLVMContext.AppendBasicBlock(function, "mir_defer_copy_live");
			var done = codegen.LLVMContext.AppendBasicBlock(function, "mir_defer_copy_done");
			Builder.BuildCondBr(Builder.BuildLoad2(codegen.Int1Type, state), copy, done);
			Builder.PositionAtEnd(copy);
			Builder.BuildStore(Builder.BuildLoad2(Lower(type), source), destination);
			Builder.BuildBr(done);
			Builder.PositionAtEnd(done);
		}

		// <summary>
		// Resolves the captured logical index even when the element has zero physical size.
		// Walks nested field projections to the originating index address.
		// </summary>
		LLVMValueRef LogicalIndex(MirPlaceId place)
		{
			var instruction = graph.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];

			while (instruction is MirFieldAddress field)
			{
				place = field.Receiver;
				instruction = graph.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];
			}

			return Value(((MirIndexAddress)instruction).Index);
		}

		// <summary>
		// Emits the module-level growable UTF-8 sink used by value-producing string interpolation.
		// The builder context is a three-word record with payload pointer, byte length, and allocated capacity.
		// Growth allocates through the allocator adapter, copies existing bytes, releases the old block, and panics on failure.
		// </summary>
		LLVMValueRef EnsureInterpolationSink()
		{
			if (_interpolationSink is { } cached)
				return cached;

			var pointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
			var i64 = codegen.Int64Type;
			var i32 = codegen.Int32Type;
			var builderType = LlvmContextTypes.Struct(codegen.LLVMContext, [pointerType, i64, i64], false);
			var builderPointerType = LLVMTypeRef.CreatePointer(builderType, 0);
			var sinkType = LLVMTypeRef.CreateFunction(codegen.VoidType, [pointerType, pointerType, i64], false);
			var function = codegen.Module.AddFunction("$__cvolo_string_builder_sink", sinkType);
			codegen.Globals["$__cvolo_string_builder_sink"] = function;
			codegen.FunctionTypes["$__cvolo_string_builder_sink"] = sinkType;

			var sinkBuilder = LLVMBuilderRef.Create(codegen.LLVMContext);
			var entry = codegen.LLVMContext.AppendBasicBlock(function, "builder_entry");
			sinkBuilder.PositionAtEnd(entry);
			var contextAddress = function.GetParam(0);
			var incomingBytes = function.GetParam(1);
			var incomingLength = function.GetParam(2);
			var context = sinkBuilder.BuildBitCast(contextAddress, builderPointerType, "builder_context");

			// <summary>
			// Addresses one field of the string builder context by ordinal.
			// </summary>
			LLVMValueRef FieldPointer(int field, string name)
			{
				return sinkBuilder.BuildGEP2(builderType, context,
					new[] { LLVMValueRef.CreateConstInt(i32, (ulong)field) }, name);
			}

			var data = sinkBuilder.BuildLoad2(pointerType, FieldPointer(0, "builder_data_address"), "builder_data");
			var currentLength = sinkBuilder.BuildLoad2(i64, FieldPointer(1, "builder_length_address"), "builder_length");
			var capacity = sinkBuilder.BuildLoad2(i64, FieldPointer(2, "builder_capacity_address"), "builder_capacity");
			var maxLength = LLVMValueRef.CreateConstInt(i64, (ulong)int.MaxValue);
			var incomingTooLarge = sinkBuilder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, incomingLength, maxLength, "builder_incoming_large");
			var remaining = sinkBuilder.BuildSub(maxLength, incomingLength, "builder_remaining");
			var lengthOverflow = sinkBuilder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, currentLength, remaining, "builder_length_overflow");
			var reject = sinkBuilder.BuildOr(incomingTooLarge, lengthOverflow, "builder_reject");
			var required = sinkBuilder.BuildAdd(currentLength, incomingLength, "builder_required");
			var panicBlock = codegen.LLVMContext.AppendBasicBlock(function, "builder_panic");
			var fitsBlock = codegen.LLVMContext.AppendBasicBlock(function, "builder_fits");
			sinkBuilder.BuildCondBr(reject, panicBlock, fitsBlock);

			// <summary>
			// Emits the shared allocation failure panic and unreachable terminator for the string builder sink.
			// </summary>
			void EmitBuilderPanic()
			{
				var entryValue = EnsurePanicEntryValue();
				var usizeType = codegen.LLVMContext.GetIntType((uint)codegen.NativePointerBits);
				var nullPointer = LLVMValueRef.CreateConstNull(pointerType);
				var panicArguments = new[]
				{
					LLVMValueRef.CreateConstInt(i32, (ulong)(int)MirPanicReasonCode.AllocationFailure),
					nullPointer,
					LLVMValueRef.CreateConstInt(usizeType, 0),
					nullPointer,
					LLVMValueRef.CreateConstInt(usizeType, 0)
				};
				sinkBuilder.BuildCall2(entryValue.Type, entryValue.Func, panicArguments, "");
				var trapType = LLVMTypeRef.CreateFunction(codegen.VoidType, [], false);
				var trap = codegen.Module.GetNamedFunction("llvm.trap");
				if (trap.Handle == IntPtr.Zero)
				{
					trap = codegen.Module.AddFunction("llvm.trap", trapType);
				}

				sinkBuilder.BuildCall2(trapType, trap, Array.Empty<LLVMValueRef>(), "");
				sinkBuilder.BuildUnreachable();
			}

			sinkBuilder.PositionAtEnd(panicBlock);
			EmitBuilderPanic();
			sinkBuilder.PositionAtEnd(fitsBlock);
			var copyBlock = codegen.LLVMContext.AppendBasicBlock(function, "builder_copy");
			var growCheck = sinkBuilder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, required, capacity, "builder_needs_growth");
			var growBlock = codegen.LLVMContext.AppendBasicBlock(function, "builder_grow");
			sinkBuilder.BuildCondBr(growCheck, growBlock, copyBlock);

			sinkBuilder.PositionAtEnd(growBlock);
			var doubledCapacity = sinkBuilder.BuildShl(capacity, LLVMValueRef.CreateConstInt(i64, 1), "builder_doubled_capacity");
			var minimumCapacity = sinkBuilder.BuildSelect(
				sinkBuilder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, capacity, LLVMValueRef.CreateConstInt(i64, 0), "builder_empty"),
				LLVMValueRef.CreateConstInt(i64, 64), doubledCapacity, "builder_minimum_capacity");
			var useMinimum = sinkBuilder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, minimumCapacity, required, "builder_capacity_sufficient");
			var newCapacity = sinkBuilder.BuildSelect(useMinimum, minimumCapacity, required, "builder_new_capacity");
			var headerSize = (ulong)NativeStringLayout.HeaderSize(codegen);
			var totalBytes = sinkBuilder.BuildAdd(newCapacity, LLVMValueRef.CreateConstInt(i64, headerSize + 1), "builder_total_bytes");
			var allocator = EnsureAllocatorAdapter();
			var alignment = LLVMValueRef.CreateConstInt(i64, (ulong)codegen.NativePointerBytes);
			var allocated = sinkBuilder.BuildCall2(codegen.FunctionTypes[RuntimeRequirementCollector.AllocatorAdapterSymbol],
				allocator, new[] { totalBytes, alignment }, "builder_allocation");
			var allocationNull = sinkBuilder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, allocated, LLVMValueRef.CreateConstNull(pointerType), "builder_allocation_null");
			var allocationFailed = codegen.LLVMContext.AppendBasicBlock(function, "builder_allocation_failed");
			var allocationReady = codegen.LLVMContext.AppendBasicBlock(function, "builder_allocation_ready");
			sinkBuilder.BuildCondBr(allocationNull, allocationFailed, allocationReady);
			sinkBuilder.PositionAtEnd(allocationFailed);
			EmitBuilderPanic();
			sinkBuilder.PositionAtEnd(allocationReady);
			var newData = sinkBuilder.BuildGEP2(codegen.Int8Type, allocated,
				new[] { LLVMValueRef.CreateConstInt(i64, headerSize) }, "builder_new_data");

			// <summary>
			// Copies a byte range between buffers with a simple index loop and hint-prefixed block names.
			// </summary>
			void CopyBytes(LLVMValueRef source, LLVMValueRef destination, LLVMValueRef count, string hint)
			{
				var indexSlot = sinkBuilder.BuildAlloca(i64, hint + "_index_slot");
				sinkBuilder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), indexSlot);
				var loop = codegen.LLVMContext.AppendBasicBlock(function, hint + "_loop");
				var body = codegen.LLVMContext.AppendBasicBlock(function, hint + "_body");
				var done = codegen.LLVMContext.AppendBasicBlock(function, hint + "_done");
				sinkBuilder.BuildBr(loop);
				sinkBuilder.PositionAtEnd(loop);
				var index = sinkBuilder.BuildLoad2(i64, indexSlot, hint + "_index");
				var more = sinkBuilder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, count, hint + "_more");
				sinkBuilder.BuildCondBr(more, body, done);
				sinkBuilder.PositionAtEnd(body);
				var byteValue = sinkBuilder.BuildLoad2(codegen.Int8Type,
					sinkBuilder.BuildGEP2(codegen.Int8Type, source, new[] { index }, hint + "_source"), hint + "_byte");
				sinkBuilder.BuildStore(byteValue,
					sinkBuilder.BuildGEP2(codegen.Int8Type, destination, new[] { index }, hint + "_destination"));
				sinkBuilder.BuildStore(sinkBuilder.BuildAdd(index, LLVMValueRef.CreateConstInt(i64, 1), hint + "_next"), indexSlot);
				sinkBuilder.BuildBr(loop);
				sinkBuilder.PositionAtEnd(done);
			}

			CopyBytes(data, newData, currentLength, "builder_growth_copy");
			var hasOldAllocation = sinkBuilder.BuildICmp(LLVMIntPredicate.LLVMIntNE, capacity,
				LLVMValueRef.CreateConstInt(i64, 0), "builder_has_old");
			var releaseBlock = codegen.LLVMContext.AppendBasicBlock(function, "builder_release_old");
			var installBlock = codegen.LLVMContext.AppendBasicBlock(function, "builder_install_new");
			sinkBuilder.BuildCondBr(hasOldAllocation, releaseBlock, installBlock);
			sinkBuilder.PositionAtEnd(releaseBlock);
			var oldBase = sinkBuilder.BuildGEP2(codegen.Int8Type, data,
				new[] { sinkBuilder.BuildSub(LLVMValueRef.CreateConstInt(i64, 0), LLVMValueRef.CreateConstInt(i64, headerSize), "builder_header_offset") },
				"builder_old_base");
			var oldSize = sinkBuilder.BuildAdd(capacity, LLVMValueRef.CreateConstInt(i64, headerSize + 1), "builder_old_size");
			var deallocator = EnsureDeallocatorAdapter();
			sinkBuilder.BuildCall2(codegen.FunctionTypes[RuntimeRequirementCollector.DeallocatorAdapterSymbol], deallocator,
				new[] { oldBase, oldSize, alignment }, "");
			sinkBuilder.BuildBr(installBlock);
			sinkBuilder.PositionAtEnd(installBlock);
			sinkBuilder.BuildStore(newData, FieldPointer(0, "builder_data_store"));
			sinkBuilder.BuildStore(newCapacity, FieldPointer(2, "builder_capacity_store"));
			sinkBuilder.BuildBr(copyBlock);

			sinkBuilder.PositionAtEnd(copyBlock);
			var copyData = sinkBuilder.BuildLoad2(pointerType, FieldPointer(0, "builder_copy_data_address"), "builder_copy_data");
			var copyLength = sinkBuilder.BuildLoad2(i64, FieldPointer(1, "builder_copy_length_address"), "builder_copy_length");
			var destinationStart = sinkBuilder.BuildGEP2(codegen.Int8Type, copyData, new[] { copyLength }, "builder_copy_start");
			CopyBytes(incomingBytes, destinationStart, incomingLength, "builder_append_copy");
			sinkBuilder.BuildStore(required, FieldPointer(1, "builder_length_store"));
			sinkBuilder.BuildRetVoid();

			_interpolationSink = function;

			return function;
		}

		// <summary>
		// Publishes the growable builder as an immutable owned string.
		// The buffer is shrunk to the exact byte length so later release uses the same allocation size the deallocator contract expects.
		// Empty interpolation returns the static immortal empty string.
		// </summary>
		LLVMValueRef EmitFormatStringFinish(MirFormatStringFinish finish)
		{
			if (!stringBuilders.TryGetValue(finish.Sink, out var builderSlot))
				throw new InvalidOperationException("String interpolation finish lacks a builder sink.");

			var pointerType = LLVMTypeRef.CreatePointer(codegen.Int8Type, 0);
			var i64 = codegen.Int64Type;
			var i32 = codegen.Int32Type;
			var builderType = LlvmContextTypes.Struct(codegen.LLVMContext, [pointerType, i64, i64], false);

			// <summary>
			// Addresses one field of the builder context slot by ordinal.
			// </summary>
			LLVMValueRef FieldPointer(int field, string name)
			{
				return Builder.BuildGEP2(builderType, builderSlot,
					new[] { LLVMValueRef.CreateConstInt(i32, (ulong)field) }, name);
			}

			var data = Builder.BuildLoad2(pointerType, FieldPointer(0, "str_finish_data_address"), "str_finish_data");
			var length = Builder.BuildLoad2(i64, FieldPointer(1, "str_finish_length_address"), "str_finish_length");
			var capacity = Builder.BuildLoad2(i64, FieldPointer(2, "str_finish_capacity_address"), "str_finish_capacity");
			var resultSlot = Builder.BuildAlloca(Lower(TypeSymbol.String.Identity), "str_finish_result");
			var emptyBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_empty");
			var nonEmptyBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_non_empty");
			var doneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_done");
			Builder.BuildCondBr(Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, length, LLVMValueRef.CreateConstInt(i64, 0), "str_finish_is_empty"),
				emptyBlock, nonEmptyBlock);

			Builder.PositionAtEnd(emptyBlock);

			if (_emptyStringLiteral is null)
			{
				_emptyStringLiteral = NativeStringLayout.CreateStaticLiteral(codegen, string.Empty, "empty_string", ref _stringLiteralOrdinal);
			}

			Builder.BuildStore(_emptyStringLiteral.Value, resultSlot);
			Builder.BuildBr(doneBlock);

			Builder.PositionAtEnd(nonEmptyBlock);
			var payloadSlot = Builder.BuildAlloca(pointerType, "str_finish_payload");
			Builder.BuildStore(data, payloadSlot);
			var needsShrink = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, capacity, length, "str_finish_needs_shrink");
			var shrinkBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_shrink");
			var readyBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_ready");
			Builder.BuildCondBr(needsShrink, shrinkBlock, readyBlock);

			Builder.PositionAtEnd(shrinkBlock);
			var headerSize = (ulong)NativeStringLayout.HeaderSize(codegen);
			var totalBytes = Builder.BuildAdd(length, LLVMValueRef.CreateConstInt(i64, headerSize + 1), "str_finish_total");
			var allocation = EnsureNonNullAllocation(AllocateBacking(totalBytes, "str_finish_shrink_allocation"));
			var shrunkData = Builder.BuildGEP2(codegen.Int8Type, allocation,
				new[] { LLVMValueRef.CreateConstInt(i64, headerSize) }, "str_finish_shrunk_data");
			var shrinkIndexSlot = Builder.BuildAlloca(i64, "str_finish_shrink_index");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), shrinkIndexSlot);
			var shrinkLoop = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_shrink_loop");
			var shrinkBody = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_shrink_body");
			var shrinkDone = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_shrink_done");
			Builder.BuildBr(shrinkLoop);
			Builder.PositionAtEnd(shrinkLoop);
			var shrinkIndex = Builder.BuildLoad2(i64, shrinkIndexSlot, "str_finish_shrink_index_value");
			var shrinkMore = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, shrinkIndex, length, "str_finish_shrink_more");
			Builder.BuildCondBr(shrinkMore, shrinkBody, shrinkDone);
			Builder.PositionAtEnd(shrinkBody);
			var shrinkByte = Builder.BuildLoad2(codegen.Int8Type,
				Builder.BuildGEP2(codegen.Int8Type, data, new[] { shrinkIndex }, "str_finish_shrink_source"), "str_finish_shrink_byte");
			Builder.BuildStore(shrinkByte,
				Builder.BuildGEP2(codegen.Int8Type, shrunkData, new[] { shrinkIndex }, "str_finish_shrink_destination"));
			Builder.BuildStore(Builder.BuildAdd(shrinkIndex, LLVMValueRef.CreateConstInt(i64, 1), "str_finish_shrink_next"), shrinkIndexSlot);
			Builder.BuildBr(shrinkLoop);
			Builder.PositionAtEnd(shrinkDone);
			var oldBase = Builder.BuildGEP2(codegen.Int8Type, data,
				new[] { Builder.BuildSub(LLVMValueRef.CreateConstInt(i64, 0), LLVMValueRef.CreateConstInt(i64, headerSize), "str_finish_header_offset") },
				"str_finish_old_base");
			var oldSize = Builder.BuildAdd(capacity, LLVMValueRef.CreateConstInt(i64, headerSize + 1), "str_finish_old_size");
			var deallocator = EnsureDeallocatorAdapter();
			Builder.BuildCall2(codegen.FunctionTypes[RuntimeRequirementCollector.DeallocatorAdapterSymbol], deallocator,
				new[] { oldBase, oldSize, LLVMValueRef.CreateConstInt(i64, (ulong)codegen.NativePointerBytes) }, "");
			Builder.BuildStore(shrunkData, payloadSlot);
			Builder.BuildBr(readyBlock);

			Builder.PositionAtEnd(readyBlock);
			var payload = Builder.BuildLoad2(pointerType, payloadSlot, "str_finish_payload_value");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int8Type, 0),
				Builder.BuildGEP2(codegen.Int8Type, payload, new[] { length }, "str_finish_nul"));
			var scalarSlot = Builder.BuildAlloca(i64, "str_finish_scalar_count");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), scalarSlot);
			var indexSlot = Builder.BuildAlloca(i64, "str_finish_scan_index");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), indexSlot);
			var scanLoop = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_scan_loop");
			var scanBody = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_scan_body");
			var scanDone = codegen.LLVMContext.AppendBasicBlock(function, "str_finish_scan_done");
			Builder.BuildBr(scanLoop);
			Builder.PositionAtEnd(scanLoop);
			var scanIndex = Builder.BuildLoad2(i64, indexSlot, "str_finish_scan_index_value");
			var scanMore = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, scanIndex, length, "str_finish_scan_more");
			Builder.BuildCondBr(scanMore, scanBody, scanDone);
			Builder.PositionAtEnd(scanBody);
			var scanByte = Builder.BuildLoad2(codegen.Int8Type,
				Builder.BuildGEP2(codegen.Int8Type, payload, new[] { scanIndex }, "str_finish_scan_byte_address"), "str_finish_scan_byte");
			var masked = Builder.BuildAnd(scanByte, LLVMValueRef.CreateConstInt(codegen.Int8Type, 0xC0), "str_finish_scan_masked");
			var continuation = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, masked,
				LLVMValueRef.CreateConstInt(codegen.Int8Type, 0x80), "str_finish_scan_continuation");
			var increment = Builder.BuildSelect(continuation, LLVMValueRef.CreateConstInt(i64, 0),
				LLVMValueRef.CreateConstInt(i64, 1), "str_finish_scan_increment");
			Builder.BuildStore(Builder.BuildAdd(Builder.BuildLoad2(i64, scalarSlot, "str_finish_scalar_value"), increment, "str_finish_scalar_next"), scalarSlot);
			Builder.BuildStore(Builder.BuildAdd(scanIndex, LLVMValueRef.CreateConstInt(i64, 1), "str_finish_scan_next"), indexSlot);
			Builder.BuildBr(scanLoop);
			Builder.PositionAtEnd(scanDone);
			var scalarCount = Builder.BuildLoad2(i64, scalarSlot, "str_finish_scalar_result");
			NativeStringLayout.StoreHeader(codegen, payload, length, scalarCount, 1);
			Builder.BuildStore(payload, resultSlot);
			Builder.BuildBr(doneBlock);

			Builder.PositionAtEnd(doneBlock);

			return Builder.BuildLoad2(Lower(TypeSymbol.String.Identity), resultSlot, "str_finish_value");
		}

		// <summary>
		// Emits one lowered formatting part into its sink.
		// Formatting leaves already carry their chosen operation; the enclosing MIR owns tag branches and exact evaluation order.
		// </summary>
		void EmitFormatPart(MirFormatPart part)
		{
			var sink = formatSinks[part.Sink];
			var value = Value(part.Value);

			switch (part.Selection)
			{
				case HirStringFormatting:
					calls.Formatting.EmitStringWrite(sink, value);

					break;

				case HirPrimitiveFormatting primitive:
					var storage = formatValues[primitive.Type];
					Builder.BuildStore(value, storage);
					calls.Formatting.EmitPrimitive(plan.Types[primitive.Type], sink, storage);

					break;

				case HirMemberFormatting member:
					var receiver = formatValues[member.Type];
					Builder.BuildStore(value, receiver);
					var target = plan.ByCallable[member.Target.Callable];
					var arguments = member.Kind == FormattingOperationKind.IFormattable ? new[] { receiver, sink } : new[] { receiver };
					var result = Builder.BuildCall2(codegen.FunctionTypes[target.Name], codegen.Globals[target.Name], arguments,
						member.Kind == FormattingOperationKind.IStringable ? "mir_format_string" : "");

					if (member.Kind == FormattingOperationKind.IStringable)
					{
						calls.Formatting.EmitStringWrite(sink, result);
					}

					break;

				default:
					throw new InvalidOperationException("Composite formatting must be lowered to MIR branches.");
			}
		}

		// <summary>
		// Extracts the string view value from its storage place, or returns the address for array conversion.
		// </summary>
		LLVMValueRef EmitStringView(MirStringView view)
		{
			var address = places[view.Storage];
			if (view.Kind == CallArgumentConversionKind.ArrayToString)
				return address;

			var storage = (MirPlaceInstruction)graph.Blocks[view.Storage.Block.Ordinal].Instructions[view.Storage.Ordinal];

			return Builder.BuildExtractValue(Builder.BuildLoad2(Lower(storage.Type), address), 0, "mir_string_view");
		}

		// <summary>
		// Builds the runtime type descriptor value from the planned type name id and static name literal.
		// </summary>
		LLVMValueRef EmitTypeDescriptor(MirTypeDescriptor descriptor)
		{
			var layout = plan.Structures[descriptor.Type];
			var value = LLVMValueRef.CreateConstNull(Lower(descriptor.Type));
			value = Builder.BuildInsertValue(value, LLVMValueRef.CreateConstInt(codegen.Int32Type, descriptor.NameId),
				(uint)layout.Fields[0].PhysicalIndex, "mir_type_id");

			return Builder.BuildInsertValue(value, NativeStringLayout.CreateStaticLiteral(codegen, descriptor.Name, "mir_type_name", ref _stringLiteralOrdinal),
				(uint)layout.Fields[1].PhysicalIndex, "mir_type_name_value");
		}

		// <summary>
		// Emits the selected closed intrinsic operation through the call emitter.
		// </summary>
		LLVMValueRef EmitIntrinsic(MirIntrinsic intrinsic)
		{
			var selected = intrinsic.Selection.Intrinsic
				?? throw new InvalidOperationException("MIR intrinsic emission requires a closed selection.");
			if (!MirIntrinsicContract.IsClosedOperation(selected.Operation) || !selected.Matches(intrinsic.Selection))
			{
				throw new InvalidOperationException("MIR intrinsic emission requires a closed catalog operation.");
			}

			return calls.EmitSelectedIntrinsic(
				selected.Operation,
				Lower(intrinsic.Type),
				intrinsic.Arguments
					.Select(Value)
					.ToList());
		}

		// <summary>
		// Emits selected inline assembly operands through the physical assembly emitter.
		// </summary>
		LLVMValueRef EmitAssembly(MirInlineAsm assembly)
		{
			var outputs = assembly.Operands
				.Where(operand => operand.Output is not null)
				.Select(operand => (operand.Name, operand.Constraint))
				.ToArray();
			var inputs = assembly.Operands
				.Where(operand => operand.Input is not null)
				.ToArray();

			return PhysicalAssemblyEmitter.EmitSelectedAssembly(
				Builder,
				assembly.Template,
				assembly.Options,
				outputs,
				inputs
					.Select(operand => (operand.Name, operand.Constraint))
					.ToArray(),
				assembly.Clobbers,
				Lower(assembly.Type),
				inputs
					.Select(operand => Value(operand.Input!.Value))
					.ToArray());
		}

		// <summary>
		// Emits the selected verified iterator phase call on the receiver place.
		// </summary>
		LLVMValueRef EmitIterator(MirIteratorInvoke iterator)
		{
			var target = iterator.Phase switch
			{
				MirIteratorPhase.GetEnumerator => iterator.Selection.GetEnumerator,
				MirIteratorPhase.MoveNext => iterator.Selection.MoveNext,
				MirIteratorPhase.Current => iterator.Selection.Current,
				_ => throw new InvalidOperationException("Unknown verified iterator phase.")
			};

			return EmitInternalCall(target.Callable, places[iterator.Receiver], []);
		}

		// <summary>
		// Computes whether a heap allocation succeeded for a sentinel, empty, or acquired allocation.
		// </summary>
		LLVMValueRef EmitAllocationSucceeded(MirAllocationSucceeded succeeded)
		{
			var allocation = succeeded.Allocation;
			var reserve = (MirHeapReserve)graph.Blocks[allocation.Block.Ordinal].Instructions[allocation.Ordinal];
			if (reserve.Descriptor is { Provider: MirAllocationProvider.Sentinel })
				return LLVMValueRef.CreateConstInt(codegen.Int1Type, 1);

			var address = places[allocation];
			var nonNull = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, address, nullPointer, "mir_allocation_acquired");

			if (reserve.Count is not { } countId)
				return nonNull;

			var countInstruction = graph.Blocks[countId.Block.Ordinal].Instructions[countId.Ordinal];
			if (countInstruction is MirIntegerConstant { Value: 0 })
				return LLVMValueRef.CreateConstInt(codegen.Int1Type, 1);

			var count = Value(countId);
			if (count.TypeOf.IntWidth < 64)
			{
				count = Builder.BuildSExt(count, codegen.Int64Type, "mir_allocation_success_count");
			}

			var empty = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, count,
				LLVMValueRef.CreateConstInt(codegen.Int64Type, 0), "mir_allocation_success_empty");

			return Builder.BuildOr(empty, nonNull, "mir_allocation_succeeded");
		}

		// <summary>
		// Maps an allocation result to the runtime out-of-memory error code.
		// </summary>
		LLVMValueRef EmitAllocationErrorCode(MirAllocationErrorCode error)
		{
			var succeeded = EmitAllocationSucceeded(new MirAllocationSucceeded(error.Origin, TypeSymbol.Bool.Identity, error.Allocation));

			return Builder.BuildSelect(succeeded, LLVMValueRef.CreateConstInt(codegen.Int32Type, 0),
				LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)MirAllocationFailureKind.OutOfMemory),
				"mir_allocation_error_code");
		}

		// <summary>
		// Emits string equality or ordering comparison, including byte-wise equality with negation for inequality.
		// </summary>
		LLVMValueRef EmitStringComparison(MirStringComparison comparison, LLVMValueRef left, LLVMValueRef right)
		{
			var negate = comparison.Operator == "!=";

			if (comparison.Operator is not ("==" or "!="))
				return Builder.BuildICmp(Comparison(comparison.Operator, false), left, right);

			var leftLength = NativeStringLayout.LoadByteLength(codegen, left, "str_left_len");
			var rightLength = NativeStringLayout.LoadByteLength(codegen, right, "str_right_len");
			var result = Builder.BuildAlloca(codegen.Int1Type, "str_equal_result");
			var currentFunction = Builder.InsertBlock.Parent;
			var compareBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "str_equal_compare");
			var mismatchBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "str_equal_mismatch");
			var completeBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "str_equal_complete");
			var loopBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "str_equal_loop");
			var bodyBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "str_equal_body");
			var advanceBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "str_equal_advance");
			var doneBlock = codegen.LLVMContext.AppendBasicBlock(currentFunction, "str_equal_done");
			var sameLength = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, leftLength, rightLength, "str_equal_same_length");
			Builder.BuildCondBr(sameLength, compareBlock, mismatchBlock);

			Builder.PositionAtEnd(mismatchBlock);
			Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int1Type, negate ? 1UL : 0UL), result);
			Builder.BuildBr(doneBlock);

			Builder.PositionAtEnd(compareBlock);
			var position = Builder.BuildAlloca(codegen.Int64Type, "str_equal_position");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int64Type, 0), position);
			Builder.BuildBr(loopBlock);

			Builder.PositionAtEnd(loopBlock);
			var index = Builder.BuildLoad2(codegen.Int64Type, position, "str_equal_index");
			var inRange = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, leftLength, "str_equal_in_range");
			Builder.BuildCondBr(inRange, bodyBlock, completeBlock);

			Builder.PositionAtEnd(bodyBlock);
			var leftByte = Builder.BuildLoad2(codegen.Int8Type,
				Builder.BuildGEP2(codegen.Int8Type, left, new[] { index }, "str_left_byte_ptr"), "str_left_byte");
			var rightByte = Builder.BuildLoad2(codegen.Int8Type,
				Builder.BuildGEP2(codegen.Int8Type, right, new[] { index }, "str_right_byte_ptr"), "str_right_byte");
			var equalByte = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, leftByte, rightByte, "str_equal_byte");
			Builder.BuildCondBr(equalByte, advanceBlock, mismatchBlock);

			Builder.PositionAtEnd(advanceBlock);
			Builder.BuildStore(Builder.BuildAdd(index, LLVMValueRef.CreateConstInt(codegen.Int64Type, 1), "str_equal_next"), position);
			Builder.BuildBr(loopBlock);

			Builder.PositionAtEnd(completeBlock);
			Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int1Type, negate ? 0UL : 1UL), result);
			Builder.BuildBr(doneBlock);

			Builder.PositionAtEnd(doneBlock);

			return Builder.BuildLoad2(codegen.Int1Type, result, "str_equal_value");
		}

		// <summary>
		// Concatenates two owned string payloads into one fresh allocation with checked byte arithmetic.
		// </summary>
		LLVMValueRef EmitStringConcatenation(MirStringConcatenation concatenation)
		{
			var i64 = codegen.Int64Type;
			var left = Value(concatenation.Left);
			var right = Value(concatenation.Right);
			var leftBytes = NativeStringLayout.LoadByteLength(codegen, left, "str_concat_left_bytes");
			var rightBytes = NativeStringLayout.LoadByteLength(codegen, right, "str_concat_right_bytes");
			var headerSize = (ulong)NativeStringLayout.HeaderSize(codegen);
			var maxPayload = LLVMValueRef.CreateConstInt(i64, (ulong)int.MaxValue - headerSize - 1);
			var remaining = Builder.BuildSub(maxPayload, rightBytes, "str_concat_remaining");
			var tooLarge = Builder.BuildICmp(LLVMIntPredicate.LLVMIntUGT, leftBytes, remaining, "str_concat_too_large");
			var overflowBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_concat_overflow");
			var fitsBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_concat_fits");
			Builder.BuildCondBr(tooLarge, overflowBlock, fitsBlock);
			Builder.PositionAtEnd(overflowBlock);
			EmitSharedPanicEntryCall(MirPanicPayload.ForReason(MirPanicReasonCode.AllocationFailure), 0, 0);
			emitTrap();
			Builder.PositionAtEnd(fitsBlock);

			var payloadBytes = Builder.BuildAdd(leftBytes, rightBytes, "str_concat_payload_bytes");
			var totalBytes = Builder.BuildAdd(payloadBytes, LLVMValueRef.CreateConstInt(i64, headerSize + 1), "str_concat_total_bytes");
			var allocation = EnsureNonNullAllocation(AllocateBacking(totalBytes, "str_concat_allocation"));
			var data = Builder.BuildGEP2(codegen.Int8Type, allocation,
				new[] { LLVMValueRef.CreateConstInt(i64, headerSize) }, "str_concat_data");

			// <summary>
			// Copies a byte range between string buffers with a simple index loop and hint-prefixed block names.
			// </summary>
			void CopyBytes(LLVMValueRef source, LLVMValueRef destination, LLVMValueRef count, string hint)
			{
				var indexSlot = Builder.BuildAlloca(i64, hint + "_index_slot");
				Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), indexSlot);
				var checkBlock = codegen.LLVMContext.AppendBasicBlock(function, hint + "_check");
				var bodyBlock = codegen.LLVMContext.AppendBasicBlock(function, hint + "_body");
				var doneBlock = codegen.LLVMContext.AppendBasicBlock(function, hint + "_done");
				Builder.BuildBr(checkBlock);
				Builder.PositionAtEnd(checkBlock);
				var index = Builder.BuildLoad2(i64, indexSlot, hint + "_index");
				var more = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, count, hint + "_more");
				Builder.BuildCondBr(more, bodyBlock, doneBlock);
				Builder.PositionAtEnd(bodyBlock);
				var byteValue = Builder.BuildLoad2(codegen.Int8Type,
					Builder.BuildGEP2(codegen.Int8Type, source, new[] { index }, hint + "_source"), hint + "_byte");
				Builder.BuildStore(byteValue,
					Builder.BuildGEP2(codegen.Int8Type, destination, new[] { index }, hint + "_destination"));
				Builder.BuildStore(Builder.BuildAdd(index, LLVMValueRef.CreateConstInt(i64, 1), hint + "_next"), indexSlot);
				Builder.BuildBr(checkBlock);
				Builder.PositionAtEnd(doneBlock);
			}

			CopyBytes(left, data, leftBytes, "str_concat_left");
			var rightDestination = Builder.BuildGEP2(codegen.Int8Type, data, new[] { leftBytes }, "str_concat_right_start");
			CopyBytes(right, rightDestination, rightBytes, "str_concat_right");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int8Type, 0),
				Builder.BuildGEP2(codegen.Int8Type, data, new[] { payloadBytes }, "str_concat_nul"));
			var scalarCount = Builder.BuildAdd(
				NativeStringLayout.LoadScalarCount(codegen, left, "str_concat_left_scalars"),
				NativeStringLayout.LoadScalarCount(codegen, right, "str_concat_right_scalars"),
				"str_concat_scalars");
			NativeStringLayout.StoreHeader(codegen, data, payloadBytes, scalarCount, 1);

			return data;
		}

		// <summary>
		// Returns a static string unchanged and clones an owned string into fresh backing.
		// </summary>
		LLVMValueRef EmitStringClone(MirStringClone clone)
		{
			var i64 = codegen.Int64Type;
			var source = Value(clone.Value);
			var resultSlot = Builder.BuildAlloca(Lower(TypeSymbol.String.Identity), "str_clone_result");
			var flags = NativeStringLayout.LoadFlags(codegen, source, "str_clone_flags");
			var isStatic = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, flags,
				LLVMValueRef.CreateConstInt(i64, 0), "str_clone_is_static");
			var staticBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_clone_static");
			var ownedBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_clone_owned");
			var doneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_clone_done");
			Builder.BuildCondBr(isStatic, staticBlock, ownedBlock);

			Builder.PositionAtEnd(staticBlock);
			Builder.BuildStore(source, resultSlot);
			Builder.BuildBr(doneBlock);

			Builder.PositionAtEnd(ownedBlock);
			var byteLength = NativeStringLayout.LoadByteLength(codegen, source, "str_clone_bytes");
			var headerSize = (ulong)NativeStringLayout.HeaderSize(codegen);
			var totalBytes = Builder.BuildAdd(byteLength, LLVMValueRef.CreateConstInt(i64, headerSize + 1), "str_clone_total");
			var allocation = EnsureNonNullAllocation(AllocateBacking(totalBytes, "str_clone_allocation"));
			var data = Builder.BuildGEP2(codegen.Int8Type, allocation,
				new[] { LLVMValueRef.CreateConstInt(i64, headerSize) }, "str_clone_data");
			var indexSlot = Builder.BuildAlloca(i64, "str_clone_index_slot");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), indexSlot);
			var checkBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_clone_check");
			var bodyBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_clone_body");
			var copyDoneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_clone_copy_done");
			Builder.BuildBr(checkBlock);
			Builder.PositionAtEnd(checkBlock);
			var index = Builder.BuildLoad2(i64, indexSlot, "str_clone_index");
			var more = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, byteLength, "str_clone_more");
			Builder.BuildCondBr(more, bodyBlock, copyDoneBlock);
			Builder.PositionAtEnd(bodyBlock);
			var sourceByte = Builder.BuildLoad2(codegen.Int8Type,
				Builder.BuildGEP2(codegen.Int8Type, source, new[] { index }, "str_clone_source"), "str_clone_byte");
			Builder.BuildStore(sourceByte, Builder.BuildGEP2(codegen.Int8Type, data, new[] { index }, "str_clone_destination"));
			Builder.BuildStore(Builder.BuildAdd(index, LLVMValueRef.CreateConstInt(i64, 1), "str_clone_next"), indexSlot);
			Builder.BuildBr(checkBlock);
			Builder.PositionAtEnd(copyDoneBlock);
			Builder.BuildStore(LLVMValueRef.CreateConstInt(codegen.Int8Type, 0),
				Builder.BuildGEP2(codegen.Int8Type, data, new[] { byteLength }, "str_clone_nul"));
			var scalarCount = NativeStringLayout.LoadScalarCount(codegen, source, "str_clone_scalars");
			NativeStringLayout.StoreHeader(codegen, data, byteLength, scalarCount, 1);
			Builder.BuildStore(data, resultSlot);
			Builder.BuildBr(doneBlock);

			Builder.PositionAtEnd(doneBlock);

			return Builder.BuildLoad2(Lower(TypeSymbol.String.Identity), resultSlot, "str_clone_value");
		}

		// <summary>
		// Verifies that a string has no interior NUL byte and returns its data pointer for C interop.
		// </summary>
		LLVMValueRef EmitStringAsCString(MirStringAsCString cString)
		{
			var i64 = codegen.Int64Type;
			var data = Value(cString.Value);
			var byteLength = NativeStringLayout.LoadByteLength(codegen, data, "str_cstring_bytes");
			var position = Builder.BuildAlloca(i64, "str_cstring_position");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), position);
			var loopBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_cstring_loop");
			var bodyBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_cstring_body");
			var advanceBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_cstring_advance");
			var foundBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_cstring_interior_nul");
			var doneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_cstring_done");
			Builder.BuildBr(loopBlock);
			Builder.PositionAtEnd(loopBlock);
			var index = Builder.BuildLoad2(i64, position, "str_cstring_index");
			var inRange = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, byteLength, "str_cstring_in_range");
			Builder.BuildCondBr(inRange, bodyBlock, doneBlock);
			Builder.PositionAtEnd(bodyBlock);
			var value = Builder.BuildLoad2(codegen.Int8Type,
				Builder.BuildGEP2(codegen.Int8Type, data, new[] { index }, "str_cstring_byte_ptr"), "str_cstring_byte");
			var isNul = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, value,
				LLVMValueRef.CreateConstInt(codegen.Int8Type, 0), "str_cstring_is_nul");
			Builder.BuildCondBr(isNul, foundBlock, advanceBlock);
			Builder.PositionAtEnd(advanceBlock);
			Builder.BuildStore(Builder.BuildAdd(index, LLVMValueRef.CreateConstInt(i64, 1), "str_cstring_next"), position);
			Builder.BuildBr(loopBlock);
			Builder.PositionAtEnd(foundBlock);
			EmitSharedPanicEntryCall(MirPanicPayload.ForReason(MirPanicReasonCode.InteriorNul), 0, 0);
			emitTrap();
			Builder.PositionAtEnd(doneBlock);

			return data;
		}

		// <summary>
		// Converts a string to a C string result, including the error alternative when an interior NUL exists.
		// </summary>
		LLVMValueRef EmitStringTryAsCString(MirStringTryAsCString operation)
		{
			var i64 = codegen.Int64Type;
			var data = Value(operation.Value);
			var byteLength = NativeStringLayout.LoadByteLength(codegen, data, "str_try_cstring_bytes");
			var resultShape = (HirResultShape)graph.StorageShapes[operation.Type];
			var errorPayload = LLVMValueRef.CreateConstInt(Lower(resultShape.Err.Payload), 1);
			var resultSlot = Builder.BuildAlloca(Lower(operation.Type), "str_try_cstring_result_slot");
			var position = Builder.BuildAlloca(i64, "str_try_cstring_position");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), position);
			var loopBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_try_cstring_loop");
			var bodyBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_try_cstring_body");
			var advanceBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_try_cstring_advance");
			var errorBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_try_cstring_error");
			var okBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_try_cstring_ok");
			var doneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_try_cstring_done");
			Builder.BuildBr(loopBlock);

			Builder.PositionAtEnd(loopBlock);
			var index = Builder.BuildLoad2(i64, position, "str_try_cstring_index");
			var inRange = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, byteLength, "str_try_cstring_in_range");
			Builder.BuildCondBr(inRange, bodyBlock, okBlock);

			Builder.PositionAtEnd(bodyBlock);
			var value = Builder.BuildLoad2(codegen.Int8Type,
				Builder.BuildGEP2(codegen.Int8Type, data, new[] { index }, "str_try_cstring_byte_ptr"), "str_try_cstring_byte");
			var isNul = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, value,
				LLVMValueRef.CreateConstInt(codegen.Int8Type, 0), "str_try_cstring_is_nul");
			Builder.BuildCondBr(isNul, errorBlock, advanceBlock);

			Builder.PositionAtEnd(advanceBlock);
			Builder.BuildStore(Builder.BuildAdd(index, LLVMValueRef.CreateConstInt(i64, 1), "str_try_cstring_next"), position);
			Builder.BuildBr(loopBlock);

			Builder.PositionAtEnd(errorBlock);
			Builder.BuildStore(FormTagged(operation.Type, TagConstant(resultShape.Err.Ordinal), errorPayload), resultSlot);
			Builder.BuildBr(doneBlock);

			Builder.PositionAtEnd(okBlock);
			Builder.BuildStore(FormTagged(operation.Type, TagConstant(resultShape.Ok.Ordinal), data), resultSlot);
			Builder.BuildBr(doneBlock);

			Builder.PositionAtEnd(doneBlock);

			return Builder.BuildLoad2(Lower(operation.Type), resultSlot, "str_try_cstring_result");
		}

		// <summary>
		// Builds a byte view descriptor carrying the string data pointer and truncated byte length.
		// </summary>
		LLVMValueRef EmitStringByteView(MirStringByteView view)
		{
			var data = Value(view.Value);
			var byteLength = Builder.BuildTrunc(NativeStringLayout.LoadByteLength(codegen, data, "str_view_bytes"),
				codegen.Int32Type, "str_view_length");
			var descriptor = LLVMValueRef.CreateConstNull(Lower(view.Type));
			descriptor = Builder.BuildInsertValue(descriptor, data, 0, "str_view_data");

			return Builder.BuildInsertValue(descriptor, byteLength, 1, "str_view_extent");
		}

		// <summary>
		// Decodes the scalar value at a scalar index, trapping when the index exceeds the scalar count.
		// </summary>
		LLVMValueRef EmitStringScalarAt(MirStringScalarAt scalarAt)
		{
			var i8 = codegen.Int8Type;
			var i32 = codegen.Int32Type;
			var i64 = codegen.Int64Type;
			var data = Value(scalarAt.Value);
			var scalarCount = NativeStringLayout.LoadScalarCount(codegen, data, "str_char_scalar_count");
			var requestedIndex = Builder.BuildSExt(Value(scalarAt.Index), i64, "str_char_index");
			var inBounds = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, requestedIndex, scalarCount, "str_char_in_bounds");
			var boundsBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_out_of_bounds");
			var validBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_valid");
			Builder.BuildCondBr(inBounds, validBlock, boundsBlock);
			Builder.PositionAtEnd(boundsBlock);
			EmitSharedPanicEntryCall(MirPanicPayload.ForReason(MirPanicReasonCode.Bounds), 0, 0);
			emitTrap();

			Builder.PositionAtEnd(validBlock);
			var positionSlot = Builder.BuildAlloca(i64, "str_char_position_slot");
			var counterSlot = Builder.BuildAlloca(i64, "str_char_counter_slot");
			var resultSlot = Builder.BuildAlloca(i32, "str_char_result_slot");
			Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), positionSlot);
			Builder.BuildStore(LLVMValueRef.CreateConstInt(i64, 0), counterSlot);
			var scanBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_scan");
			var incrementBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_increment");
			var decodeBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_decode");
			var decodeTwoCheckBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_two_check");
			var decodeThreeCheckBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_three_check");
			var decodeOneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_decode_one");
			var decodeTwoBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_decode_two");
			var decodeThreeBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_decode_three");
			var decodeFourBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_decode_four");
			var doneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_char_done");

			// <summary>
			// Loads one byte at the offset, zero-extended to a 32-bit scalar fragment.
			// </summary>
			LLVMValueRef ByteAt(LLVMValueRef offset, string hint)
			{
				var pointer = Builder.BuildGEP2(i8, data, new[] { offset }, hint + "_ptr");

				return Builder.BuildZExt(Builder.BuildLoad2(i8, pointer, hint + "_byte"), i32, hint + "_wide");
			}

			// <summary>
			// Stores the decoded scalar in the result slot and branches to the done block.
			// </summary>
			void StoreResult(LLVMValueRef value, string hint)
			{
				Builder.BuildStore(value, resultSlot);
				Builder.BuildBr(doneBlock);
			}

			Builder.BuildBr(scanBlock);
			Builder.PositionAtEnd(scanBlock);
			var counter = Builder.BuildLoad2(i64, counterSlot, "str_char_counter");
			var reachedIndex = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, counter, requestedIndex, "str_char_reached");
			Builder.BuildCondBr(reachedIndex, decodeBlock, incrementBlock);

			Builder.PositionAtEnd(incrementBlock);
			var position = Builder.BuildLoad2(i64, positionSlot, "str_char_position");
			var leadByte = Builder.BuildLoad2(i8,
				Builder.BuildGEP2(i8, data, new[] { position }, "str_char_lead_ptr"), "str_char_lead");
			var isAscii = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, leadByte,
				LLVMValueRef.CreateConstInt(i8, 0x80), "str_char_is_ascii");
			var isUnderE0 = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, leadByte,
				LLVMValueRef.CreateConstInt(i8, 0xE0), "str_char_under_e0");
			var isUnderF0 = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, leadByte,
				LLVMValueRef.CreateConstInt(i8, 0xF0), "str_char_under_f0");
			var lowerWidth = Builder.BuildSelect(isUnderE0,
				LLVMValueRef.CreateConstInt(i64, 2), LLVMValueRef.CreateConstInt(i64, 3), "str_char_lower_width");
			var upperWidth = Builder.BuildSelect(isUnderF0, lowerWidth,
				LLVMValueRef.CreateConstInt(i64, 4), "str_char_upper_width");
			var width = Builder.BuildSelect(isAscii,
				LLVMValueRef.CreateConstInt(i64, 1), upperWidth, "str_char_width");
			Builder.BuildStore(Builder.BuildAdd(position, width, "str_char_next_position"), positionSlot);
			Builder.BuildStore(Builder.BuildAdd(counter, LLVMValueRef.CreateConstInt(i64, 1), "str_char_next_counter"), counterSlot);
			Builder.BuildBr(scanBlock);

			Builder.PositionAtEnd(decodeBlock);
			var decodePosition = Builder.BuildLoad2(i64, positionSlot, "str_char_decode_position");
			var first = Builder.BuildLoad2(i8,
				Builder.BuildGEP2(i8, data, new[] { decodePosition }, "str_char_first_ptr"), "str_char_first");
			var isOneByte = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, first,
				LLVMValueRef.CreateConstInt(i8, 0x80), "str_char_one_byte");
			var isTwoBytes = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, first,
				LLVMValueRef.CreateConstInt(i8, 0xE0), "str_char_two_bytes");
			var isThreeBytes = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, first,
				LLVMValueRef.CreateConstInt(i8, 0xF0), "str_char_three_bytes");
			Builder.BuildCondBr(isOneByte, decodeOneBlock, decodeTwoCheckBlock);

			Builder.PositionAtEnd(decodeTwoCheckBlock);
			Builder.BuildCondBr(isTwoBytes, decodeTwoBlock, decodeThreeCheckBlock);

			Builder.PositionAtEnd(decodeThreeCheckBlock);
			Builder.BuildCondBr(isThreeBytes, decodeThreeBlock, decodeFourBlock);

			Builder.PositionAtEnd(decodeOneBlock);
			StoreResult(Builder.BuildZExt(first, i32, "str_char_scalar_one"), "str_char_one_store");

			Builder.PositionAtEnd(decodeTwoBlock);
			var firstValue = Builder.BuildZExt(first, i32, "str_char_first_two");
			var twoLead = Builder.BuildAnd(firstValue, LLVMValueRef.CreateConstInt(i32, 0x1F), "str_char_two_lead");
			var twoTail = Builder.BuildAnd(ByteAt(Builder.BuildAdd(decodePosition, LLVMValueRef.CreateConstInt(i64, 1), "str_char_two_offset"), "str_char_two_tail_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_char_two_tail");
			var twoScalar = Builder.BuildOr(Builder.BuildShl(twoLead, LLVMValueRef.CreateConstInt(i32, 6), "str_char_two_shift"),
				twoTail, "str_char_scalar_two");
			StoreResult(twoScalar, "str_char_two_store");

			Builder.PositionAtEnd(decodeThreeBlock);
			var threeFirstValue = Builder.BuildZExt(first, i32, "str_char_first_three");
			var threeLead = Builder.BuildAnd(threeFirstValue, LLVMValueRef.CreateConstInt(i32, 0x0F), "str_char_three_lead");
			var threeTailOne = Builder.BuildAnd(ByteAt(Builder.BuildAdd(decodePosition, LLVMValueRef.CreateConstInt(i64, 1), "str_char_three_offset_one"), "str_char_three_tail_one_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_char_three_tail_one");
			var threeTailTwo = Builder.BuildAnd(ByteAt(Builder.BuildAdd(decodePosition, LLVMValueRef.CreateConstInt(i64, 2), "str_char_three_offset_two"), "str_char_three_tail_two_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_char_three_tail_two");
			var threeShiftedLead = Builder.BuildShl(threeLead, LLVMValueRef.CreateConstInt(i32, 12), "str_char_three_lead_shift");
			var threeShiftedTail = Builder.BuildShl(threeTailOne, LLVMValueRef.CreateConstInt(i32, 6), "str_char_three_tail_shift");
			var threeScalar = Builder.BuildOr(Builder.BuildOr(threeShiftedLead, threeShiftedTail, "str_char_three_upper"), threeTailTwo, "str_char_scalar_three");
			StoreResult(threeScalar, "str_char_three_store");

			Builder.PositionAtEnd(decodeFourBlock);
			var fourFirstValue = Builder.BuildZExt(first, i32, "str_char_first_four");
			var fourLead = Builder.BuildAnd(fourFirstValue, LLVMValueRef.CreateConstInt(i32, 0x07), "str_char_four_lead");
			var fourTailOne = Builder.BuildAnd(ByteAt(Builder.BuildAdd(decodePosition, LLVMValueRef.CreateConstInt(i64, 1), "str_char_four_offset_one"), "str_char_four_tail_one_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_char_four_tail_one");
			var fourTailTwo = Builder.BuildAnd(ByteAt(Builder.BuildAdd(decodePosition, LLVMValueRef.CreateConstInt(i64, 2), "str_char_four_offset_two"), "str_char_four_tail_two_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_char_four_tail_two");
			var fourTailThree = Builder.BuildAnd(ByteAt(Builder.BuildAdd(decodePosition, LLVMValueRef.CreateConstInt(i64, 3), "str_char_four_offset_three"), "str_char_four_tail_three_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_char_four_tail_three");
			var fourShiftedLead = Builder.BuildShl(fourLead, LLVMValueRef.CreateConstInt(i32, 18), "str_char_four_lead_shift");
			var fourShiftedOne = Builder.BuildShl(fourTailOne, LLVMValueRef.CreateConstInt(i32, 12), "str_char_four_one_shift");
			var fourShiftedTwo = Builder.BuildShl(fourTailTwo, LLVMValueRef.CreateConstInt(i32, 6), "str_char_four_two_shift");
			var fourUpper = Builder.BuildOr(Builder.BuildOr(fourShiftedLead, fourShiftedOne, "str_char_four_first_join"), fourShiftedTwo, "str_char_four_second_join");
			var fourScalar = Builder.BuildOr(fourUpper, fourTailThree, "str_char_scalar_four");
			StoreResult(fourScalar, "str_char_four_store");

			Builder.PositionAtEnd(doneBlock);

			return Builder.BuildLoad2(i32, resultSlot, "str_char_value");
		}

		// <summary>
		// Decodes the scalar value starting at a known UTF-8 byte offset.
		// </summary>
		LLVMValueRef EmitStringScalarAtOffset(MirStringScalarAtOffset scalarAtOffset)
		{
			var i8 = codegen.Int8Type;
			var i32 = codegen.Int32Type;
			var i64 = codegen.Int64Type;
			var data = Value(scalarAtOffset.Value);
			var position = Builder.BuildSExt(Value(scalarAtOffset.Offset), i64, "str_offset_position");
			var resultSlot = Builder.BuildAlloca(i32, "str_offset_result_slot");
			var decodeBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_offset_decode");
			var decodeTwoCheckBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_offset_two_check");
			var decodeThreeCheckBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_offset_three_check");
			var decodeOneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_offset_decode_one");
			var decodeTwoBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_offset_decode_two");
			var decodeThreeBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_offset_decode_three");
			var decodeFourBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_offset_decode_four");
			var doneBlock = codegen.LLVMContext.AppendBasicBlock(function, "str_offset_done");
			var first = Builder.BuildLoad2(i8,
				Builder.BuildGEP2(i8, data, new[] { position }, "str_offset_first_ptr"), "str_offset_first");
			var isOneByte = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, first,
				LLVMValueRef.CreateConstInt(i8, 0x80), "str_offset_one_byte");
			var isTwoBytes = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, first,
				LLVMValueRef.CreateConstInt(i8, 0xE0), "str_offset_two_bytes");
			var isThreeBytes = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, first,
				LLVMValueRef.CreateConstInt(i8, 0xF0), "str_offset_three_bytes");
			Builder.BuildBr(decodeBlock);

			// <summary>
			// Loads one byte at the offset, zero-extended to a 32-bit scalar fragment.
			// </summary>
			LLVMValueRef ByteAt(LLVMValueRef offset, string hint)
			{
				var pointer = Builder.BuildGEP2(i8, data, new[] { offset }, hint + "_ptr");

				return Builder.BuildZExt(Builder.BuildLoad2(i8, pointer, hint + "_byte"), i32, hint + "_wide");
			}

			// <summary>
			// Stores the decoded scalar in the result slot and branches to the done block.
			// </summary>
			void StoreResult(LLVMValueRef value)
			{
				Builder.BuildStore(value, resultSlot);
				Builder.BuildBr(doneBlock);
			}

			Builder.PositionAtEnd(decodeBlock);
			Builder.BuildCondBr(isOneByte, decodeOneBlock, decodeTwoCheckBlock);

			Builder.PositionAtEnd(decodeTwoCheckBlock);
			Builder.BuildCondBr(isTwoBytes, decodeTwoBlock, decodeThreeCheckBlock);

			Builder.PositionAtEnd(decodeThreeCheckBlock);
			Builder.BuildCondBr(isThreeBytes, decodeThreeBlock, decodeFourBlock);

			Builder.PositionAtEnd(decodeOneBlock);
			StoreResult(Builder.BuildZExt(first, i32, "str_offset_scalar_one"));

			Builder.PositionAtEnd(decodeTwoBlock);
			var firstValue = Builder.BuildZExt(first, i32, "str_offset_first_two");
			var twoLead = Builder.BuildAnd(firstValue, LLVMValueRef.CreateConstInt(i32, 0x1F), "str_offset_two_lead");
			var twoTail = Builder.BuildAnd(ByteAt(Builder.BuildAdd(position, LLVMValueRef.CreateConstInt(i64, 1), "str_offset_two_offset"), "str_offset_two_tail_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_offset_two_tail");
			var twoScalar = Builder.BuildOr(Builder.BuildShl(twoLead, LLVMValueRef.CreateConstInt(i32, 6), "str_offset_two_shift"),
				twoTail, "str_offset_scalar_two");
			StoreResult(twoScalar);

			Builder.PositionAtEnd(decodeThreeBlock);
			var threeFirstValue = Builder.BuildZExt(first, i32, "str_offset_first_three");
			var threeLead = Builder.BuildAnd(threeFirstValue, LLVMValueRef.CreateConstInt(i32, 0x0F), "str_offset_three_lead");
			var threeTailOne = Builder.BuildAnd(ByteAt(Builder.BuildAdd(position, LLVMValueRef.CreateConstInt(i64, 1), "str_offset_three_offset_one"), "str_offset_three_tail_one_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_offset_three_tail_one");
			var threeTailTwo = Builder.BuildAnd(ByteAt(Builder.BuildAdd(position, LLVMValueRef.CreateConstInt(i64, 2), "str_offset_three_offset_two"), "str_offset_three_tail_two_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_offset_three_tail_two");
			var threeShiftedLead = Builder.BuildShl(threeLead, LLVMValueRef.CreateConstInt(i32, 12), "str_offset_three_lead_shift");
			var threeShiftedTail = Builder.BuildShl(threeTailOne, LLVMValueRef.CreateConstInt(i32, 6), "str_offset_three_tail_shift");
			var threeScalar = Builder.BuildOr(Builder.BuildOr(threeShiftedLead, threeShiftedTail, "str_offset_three_upper"), threeTailTwo, "str_offset_scalar_three");
			StoreResult(threeScalar);

			Builder.PositionAtEnd(decodeFourBlock);
			var fourFirstValue = Builder.BuildZExt(first, i32, "str_offset_first_four");
			var fourLead = Builder.BuildAnd(fourFirstValue, LLVMValueRef.CreateConstInt(i32, 0x07), "str_offset_four_lead");
			var fourTailOne = Builder.BuildAnd(ByteAt(Builder.BuildAdd(position, LLVMValueRef.CreateConstInt(i64, 1), "str_offset_four_offset_one"), "str_offset_four_tail_one_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_offset_four_tail_one");
			var fourTailTwo = Builder.BuildAnd(ByteAt(Builder.BuildAdd(position, LLVMValueRef.CreateConstInt(i64, 2), "str_offset_four_offset_two"), "str_offset_four_tail_two_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_offset_four_tail_two");
			var fourTailThree = Builder.BuildAnd(ByteAt(Builder.BuildAdd(position, LLVMValueRef.CreateConstInt(i64, 3), "str_offset_four_offset_three"), "str_offset_four_tail_three_byte"),
				LLVMValueRef.CreateConstInt(i32, 0x3F), "str_offset_four_tail_three");
			var fourShiftedLead = Builder.BuildShl(fourLead, LLVMValueRef.CreateConstInt(i32, 18), "str_offset_four_lead_shift");
			var fourShiftedOne = Builder.BuildShl(fourTailOne, LLVMValueRef.CreateConstInt(i32, 12), "str_offset_four_one_shift");
			var fourShiftedTwo = Builder.BuildShl(fourTailTwo, LLVMValueRef.CreateConstInt(i32, 6), "str_offset_four_two_shift");
			var fourUpper = Builder.BuildOr(Builder.BuildOr(fourShiftedLead, fourShiftedOne, "str_offset_four_first_join"), fourShiftedTwo, "str_offset_four_second_join");
			var fourScalar = Builder.BuildOr(fourUpper, fourTailThree, "str_offset_scalar_four");
			StoreResult(fourScalar);

			Builder.PositionAtEnd(doneBlock);

			return Builder.BuildLoad2(i32, resultSlot, "str_offset_value");
		}

		// <summary>
		// Returns the UTF-8 byte width of the scalar starting at the given byte offset.
		// </summary>
		LLVMValueRef EmitStringScalarWidthAt(MirStringScalarWidthAt scalarWidth)
		{
			var i8 = codegen.Int8Type;
			var i32 = codegen.Int32Type;
			var data = Value(scalarWidth.Value);
			var position = Builder.BuildSExt(Value(scalarWidth.Offset), codegen.Int64Type, "str_width_position");
			var leadByte = Builder.BuildLoad2(i8,
				Builder.BuildGEP2(i8, data, new[] { position }, "str_width_lead_ptr"), "str_width_lead");
			var isAscii = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, leadByte,
				LLVMValueRef.CreateConstInt(i8, 0x80), "str_width_ascii");
			var isUnderE0 = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, leadByte,
				LLVMValueRef.CreateConstInt(i8, 0xE0), "str_width_under_e0");
			var isUnderF0 = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, leadByte,
				LLVMValueRef.CreateConstInt(i8, 0xF0), "str_width_under_f0");
			var lowerWidth = Builder.BuildSelect(isUnderE0,
				LLVMValueRef.CreateConstInt(i32, 2), LLVMValueRef.CreateConstInt(i32, 3), "str_width_lower");
			var upperWidth = Builder.BuildSelect(isUnderF0, lowerWidth,
				LLVMValueRef.CreateConstInt(i32, 4), "str_width_upper");

			return Builder.BuildSelect(isAscii,
				LLVMValueRef.CreateConstInt(i32, 1), upperWidth, "str_width_value");
		}

		// <summary>
		// Looks up the LLVM value already emitted for a MIR value identifier.
		// </summary>
		LLVMValueRef Value(MirValueId id)
		{
			return values[id];
		}

		// <summary>
		// Emits the selected MIR value instruction into its LLVM value.
		// </summary>
		LLVMValueRef EmitValue(MirValueInstruction instruction)
		{
			return instruction switch
			{
				MirIntegerConstant constant => LLVMValueRef.CreateConstInt(Lower(constant.Type), constant.Value),
				MirBooleanConstant constant => LLVMValueRef.CreateConstInt(codegen.Int1Type, constant.Value ? 1UL : 0UL),
				MirFloatingConstant constant => FloatingBits(constant.Type, constant.Bits),
				MirCharacterConstant constant => LLVMValueRef.CreateConstInt(Lower(constant.Type), unchecked((ulong)constant.Value)),
				MirDefaultConstant constant => EmitDefault(constant, FormDefault),
				MirFormDefault formation => FormDefault(formation.Type),
				MirIsLive query => QueryLive(query),
				MirCleanupValue cleanup => Builder.BuildLoad2(Lower(cleanup.Type), stagedSlots[cleanup.Invocation], "mir_cleanup_value"),
				MirRead read => ReadPlace(read),
				MirBorrow borrow => places[borrow.Place],
				MirQualifyReference qualification => Value(qualification.Operand),
				MirSliceView view => EmitSliceView(view),
				MirSliceLength length => Builder.BuildExtractValue(Value(length.Slice), 1, "mir_slice_length"),
				MirStructValue structure => EmitStruct(structure),
				MirTaggedValue tagged => FormTagged(tagged.Type, TagConstant(tagged.VariantOrdinal), tagged.Payload is { } payload ? Value(payload) : (LLVMValueRef?)null),
				MirResultValue result => FormTagged(result.Type, TagConstant(result.VariantOrdinal), result.Payload is { } payload ? Value(payload) : (LLVMValueRef?)null),
				MirResultPayload result => ReadPayload(result.Result, result.Type),
				MirOptionPayload option => ReadPayload(option.Option, option.Type),
				MirVariantTest test => TestVariant(test.Operand, test.VariantOrdinal),
				MirPatternPayload pattern => ReadPayload(pattern.Subject, pattern.Type),
				MirValueField field => Builder.BuildExtractValue(Value(field.Receiver),
					(uint)plan.Structures[ValueType(field.Receiver)].Fields[field.FieldOrdinal].PhysicalIndex, "mir_value_field"),
				MirArrayValue array => EmitArray(array),
				MirEnumConstant enumeration => EnumConstant(enumeration.Type, enumeration.VariantOrdinal),
				MirEnumUnary unary => EmitEnumUnary(unary, Value(unary.Operand)),
				MirEnumBinary binary => EmitEnumBinary(binary, Value(binary.Left), Value(binary.Right)),
				MirEnumTest test => EmitEnumTest(test),
				MirIntegerConvert convert => ConvertInteger(Value(convert.Operand), convert.SourceType, convert.Type),
				MirFloatingConvert convert => ConvertNumeric(Value(convert.Operand), convert.SourceType, convert.Type),
				MirScalarUnary unary => EmitUnary(unary, Value(unary.Operand)),
				MirScalarBinary binary => EmitBinary(binary, Value(binary.Left), Value(binary.Right)),
				MirRawNull raw => LLVMValueRef.CreateConstNull(Lower(raw.Type)),
				MirRawAddress raw => places[raw.Place],
				MirRawCast raw => EmitRawCast(raw),
				MirRawBinary raw => EmitRawBinary(raw),
				MirRawUnionValue raw => EmitRawUnion(raw),
				MirStringConstant literal => NativeStringLayout.CreateStaticLiteral(codegen, literal.Value, "mir", ref _stringLiteralOrdinal),
				MirStringView view => EmitStringView(view),
				MirTypeDescriptor descriptor => EmitTypeDescriptor(descriptor),
				MirIntrinsic intrinsic => EmitIntrinsic(intrinsic),
				MirInlineAsm assembly => EmitAssembly(assembly),
				MirStringComparison comparison => EmitStringComparison(comparison, Value(comparison.Left), Value(comparison.Right)),
				MirStringConcatenation concatenation => EmitStringConcatenation(concatenation),
				MirStringLength length => Builder.BuildTrunc(
					NativeStringLayout.LoadScalarCount(codegen, Value(length.Value), "mir_string_len"),
					codegen.Int32Type,
					"mir_string_scalar_count"),
				MirStringClone clone => EmitStringClone(clone),
				MirStringAsCString cString => EmitStringAsCString(cString),
				MirStringAsUtf8Pointer utf8Pointer => Value(utf8Pointer.Value),
				MirStringTryAsCString tryAsCString => EmitStringTryAsCString(tryAsCString),
				MirStringByteView byteView => EmitStringByteView(byteView),
				MirStringScalarAt scalarAt => EmitStringScalarAt(scalarAt),
				MirStringByteLength byteLength => Builder.BuildTrunc(
					NativeStringLayout.LoadByteLength(codegen, Value(byteLength.Value), "mir_string_bytes"),
					codegen.Int32Type,
					"mir_string_byte_count"),
				MirStringScalarAtOffset scalarAtOffset => EmitStringScalarAtOffset(scalarAtOffset),
				MirStringScalarWidthAt scalarWidth => EmitStringScalarWidthAt(scalarWidth),
				MirFormatStringFinish finish => EmitFormatStringFinish(finish),
				MirConstruct construct => EmitConstruct(construct),
				MirOptionalInvoke optional => EmitOptional(optional),
				MirNativeInvoke native => EmitNative(native),
				MirFunctionDelegate formation => EmitFunctionDelegate(formation),
				MirBoundMethodDelegate formation => EmitBoundMethodDelegate(formation),
				MirLambda formation => FormLambda(formation),
				MirNativeFunctionAddress address => EmitNativeAddress(address),
				MirDelegateInvoke call => EmitDelegateCall(call),
				MirIteratorInvoke iterator => EmitIterator(iterator),
				MirInvoke call => EmitInternalCall(call.Selection.Signature.Callable, call.Receiver is { } receiver ? places[receiver] : (LLVMValueRef?)null, call.Arguments),
				_ => throw new InvalidOperationException("Unsupported scalar MIR value escaped module admission.")
			};
		}

		// <summary>
		// Reports whether the place is a global whose foreign object representation stores a one-byte boolean.
		// The C object representation is a byte even though the MIR scalar value uses an internal one-bit boolean register.
		// </summary>
		bool IsForeignBoolean(MirPlaceId place)
		{
			if (graph.Blocks[place.Block.Ordinal].Instructions[place.Ordinal] is not MirGlobalAddress address)
			{
				return false;
			}

			return graph.GlobalStorage[address.Global].ForeignLinkage is { IsByteBoolean: true };
		}

		// <summary>
		// Reads a place as a scalar value, normalizing foreign byte booleans to one-bit booleans.
		// </summary>
		LLVMValueRef ReadPlace(MirRead read)
		{
			if (!IsForeignBoolean(read.Place))
			{
				var loaded = Builder.BuildLoad2(Lower(read.Type), places[read.Place], "mir_read");
				ApplyTbaa(read.Place, loaded);

				return loaded;
			}

			var raw = Builder.BuildLoad2(codegen.Int8Type, places[read.Place], "mir_foreign_bool_read");

			return Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, raw, LLVMValueRef.CreateConstInt(codegen.Int8Type, 0), "mir_foreign_bool");
		}

		// <summary>
		// Attaches the frozen field access tag to a load or store after the instruction has been created.
		// Non-field places carry no tag.
		// </summary>
		void ApplyTbaa(MirPlaceId place, LLVMValueRef instruction)
		{
			if (placeTbaa.TryGetValue(place, out var tag))
			{
				instruction.SetMetadata(tbaa!.TbaaKindId, tag);
			}
		}

		// <summary>
		// Checks whether a lexical scope or any enclosing scope is unsafe, so alias metadata is suppressed throughout the unsafe region.
		// </summary>
		bool IsUnsafe(HirRegionId? scope)
		{
			var current = scope;

			while (current is { } id && scopesById.TryGetValue(id, out var entry))
			{
				if (entry.IsUnsafe)
					return true;

				current = entry.Parent;
			}

			return false;
		}

		// <summary>
		// Resolves the type of a MIR value identifier from its defining instruction.
		// </summary>
		TypeIdentity ValueType(MirValueId id)
		{
			return ((MirValueInstruction)graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal]).Type;
		}

		// <summary>
		// Builds a tagged value by storing the payload and logical tag in tagged scratch storage.
		// The selected logical tag is encoded in the existing physical slot; NPO instead transports the reference itself or null.
		// </summary>
		LLVMValueRef FormTagged(TypeIdentity type, LLVMValueRef tag, LLVMValueRef? payload)
		{
			var layout = Lower(type);

			if (graph.StorageShapes[type] is HirOptionShape { IsNpo: true })
				return payload ?? LLVMValueRef.CreateConstNull(layout);

			var address = taggedScratch[type];
			Builder.BuildStore(LLVMValueRef.CreateConstNull(layout), address);

			if (payload is { } active)
			{
				Builder.BuildStore(active, codegen.GetUnionPayloadPointer(layout, address, "mir_tagged_payload"));
			}

			Builder.BuildStore(tag, codegen.GetUnionTagPointer(layout, address, "mir_tagged_tag"));

			return Builder.BuildLoad2(layout, address, "mir_tagged_value");
		}

		// <summary>
		// Loads the discriminator of a possibly referenced or NPO tagged subject.
		// A referenced tagged subject observes its original discriminator, not a copied payload; an NPO tag is derived from pointer absence.
		// </summary>
		LLVMValueRef Tag(MirValueId subject)
		{
			var type = ValueType(subject);
			var value = Value(subject);

			if (graph.StorageShapes[type] is HirReferenceShape reference)
			{
				if (graph.StorageShapes[reference.Referent] is HirOptionShape { IsNpo: true } borrowed)
					return NullableTag(LoadNullableReference(value, reference.Referent), borrowed);

				return Builder.BuildLoad2(codegen.Int8Type, codegen.GetUnionTagPointer(Lower(reference.Referent), value, "mir_tag_address"), "mir_tag");
			}

			if (graph.StorageShapes[type] is HirOptionShape { IsNpo: true } option)
				return NullableTag(value, option);

			return Builder.BuildExtractValue(value, 1, "mir_tag");
		}

		// <summary>
		// Loads the nullable reference word for an NPO option owner.
		// NPO storage is the reference word itself, including when accessed through another loan; it has no tagged-union fields.
		// </summary>
		LLVMValueRef LoadNullableReference(LLVMValueRef address, TypeIdentity owner)
		{
			return Builder.BuildLoad2(Lower(owner), address, "mir_npo_ref_value");
		}

		// <summary>
		// Selects the NPO option tag from pointer presence.
		// </summary>
		LLVMValueRef NullableTag(LLVMValueRef value, HirOptionShape option)
		{
			var present = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, value, LLVMValueRef.CreateConstNull(value.TypeOf));

			return Builder.BuildSelect(present, TagConstant(option.SomeOrdinal), TagConstant(option.NoneOrdinal), "mir_npo_tag");
		}

		// <summary>
		// Tests whether a tagged subject currently carries the given variant ordinal.
		// </summary>
		LLVMValueRef TestVariant(MirValueId subject, int ordinal)
		{
			return Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, Tag(subject), TagConstant(ordinal), "mir_variant_test");
		}

		// <summary>
		// Reads the active payload of a tagged subject.
		// MIR has already established the exact active alternative; a borrowed pattern returns the original payload address, and a value pattern loads through temporary storage.
		// </summary>
		LLVMValueRef ReadPayload(MirValueId subject, TypeIdentity type)
		{
			var owner = ValueType(subject);
			var value = Value(subject);

			if (graph.StorageShapes[owner] is HirReferenceShape reference)
			{
				if (graph.StorageShapes[reference.Referent] is HirOptionShape { IsNpo: true })
					return LoadNullableReference(value, reference.Referent);

				return codegen.GetUnionPayloadPointer(Lower(reference.Referent), value, "mir_borrowed_payload");
			}

			if (graph.StorageShapes[owner] is HirOptionShape { IsNpo: true })
				return value;

			var layout = Lower(owner);
			var address = taggedScratch[owner];
			Builder.BuildStore(value, address);

			return Builder.BuildLoad2(Lower(type), codegen.GetUnionPayloadPointer(layout, address, "mir_active_payload"), "mir_payload_value");
		}

		// <summary>
		// Forms the default value for a type, seeding nonzero None tags recursively inside structs and arrays.
		// Zero is sufficient only when no nested nonzero default tag is required.
		// </summary>
		LLVMValueRef FormDefault(TypeIdentity type)
		{
			var value = LLVMValueRef.CreateConstNull(Lower(type));

			switch (graph.StorageShapes.GetValueOrDefault(type))
			{
				case HirOptionShape { IsNpo: false } option when option.NoneOrdinal != 0:
					return Builder.BuildInsertValue(value, TagConstant(option.NoneOrdinal), 1, "mir_default_none");

				case HirStructShape structure:
					for (var ordinal = 0; ordinal < structure.Fields.Length; ordinal++)
					{
						var field = structure.Fields[ordinal];
						if (NeedsDefaultTag(field.Type))
						{
							value = Builder.BuildInsertValue(value, FormDefault(field.Type), (uint)plan.Structures[type].Fields[ordinal].PhysicalIndex, "mir_default_field");
						}
					}

					break;

				case HirArrayShape array when NeedsDefaultTag(array.Element):
					var element = FormDefault(array.Element);

					for (var ordinal = 0; ordinal < array.Extent; ordinal++)
					{
						value = Builder.BuildInsertValue(value, element, (uint)ordinal, "mir_default_element");
					}

					break;
			}

			return value;
		}

		// <summary>
		// Reports whether forming the default value of a type requires a nonzero nested tag seed.
		// </summary>
		bool NeedsDefaultTag(TypeIdentity type)
		{
			return graph.StorageShapes.GetValueOrDefault(type) switch
			{
				HirOptionShape { IsNpo: false } option => option.NoneOrdinal != 0,
				HirStructShape structure => structure.Fields.Any(field => NeedsDefaultTag(field.Type)),
				HirArrayShape array => NeedsDefaultTag(array.Element),
				_ => false
			};
		}

		// <summary>
		// Forms a slice view descriptor pointing at the original verified array backing place.
		// It does not copy the array or introduce another allocation.
		// </summary>
		LLVMValueRef EmitSliceView(MirSliceView view)
		{
			var descriptor = LLVMValueRef.CreateConstNull(Lower(view.Type));
			descriptor = Builder.BuildInsertValue(descriptor, places[view.Array], 0, "mir_slice_data");

			return Builder.BuildInsertValue(descriptor, LLVMValueRef.CreateConstInt(codegen.Int32Type, (ulong)view.Extent), 1, "mir_slice_extent");
		}

		// <summary>
		// Compares an index against the captured slice extent in a width that preserves every supported source index.
		// Sign extension retains negative narrow indices outside the nonnegative range.
		// </summary>
		LLVMValueRef SliceInBounds(MirValueId indexId, MirValueId lengthId)
		{
			var index = Value(indexId);
			var length = Value(lengthId);
			var indexType = ((MirValueInstruction)graph.Blocks[indexId.Block.Ordinal].Instructions[indexId.Ordinal]).Type;

			if (index.TypeOf.IntWidth < 64)
			{
				index = ScalarPrimitiveFacts.IsSignedInteger(indexType)
					? Builder.BuildSExt(index, codegen.Int64Type, "mir_slice_index_wide")
					: Builder.BuildZExt(index, codegen.Int64Type, "mir_slice_index_wide");
			}

			var extent = Builder.BuildZExt(length, codegen.Int64Type, "mir_slice_length_wide");

			return Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, extent, "mir_slice_in_bounds");
		}

		// <summary>
		// Builds a struct value by inserting evaluated field operands at their planned physical indices.
		// Field operands were evaluated in MIR order already; insertion preserves the producer's evaluation and layout contracts.
		// </summary>
		LLVMValueRef EmitStruct(MirStructValue structure)
		{
			var layout = plan.Structures[structure.Type];
			var value = LLVMValueRef.CreateConstNull(Lower(structure.Type));

			foreach (var field in structure.Fields)
			{
				var physical = layout.Fields[field.FieldOrdinal].PhysicalIndex;
				value = Builder.BuildInsertValue(value, Value(field.Value), (uint)physical, "mir_field_value");
			}

			return value;
		}

		// <summary>
		// Builds an array value by inserting already evaluated elements in source order.
		// Insertion does not repeat a replication operand or an index expression.
		// </summary>
		LLVMValueRef EmitArray(MirArrayValue array)
		{
			var value = LLVMValueRef.CreateConstNull(Lower(array.Type));

			for (var index = 0; index < array.Elements.Length; index++)
			{
				value = Builder.BuildInsertValue(value, Value(array.Elements[index]), (uint)index, "mir_array_value");
			}

			return value;
		}

		// <summary>
		// Returns the LLVM integer constant for one enum variant ordinal.
		// </summary>
		LLVMValueRef EnumConstant(TypeIdentity type, int ordinal)
		{
			var shape = (HirEnumShape)graph.StorageShapes[type];

			return LLVMValueRef.CreateConstInt(Lower(type), unchecked((ulong)shape.Values[ordinal]));
		}

		// <summary>
		// Tests whether an enum operand equals the constant for one variant.
		// </summary>
		LLVMValueRef EmitEnumTest(MirEnumTest test)
		{
			var operand = (MirValueInstruction)graph.Blocks[test.Operand.Block.Ordinal].Instructions[test.Operand.Ordinal];

			return Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, Value(test.Operand), EnumConstant(operand.Type, test.VariantOrdinal));
		}

		// <summary>
		// Emits one unary enum operation selected by the verified kind.
		// </summary>
		LLVMValueRef EmitEnumUnary(MirEnumUnary unary, LLVMValueRef operand)
		{
			var source = graph.StorageShapes.GetValueOrDefault(unary.SourceType) is HirEnumShape enumeration
				? enumeration.Storage : unary.SourceType;

			return unary.Kind switch
			{
				EnumUnaryKind.FlagsComplement => Builder.BuildAnd(Builder.BuildNot(operand), LLVMValueRef.CreateConstInt(operand.TypeOf, unchecked((ulong)unary.Mask))),
				EnumUnaryKind.EnumToInteger or EnumUnaryKind.EnumToEnum => ConvertInteger(operand, source, unary.Type),
				EnumUnaryKind.CheckedIntegerToEnum => EmitCheckedEnum(unary, operand),
				EnumUnaryKind.UncheckedIntegerToEnum => ConvertInteger(operand, unary.SourceType, unary.Type),
				_ => throw new InvalidOperationException("Unsupported MIR enum conversion.")
			};
		}

		// <summary>
		// Emits a checked integer-to-enum conversion as an option selected without inserting non-MIR CFG edges.
		// Normalizes to the selected storage width and matches the declared representation.
		// </summary>
		LLVMValueRef EmitCheckedEnum(MirEnumUnary unary, LLVMValueRef operand)
		{
			var shape = (HirEnumShape)graph.StorageShapes[unary.Enum];
			var option = (HirOptionShape)graph.StorageShapes[unary.Type];
			var normalized = ConvertInteger(operand, unary.SourceType, unary.Enum);
			var valid = LLVMValueRef.CreateConstInt(codegen.Int1Type, 0);

			foreach (var variant in shape.Values)
			{
				var constant = LLVMValueRef.CreateConstInt(normalized.TypeOf, unchecked((ulong)variant));
				valid = Builder.BuildOr(valid, Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, normalized, constant));
			}

			var tag = Builder.BuildSelect(valid, TagConstant(option.SomeOrdinal), TagConstant(option.NoneOrdinal), "mir_enum_cast_tag");
			var payload = Builder.BuildSelect(valid, normalized, LLVMValueRef.CreateConstNull(normalized.TypeOf), "mir_enum_cast_payload");

			return FormTagged(unary.Type, tag, payload);
		}

		// <summary>
		// Emits an internal call or imported call with the prepared argument and receiver conventions.
		// Receiver addresses and explicit arguments have already been evaluated in MIR order.
		// </summary>
		LLVMValueRef EmitInternalCall(TypeIdentity callable, LLVMValueRef? receiver, ImmutableArray<MirValueId> operands)
		{
			if (plan.ImportedTargets.TryGetValue(callable, out var imported))
			{
				if (receiver is not null)
					throw new InvalidOperationException("Imported detached call has an unexpected receiver.");

				var name = imported.Declaration.EmissionName;

				return Builder.BuildCall2(
					codegen.FunctionTypes[name],
					codegen.Globals[name],
					operands
						.Select(Value)
						.ToArray(),
					imported.Abi.Return.SemanticType.Identity.Equals(TypeSymbol.Void.Identity) ? "" : "mir_imported_call");
			}

			var target = plan.ByCallable[callable];
			var receiverParameters = target.Abi.Parameters.Count - operands.Length;

			if (HasInvalidCallAbi())
			{
				var message = $"Verified internal call to '{target.Name}' does not match the prepared ABI: {operands.Length} operands, receiver={receiver.HasValue}, {target.Abi.Parameters.Count} logical and {target.Abi.PhysicalParameterCount} physical parameters.";

				throw new InvalidOperationException(message);
			}

			var arguments = new List<LLVMValueRef>();

			if (receiver is { } address)
			{
				arguments.Add(address);
			}

			for (var index = 0; index < operands.Length; index++)
			{
				var operand = operands[index];
				var parameter = target.Abi.Parameters[index + receiverParameters];
				arguments.Add(parameter.OwnershipState is { } state
					? InternalAbiLowering.PackArrayOwner(Builder, state, Value(operand), TransferredState(operand)) : Value(operand));
			}

			return Builder.BuildCall2(codegen.FunctionTypes[target.Name], codegen.Globals[target.Name], arguments.ToArray(),
				target.Graph.Signature.ReturnType.Equals(TypeSymbol.Void.Identity) ? "" : "mir_call");

			// <summary>
			// Checks that the receiver parameters and physical parameter count match the prepared callable ABI.
			// </summary>
			bool HasInvalidCallAbi()
			{
				if (receiverParameters is < 0 or > 1)
				{
					return true;
				}

				if (receiverParameters == 1 && receiver is null)
				{
					return true;
				}

				if (receiverParameters == 0 && receiver is not null && !target.Abi.HasSRet)
				{
					return true;
				}

				return target.Abi.PhysicalParameterCount != operands.Length + (receiver is null ? 0 : 1);
			}
		}

		// <summary>
		// Emits a construct call into its destination place and loads the constructed value.
		// </summary>
		LLVMValueRef EmitConstruct(MirConstruct construct)
		{
			var address = places[construct.Destination];
			EmitInternalCall(construct.Selection.Signature.Callable, address, construct.Arguments);

			return Builder.BuildLoad2(Lower(construct.Type), address, "mir_constructed");
		}

		// <summary>
		// Emits an optional invoke, staging the receiver when the optional slot uses address storage.
		// </summary>
		LLVMValueRef EmitOptional(MirOptionalInvoke optional)
		{
			var receiver = Value(optional.Receiver);

			if (optionalSlots.TryGetValue(optional, out var slot))
			{
				Builder.BuildStore(receiver, slot);
				receiver = slot;
			}

			return EmitInternalCall(optional.Signature.Callable, receiver, optional.Arguments);
		}

		// <summary>
		// Emits a selected raw cast operation.
		// </summary>
		LLVMValueRef EmitRawCast(MirRawCast cast)
		{
			var operand = Value(cast.Operand);

			return cast.Kind switch
			{
				HirRawCastKind.Reinterpret => operand,
				HirRawCastKind.PointerToInteger => Builder.BuildPtrToInt(operand, Lower(cast.Type), "mir_ptrtoint"),
				HirRawCastKind.IntegerToPointer => Builder.BuildIntToPtr(operand, Lower(cast.Type), "mir_inttoptr"),
				HirRawCastKind.HandleToPointer => Builder.BuildExtractValue(operand,
					(uint)plan.Structures[cast.SourceType].Fields[0].PhysicalIndex, "handle_hidden_ptr"),
				_ => throw new InvalidOperationException("Unknown verified raw conversion.")
			};
		}

		// <summary>
		// Emits a selected raw pointer comparison or arithmetic operation.
		// </summary>
		LLVMValueRef EmitRawBinary(MirRawBinary binary)
		{
			var left = Value(binary.Left);
			var right = Value(binary.Right);

			if (binary.Builtin == BuiltinBinaryOperatorKind.NativeDelegateEquality)
			{
				return Builder.BuildICmp(Comparison(binary.Operator, false), left, right, "mir_native_delegate_cmp");
			}

			if (binary.Builtin == BuiltinBinaryOperatorKind.RawPointerComparison)
				return Builder.BuildICmp(Comparison(binary.Operator, false), left, right, "mir_raw_compare");

			var element = ((HirRawPointerShape)graph.StorageShapes[binary.PointerType]).Element;

			return binary.Builtin switch
			{
				BuiltinBinaryOperatorKind.RawPointerAdd => Builder.BuildGEP2(Lower(element), left, new LLVMValueRef[] { right }, "mir_raw_add"),
				BuiltinBinaryOperatorKind.RawPointerAddReversed => Builder.BuildGEP2(Lower(element), right, new LLVMValueRef[] { left }, "mir_raw_add"),
				BuiltinBinaryOperatorKind.RawPointerSubtract => Builder.BuildGEP2(Lower(element), left, new LLVMValueRef[] { Builder.BuildNeg(right) }, "mir_raw_sub"),
				_ => throw new InvalidOperationException("Unknown verified pointer operation.")
			};
		}

		// <summary>
		// Emits a raw union value through tagged scratch storage.
		// </summary>
		LLVMValueRef EmitRawUnion(MirRawUnionValue raw)
		{
			var address = taggedScratch[raw.Type];
			var type = Lower(raw.Type);
			Builder.BuildStore(LLVMValueRef.CreateConstNull(type), address);
			Builder.BuildStore(Value(raw.Value), address);

			return Builder.BuildLoad2(type, address, "mir_raw_union");
		}

		// <summary>
		// Builds the closure environment type from capture slots in producer-selected order and mode.
		// A reference field contains the original borrowed address.
		// </summary>
		LLVMTypeRef EnvironmentType(MirBody implementation)
		{
			return LlvmContextTypes.Struct(
				codegen.LLVMContext,
				implementation.CaptureSlots
					.Select(slot => slot.Mode == LambdaCaptureMode.Ref ? pointer : Lower(slot.Type))
					.ToArray(),
				false);
		}

		// <summary>
		// Builds a delegate value from the thunk global and context pointer.
		// </summary>
		LLVMValueRef FormDelegate(TypeIdentity type, MirBody implementation, LLVMValueRef context)
		{
			var target = plan.ByCallable[implementation.Signature.Callable];
			var value = LLVMValueRef.CreateConstNull(Lower(type));
			value = Builder.BuildInsertValue(value, codegen.Globals[target.Name], 0, "mir_delegate_invoke");

			return Builder.BuildInsertValue(value, context, 1, "mir_delegate_context");
		}

		// <summary>
		// Emits a free function delegate using the uniform safe descriptor with an explicit null context.
		// Bound and closure values retain non-null context ownership under their own validated plans.
		// </summary>
		LLVMValueRef EmitFunctionDelegate(MirFunctionDelegate formation)
		{
			var message = "MIR free delegate has no valid uniform context descriptor.";

			if (formation.CallableAbi is not
				{
					Kind: MirCallableAbiKind.SafeUniformContext,
					HasContextSlot: true,
					ContextMayBeNull: true,
					ContextType: null,
					NativeAbi: null
				} descriptor)
			{
				throw new InvalidOperationException(message);
			}

			if (!MirDelegatePlanValidator.IsValidSafeDescriptor(descriptor, formation.Target))
			{
				throw new InvalidOperationException(message);
			}

			return FormDelegate(formation.Type, formation.Thunk, nullPointer);
		}

		// <summary>
		// Emits a bound method delegate with a borrowed receiver context descriptor.
		// </summary>
		LLVMValueRef EmitBoundMethodDelegate(MirBoundMethodDelegate formation)
		{
			if (!HasValidBorrowedDescriptor())
			{
				throw new InvalidOperationException("MIR bound delegate has no valid borrowed receiver descriptor.");
			}

			return FormDelegate(formation.Type, formation.Thunk, Value(formation.Receiver));

			// <summary>
			// Checks that the bound delegate formation has a borrowed receiver descriptor matching its delegate shape.
			// </summary>
			bool HasValidBorrowedDescriptor()
			{
				if (formation.CallableAbi is not
					{
						Kind: MirCallableAbiKind.SafeUniformContext,
						HasContextSlot: true,
						ContextMayBeNull: false,
						ContextType: not null,
						NativeAbi: null
					} descriptor)
				{
					return false;
				}

				if (graph.StorageShapes.GetValueOrDefault(formation.Type) is not HirDelegateShape shape)
				{
					return false;
				}

				if (!MirDelegatePlanValidator.MatchesFormationShape(descriptor, shape, formation.Target, bound: true, closure: false))
				{
					return false;
				}

				if (formation.ReceiverPlan is not { BorrowsReadonly: true, CopiesReceiver: false } receiverPlan)
				{
					return false;
				}

				return receiverPlan.Type.Equals(descriptor.ContextType);
			}
		}

		// <summary>
		// Emits the global function address for a native function target.
		// </summary>
		LLVMValueRef EmitNativeAddress(MirNativeFunctionAddress address)
		{
			var message = "MIR native function address has no valid selected ABI.";

			if (address.CallableAbi is not { } descriptor)
			{
				throw new InvalidOperationException(message);
			}

			if (!MirDelegatePlanValidator.IsValidNativeDescriptor(descriptor, address.Target, address.Abi))
			{
				throw new InvalidOperationException(message);
			}

			return codegen.Globals[plan.NativeTargets[address.Target.Callable].Name];
		}

		// <summary>
		// Allocates a fresh closure environment, stores its captures, and forms the lambda delegate.
		// Every evaluated formation has distinct storage, including repeated formations in loops.
		// </summary>
		LLVMValueRef FormLambda(MirLambda lambda)
		{
			var message = "MIR closure has no valid uniform context environment plan.";

			if (lambda.CallableAbi is not
				{
					Kind: MirCallableAbiKind.SafeUniformContext,
					HasContextSlot: true,
					ContextMayBeNull: false,
					NativeAbi: null
				})
			{
				throw new InvalidOperationException(message);
			}

			if (lambda.Environment is not { OwnedByFormation: true, CleanupAtOwnerScope: true })
			{
				throw new InvalidOperationException(message);
			}

			var environment = EnvironmentType(lambda.Implementation);
			var context = Builder.BuildAlloca(environment, "mir_lambda_environment");

			for (var index = 0; index < lambda.Captures.Length; index++)
			{
				var field = Builder.BuildGEP2(environment, context,
					new LLVMValueRef[] { zero, LLVMValueRef.CreateConstInt(codegen.Int32Type, (uint)index) }, "mir_capture_init");
				Builder.BuildStore(Value(lambda.Captures[index]), field);
			}

			return FormDelegate(lambda.Type, lambda.Implementation, context);
		}

		// <summary>
		// Emits a delegate call through the validated native or safe invoke descriptor.
		// </summary>
		LLVMValueRef EmitDelegateCall(MirDelegateInvoke call)
		{
			var identity = call.Selection.Signature.Callable;
			var descriptor = call.CallableAbi
				?? throw new InvalidOperationException("MIR delegate call has no explicit callable ABI descriptor.");
			var callable = Value(call.Callable);

			if (call.NativeAbi is { } nativeAbi)
			{
				if (!MirDelegatePlanValidator.IsValidNativeDescriptor(descriptor, call.Selection.Signature, nativeAbi))
				{
					throw new InvalidOperationException("MIR native delegate call has an inconsistent selected ABI.");
				}

				return EmitNativeTransport(call, nativeDelegatePlans[identity], callable, call.Arguments, []);
			}

			if (!MirDelegatePlanValidator.IsValidSafeInvokeDescriptor(descriptor, call.Selection.Signature))
			{
				throw new InvalidOperationException("MIR safe delegate call has no uniform context ABI.");
			}

			var abi = plan.DelegateAbi[identity];
			var invoke = Builder.BuildExtractValue(callable, 0, "mir_invoke_word");
			var context = Builder.BuildExtractValue(callable, 1, "mir_context_word");
			var arguments = new[] { context }
				.Concat(call.Arguments.Select(Value))
				.ToArray();

			return Builder.BuildCall2(InternalAbiLowering.Build(codegen, abi), invoke, arguments,
				call.Type.Equals(TypeSymbol.Void.Identity) ? "" : "mir_delegate_call");
		}

		// <summary>
		// Reserves prologue scratch slots for non-scalar native arguments and results.
		// </summary>
		void ReserveNativeScratch(MirValueInstruction call, NativeAbiFunctionPlan transport)
		{
			for (var index = 0; index < transport.Parameters.Count; index++)
			{
				var parameter = transport.Parameters[index];
				if (parameter.Kind != NativeAbiValuePassKind.Scalar)
				{
					nativeArguments.Add((call, index), Builder.BuildAlloca(codegen.Types.Lower(parameter.SemanticType), "mir_native_arg"));
				}
			}

			if (transport.Return.Kind != NativeAbiValuePassKind.Scalar)
			{
				nativeResults.Add(call, Builder.BuildAlloca(codegen.Types.Lower(transport.Return.SemanticType), "mir_native_result"));
			}
		}

		// <summary>
		// Realizes the selected native transport without reclassifying its arguments or result.
		// Aggregate argument and result scratch is reserved in the prologue, and variadic promotions come from the MIR receipt.
		// </summary>
		LLVMValueRef EmitNative(MirNativeInvoke native)
		{
			var target = plan.NativeTargets[native.Selection.Signature.Callable];
			var transport = codegen.NativeAbiFunctionPlans[target.Name];

			return EmitNativeTransport(native, transport, codegen.Globals[target.Name], native.Arguments, native.VariadicConversions);
		}

		// <summary>
		// Emits the native call with aggregate scratch addressing, variadic promotions, and ABI attributes.
		// </summary>
		LLVMValueRef EmitNativeTransport(MirValueInstruction native, NativeAbiFunctionPlan transport, LLVMValueRef functionPointer,
			ImmutableArray<MirValueId> operands, ImmutableArray<AbiScalarConversion> promotions)
		{
			var arguments = new List<LLVMValueRef>();

			if (transport.HasSRet)
			{
				arguments.Add(nativeResults[native]);
			}

			for (var index = 0; index < operands.Length; index++)
			{
				var argument = Value(operands[index]);

				if (index < transport.Parameters.Count)
				{
					var parameter = transport.Parameters[index];
					if (parameter.Kind != NativeAbiValuePassKind.Scalar)
					{
						var slot = nativeArguments[(native, index)];
						Builder.BuildStore(argument, slot);
						argument = parameter.Kind == NativeAbiValuePassKind.DirectIntegerAggregate
							? _nativeAggregates.PackDirectAggregate(Builder, parameter, slot, "mir_native_arg") : slot;
					}
					else if (parameter.SemanticPlan.IsBooleanValue && parameter.AbiType.IntWidth > argument.TypeOf.IntWidth)
					{
						argument = Builder.BuildZExt(argument, parameter.AbiType, "mir_native_bool");
					}
				}
				else if (promotions[index - transport.Parameters.Count] == AbiScalarConversion.ZeroExtendToInt32)
				{
					argument = Builder.BuildZExt(argument, codegen.Int32Type, "mir_native_promotion");
				}

				arguments.Add(argument);
			}

			var call = Builder.BuildCall2(transport.CreateFunctionType(), functionPointer, arguments.ToArray(),
				transport.FunctionReturnType.Kind == LLVMTypeKind.LLVMVoidTypeKind ? "" : "mir_native_call");
			call.FunctionCallConv = CallingConventionResolver.Resolve(transport.SemanticPlan.CallingConvention, codegen.Module.Target);
			_nativeAggregates.ApplyCallSiteAggregateAttributes(call, transport);

			if (transport.Return.Kind != NativeAbiValuePassKind.Scalar)
			{
				var result = nativeResults[native];

				if (!transport.HasSRet)
				{
					_nativeAggregates.MaterializeDirectAggregate(Builder, transport.Return, call, "mir_native_ret", result);
				}

				return Builder.BuildLoad2(Lower(native.Type), result, "mir_native_value");
			}

			if (transport.Return.SemanticPlan.IsBooleanValue && call.TypeOf.IntWidth > 1)
			{
				return Builder.BuildTrunc(call, codegen.Int1Type, "mir_native_bool_result");
			}

			return call;
		}
	}

	/// <summary>
	/// Computes the allocation size of one compiler-generated MIR defer-registration node.
	/// </summary>
	/// <remarks>
	/// The registration node is synthesized from pointer, tag, snapshot, and transferred-state
	/// types rather than a Cvolo declaration, so no authoritative layout plan exists for it. This
	/// transitional query reads the module data layout and disposes the borrowed target data. It is
	/// owned by <c>MirScalarBodyEmitter.PushDefer</c> in the verified MIR emitter and retires at the
	/// 11.8 physical-contract cutover, when the node is sized from planned capture facts or receives
	/// an explicit synthetic node layout receipt.
	/// </remarks>
	private unsafe ulong AllocationSize(LLVMTypeRef type)
	{
		var targetData = LLVMTargetDataRef.FromStringRepresentation(codegen.Module.DataLayout);

		try
		{
			return targetData.ABISizeOfType(type);
		}
		finally
		{
			LLVMSharp.Interop.LLVM.DisposeTargetData(targetData);
		}
	}

	/// <summary>
	/// Returns the one-byte LLVM tag constant for the given logical variant ordinal.
	/// </summary>
	private LLVMValueRef TagConstant(int ordinal)
	{
		return LLVMValueRef.CreateConstInt(codegen.Int8Type, (ulong)ordinal);
	}

	/// <summary>
	/// Materializes the producer's exact IEEE payload without a decimal
	/// roundtrip or a binary32-to-binary64 conversion that could change it.
	/// </summary>
	private LLVMValueRef FloatingBits(TypeIdentity type, ulong bits)
	{
		var carrier = type.Equals(TypeSymbol.Float.Identity) ? codegen.Int32Type : codegen.Int64Type;

		return LLVMValueRef.CreateConstBitCast(LLVMValueRef.CreateConstInt(carrier, bits), Lower(type));
	}

	/// <summary>
	/// Defaults are canonical declaration-bound payloads checked by MIR,
	/// not expressions to be rebound in the caller's source environment.
	/// </summary>
	private LLVMValueRef EmitDefault(MirDefaultConstant constant, Func<TypeIdentity, LLVMValueRef> formDefault)
	{
		var payload = constant.Value;
		var type = Lower(constant.Type);

		switch (payload.Kind)
		{
			case BoundDefaultArgumentKind.Integer:
				var integer = BigInteger.Parse(payload.Value, CultureInfo.InvariantCulture);

				return LLVMValueRef.CreateConstInt(type, (ulong)(integer & ulong.MaxValue));

			case BoundDefaultArgumentKind.Boolean:
				return LLVMValueRef.CreateConstInt(type, payload.Value == "true" ? 1UL : 0UL);

			case BoundDefaultArgumentKind.Character:
				return LLVMValueRef.CreateConstInt(type, char.Parse(payload.Value));

			case BoundDefaultArgumentKind.Floating:
				if (payload.FloatingBits is { } bits)
				{
					return FloatingBits(constant.Type, ulong.Parse(bits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
				}

				// Legacy canonical defaults can retain only roundtrip text.
				var value = double.Parse(payload.Value, CultureInfo.InvariantCulture);

				return LLVMValueRef.CreateConstReal(type, value);

			case BoundDefaultArgumentKind.String:
				return NativeStringLayout.CreateStaticLiteral(codegen, payload.Value, "default", ref _stringLiteralOrdinal);

			case BoundDefaultArgumentKind.EnumValue:
				var message = "Verified enum default payload is malformed.";

				if (payload.EnumBits is not { } enumBits)
				{
					throw new InvalidOperationException(message);
				}

				if (!ulong.TryParse(enumBits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var enumValueBits))
				{
					throw new InvalidOperationException(message);
				}

				return LLVMValueRef.CreateConstInt(type, enumValueBits);

			case BoundDefaultArgumentKind.DefaultValue:
				return formDefault(constant.Type);

			default:
				throw new InvalidOperationException("Unsupported scalar MIR default payload.");
		}
	}

	/// <summary>
	/// Realizes the already selected numeric conversion. A floating to
	/// integer cast is reachable only through its verified guard edge.
	/// </summary>
	private LLVMValueRef ConvertNumeric(LLVMValueRef operand, TypeIdentity source, TypeIdentity target)
	{
		var type = Lower(target);

		if (source.Equals(target))
			return operand;

		if (ScalarPrimitiveFacts.IsFloating(source))
		{
			if (ScalarPrimitiveFacts.IsFloating(target))
			{
				return target.Equals(TypeSymbol.Double.Identity) ? Builder.BuildFPExt(operand, type) : Builder.BuildFPTrunc(operand, type);
			}

			return ScalarPrimitiveFacts.IsSignedInteger(target) ? Builder.BuildFPToSI(operand, type) : Builder.BuildFPToUI(operand, type);
		}

		return ScalarPrimitiveFacts.IsSignedInteger(source) ? Builder.BuildSIToFP(operand, type) : Builder.BuildUIToFP(operand, type);
	}

	/// <summary>
	/// Converts an integer operand to the target integer type using truncation or signedness-aware extension.
	/// </summary>
	private LLVMValueRef ConvertInteger(LLVMValueRef operand, TypeIdentity source, TypeIdentity target)
	{
		var type = Lower(target);
		if (operand.TypeOf.IntWidth == type.IntWidth)
			return operand;

		if (operand.TypeOf.IntWidth > type.IntWidth)
			return Builder.BuildTrunc(operand, type, "mir_trunc");

		return ScalarPrimitiveFacts.IsSignedInteger(source)
			? Builder.BuildSExt(operand, type, "mir_sext")
			: Builder.BuildZExt(operand, type, "mir_zext");
	}

	/// <summary>
	/// Emits the selected scalar unary operation over its already emitted operand.
	/// </summary>
	private LLVMValueRef EmitUnary(MirScalarUnary unary, LLVMValueRef operand)
	{
		return unary.Selection.Kind switch
		{
			ScalarUnaryKind.Plus => operand,
			ScalarUnaryKind.Negate => ScalarPrimitiveFacts.IsFloating(unary.Type) ? Builder.BuildFNeg(operand) : Builder.BuildNeg(operand),
			ScalarUnaryKind.BitwiseNot or ScalarUnaryKind.LogicalNot => Builder.BuildNot(operand),
			ScalarUnaryKind.IntegerCast => ConvertInteger(operand, unary.Selection.OperandType, unary.Type),
			ScalarUnaryKind.NumericCast => ConvertNumeric(operand, unary.Selection.OperandType, unary.Type),
			_ => throw new InvalidOperationException("Unsupported scalar MIR unary operation.")
		};
	}

	/// <summary>
	/// Emits the selected scalar binary operation over its already emitted operands.
	/// </summary>
	private LLVMValueRef EmitBinary(MirScalarBinary binary, LLVMValueRef left, LLVMValueRef right)
	{
		var unsigned = binary.UseUnsignedIntegerSemantics;

		return binary.Builtin switch
		{
			BuiltinBinaryOperatorKind.IntegerArithmetic => binary.Operator switch
			{
				"+" => Builder.BuildAdd(left, right),
				"-" => Builder.BuildSub(left, right),
				"*" => Builder.BuildMul(left, right),
				"/" => unsigned ? Builder.BuildUDiv(left, right) : Builder.BuildSDiv(left, right),
				"%" => unsigned ? Builder.BuildURem(left, right) : Builder.BuildSRem(left, right),
				_ => throw new InvalidOperationException("Unsupported scalar MIR arithmetic.")
			},
			BuiltinBinaryOperatorKind.FloatingArithmetic => binary.Operator switch
			{
				"+" => Builder.BuildFAdd(left, right),
				"-" => Builder.BuildFSub(left, right),
				"*" => Builder.BuildFMul(left, right),
				"/" => Builder.BuildFDiv(left, right),
				"%" => Builder.BuildFRem(left, right),
				_ => throw new InvalidOperationException("Unsupported scalar MIR floating arithmetic.")
			},
			BuiltinBinaryOperatorKind.FloatingComparison => Builder.BuildFCmp(FloatingComparison(binary.Operator), left, right),
			BuiltinBinaryOperatorKind.IntegerComparison =>
				Builder.BuildICmp(Comparison(binary.Operator, IsUnsignedIntegerComparison(binary.OperationType)), left, right),
			BuiltinBinaryOperatorKind.BooleanComparison => Builder.BuildICmp(Comparison(binary.Operator, false), left, right),
			BuiltinBinaryOperatorKind.IntegerBitwise => binary.Operator switch
			{
				"&" => Builder.BuildAnd(left, right),
				"|" => Builder.BuildOr(left, right),
				"^" => Builder.BuildXor(left, right),
				_ => throw new InvalidOperationException("Unsupported scalar MIR bitwise operation.")
			},
			BuiltinBinaryOperatorKind.ShiftLeft => Builder.BuildShl(left, right),
			BuiltinBinaryOperatorKind.ShiftRightArithmetic => Builder.BuildAShr(left, right),
			BuiltinBinaryOperatorKind.ShiftRightLogical => Builder.BuildLShr(left, right),
			_ => throw new InvalidOperationException("Unsupported scalar MIR binary operation.")
		};
	}

	/// <summary>
	/// Retains the existing ordered enum comparison contract and the
	/// verified flags operator selection, without re-resolving a type.
	/// </summary>
	private LLVMValueRef EmitEnumBinary(MirEnumBinary binary, LLVMValueRef left, LLVMValueRef right)
	{
		return binary.Builtin switch
		{
			BuiltinBinaryOperatorKind.EnumComparison => Builder.BuildICmp(Comparison(binary.Operator, false), left, right),
			BuiltinBinaryOperatorKind.FlagsBitwise => binary.Operator switch
			{
				"&" => Builder.BuildAnd(left, right),
				"|" => Builder.BuildOr(left, right),
				"^" => Builder.BuildXor(left, right),
				_ => throw new InvalidOperationException("Unsupported MIR flags operator.")
			},
			_ => throw new InvalidOperationException("Unsupported MIR enum binary operation.")
		};
	}

	/// <summary>
	/// The strict graph captures a normalized int index. An unsigned
	/// comparison rejects both negative values and values at or above
	/// the logical extent before an element address can be formed.
	/// </summary>
	private LLVMValueRef InBounds(LLVMValueRef index, int extent)
	{
		return Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, LLVMValueRef.CreateConstInt(index.TypeOf, (ulong)extent));
	}

	/// <summary>
	/// Integer comparisons order by the canonical common operation type, not
	/// by whether either source operand is unsigned.
	/// </summary>
	private static bool IsUnsignedIntegerComparison(TypeIdentity operationType)
	{
		return operationType.Primitive is PrimitiveKind.Byte or PrimitiveKind.UShort
			or PrimitiveKind.UInt or PrimitiveKind.ULong or PrimitiveKind.NUInt;
	}

	/// <summary>
	/// Maps a comparison operator and signedness to its LLVM integer predicate.
	/// </summary>
	private static LLVMIntPredicate Comparison(string operation, bool unsigned)
	{
		return operation switch
		{
			"==" => LLVMIntPredicate.LLVMIntEQ,
			"!=" => LLVMIntPredicate.LLVMIntNE,
			"<" => unsigned ? LLVMIntPredicate.LLVMIntULT : LLVMIntPredicate.LLVMIntSLT,
			">" => unsigned ? LLVMIntPredicate.LLVMIntUGT : LLVMIntPredicate.LLVMIntSGT,
			"<=" => unsigned ? LLVMIntPredicate.LLVMIntULE : LLVMIntPredicate.LLVMIntSLE,
			">=" => unsigned ? LLVMIntPredicate.LLVMIntUGE : LLVMIntPredicate.LLVMIntSGE,
			_ => throw new InvalidOperationException("Unsupported scalar MIR comparison.")
		};
	}

	/// <summary>
	/// The source comparison contract is ordered, including inequality.
	/// In particular an unordered comparison must not become true for NaN.
	/// </summary>
	private static LLVMRealPredicate FloatingComparison(string operation)
	{
		return operation switch
		{
			"==" => LLVMRealPredicate.LLVMRealOEQ,
			"!=" => LLVMRealPredicate.LLVMRealONE,
			"<" => LLVMRealPredicate.LLVMRealOLT,
			">" => LLVMRealPredicate.LLVMRealOGT,
			"<=" => LLVMRealPredicate.LLVMRealOLE,
			">=" => LLVMRealPredicate.LLVMRealOGE,
			_ => throw new InvalidOperationException("Unsupported scalar MIR floating comparison.")
		};
	}

	/// <summary>
	/// Uses the canonical source-format range, not a second conversion
	/// policy. Ordered comparisons reject NaN, infinity and values whose
	/// truncated result cannot fit the selected target.
	/// </summary>
	private LLVMValueRef EmitFloatingGuard(MirBody graph, MirFloatCastBranch guard, LLVMValueRef operand)
	{
		var source = (MirValueInstruction)graph.Blocks[guard.Operand.Block.Ordinal].Instructions[guard.Operand.Ordinal];
		var width = ScalarPrimitiveFacts.IntegerWidth(guard.Target, graph.NativeIntegerBits);
		var range = NumericConversionSemantics.GetFloatingIntegerRange(plan.Types[source.Type], width, ScalarPrimitiveFacts.IsSignedInteger(guard.Target));
		var lower = LLVMValueRef.CreateConstReal(operand.TypeOf, range.Lower);
		var upper = LLVMValueRef.CreateConstReal(operand.TypeOf, range.UpperExclusive);
		var above = Builder.BuildFCmp(range.LowerInclusive ? LLVMRealPredicate.LLVMRealOGE : LLVMRealPredicate.LLVMRealOGT, operand, lower);
		var below = Builder.BuildFCmp(LLVMRealPredicate.LLVMRealOLT, operand, upper);

		return Builder.BuildAnd(above, below, "mir_fpint_valid");
	}

	/// <summary>
	/// Emits only the selected domain predicate. The graph already
	/// contains the valid and trapping successors. Unsigned comparison
	/// with the original width rejects negative counts as well.
	/// </summary>
	private LLVMValueRef EmitIntegerGuard(MirIntegerBranch guard, LLVMValueRef left, LLVMValueRef right)
	{
		var checks = guard.Checks;
		if (checks.ShiftCountDomain)
		{
			// Out-of-domain shift counts are the trapping predicate; the
			// valid path is its negation, preserving both negative counts
			// and counts at or above the source bit width.
			var exceedsWidth = Builder.BuildICmp(LLVMIntPredicate.LLVMIntUGE, right,
				LLVMValueRef.CreateConstInt(right.TypeOf, (ulong)checks.ValueBitWidth), "mir_shift_out_of_range");

			return Builder.BuildNot(exceedsWidth, "mir_shift_valid");
		}

		if (!checks.DivisorNonZero)
			throw new InvalidOperationException("Unknown scalar MIR integer guard.");

		var valid = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, right, LLVMValueRef.CreateConstInt(right.TypeOf, 0));
		if (!checks.SignedMinMinusOne)
			return valid;

		var minimum = LLVMValueRef.CreateConstInt(left.TypeOf, 1UL << (checks.ValueBitWidth - 1));
		var minusOne = LLVMValueRef.CreateConstInt(right.TypeOf, ulong.MaxValue);
		var overflow = Builder.BuildAnd(Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, left, minimum),
			Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, right, minusOne));

		return Builder.BuildAnd(valid, Builder.BuildNot(overflow));
	}
}
