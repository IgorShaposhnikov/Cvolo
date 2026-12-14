using Cvolo.Analysis;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using LLVMSharp.Interop;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Emits destruction and ownership cleanup for values whose lifetime ends during LLVM code
/// generation.
/// </summary>
/// <remarks>
/// This emitter owns cleanup IR only. It does not decide lexical lifetime, move validity, or
/// ownership-transfer semantics; those decisions remain represented by <see cref="FunctionCodegenContext"/>
/// and the already-bound semantic model. The implementation intentionally preserves the cleanup
/// behavior that previously lived in <see cref="CodeGenerator"/>.
/// </remarks>
/// <remarks>
/// Creates a cleanup emitter backed by the module-lifetime code generation context.
/// </remarks>
internal sealed class CleanupEmitter(CodegenContext codegen, MemoryEmitter memory)
{
	private LLVMBuilderRef Builder => codegen.Builder;
	private BindingContext BindingContext => codegen.BindingContext ?? throw new InvalidOperationException("Cleanup emission requires an active binding context.");

	/// <summary>Returns whether the type carries a recursive destruction obligation.</summary>
	public bool TypeRequiresDestruction(TypeSymbol type) => TypeNeedsDestruction(type);

	private static string SanitizeFlagName(string path)
	{
		Span<char> buffer = stackalloc char[path.Length];
		for (var i = 0; i < path.Length; i++)
		{
			var c = path[i];
			buffer[i] = char.IsLetterOrDigit(c) ? c : '_';
		}
		return new string(buffer);
	}

	/// <summary>
	/// Returns the runtime liveness flag for a move path, creating a function-entry alloca
	/// initialized to false on first use.
	/// </summary>
	public LLVMValueRef GetOrCreateLiveFlag(FunctionCodegenContext function, string path)
	{
		if (function.LiveFlags.TryGetValue(path, out var existing))
		{
			return existing;
		}

		// Flags must be allocated in the function entry block: first use may occur inside a
		// conditional or loop body, where a local alloca would be re-executed and reset ownership.
		var flag = memory.BuildEntryAlloca(LLVMTypeRef.Int1, $"live_{SanitizeFlagName(path)}");
		memory.BuildEntryStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 0), flag);
		function.LiveFlags[path] = flag;
		return flag;
	}

	/// <summary>Sets the runtime liveness flag for a move path to the given value.</summary>
	public void SetLiveFlag(FunctionCodegenContext function, string path, bool live)
	{
		var flag = GetOrCreateLiveFlag(function, path);
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, live ? 1UL : 0UL), flag);
	}

	/// <summary>
	/// Physical flags for one activation. They alias only when the
	/// checked emission contract excludes acquired-but-unpublished exits.
	/// </summary>
	internal readonly record struct HeapActivation(LLVMValueRef Backing, LLVMValueRef Value)
	{
		internal bool IsAtomic => Backing.Handle == Value.Handle;
	}

	/// <summary>
	/// Creates one entry-initialized flag for atomic owners or an
	/// independent acquisition flag for a split formation contract.
	/// Repeated source emission must use the same physical representation.
	/// </summary>
	internal HeapActivation GetOrCreateHeapActivation(FunctionCodegenContext function, string name, bool independentPublication)
	{
		var value = GetOrCreateLiveFlag(function, name);
		if (function.IndependentBackingFlags.TryGetValue(name, out var existing))
		{
			if (!independentPublication)
				throw new InvalidOperationException("Heap activation representation changed.");

			return new HeapActivation(existing, value);
		}

		if (!independentPublication)
			return new HeapActivation(value, value);

		var backing = memory.BuildEntryAlloca(LLVMTypeRef.Int1, $"backing_{SanitizeFlagName(name)}");
		memory.BuildEntryStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 0), backing);
		function.IndependentBackingFlags.Add(name, backing);
		return new HeapActivation(backing, value);
	}

	/// <summary>
	/// Records acquired storage before formation. An atomic activation
	/// becomes observable only at publication; it needs no extra store.
	/// </summary>
	internal void RecordHeapReservation(HeapActivation activation)
	{
		if (!activation.IsAtomic)
			Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 1), activation.Backing);
	}

	/// <summary>
	/// Publishes the fully formed value after its initializing stores.
	/// </summary>
	internal void PublishHeapValue(HeapActivation activation)
	{
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 1), activation.Value);
	}

	/// <summary>
	/// Discharges both responsibilities on a verified transfer, without
	/// destroying the value or releasing the transferred allocation.
	/// </summary>
	internal void TransferHeapBacking(FunctionCodegenContext function, string name)
	{
		SetLiveFlag(function, name, false);
		if (function.IndependentBackingFlags.TryGetValue(name, out var backing))
			Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 0), backing);
	}

	/// <summary>
	/// Runs <paramref name="body"/> only when the runtime liveness flag for <paramref name="path"/>
	/// is true. When no flag exists the body runs unconditionally, preserving prior behavior for
	/// projections that never participate in conditional ownership flow.
	/// </summary>
	public void EmitGuardedByLiveFlag(FunctionCodegenContext? function, string path, Action body)
	{
		if (function is null || !function.LiveFlags.TryGetValue(path, out var flag))
		{
			body();
			return;
		}

		EmitGuardedByFlag(flag, $"live_{SanitizeFlagName(path)}", body);
	}

	/// <summary>
	/// Emits the actual state guard without assigning semantic ownership
	/// to the storage that contains the flag.
	/// </summary>
	private void EmitGuardedByFlag(LLVMValueRef flag, string label, Action body)
	{
		var currentFunc = Builder.InsertBlock.Parent;
		var doBlock = currentFunc.AppendBasicBlock($"{label}_do");
		var afterBlock = currentFunc.AppendBasicBlock($"{label}_after");
		var isLive = Builder.BuildLoad2(LLVMTypeRef.Int1, flag, "live_flag");
		Builder.BuildCondBr(isLive, doBlock, afterBlock);
		Builder.PositionAtEnd(doBlock);
		body();
		Builder.BuildBr(afterBlock);
		Builder.PositionAtEnd(afterBlock);
	}

	/// <summary>
	/// Returns (creating on first use) the per-element liveness flag array for an owned fixed
	/// array root. Element i is true only while element i holds a live owned value, so the array
	/// destructor loop and element replacement touch only live elements. Missing entries therefore
	/// must never be destroyed.
	/// </summary>
	public LLVMValueRef GetOrCreateElementFlags(FunctionCodegenContext function, string root, int size)
	{
		if (function.ElementLiveFlagArrays.TryGetValue(root, out var existing))
			return existing;

		var flagsType = LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)size);
		var flags = memory.BuildEntryAlloca(flagsType, $"live_{SanitizeFlagName(root)}_elems");
		// Zero the whole array in the entry block. Element GEPs built at the lazy use site would
		// not dominate an entry store, and per-iteration stores would erase accumulated flags.
		memory.BuildEntryStore(LLVMValueRef.CreateConstNull(flagsType), flags);
		function.ElementLiveFlagArrays[root] = flags;
		return flags;
	}

	/// <summary>Sets the liveness flag for one fixed-index array element (creating flags if needed).</summary>
	public void SetElementFlag(FunctionCodegenContext function, string root, int size, int index, bool live)
	{
		var flags = GetOrCreateElementFlags(function, root, size);
		var slot = Builder.BuildGEP2(LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)size), flags, new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)index)
		}, $"live_elem_set_{index}");
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, live ? 1UL : 0UL), slot);
	}

	/// <summary>Clears every liveness flag for a whole-array move at the current insertion point.</summary>
	public void ClearAllElementFlags(FunctionCodegenContext function, string root, int size)
	{
		var flagsType = LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)size);
		var flags = GetOrCreateElementFlags(function, root, size);
		Builder.BuildStore(LLVMValueRef.CreateConstNull(flagsType), flags);
	}

	/// <summary>
	/// Stages a direct owning array without reading unavailable payload.
	/// The private payload is initialized independently of the source; only
	/// live slots are loaded. The original cleanup obligation is cleared
	/// before any destination destructor can execute.
	/// </summary>
	public (LLVMValueRef Payload, LLVMValueRef State) StageArrayOwner(FunctionCodegenContext function, string root, ArrayTypeSymbol type)
	{
		var layout = codegen.Types.Lower(type);
		var flagsType = LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)type.Size);
		var sourceFlags = GetOrCreateElementFlags(function, root, type.Size);
		var state = Builder.BuildLoad2(flagsType, sourceFlags, "array_move_state");
		var staged = memory.BuildEntryAlloca(layout, "array_move_payload");
		Builder.BuildStore(LLVMValueRef.CreateConstNull(layout), staged);
		var indexStorage = memory.BuildEntryAlloca(LLVMTypeRef.Int32, "array_move_index");
		var zero = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0);
		var one = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1);
		Builder.BuildStore(zero, indexStorage);

		var current = Builder.InsertBlock.Parent;
		var test = current.AppendBasicBlock("array_move_test");
		var body = current.AppendBasicBlock("array_move_body");
		var done = current.AppendBasicBlock("array_move_done");
		Builder.BuildBr(test);
		Builder.PositionAtEnd(test);
		var index = Builder.BuildLoad2(LLVMTypeRef.Int32, indexStorage, "array_move_i");
		var inRange = Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, index, LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)type.Size), "array_move_in_range");
		Builder.BuildCondBr(inRange, body, done);

		Builder.PositionAtEnd(body);
		var live = LoadElementFlag(function, root, type.Size, index);
		EmitGuardedByCondition(live, () =>
		{
			var source = Builder.BuildGEP2(layout, function.Locals[root], new[] { zero, index }, "array_move_source");
			var destination = Builder.BuildGEP2(layout, staged, new[] { zero, index }, "array_move_destination");
			var value = Builder.BuildLoad2(codegen.Types.Lower(type.ElementType), source, "array_move_element");
			Builder.BuildStore(value, destination);
		});

		Builder.BuildStore(Builder.BuildAdd(index, one, "array_move_next"), indexStorage);
		Builder.BuildBr(test);
		Builder.PositionAtEnd(done);
		ClearAllElementFlags(function, root, type.Size);
		SetLiveFlag(function, root, false);
		return (Builder.BuildLoad2(layout, staged, "array_move_value"), state);
	}

	/// <summary>
	/// Consumes a bound direct owner or forwards an already staged callable
	/// result, including an actual conditional result. No caller chooses a
	/// different physical signature or manufactures a join payload.
	/// </summary>
	public LLVMValueRef StageArrayTransport(FunctionCodegenContext function, ArrayTypeSymbol type, ExpressionSyntax expression, Func<ExpressionSyntax, LLVMValueRef> emit)
	{
		var plan = BindingContext.AbiPlans.GetOwnershipArrayState(type)
			?? throw new InvalidOperationException("Missing owning array ABI plan.");
		if (BindingContext.GetResolvedWholeOwnerMove(expression) is { Depth: 0 } owner)
		{
			var (payload, state) = StageArrayOwner(function, owner.Root, type);
			return InternalAbiLowering.PackArrayOwner(Builder, plan, payload, state);
		}

		if (expression is TernaryExpressionSyntax conditional && BindingContext.GetResolvedConditionalArrayResult(conditional)?.Equals(type) == true)
		{
			var condition = emit(conditional.Condition);
			var current = Builder.InsertBlock.Parent;
			var then = current.AppendBasicBlock("array_owner_then");
			var otherwise = current.AppendBasicBlock("array_owner_else");
			var join = current.AppendBasicBlock("array_owner_join");
			Builder.BuildCondBr(condition, then, otherwise);

			Builder.PositionAtEnd(then);
			var first = StageArrayTransport(function, type, conditional.ThenExpression, emit);
			InternalAbiLowering.VerifyArrayOwnerTransport(codegen.Types.Lower(type), plan, first);
			var slot = memory.BuildEntryAlloca(first.TypeOf, "array_owner_result");
			Builder.BuildStore(first, slot);
			Builder.BuildBr(join);

			Builder.PositionAtEnd(otherwise);
			var second = StageArrayTransport(function, type, conditional.ElseExpression, emit);
			InternalAbiLowering.VerifyArrayOwnerTransport(codegen.Types.Lower(type), plan, second);
			Builder.BuildStore(second, slot);
			Builder.BuildBr(join);

			Builder.PositionAtEnd(join);
			return Builder.BuildLoad2(first.TypeOf, slot, "array_owner_selected");
		}

		if (expression is CallExpressionSyntax call && BindingContext.ResolvedCalls.TryGetValue(call, out var target)
			&& !target.IsExtern && !target.IsExported && !target.IsNativeAbi && target.ReturnType.Equals(type))
		{
			var result = emit(expression);
			InternalAbiLowering.VerifyArrayOwnerTransport(codegen.Types.Lower(type), plan, result);
			return result;
		}

		throw new InvalidOperationException("Owning array transfer has no selected direct owner or callable result.");
	}

	/// <summary>
	/// Installs a staged payload and the exact associated slot state.
	/// No unavailable source slot is published as live.
	/// </summary>
	public void InstallArrayOwner(FunctionCodegenContext function, string root, ArrayTypeSymbol type, LLVMValueRef payload, LLVMValueRef state)
	{
		Builder.BuildStore(payload, function.Locals[root]);
		Builder.BuildStore(state, GetOrCreateElementFlags(function, root, type.Size));
		SetLiveFlag(function, root, true);
	}

	/// <summary>Returns the address of one element liveness flag using an already-evaluated index.</summary>
	public LLVMValueRef GetElementFlagPointer(
		FunctionCodegenContext function, string root, int size, LLVMValueRef index, string name = "live_elem_ptr")
	{
		var flags = GetOrCreateElementFlags(function, root, size);
		return Builder.BuildGEP2(LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)size), flags, new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			IndexNormalizer.ToI32AfterBoundsCheck(Builder, index)
		}, name);
	}

	/// <summary>Loads one element liveness flag using an already-evaluated index.</summary>
	public LLVMValueRef LoadElementFlag(
		FunctionCodegenContext function, string root, int size, LLVMValueRef index)
	{
		var slot = GetElementFlagPointer(function, root, size, index, "elem_live_flag");
		return Builder.BuildLoad2(LLVMTypeRef.Int1, slot, "elem_live");
	}

	/// <summary>Sets one element liveness flag using an already-evaluated index.</summary>
	public void SetElementFlagByValue(
		FunctionCodegenContext function, string root, int size, LLVMValueRef index, bool live)
	{
		var slot = GetElementFlagPointer(function, root, size, index, "live_elem_set");
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, live ? 1UL : 0UL), slot);
	}

	/// <summary>
	/// Guards <paramref name="body"/> on a runtime i1 condition, splitting the current block into
	/// a body block and a continuation block. Used for per-element array liveness where the
	/// condition is an indexed load rather than a named flag.
	/// </summary>
	public void EmitGuardedByCondition(LLVMValueRef condition, Action body)
	{
		var currentFunc = Builder.InsertBlock.Parent;
		var doBlock = currentFunc.AppendBasicBlock("elem_live_do");
		var afterBlock = currentFunc.AppendBasicBlock("elem_live_after");
		Builder.BuildCondBr(condition, doBlock, afterBlock);
		Builder.PositionAtEnd(doBlock);
		body();
		Builder.BuildBr(afterBlock);
		Builder.PositionAtEnd(afterBlock);
	}

	/// <summary>
	/// Emits physical cleanup for the explicitly selected variables in a
	/// function frame. Selection belongs to the caller; this method only
	/// guards the actual destruction and backing release by runtime state.
	/// </summary>
	public void EmitScopeCleanup(FunctionCodegenContext function, IEnumerable<string> variableNames)
	{
		// Destruction follows lexical ownership order: the most recently
		// registered local is destroyed first, including on early exits.
		foreach (var name in variableNames.Reverse())
		{
			// A runtime flag belongs to the executed path. Emitting cleanup
			// for one return must not suppress it on a sibling return.
			var hasFlag = function.LiveFlags.ContainsKey(name);
			if (!hasFlag && function.DisposedVars.Contains(name))
			{
				continue;
			}

			// When a runtime liveness flag exists it is the sole authority for this projection:
			// a compile-time "moved" mark would incorrectly suppress cleanup on paths where the
			// move did not execute. Without a flag the previous name-based skip is preserved.
			if (!hasFlag && function.MovedVars.Contains(name))
			{
				continue;
			}

			if (!hasFlag)
				function.DisposedVars.Add(name);

			var ptrAlloc = function.Locals[name];
			var type = function.VariableTypes[name];

			var isHeap = function.HeapAllocatedVars.Contains(name);
			if (isHeap && hasFlag)
			{
				var value = function.LiveFlags[name];
				var backing = function.IndependentBackingFlags.GetValueOrDefault(name, value);
				EmitGuardedHeapCleanup(backing, value,
					() => EmitScopeValueDestruction(function, name, ptrAlloc, type, true),
					() => EmitHeapBackingRelease(ptrAlloc, type));
				continue;
			}

			EmitGuardedByLiveFlag(hasFlag ? function : null, name, () =>
			{
				EmitScopeValueDestruction(function, name, ptrAlloc, type, isHeap);
				if (isHeap)
					EmitHeapBackingRelease(ptrAlloc, type);

				if (hasFlag)
				{
					SetLiveFlag(function, name, false);
					if (type is ArrayTypeSymbol array)
						ClearAllElementFlags(function, name, array.Size);
				}
			});
		}
	}

	/// <summary>
	/// Materializes an already selected backing release. The backing
	/// guard encloses all access to allocation storage. A separate value
	/// flag guards publication-dependent destruction, or null suppresses
	/// value destruction for a reserved-only receipt. Identical flags
	/// share one branch for the existing atomic source declaration.
	/// </summary>
	internal void EmitGuardedHeapCleanup(LLVMValueRef backingFlag, LLVMValueRef? valueFlag, Action destroyValue, Action releaseBacking)
	{
		var unavailable = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, 0);
		EmitGuardedByFlag(backingFlag, "heap_backing_live", () =>
		{
			if (valueFlag is { } published)
			{
				if (published.Handle == backingFlag.Handle)
				{
					destroyValue();
				}
				else
				{
					EmitGuardedByFlag(published, "heap_value_live", () =>
					{
						destroyValue();
						Builder.BuildStore(unavailable, published);
					});
				}
			}

			releaseBacking();
			Builder.BuildStore(unavailable, backingFlag);
		});
	}

	/// <summary>
	/// Destroys the selected live value without releasing its allocation.
	/// Backing lifetime is a separate responsibility of the selected exit.
	/// </summary>
	private void EmitScopeValueDestruction(FunctionCodegenContext function, string name, LLVMValueRef ptrAlloc, TypeSymbol type, bool isHeap)
	{
		// Call the type's destructor only for owned structs. A struct without its own
		// destructor still drops resource-owning fields transitively.
		if (type is StructTypeSymbol structType)
		{
			LLVMValueRef thisPtr;
			if (isHeap)
			{
				thisPtr = Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), ptrAlloc, "this_ptr");
			}
			else
			{
				thisPtr = ptrAlloc;
			}

			if (BindingContext.Destructors.TryGetValue(structType.Identity, out var disposeSymbol))
			{
				var callee = codegen.Globals[disposeSymbol.Name];
				var funcType = codegen.FunctionTypes[disposeSymbol.Name];

				Builder.BuildCall2(funcType, callee, new LLVMValueRef[] { thisPtr }, "");
			}
			else
			{
				EmitNestedFieldDestruction(thisPtr, structType, name, name, function);
			}
		}

		// Resource-owning unions require tag-checked destruction of the active payload.
		if (type is UnionTypeSymbol unionType)
		{
			EmitUnionTagCheckedCleanup(name, ptrAlloc, unionType);
		}

		// Static arrays destroy resource-owning elements in reverse index order.
		if (type is ArrayTypeSymbol arrayType)
		{
			EmitArrayDestructorLoop(ptrAlloc, arrayType, name, function);
		}

	}

	/// <summary>
	/// Releases the actual original backing, without inspecting or
	/// destroying its payload. The caller must guard acquisition.
	/// </summary>
	private void EmitHeapBackingRelease(LLVMValueRef ptrAlloc, TypeSymbol type)
	{
		LLVMValueRef actualHeapPtr;
		if (type is SliceTypeSymbol sliceType)
		{
			var sliceLayout = codegen.Types.Lower(sliceType);
			var ptrField = Builder.BuildGEP2(sliceLayout, ptrAlloc, new LLVMValueRef[] {
					LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
					LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0)
				}, "slice_ptr_field");
			actualHeapPtr = Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), ptrField, "heap_ptr");
		}
		else
		{
			actualHeapPtr = Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), ptrAlloc, "heap_ptr");
		}

		var freeFunc = codegen.Globals["free"];
		var freeType = codegen.FunctionTypes["free"];
		Builder.BuildCall2(freeType, freeFunc, new LLVMValueRef[] { actualHeapPtr }, "");
	}

	/// <summary>
	/// Emits deferred destruction of the hidden foreach enumerator after the loop completes.
	/// </summary>
	public void EmitForEachEnumeratorCleanup(LLVMValueRef enumeratorAlloca, TypeSymbol enumeratorType)
	{
		if (enumeratorType is not StructTypeSymbol structType)
		{
			return;
		}

		if (BindingContext.Destructors.TryGetValue(structType.Identity, out var disposeSymbol))
		{
			var callee = codegen.Globals[disposeSymbol.Name];
			var funcType = codegen.FunctionTypes[disposeSymbol.Name];
			Builder.BuildCall2(funcType, callee, new LLVMValueRef[] { enumeratorAlloca }, "");
		}
		else
		{
			EmitNestedFieldDestruction(enumeratorAlloca, structType, "__fe_enumerator", "__fe_enumerator", null);
		}
	}


	/// <summary>
	/// Returns whether a type can transitively expose heap-owned storage through a reference-bearing
	/// field, variant payload, array element, or slice element.
	/// </summary>
	/// <remarks>
	/// The result is used by existing ownership-transfer decisions. It intentionally preserves the
	/// previous recursive classification without introducing new escape-analysis semantics.
	/// </remarks>
	public bool TypeEscapesHeap(TypeSymbol type)
	{
		return type switch
		{
			PointerTypeSymbol or RawPointerTypeSymbol => true,
			StructTypeSymbol structType => structType.Fields.Any(field => TypeEscapesHeap(field.Type)),
			UnionTypeSymbol { IsUnsafe: true } => false,
			UnionTypeSymbol unionType => unionType.Fields.Any(field => TypeEscapesHeap(field.Type)),
			ArrayTypeSymbol arrayType => TypeEscapesHeap(arrayType.ElementType),
			SliceTypeSymbol sliceType => TypeEscapesHeap(sliceType.ElementType),
			_ => false,
		};
	}

	/// <summary>
	/// Returns whether a union can hold a payload that carries a destruction obligation.
	/// </summary>
	public bool UnionNeedsTagCheckedCleanup(UnionTypeSymbol unionType) => UnionNeedsTagCheckedCleanup(unionType, []);

	private bool UnionNeedsTagCheckedCleanup(UnionTypeSymbol unionType, HashSet<TypeIdentity> active)
	{
		if (unionType.IsUnsafe)
			return false;
		if (!active.Add(unionType.Identity))
			return false;

		var owned = unionType.Fields.Any(f => !f.IsVoidVariant && TypeNeedsDestruction(f.Type, active));
		active.Remove(unionType.Identity);
		return owned;
	}

	/// <summary>
	/// Emits tag-checked destruction for a resource-owning union. The active tag is reset to the
	/// None variant before the payload destructor runs so destructor failure cannot drop the same
	/// payload twice.
	/// </summary>
	public void EmitUnionTagCheckedCleanup(string name, LLVMValueRef ptrAlloc, UnionTypeSymbol unionType)
	{
		if (unionType.IsUnsafe)
			return;

		var dropped = unionType.Fields
			.Where(f => !f.IsVoidVariant)
			.Select(f => (Field: f, Index: codegen.AggregateLayout.GetFieldIndex(unionType, f!.Name)))
			.Where(t => TypeNeedsDestruction(t.Field.Type))
			.ToList();

		if (dropped.Count == 0)
		{
			return;
		}

		var unionLayout = codegen.Types.Lower(unionType);
		var currentFunc = Builder.InsertBlock.Parent;

		var tagPtr = codegen.GetUnionTagPointer(unionLayout, ptrAlloc, "union_tag_ptr");
		var tagVal = Builder.BuildLoad2(LLVMTypeRef.Int8, tagPtr, "union_tag_val");

		var noneIndex = unionType.NoneVariant is not null ? codegen.AggregateLayout.GetFieldIndex(unionType, unionType.NoneVariant.Name) : 0;
		var noneTag = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, (ulong)noneIndex);
		var after = currentFunc.AppendBasicBlock($"{name}_cleanup_after");

		for (var i = 0; i < dropped.Count; i++)
		{
			var (field, fieldIndex) = dropped[i];
			var isLast = i == dropped.Count - 1;

			var failBlock = isLast ? after : currentFunc.AppendBasicBlock($"{name}_cleanup_chk_{i + 1}");
			var dropBlock = currentFunc.AppendBasicBlock($"{name}_cleanup_drop_{i}");

			var isMatch = Builder.BuildICmp(
				LLVMIntPredicate.LLVMIntEQ,
				tagVal,
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, (ulong)fieldIndex),
				"tag_match");
			Builder.BuildCondBr(isMatch, dropBlock, failBlock);

			Builder.PositionAtEnd(dropBlock);
			Builder.BuildStore(noneTag, tagPtr);
			var payloadPtr = codegen.GetUnionPayloadPointer(unionLayout, ptrAlloc, $"{name}_payload");
			var castPtr = Builder.BuildBitCast(
				payloadPtr,
				LLVMTypeRef.CreatePointer(codegen.Types.Lower(field.Type), 0),
				$"{name}_payload_ptr");
			EmitElementDestructor(castPtr, field.Type, $"{name}_u");
			Builder.BuildBr(after);

			Builder.PositionAtEnd(failBlock);
		}

		Builder.PositionAtEnd(after);
	}

	/// <summary>
	/// Emits the reverse-index destructor loop for a static array whose element type requires
	/// destruction.
	/// </summary>
	private void EmitArrayDestructorLoop(LLVMValueRef ptrAlloc, ArrayTypeSymbol arrayType, string name, FunctionCodegenContext? function = null, LLVMValueRef? temporaryFlags = null)
	{
		if (arrayType.Size == 0 || !TypeNeedsDestruction(arrayType.ElementType))
			return;

		var currentFunc = Builder.InsertBlock.Parent;
		var arrayLayout = codegen.Types.Lower(arrayType);

		var indexAlloca = Builder.BuildAlloca(LLVMTypeRef.Int32, $"{name}_arr_i");
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)Math.Max(0, arrayType.Size - 1)), indexAlloca);

		var condBlock = currentFunc.AppendBasicBlock($"{name}_arr_cond");
		var bodyBlock = currentFunc.AppendBasicBlock($"{name}_arr_body");
		var endBlock = currentFunc.AppendBasicBlock($"{name}_arr_end");

		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(condBlock);
		var iVal = Builder.BuildLoad2(LLVMTypeRef.Int32, indexAlloca, $"{name}_arr_i_val");
		var zero = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0);
		var cond = Builder.BuildICmp(LLVMIntPredicate.LLVMIntSGE, iVal, zero, $"{name}_arr_cond");
		Builder.BuildCondBr(cond, bodyBlock, endBlock);

		Builder.PositionAtEnd(bodyBlock);
		var elementPtr = Builder.BuildGEP2(arrayLayout, ptrAlloc, new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			iVal
		}, $"{name}_arr_elem");

		// Per-element liveness: a fixed-array element that was never initialized (or whose
		// ownership already moved out) must not be destroyed. When element flags exist the
		// destruction is conditioned on the runtime flag value.
		var flagsArray = temporaryFlags;
		if (flagsArray is null && function is not null && function.ElementLiveFlagArrays.TryGetValue(name, out var localFlags))
			flagsArray = localFlags;

		if (flagsArray is { } flagsStorage)
		{
			var flagsType = LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)arrayType.Size);
			var flagPtr = Builder.BuildGEP2(flagsType, flagsStorage, new LLVMValueRef[]
			{
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
				iVal
			}, $"{name}_arr_flag");
			var elementLive = Builder.BuildLoad2(LLVMTypeRef.Int1, flagPtr, $"{name}_arr_live");
			EmitGuardedByCondition(elementLive, () => EmitElementDestructor(elementPtr, arrayType.ElementType, name));
		}
		else
		{
			EmitElementDestructor(elementPtr, arrayType.ElementType, name);
		}

		var next = Builder.BuildSub(iVal, LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1), $"{name}_arr_dec");
		Builder.BuildStore(next, indexAlloca);
		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(endBlock);
	}

	/// <summary>
	/// Discharges a direct callable result or checked fresh resource
	/// temporary at the end of its expression. Array ABI state is carried
	/// separately from the payload and never
	/// replaced with an all-live assumption.
	/// </summary>
	public void EmitDiscardedCallOwner(LLVMValueRef value, TypeSymbol type)
	{
		var layout = codegen.Types.Lower(type);
		if (type is ArrayTypeSymbol array && BindingContext.AbiPlans.GetOwnershipArrayState(array) is { } plan)
		{
			var (payload, state) = InternalAbiLowering.UnpackArrayOwner(Builder, layout, plan, value);
			var storage = Builder.BuildAlloca(layout, "discard_array");
			var flags = Builder.BuildAlloca(LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)array.Size), "discard_array_flags");
			Builder.BuildStore(payload, storage);
			Builder.BuildStore(state, flags);
			EmitArrayDestructorLoop(storage, array, "discard_array", temporaryFlags: flags);
			return;
		}

		if (value.TypeOf.Kind != LLVMTypeKind.LLVMPointerTypeKind)
		{
			var storage = Builder.BuildAlloca(layout, "discard_owner");
			Builder.BuildStore(value, storage);
			value = storage;
		}

		EmitElementDestructor(value, type, "discard_owner");
	}

	/// <summary>
	/// Destroys one owned value in place at <paramref name="valuePtr"/>, recursively handling
	/// structs, resource-owning unions, and static arrays. Exposed so replacement lowering can
	/// drop a live destination value before installing a replacement.
	/// </summary>
	public void EmitDestructionAt(LLVMValueRef valuePtr, TypeSymbol type, string name)
		=> EmitElementDestructor(valuePtr, type, name);

	/// <summary>
	/// Destroys a tracked destination using the existing projection and element metadata.
	/// Reinitialization of the destination restores its previously consumed descendants.
	/// </summary>
	public void EmitTrackedReplacementCleanup(FunctionCodegenContext function, LLVMValueRef valuePtr, TypeSymbol type, string path)
	{
		EmitElementDestructor(valuePtr, type, path, path, function);
	}

	/// <summary>
	/// Establishes field liveness when a complete struct value is installed.
	/// The flag is initialized on the executed path, before any later move
	/// or branch. A custom destructor remains the authority for its fields.
	/// </summary>
	public void InitializeFieldOwnership(FunctionCodegenContext function, string path, TypeSymbol type, bool live = true)
	{
		foreach (var child in GetFieldOwnershipPaths(path, type))
		{
			SetLiveFlag(function, child, live);
		}
	}

	/// <summary>
	/// Returns the same field-state domain used for initialization, staging
	/// and restoration. A destructor-owning struct is an opaque leaf.
	/// </summary>
	private IEnumerable<string> GetFieldOwnershipPaths(string path, TypeSymbol type)
	{
		if (type is not StructTypeSymbol structure || BindingContext.Destructors.ContainsKey(structure.Identity))
			yield break;

		var selected = OwnershipStructStatePlan.GetFieldStatePaths(type, BindingContext, path);
		if (!selected.IsEmpty)
		{
			foreach (var child in selected)
			{
				yield return child;
			}

			yield break;
		}

		// Preserve the transitional cleanup behavior for types without a
		// complete field-state contract.
		foreach (var field in structure.Fields)
		{
			if (field.Type is not StructTypeSymbol || !TypeRequiresDestruction(field.Type))
				continue;

			var child = $"{path}.{field.Name}";
			yield return child;
			foreach (var descendant in GetFieldOwnershipPaths(child, field.Type))
				yield return descendant;
		}
	}

	/// <summary>
	/// Returns the mask extent for the supported finite struct transport.
	/// Other aggregate families keep their existing transport contracts.
	/// </summary>
	public int GetStructFieldStateCount(TypeSymbol type)
	{
		return OwnershipStructStatePlan.GetFieldStateCount(type, BindingContext);
	}

	/// <summary>
	/// Limits direct moves to storage with established runtime field flags.
	/// Other storage forms do not yet have this field-state contract.
	/// </summary>
	public bool HasStructFieldState(FunctionCodegenContext function, string root, StructTypeSymbol type)
	{
		return function.LiveFlags.ContainsKey(root) && GetFieldOwnershipPaths(root, type).All(function.LiveFlags.ContainsKey);
	}

	/// <summary>
	/// Stages only live subobjects alongside the actual runtime field
	/// mask. Unavailable bytes in the staging slot are representation
	/// filler, not newly initialized Cvolo values.
	/// </summary>
	public (LLVMValueRef Payload, LLVMValueRef State) StageStructOwner(FunctionCodegenContext function, string root, StructTypeSymbol type)
	{
		return StageStructOwner(function, root, type, function.Locals[root]);
	}

	/// <summary>
	/// Stages a previously evaluated direct struct place, including a
	/// tracked field subtree. The path selects its logical state only.
	/// </summary>
	public (LLVMValueRef Payload, LLVMValueRef State) StageStructOwner(FunctionCodegenContext function, string root, StructTypeSymbol type, LLVMValueRef address)
	{
		var paths = GetFieldOwnershipPaths(root, type).ToArray();
		var stateType = LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)paths.Length);
		var state = memory.BuildEntryAlloca(stateType, "struct_move_state");
		var layout = codegen.Types.Lower(type);
		var staged = memory.BuildEntryAlloca(layout, "struct_move_payload");
		Builder.BuildStore(LLVMValueRef.CreateConstNull(layout), staged);

		for (var index = 0; index < paths.Length; index++)
		{
			var flag = Builder.BuildLoad2(LLVMTypeRef.Int1, function.LiveFlags[paths[index]], "struct_field_live");
			var slot = GetStructStateSlot(stateType, state, index);
			Builder.BuildStore(flag, slot);
		}

		CopyLiveStructFields(function, root, type, address, staged);
		foreach (var path in paths)
			SetLiveFlag(function, path, false);

		SetLiveFlag(function, root, false);
		return (Builder.BuildLoad2(layout, staged, "struct_move_value"), Builder.BuildLoad2(stateType, state, "struct_move_mask"));
	}

	/// <summary>
	/// Restores the captured mask before any action reads or destroys its
	/// invocation-local owner.
	/// </summary>
	public void InstallStructOwner(FunctionCodegenContext function, string root, StructTypeSymbol type, LLVMValueRef payload, LLVMValueRef state)
	{
		InstallStructOwner(function, root, type, function.Locals[root], payload, state);
	}

	/// <summary>
	/// Installs staged responsibility into the same evaluated place used
	/// for old-value cleanup; neither payload nor path is re-evaluated.
	/// </summary>
	public void InstallStructOwner(FunctionCodegenContext function, string root, StructTypeSymbol type, LLVMValueRef address, LLVMValueRef payload, LLVMValueRef state)
	{
		var paths = GetFieldOwnershipPaths(root, type).ToArray();
		var stateType = LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)paths.Length);
		var stateStorage = memory.BuildEntryAlloca(stateType, "struct_install_state");
		Builder.BuildStore(state, stateStorage);
		Builder.BuildStore(payload, address);
		var prefix = root + ".";
		function.MovedFieldPaths.RemoveWhere(candidate => candidate == root || candidate.StartsWith(prefix, StringComparison.Ordinal));
		for (var index = 0; index < paths.Length; index++)
		{
			var slot = GetStructStateSlot(stateType, stateStorage, index);
			var flag = Builder.BuildLoad2(LLVMTypeRef.Int1, slot, "struct_field_state");
			Builder.BuildStore(flag, GetOrCreateLiveFlag(function, paths[index]));
		}

		GetOrCreateLiveFlag(function, root);
		ActivateFieldAncestors(function, root);
	}

	/// <summary>
	/// Addresses a logical field-state slot, not a payload field.
	/// </summary>
	private LLVMValueRef GetStructStateSlot(LLVMTypeRef stateType, LLVMValueRef state, int index)
	{
		return Builder.BuildGEP2(stateType, state, new[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)index)
		}, "struct_state_slot");
	}

	/// <summary>
	/// Recurses only through available owning parents. A custom destructor's
	/// payload is copied atomically, preserving its whole-owner contract.
	/// </summary>
	private void CopyLiveStructFields(FunctionCodegenContext function, string path, StructTypeSymbol type, LLVMValueRef source, LLVMValueRef destination)
	{
		var layout = codegen.Types.Lower(type);
		if (BindingContext.Destructors.ContainsKey(type.Identity))
		{
			Builder.BuildStore(Builder.BuildLoad2(layout, source, "struct_move_leaf"), destination);
			return;
		}

		foreach (var field in type.Fields)
		{
			var child = $"{path}.{field.Name}";
			var indices = new[]
			{
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)codegen.AggregateLayout.GetFieldIndex(type, field.Name))
			};
			var from = Builder.BuildGEP2(layout, source, indices, "struct_move_source");
			var to = Builder.BuildGEP2(layout, destination, indices, "struct_move_destination");
			if (field.Type is StructTypeSymbol nested && TypeRequiresDestruction(nested))
			{
				EmitGuardedByLiveFlag(function, child, () => CopyLiveStructFields(function, child, nested, from, to));
			}
			else if (TypeRequiresDestruction(field.Type) && function.LiveFlags.ContainsKey(child))
			{
				// Opaque whole tagged children have a single field flag.
				EmitGuardedByLiveFlag(function, child, () => CopyField());
			}
			else
			{
				CopyField();
			}

			void CopyField()
			{
				Builder.BuildStore(Builder.BuildLoad2(codegen.Types.Lower(field.Type), from, "struct_move_field"), to);
			}
		}
	}

	/// <summary>
	/// Records a selected field move using its initialized runtime flag.
	/// Retains the existing fallback for projections without this storage
	/// contract; a move must not create a false flag on an untaken path.
	/// </summary>
	public void MarkFieldMoved(FunctionCodegenContext function, string path)
	{
		if (function.LiveFlags.ContainsKey(path))
			SetLiveFlag(function, path, false);
		else
			function.MovedFieldPaths.Add(path);
	}

	/// <summary>
	/// Restores the ownership metadata for a completely installed struct subtree.
	/// </summary>
	public void RestoreFieldOwnership(FunctionCodegenContext function, string path)
	{
		var prefix = path + ".";
		function.MovedFieldPaths.RemoveWhere(candidate => candidate == path || candidate.StartsWith(prefix, StringComparison.Ordinal));
		foreach (var candidate in function.LiveFlags.Keys.Where(candidate => candidate.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
			SetLiveFlag(function, candidate, true);

		ActivateFieldAncestors(function, path);
	}

	/// <summary>
	/// Installing a tracked child activates its enclosing projection
	/// containers, not their other children. In particular, initializing
	/// one nested resource must not mark its sibling as initialized.
	/// </summary>
	private void ActivateFieldAncestors(FunctionCodegenContext function, string path)
	{
		while (function.LiveFlags.ContainsKey(path))
		{
			SetLiveFlag(function, path, true);
			var separator = path.LastIndexOf('.');
			if (separator < 0)
				break;

			path = path[..separator];
		}
	}

	/// <summary>
	/// Emits in-place destruction for one value, recursively handling structs, resource-owning
	/// unions, and static arrays.
	/// </summary>
	private void EmitElementDestructor(LLVMValueRef valuePtr, TypeSymbol type, string name, string? path = null, FunctionCodegenContext? function = null)
	{
		switch (type)
		{
			case StructTypeSymbol structType:
				if (BindingContext.Destructors.TryGetValue(structType.Identity, out var disposeSymbol))
				{
					var disposeCallee = codegen.Globals[disposeSymbol.Name];
					var disposeType = codegen.FunctionTypes[disposeSymbol.Name];
					Builder.BuildCall2(disposeType, disposeCallee, new LLVMValueRef[] { valuePtr }, "");
				}
				else
				{
					EmitNestedFieldDestruction(valuePtr, structType, name, path ?? name, function);
				}

				return;

			case UnionTypeSymbol unionType:
				if (UnionNeedsTagCheckedCleanup(unionType))
				{
					EmitUnionTagCheckedCleanup(name, valuePtr, unionType);
				}

				return;

			case ArrayTypeSymbol arrayType:
				// A nested whole array field must not inherit an unrelated
				// direct array's flags through its enclosing cleanup label.
				EmitArrayDestructorLoop(valuePtr, arrayType, path ?? name, function);
				return;
		}
	}

	/// <summary>
	/// Emits the selected normal-exit obligations of a whole live
	/// receiver. The checked empty-body compatibility path may lack a
	/// finite MIR shape; only that path uses the legacy field walk.
	/// </summary>
	public void EmitDestructorChildren(LLVMValueRef receiver, StructTypeSymbol owner, IReadOnlyList<(int Ordinal, TypeIdentity Type)>? children)
	{
		const string name = "destructor_children";
		if (children is null)
		{
			EmitNestedFieldDestruction(receiver, owner, name, name, null);
			return;
		}

		var layout = codegen.Types.Lower(owner);
		var previous = -1;
		foreach (var (ordinal, type) in children)
		{
			if (ordinal <= previous || ordinal >= owner.Fields.Count || !owner.Fields[ordinal].Type.Identity.Equals(type))
				throw new InvalidOperationException("Destructor child projection differs from the selected MIR plan.");

			var field = owner.Fields[ordinal];
			var physicalIndex = codegen.AggregateLayout.GetFieldIndex(owner, field.Name);
			var fieldPtr = Builder.BuildGEP2(layout, receiver, new LLVMValueRef[]
			{
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)physicalIndex)
			}, $"{name}_f_{field.Name}");
			EmitElementDestructor(fieldPtr, field.Type, name);
			previous = ordinal;
		}
	}

	/// <summary>
	/// Drops resource-owning fields in logical declaration order.
	/// A custom destructor calls this only from an admitted epilogue.
	/// </summary>
	private void EmitNestedFieldDestruction(LLVMValueRef valuePtr, StructTypeSymbol structType, string name, string path, FunctionCodegenContext? function)
	{
		var structLayout = codegen.Types.Lower(structType);
		foreach (var field in structType.Fields)
		{
			if (!TypeNeedsDestruction(field.Type))
			{
				continue;
			}

			var childPath = $"{path}.{field.Name}";
			var hasFlag = function is not null && function.LiveFlags.ContainsKey(childPath);
			if (!hasFlag && function is not null && function.MovedFieldPaths.Contains(childPath))
			{
				continue;
			}

			var fieldPtr = Builder.BuildGEP2(structLayout, valuePtr, new LLVMValueRef[]
			{
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)codegen.AggregateLayout.GetFieldIndex(structType, field.Name))
			}, $"{name}_f_{field.Name}");
			EmitGuardedByLiveFlag(hasFlag ? function : null, childPath, () =>
				EmitElementDestructor(fieldPtr, field.Type, name, childPath, function));
		}
	}

	/// <summary>
	/// Returns whether a semantic type carries a recursive destruction obligation.
	/// Aggregate graphs are cycle-safe: revisiting an aggregate on the active path cuts that branch.
	/// </summary>
	private bool TypeNeedsDestruction(TypeSymbol type) => TypeNeedsDestruction(type, []);

	private bool TypeNeedsDestruction(TypeSymbol type, HashSet<TypeIdentity> active)
	{
		switch (type)
		{
			case StructTypeSymbol structType:
				if (BindingContext.Destructors.ContainsKey(structType.Identity))
					return true;
				if (!active.Add(structType.Identity))
					return false;
				var structOwned = structType.Fields.Any(f => TypeNeedsDestruction(f.Type, active));
				active.Remove(structType.Identity);
				return structOwned;
			case UnionTypeSymbol unionType:
				return UnionNeedsTagCheckedCleanup(unionType, active);
			case ArrayTypeSymbol arrayType:
				return TypeNeedsDestruction(arrayType.ElementType, active);
			default:
				return false;
		}
	}

}
