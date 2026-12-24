using Cvolo.Analysis;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Emitter.LLVM.Codegen.ControlFlow;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using Cvolo.Emitter.LLVM.Codegen.Values;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Owns statement-level LLVM lowering, including lexical blocks, local declarations, returns,
/// conditionals, loops, foreach iteration, switch dispatch, unsafe blocks, and break/continue.
/// </summary>
/// <remarks>
/// Semantic expression typing is shared through <see cref="ExpressionTypeResolver"/>.
/// Cleanup, aggregate/address emission, call emission, memory allocation, and value coercion are
/// delegated to their dedicated services so this class owns statement orchestration rather than
/// duplicating those subsystems.
/// </remarks>
/// <remarks>
/// Creates a statement emitter over the shared codegen services and the current function state.
/// </remarks>
/// <remarks>
/// Expression emission remains a migration callback while semantic typing and constructor
/// classification are owned by <see cref="ExpressionTypeResolver"/>. Aggregate address resolution
/// is owned directly by <see cref="AggregateEmitter"/>.
/// </remarks>
internal sealed class StatementEmitter(
	CodegenContext codegen,
	CleanupEmitter cleanup,
	MemoryEmitter memory,
	AggregateEmitter aggregates,
	CallEmitter calls,
	ValueCoercion coercion,
	Func<FunctionCodegenContext> getFunction,
	Func<ExpressionSyntax, LLVMValueRef> emitExpression,
	Action<ExpressionSyntax, LLVMValueRef, Action> emitHeapDeclaration,
	ExpressionTypeResolver expressionTypes,
	Action emitTrapDefault)
{
	private LLVMBuilderRef Builder => codegen.Builder;
	private FunctionCodegenContext Function => getFunction();
	private BindingContext BindingContext => codegen.BindingContext ?? throw new InvalidOperationException("Statement emission requires an active binding context.");
	private readonly NativeAbiAggregateLowering _nativeAggregates = new(codegen, type => type.Equals(TypeSymbol.Bool) ? LLVMTypeRef.Int1 : codegen.Types.Lower(type));

	/// <summary>
	/// Emits a lexical block, tracks locals declared in that block, and runs scope cleanup when
	/// control reaches the block normally without an LLVM terminator.
	/// </summary>
	public void EmitBlock(BlockStatementSyntax block)
	{
		if (block.Statements.FirstOrDefault() is BlockStatementSyntax { DeferredAction.Stack: { } stack, IsDeferRegistration: false }
			&& block.Statements.All(statement => statement is BlockStatementSyntax { DeferredAction: { } site, IsDeferRegistration: false }
				&& ReferenceEquals(site.Stack, stack)))
		{
			EmitDeferStackDrain(stack, block.Statements.Cast<BlockStatementSyntax>().ToArray());
			return;
		}

		var blockVars = new List<string>();
		Function.LexicalBlocks.Push(blockVars);
		try
		{
			for (var index = 0; index < block.Statements.Count; index++)
			{
				var stmt = block.Statements[index];
				// A terminated path does not activate subsequent storage.
				if (Builder.InsertBlock.Terminator.Handle != IntPtr.Zero)
					break;

				if (stmt is IfStatementSyntax branch
					&& HeapReturnSelection.FindSplit(block, index, Function.DirectHeapReturnPlan) is { } selected)
				{
					EmitSplitBackingReturn(branch, selected.Returned, selected.Selection, selected.Suffix);
					break;
				}

				if (stmt is IfStatementSyntax partialBranch && Function.PartialSplitPredecessorReturns is { } replays
					&& HeapReturnSelection.FindPredecessorSuffix(block, index, returned => replays.GetValueOrDefault(returned)) is { } partialSplit)
				{
					EmitSplitBackingReturn(partialBranch, partialSplit.Returned, null, partialSplit.Suffix);
					break;
				}

				if (stmt is VariableDeclarationSyntax v)
					blockVars.Add(v.Name);

				EmitStatement(stmt);
			}

			if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
				EmitNormalScopeCleanup(blockVars, block.Statements.OfType<VariableDeclarationSyntax>().Where(declaration => blockVars.Contains(declaration.Name)));
		}
		finally
		{
			Function.LexicalBlocks.Pop();
		}
	}

	/// <summary>
	/// Emits a labeled block and installs a matching break target for the duration of its body.
	/// </summary>
	private void EmitLabeledBlockStatement(LabeledBlockStatementSyntax labeledBlock)
	{
		var currentFunc = Builder.InsertBlock.Parent;
		var bodyBlock = currentFunc.AppendBasicBlock(labeledBlock.Label + ".blkbody");
		var endBlock = currentFunc.AppendBasicBlock(labeledBlock.Label + ".blkend");

		Builder.BuildBr(bodyBlock);

		Function.LabeledBreaks.Push(new LabeledBreakCodegenFrame(labeledBlock.Label, endBlock)
		{
			EnclosingBlockDepth = Function.LexicalBlocks.Count
		});
		Builder.PositionAtEnd(bodyBlock);
		EmitBlock(labeledBlock.Body);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			Builder.BuildBr(endBlock);
		}

		Function.LabeledBreaks.Pop();

		Builder.PositionAtEnd(endBlock);
	}

	/// <summary>
	/// Lowers one statement at its own source granularity: the instruction builder is pointed at the
	/// statement's line/column within the enclosing <c>DISubprogram</c> for the duration of the
	/// statement, and the location is dropped again afterwards.
	/// </summary>
	/// <remarks>
	/// The location is cleared before and after every statement, not only when one is set. That keeps
	/// compiler-generated bodies that have no enclosing subprogram — delegate thunks — from inheriting
	/// an unrelated <c>!dbg</c> reference for the instructions they emit from a statement's syntax tree.
	/// </remarks>
	private void EmitStatement(SyntaxNode stmt)
	{
		var debug = codegen.Debug;
		if (debug is null)
		{
			EmitStatementCore(stmt);
			return;
		}

		debug.ClearLocation(Builder);
		var subprogram = Function.DebugSubprogram;
		if (subprogram is not null && codegen.TryGetCoordinates(stmt.Span, out var line, out var column))
			debug.SetLocation(Builder, line, column, subprogram.Value);

		try
		{
			EmitStatementCore(stmt);
		}
		finally
		{
			debug.ClearLocation(Builder);
		}
	}

	/// <summary>
	/// Dispatches a single statement to the concrete lowering path owned by this emitter.
	/// </summary>
	private void EmitStatementCore(SyntaxNode stmt)
	{
		if (stmt is BlockStatementSyntax { CleanupExit: { } boundary }
			&& Function.RoutedHeapReleases?.GetValueOrDefault(boundary) is { } releases)
			EmitRoutedHeapCleanup(releases);

		switch (stmt)
		{
			case ReturnStatementSyntax ret:
				EmitReturnStatement(ret);
				break;
			case ExpressionStatementSyntax exprStmt:
				EmitExpressionStatement(exprStmt.Expression);
				break;
			case VariableDeclarationSyntax varDecl:
				EmitVariableDeclaration(varDecl);
				break;
			case BlockStatementSyntax { DeferredAction: { Stack: { } stack } stackedSite, IsDeferRegistration: true }:
				EmitDeferStackRegistration(stack, stackedSite);
				break;
			case BlockStatementSyntax { DeferredAction.Stack: not null }:
				throw new InvalidOperationException("Stacked defer exit must contain the complete owner group.");
			case BlockStatementSyntax { DeferredAction: { IsCounted: true } site } counted:
				EmitCountedDefer(counted, site);
				break;
			case BlockStatementSyntax block:
				EmitBlock(block);
				break;
			case LabeledBlockStatementSyntax labeledBlock:
				EmitLabeledBlockStatement(labeledBlock);
				break;
			case IfStatementSyntax ifStmt:
				EmitIfStatement(ifStmt);
				break;
			case SwitchStatementSyntax sw:
				EmitSwitchStatement(sw);
				break;
			case WhileStatementSyntax whileStmt:
				EmitWhileStatement(whileStmt);
				break;
			case ForStatementSyntax forStmt:
				EmitForStatement(forStmt);
				break;
			case ForEachStatementSyntax fe:
				EmitForEachStatement(fe);
				break;
			case UnsafeBlockStatementSyntax unsafeBlock:
				Function.UnsafeDepth++;
				EmitBlock(unsafeBlock.Body);
				Function.UnsafeDepth--;
				break;
			case BreakStatementSyntax brk:
				EmitBreakStatement(brk);
				break;
			case ContinueStatementSyntax cont:
				EmitContinueStatement(cont);
				break;
		}
	}

	/// <summary>
	/// Executes the actual marked registration or drains a legacy exit
	/// copy of the selected single capture-free site. Counts cannot wrap;
	/// a failed increment is abort-only. Action effects run once per pop.
	/// </summary>
	private void EmitCountedDefer(BlockStatementSyntax block, DeferSite site)
	{
		var countType = LLVMTypeRef.Int64;
		var zero = LLVMValueRef.CreateConstInt(countType, 0);
		var one = LLVMValueRef.CreateConstInt(countType, 1);
		if (!Function.CountedDefers.TryGetValue(site, out var storage))
		{
			storage = memory.BuildEntryAlloca(countType, "defer_count");
			memory.BuildEntryStore(zero, storage);
			Function.CountedDefers.Add(site, storage);
		}

		var function = Builder.InsertBlock.Parent;
		if (block.IsDeferRegistration)
		{
			var count = Builder.BuildLoad2(countType, storage, "defer_registered");
			var maximum = LLVMValueRef.CreateConstInt(countType, ulong.MaxValue);
			var full = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, count, maximum, "defer_count_full");
			var overflow = function.AppendBasicBlock("defer_count_overflow");
			var register = function.AppendBasicBlock("defer_register");
			Builder.BuildCondBr(full, overflow, register);
			Builder.PositionAtEnd(overflow);
			emitTrapDefault();
			Builder.PositionAtEnd(register);
			Builder.BuildStore(Builder.BuildAdd(count, one, "defer_count_next"), storage);
			return;
		}

		var check = function.AppendBasicBlock("defer_pending");
		var action = function.AppendBasicBlock("defer_pop");
		var done = function.AppendBasicBlock("defer_drained");
		Builder.BuildBr(check);
		Builder.PositionAtEnd(check);
		var pending = Builder.BuildLoad2(countType, storage, "defer_pending_count");
		var hasAction = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, pending, zero, "defer_has_action");
		Builder.BuildCondBr(hasAction, action, done);

		Builder.PositionAtEnd(action);
		Builder.BuildStore(Builder.BuildSub(pending, one, "defer_count_remaining"), storage);
		EmitBlock(block);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
			Builder.BuildBr(check);

		Builder.PositionAtEnd(done);
	}

	/// <summary>
	/// Obtains the owner head slot. Entry initialization dominates early
	/// exits emitted before their registration sites; normal exits drain it.
	/// </summary>
	private LLVMValueRef GetDeferStackHead(DeferStack stack, LLVMTypeRef pointerType)
	{
		if (Function.DeferStacks.TryGetValue(stack, out var head))
			return head;

		head = memory.BuildEntryAlloca(pointerType, "defer_stack_head");
		memory.BuildEntryStore(LLVMValueRef.CreateConstPointerNull(pointerType), head);
		Function.DeferStacks.Add(stack, head);
		return head;
	}

	/// <summary>
	/// Pushes one actual registration into the owner stack. Heap nodes
	/// survive child scope exits and are released when popped. Allocation
	/// failure is abort-only, never a silently lost registration.
	/// </summary>
	private void EmitDeferStackRegistration(DeferStack stack, DeferSite site)
	{
		var pointerType = LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);
		var types = site.Captures.Select(name => Function.VariableTypes[name]).ToArray();
		var nodeType = GetDeferNodeType(pointerType, types);
		var head = GetDeferStackHead(stack, pointerType);
		var node = memory.AllocateSyntheticHeap(nodeType, "defer_node");
		var isNull = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, node, LLVMValueRef.CreateConstPointerNull(pointerType), "defer_alloc_failed");
		var function = Builder.InsertBlock.Parent;
		var failed = function.AppendBasicBlock("defer_alloc_failure");
		var push = function.AppendBasicBlock("defer_push");
		Builder.BuildCondBr(isNull, failed, push);
		Builder.PositionAtEnd(failed);
		emitTrapDefault();
		Builder.PositionAtEnd(push);

		var previous = Builder.BuildLoad2(pointerType, head, "defer_previous");
		var zero = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0);
		var one = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1);
		var nextField = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero, zero }, "defer_next_field");
		var tagField = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero, one }, "defer_tag_field");
		Builder.BuildStore(previous, nextField);
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)site.StackIndex), tagField);
		var stateIndex = types.Length + 2;
		for (var index = 0; index < types.Length; index++)
		{
			var name = site.Captures[index];
			var field = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero,
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)(index + 2)) }, "defer_capture_field");
			if (types[index] is ArrayTypeSymbol array && cleanup.TypeRequiresDestruction(array))
			{
				var (payload, state) = cleanup.StageArrayOwner(Function, name, array);
				Builder.BuildStore(payload, field);
				var stateField = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero,
					LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)stateIndex++) }, "defer_capture_state");
				Builder.BuildStore(state, stateField);
				continue;
			}

			if (types[index] is StructTypeSymbol structure && cleanup.GetStructFieldStateCount(structure) > 0)
			{
				var (payload, state) = cleanup.StageStructOwner(Function, name, structure);
				Builder.BuildStore(payload, field);
				var stateField = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero,
					LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)stateIndex++) }, "defer_capture_field_state");
				Builder.BuildStore(state, stateField);
				continue;
			}

			var value = Builder.BuildLoad2(codegen.Types.Lower(types[index]), Function.Locals[name], "defer_capture");
			Builder.BuildStore(value, field);
			if (cleanup.TypeRequiresDestruction(types[index]))
				cleanup.SetLiveFlag(Function, name, false);
		}

		Builder.BuildStore(node, head);
	}

	/// <summary>
	/// The same layout is used by push and pop. Direct owning arrays and
	/// supported struct trees carry their logical mask alongside the payload.
	/// </summary>
	private LLVMTypeRef GetDeferNodeType(LLVMTypeRef pointerType, TypeSymbol[] types)
	{
		var fields = new List<LLVMTypeRef> { pointerType, LLVMTypeRef.Int32 };
		fields.AddRange(types.Select(codegen.Types.Lower));
		foreach (var type in types)
		{
			if (type is ArrayTypeSymbol array && cleanup.TypeRequiresDestruction(array))
				fields.Add(LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)array.Size));
			else if (cleanup.GetStructFieldStateCount(type) is var count && count > 0)
				fields.Add(LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)count));
		}

		return LLVMTypeRef.CreateStruct(fields.ToArray(), false);
	}

	/// <summary>
	/// Pops one node before invoking its action, then checks the same owner
	/// head again. The empty head alone permits ordinary scope cleanup.
	/// </summary>
	private void EmitDeferStackDrain(DeferStack stack, IReadOnlyList<BlockStatementSyntax> actions)
	{
		var pointerType = LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);
		var nodeType = LLVMTypeRef.CreateStruct(new LLVMTypeRef[] { pointerType, LLVMTypeRef.Int32 }, false);
		var head = GetDeferStackHead(stack, pointerType);
		var function = Builder.InsertBlock.Parent;
		var check = function.AppendBasicBlock("defer_stack_check");
		var pop = function.AppendBasicBlock("defer_stack_pop");
		var done = function.AppendBasicBlock("defer_stack_done");
		Builder.BuildBr(check);
		Builder.PositionAtEnd(check);
		var node = Builder.BuildLoad2(pointerType, head, "defer_top");
		var empty = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, node, LLVMValueRef.CreateConstPointerNull(pointerType), "defer_empty");
		Builder.BuildCondBr(empty, done, pop);

		Builder.PositionAtEnd(pop);
		var zero = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0);
		var one = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1);
		var nextField = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero, zero }, "defer_next_field");
		var tagField = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero, one }, "defer_tag_field");
		var next = Builder.BuildLoad2(pointerType, nextField, "defer_next");
		var tag = Builder.BuildLoad2(LLVMTypeRef.Int32, tagField, "defer_tag");
		Builder.BuildStore(next, head);

		foreach (var action in actions)
		{
			var site = action.DeferredAction ?? throw new InvalidOperationException("Missing defer site.");
			var body = function.AppendBasicBlock("defer_stack_action");
			var other = function.AppendBasicBlock("defer_stack_next_case");
			var matches = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, tag, LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)site.StackIndex), "defer_matches");
			Builder.BuildCondBr(matches, body, other);
			Builder.PositionAtEnd(body);
			EmitDeferStackAction(action, site, node, pointerType);
			if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
			{
				Builder.BuildCall2(codegen.FunctionTypes["free"], codegen.Globals["free"], new LLVMValueRef[] { node }, "");
				Builder.BuildBr(check);
			}

			Builder.PositionAtEnd(other);
		}

		emitTrapDefault();
		Builder.PositionAtEnd(done);
	}

	/// <summary>
	/// Binds the action's already selected snapshot slots to the popped
	/// node's fields. The node remains live until the action completes.
	/// Restoring the emission context prevents one route from changing
	/// the source storage of another route.
	/// </summary>
	private void EmitDeferStackAction(BlockStatementSyntax action, DeferSite site, LLVMValueRef node, LLVMTypeRef pointerType)
	{
		var slots = action.Statements.Take(site.Captures.Count).Cast<VariableDeclarationSyntax>().ToArray();
		var types = slots.Select(slot => BindingContext.VariableSymbols[slot].Type).ToArray();
		var nodeType = GetDeferNodeType(pointerType, types);
		var previous = new List<(string Name, bool HadStorage, LLVMValueRef Storage, TypeSymbol? Type)>();
		var zero = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0);
		var stateIndex = slots.Length + 2;
		for (var index = 0; index < slots.Length; index++)
		{
			var name = slots[index].Name;
			// LLVMValueRef has interop conversions from null handles. Track
			// presence separately so an absent slot is never restored as a
			// default LLVM address without a corresponding semantic type.
			var hadStorage = Function.Locals.TryGetValue(name, out var storage);
			previous.Add((name, hadStorage, storage, Function.VariableTypes.GetValueOrDefault(name)));
			var field = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero,
				LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)(index + 2)) }, "defer_snapshot");
			Function.Locals[name] = field;
			Function.VariableTypes[name] = types[index];
			if (types[index] is ArrayTypeSymbol array && cleanup.TypeRequiresDestruction(array))
			{
				var stateField = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero,
					LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)stateIndex++) }, "defer_snapshot_state");
				var state = Builder.BuildLoad2(LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)array.Size), stateField, "defer_array_state");
				var payload = Builder.BuildLoad2(codegen.Types.Lower(array), field, "defer_array_payload");
				cleanup.InstallArrayOwner(Function, name, array, payload, state);
			}
			else if (types[index] is StructTypeSymbol structure && cleanup.GetStructFieldStateCount(structure) is var count && count > 0)
			{
				var stateField = Builder.BuildGEP2(nodeType, node, new LLVMValueRef[] { zero,
					LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)stateIndex++) }, "defer_snapshot_field_state");
				var state = Builder.BuildLoad2(LLVMTypeRef.CreateArray(LLVMTypeRef.Int1, (uint)count), stateField, "defer_struct_state");
				var payload = Builder.BuildLoad2(codegen.Types.Lower(structure), field, "defer_struct_payload");
				cleanup.InstallStructOwner(Function, name, structure, payload, state);
			}
			else if (cleanup.TypeRequiresDestruction(types[index]))
			{
				cleanup.SetLiveFlag(Function, name, true);
			}
		}

		try
		{
			EmitBlock(new BlockStatementSyntax(action.Span, action.Statements.Skip(slots.Length).ToArray()));
			if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
				cleanup.EmitScopeCleanup(Function, slots.Where((slot, index) => cleanup.TypeRequiresDestruction(types[index])).Select(slot => slot.Name));
		}
		finally
		{
			foreach (var (name, hadStorage, storage, type) in previous)
			{
				if (hadStorage)
					Function.Locals[name] = storage;
				else
					Function.Locals.Remove(name);

				if (type is not null)
					Function.VariableTypes[name] = type;
				else
					Function.VariableTypes.Remove(name);
			}
		}
	}

	/// <summary>
	/// Emits a function return, including option-null lowering, aggregate materialization,
	/// scope cleanup, implicit reference dereference, and exported-bool ABI truncation.
	/// </summary>
	private void EmitReturnStatement(ReturnStatementSyntax ret)
	{
		HeapReturnSelection? selection = null;
		if (Function.DirectHeapReturnPlan is { } heapReturns && !heapReturns.TryGetValue(ret, out selection))
			throw new InvalidOperationException("Return edge is missing its checked backing transfer plan.");

		if (selection is { SplitPredecessor: true } || Function.PartialSplitPredecessorReturns?.ContainsKey(ret) == true)
			throw new InvalidOperationException("A checked backing return must execute on its original predecessors.");

		if (selection?.ElseBackings is { } otherwise)
		{
			EmitConditionalBackingReturn(ret, selection.Backings, selection.ReleasedBackings, otherwise, selection.ElseReleasedBackings);
			return;
		}

		var releases = Function.PartialHeapReturnReleases is null ? selection?.ReleasedBackings : GetVerifiedPartialReturnReleases(ret);

		if (Function.PartialSplitConditionalReturns?.Contains(ret) == true)
		{
			if (releases is null || Function.PartialHeapReturnReleases is null)
				throw new InvalidOperationException("Conditional partial return has no checked release program.");

			EmitConditionalBackingReturn(ret, null, releases, null, releases);
			return;
		}

		EmitReturnValue(ret, ret.Expression, selection?.Backings, releases);
	}

	/// <summary>
	/// Validates the partial terminal receipt against the acquired storage
	/// without granting either transfer or release to unresolved owners.
	/// </summary>
	private IReadOnlyList<VariableDeclarationSyntax> GetVerifiedPartialReturnReleases(ReturnStatementSyntax ret)
	{
		if (Function.PartialHeapReturnReleases?.GetValueOrDefault(ret) is not { } releases
			|| Function.PartialHeapReturnUnresolved?.GetValueOrDefault(ret) is not { } unresolved)
			throw new InvalidOperationException("Return edge is missing its independent backing dispositions.");

		var names = unresolved.Select(owner => owner.Name).ToHashSet(StringComparer.Ordinal);
		if (names.Count != unresolved.Count || releases.Any(owner => names.Contains(owner.Name))
			|| unresolved.Any(owner => !Function.MatchesHeapOwner(owner)
				|| !Function.HeapAllocatedVars.Contains(owner.Name) || !Function.Locals.ContainsKey(owner.Name)
				|| !Function.LiveFlags.ContainsKey(owner.Name)))
			throw new InvalidOperationException("Unresolved backing disposition does not match acquired owner storage.");

		return releases;
	}

	/// <summary>
	/// Evaluates the condition once and keeps the original terminal arms.
	/// Partial plans supply no selected transfer on either arm.
	/// </summary>
	private void EmitConditionalBackingReturn(ReturnStatementSyntax ret,
		IReadOnlyList<VariableDeclarationSyntax>? thenBackings, IReadOnlyList<VariableDeclarationSyntax>? thenReleases,
		IReadOnlyList<VariableDeclarationSyntax>? elseBackings, IReadOnlyList<VariableDeclarationSyntax>? elseReleases)
	{
		if (ret.Expression is not TernaryExpressionSyntax conditional)
			throw new InvalidOperationException("Conditional backing plan has no selected return condition.");

		var condition = emitExpression(conditional.Condition);
		var function = Builder.InsertBlock.Parent;
		var thenBlock = function.AppendBasicBlock("backing_return_then");
		var elseBlock = function.AppendBasicBlock("backing_return_else");
		Builder.BuildCondBr(condition, thenBlock, elseBlock);

		Builder.PositionAtEnd(thenBlock);
		EmitReturnValue(ret, conditional.ThenExpression, thenBackings, thenReleases);
		Builder.PositionAtEnd(elseBlock);
		EmitReturnValue(ret, conditional.ElseExpression, elseBackings, elseReleases);
	}

	/// <summary>
	/// Executes the original branch once and returns from the selected
	/// predecessor. Its checked arms contain no independent cleanup.
	/// </summary>
	private void EmitSplitBackingReturn(IfStatementSyntax branch, ReturnStatementSyntax returned, HeapReturnSelection? selection,
		IReadOnlyList<SyntaxNode> suffix)
	{
		if (returned.Expression is not IdentifierExpressionSyntax expression
			|| selection is not null && selection.ElseBackings is null
			|| selection is null && Function.PartialSplitPredecessorReturns?.ContainsKey(returned) != true)
			throw new InvalidOperationException("Invalid predecessor backing selection.");

		var condition = emitExpression(branch.Condition);
		var function = Builder.InsertBlock.Parent;
		var thenBlock = function.AppendBasicBlock("backing_predecessor_then");
		var elseBlock = function.AppendBasicBlock("backing_predecessor_else");
		Builder.BuildCondBr(condition, thenBlock, elseBlock);

		Builder.PositionAtEnd(thenBlock);
		EmitStatement(branch.ThenStatement);
		EmitSuffixAndReturn(selection?.Backings, selection?.ReleasedBackings);

		Builder.PositionAtEnd(elseBlock);
		if (branch.ElseClause is { } alternative)
			EmitStatement(alternative.Body);

		EmitSuffixAndReturn(selection?.ElseBackings, selection?.ElseReleasedBackings);

		void EmitSuffixAndReturn(IReadOnlyList<VariableDeclarationSyntax>? backings, IReadOnlyList<VariableDeclarationSyntax>? releases)
		{
			foreach (var statement in suffix)
			{
				EmitStatement(statement);
			}

			if (selection is null)
				releases = GetVerifiedPartialReturnReleases(returned);

			EmitReturnValue(returned, expression, backings, releases);
		}
	}

	/// <summary>
	/// Evaluates the selected return operand, transfers its backing, then
	/// discharges the remaining lexical owners on this executed exit.
	/// </summary>
	private void EmitReturnValue(ReturnStatementSyntax ret, ExpressionSyntax? expression,
		IReadOnlyList<VariableDeclarationSyntax>? selectedBackings, IReadOnlyList<VariableDeclarationSyntax>? releasedBackings)
	{
		if (selectedBackings is not null && releasedBackings is null
			|| selectedBackings is null && releasedBackings is not null && Function.PartialHeapReturnReleases is null)
			throw new InvalidOperationException("Checked backing return is missing its release obligations.");

		if (expression is not null)
		{
			// 1. Handle Null Returns on Options (Lowers null to Option.None)
			var expectedType = codegen.FunctionReturnTypes.TryGetValue(Builder.InsertBlock.Parent.Name, out var et)
				? et
				: throw new InvalidOperationException($"Return emission lost the selected LLVM return type for '{Builder.InsertBlock.Parent.Name}'.");

			if (Function.NativeAbiPlan is null && expectedType is ArrayTypeSymbol ownerArray && BindingContext.AbiPlans.GetOwnershipArrayState(ownerArray) is not null)
			{
				var staged = cleanup.StageArrayTransport(Function, ownerArray, expression, emitExpression);
				EmitReturnCleanup(releasedBackings);
				Builder.BuildRet(staged);
				return;
			}

			if (expression is NullLiteralExpressionSyntax && expectedType is UnionTypeSymbol optionUnion && optionUnion.IsOption)
			{
				var unionLayout = codegen.Types.Lower(optionUnion);
				var tempAlloc = Builder.BuildAlloca(unionLayout, "ret_null_tmp");

				// Null-Pointer Optimization: store flat nullptr (None == zero) instead of a tag.
				if (optionUnion.IsNpoEligible)
				{
					Builder.BuildStore(LLVMValueRef.CreateConstPointerNull(unionLayout), tempAlloc);
				}
				else
				{
					var fieldIndex = codegen.AggregateLayout.GetFieldIndex(optionUnion, "None");

					var tagPtr = codegen.GetUnionTagPointer(unionLayout, tempAlloc, "union_tag_ptr");
					Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, (ulong)fieldIndex), tagPtr);
				}

				var loadedNone = Builder.BuildLoad2(unionLayout, tempAlloc, "loaded_none");

				EmitReturnCleanup(releasedBackings);
				Builder.BuildRet(loadedNone);
				return;
			}

			// 2. Handle Standard Returns
			var value = expectedType is PointerTypeSymbol ? EmitReferenceValue(expression) : emitExpression(expression);
			var type = expressionTypes.Resolve(expression);

			// A selected direct heap return transfers this allocation on
			// the executed edge, not every backing owner in the frame.
			if (selectedBackings is not null)
			{
				foreach (var backing in selectedBackings)
				{
					if (!Function.MatchesHeapOwner(backing) || !Function.HeapAllocatedVars.Contains(backing.Name)
						|| !Function.LiveFlags.ContainsKey(backing.Name))
						throw new InvalidOperationException("Selected heap return has no acquired backing owner.");

					cleanup.TransferHeapBacking(Function, backing.Name);
				}
			}

			// A returned whole owner is already selected as consumed by
			// ownership analysis. Transfer it before exiting the scope so
			// cleanup cannot destroy the caller's newly acquired resource.
			if (BindingContext.TryGetCompatibilityWholeOwnerMove(expression, out var movedOwner) && movedOwner is { Depth: 0 } returnedOwner)
			{
				cleanup.SetLiveFlag(Function, returnedOwner.Root, false);
			}
			else if (BindingContext.TryGetCompatibilityOwnedProjectionMove(expression, out var projectionMove) && projectionMove?.ToFieldPathString() is { } returnedField)
			{
				cleanup.MarkFieldMoved(Function, returnedField);
			}

			// An unbound return exposes the backing graph referenced by its
			// returned value to the caller. Transfer only the owners reachable
			// from this return edge so sibling owners still clean up normally.
			if (Function.EscapingReturnOwners.TryGetValue(expression, out var escapingOwners))
			{
				foreach (var owner in escapingOwners)
				{
					if (Function.HeapAllocatedVars.Contains(owner))
					{
						cleanup.TransferHeapBacking(Function, owner);
					}
				}
			}

			// Implicit Dereference: if expected return type is value but actual is a reference
			if (type is PointerTypeSymbol retPtr && value.TypeOf.Kind == LLVMTypeKind.LLVMPointerTypeKind && expectedType is not PointerTypeSymbol)
			{
				value = Builder.BuildLoad2(codegen.Types.Lower(retPtr.ReferencedType), value, "deref_ret");
				type = retPtr.ReferencedType;
			}

			if (Function.NativeAbiPlan is { } nativePlan
				&& nativePlan.Return.Kind is NativeAbiValuePassKind.DirectIntegerAggregate or NativeAbiValuePassKind.IndirectAggregate)
			{
				if (nativePlan.Return.Kind == NativeAbiValuePassKind.DirectIntegerAggregate)
				{
					var packed = _nativeAggregates.PackDirectAggregate(Builder, nativePlan.Return, value, "native_ret");
					EmitReturnCleanup(releasedBackings);
					Builder.BuildRet(packed);
					return;
				}

				var returnStorage = _nativeAggregates.GetAggregateAddress(Builder, nativePlan.Return, value, "native_sret");
				var loadedAggregate = Builder.BuildLoad2(codegen.Types.Lower(expectedType), returnStorage, "native_sret_value");
				EmitReturnCleanup(releasedBackings);
				if (Function.NativeSRetPointer is null)
					throw new InvalidOperationException("Native ABI sret return is missing its hidden result pointer.");
				Builder.BuildStore(loadedAggregate, Function.NativeSRetPointer.Value);
				Builder.BuildRetVoid();
				return;
			}

			// Materialize memory-resident return values (structs/unions living in allocas/heap
			// slots) BEFORE scope cleanup frees them - the loaded register is what survives.
			// NPO-eligible unions lower to a single scalar (the flat ptr), so their emitted value
			// is already the scalar - loading it again would double-dereference.
			LLVMValueRef? materialized = null;
			var isMemResident = type is StructTypeSymbol || (type is UnionTypeSymbol u && !u.IsNpoEligible);
			if (isMemResident && value.TypeOf.Kind == LLVMTypeKind.LLVMPointerTypeKind)
			{
				var layout = codegen.Types.Lower(type);
				materialized = Builder.BuildLoad2(layout, value, "struct_ret_val");
			}

			if (materialized is null && type is not null)
			{
				if (BindingContext.TryGetResolvedValueConversion(ret, out var selectedConversion))
				{
					value = ApplySelectedNumericConversion(value, selectedConversion, "ret_int_to_fp");
				}
				else
				{
					value = coercion.CoerceIntegerToFloating(value, type, expectedType, "ret_int_to_fp");
				}
			}

			EmitReturnCleanup(releasedBackings);

			if (materialized is not null)
			{
				Builder.BuildRet(materialized.Value);
			}
			else
			{
				// Native scalar bool remains i1 in the LLVM function signature; target ABI
				// extension requirements are expressed through zeroext attributes. Object
				// storage such as foreign globals is handled separately as one byte.
				Builder.BuildRet(value);
			}
		}
		else
		{
			EmitReturnCleanup(releasedBackings);
			if (Function.DestructorEpilogue is { } epilogue)
				Builder.BuildBr(epilogue);
			else
				Builder.BuildRetVoid();
		}
	}

	/// <summary>
	/// The verified terminal edge determines which heap owners are
	/// eligible for release. Previously exited scopes are not replayed,
	/// and transferred allocations are not cleanup candidates. Ordinary
	/// value-owner cleanup retains its existing guarded emission order.
	/// </summary>
	private void EmitReturnCleanup(IReadOnlyList<VariableDeclarationSyntax>? releasedBackings)
	{
		if (releasedBackings is null)
		{
			cleanup.EmitScopeCleanup(Function, Function.Locals.Keys, preserveEscapingOwners: false);
			return;
		}

		var names = releasedBackings.Select(owner => owner.Name).ToHashSet(StringComparer.Ordinal);
		if (names.Count != releasedBackings.Count || releasedBackings.Any(owner => !Function.MatchesHeapOwner(owner))
			|| names.Any(name => !Function.HeapAllocatedVars.Contains(name)
			|| !Function.Locals.ContainsKey(name) || !Function.LiveFlags.ContainsKey(name)))
			throw new InvalidOperationException("Verified backing release has no acquired owner storage.");

		var locals = Function.Locals.Keys.Where(name => !Function.HeapAllocatedVars.Contains(name) || names.Contains(name)).ToArray();
		if (!locals.Reverse().Where(names.Contains).SequenceEqual(releasedBackings.Select(owner => owner.Name)))
			throw new InvalidOperationException("Verified terminal cleanup does not match lexical storage order.");

		cleanup.EmitScopeCleanup(Function, locals, preserveEscapingOwners: false);
	}

	/// <summary>
	/// Preserves the actual reference handle at a checked reference
	/// boundary. Ordinary expression loads may dereference scalar aliases.
	/// </summary>
	private LLVMValueRef EmitReferenceValue(ExpressionSyntax expression)
	{
		if (expression is IdentifierExpressionSyntax identifier
			&& Function.VariableTypes.TryGetValue(identifier.Name, out var type)
			&& type is PointerTypeSymbol)
		{
			return aggregates.GetFieldPointer(identifier).ptr;
		}

		return emitExpression(expression);
	}

	/// <summary>
	/// An unused direct callable result or explicitly discarded fresh
	/// resource still owns its payload. Discharge the temporary at the
	/// full-expression boundary before execution advances.
	/// </summary>
	private void EmitExpressionStatement(ExpressionSyntax expression)
	{
		var discarded = expression is BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax { Name: "_" } } assignment
			? assignment.Right : expression;
		if (expression is BinaryExpressionSyntax discard && BindingContext.GetDiscardedResourceLiteral(discard) is { } resource)
		{
			var value = emitExpression(discard.Right);
			cleanup.EmitDiscardedCallOwner(value, resource);
			return;
		}

		// The lifted result owns the fresh method result on Some and
		// nothing on None. Drop the actual Option at the full expression.
		if (discarded is OptionalChainExpressionSyntax chain && BindingContext.ResolvedOptionalChains.TryGetValue(chain, out var selected)
			&& selected.IsSuccess && selected.MemberKind == OptionalChainMemberKind.Method
			&& selected.MemberType is StructTypeSymbol { HasDestructor: true } member
			&& member.Fields.All(field => !cleanup.TypeRequiresDestruction(field.Type))
			&& selected.ResultType is { } option && cleanup.TypeRequiresDestruction(option))
		{
			var value = emitExpression(chain);
			cleanup.EmitDiscardedCallOwner(value, option);
			return;
		}

		if (discarded is CallExpressionSyntax call && codegen.TryGetCallTarget(call, out var target)
			&& !target.IsExtern && !target.IsExported && !target.IsNativeAbi && cleanup.TypeRequiresDestruction(target.ReturnType))
		{
			var value = emitExpression(call);
			cleanup.EmitDiscardedCallOwner(value, target.ReturnType);
			return;
		}

		emitExpression(expression);
	}

	/// <summary>
	/// Lowers the numeric operation already selected at a checked value boundary.
	/// </summary>
	private LLVMValueRef ApplySelectedNumericConversion(LLVMValueRef value, BinaryOperandConversion conversion, string name)
	{
		return conversion.NumericKind switch
		{
			BinaryNumericConversionKind.None => value,
			BinaryNumericConversionKind.IntegerWidth => coercion.CoerceIntegerWidth(value, conversion.ValueType, conversion.TargetType),
			BinaryNumericConversionKind.IntegerToFloating => coercion.CoerceIntegerToFloating(value, conversion.ValueType, conversion.TargetType, name),
			BinaryNumericConversionKind.FloatToDouble => coercion.CoerceFloatWidth(value, conversion.ValueType, conversion.TargetType),
			_ => throw new InvalidOperationException($"Unknown numeric boundary conversion '{conversion.NumericKind}'.")
		};
	}

	/// <summary>
	/// Emits local variable storage and initialization while preserving reference, heap-allocation,
	/// aggregate, constructor, option, coercion, and type-inference behavior.
	/// </summary>
	private void EmitVariableDeclaration(VariableDeclarationSyntax varDecl)
	{
		// A whole fixed-array owner carries its actual slot state, including
		// holes. Handle it before ordinary value loading or move bookkeeping.
		if (BindingContext.TryGetCompatibilityDeclarationMove(varDecl, out var arrayMove)
			&& arrayMove is not null && arrayMove.Depth == 0 && Function.VariableTypes.TryGetValue(arrayMove.Root, out var arraySource)
			&& arraySource is ArrayTypeSymbol arrayType && cleanup.TypeRequiresDestruction(arrayType))
		{
			var (payload, state) = cleanup.StageArrayOwner(Function, arrayMove.Root, arrayType);
			Function.Locals[varDecl.Name] = memory.BuildEntryAlloca(codegen.Types.Lower(arrayType), varDecl.Name);
			Function.VariableTypes[varDecl.Name] = arrayType;
			cleanup.InstallArrayOwner(Function, varDecl.Name, arrayType, payload, state);
			return;
		}

		ArrayTypeSymbol? returnedArray = null;
		if (varDecl.Initializer is { } result)
		{
			if (BindingContext.TryGetCompatibilityConditionalArrayResult(result, out var conditionalArray))
				returnedArray = conditionalArray;
			if (returnedArray is null && result is CallExpressionSyntax returnedCall
				&& codegen.TryGetCallTarget(returnedCall, out var returnedFunction)
				&& !returnedFunction.IsExtern && !returnedFunction.IsExported && !returnedFunction.IsNativeAbi)
				returnedArray = returnedFunction.ReturnType as ArrayTypeSymbol;
		}

		if (returnedArray is not null && varDecl.Initializer is { } returnedExpression
			&& BindingContext.AbiPlans.GetOwnershipArrayState(returnedArray) is { } returnedPlan)
		{
			var transport = cleanup.StageArrayTransport(Function, returnedArray, returnedExpression, emitExpression);
			var (payload, state) = InternalAbiLowering.UnpackArrayOwner(Builder, codegen.Types.Lower(returnedArray), returnedPlan, transport);
			Function.Locals[varDecl.Name] = memory.BuildEntryAlloca(codegen.Types.Lower(returnedArray), varDecl.Name);
			Function.VariableTypes[varDecl.Name] = returnedArray;
			cleanup.InstallArrayOwner(Function, varDecl.Name, returnedArray, payload, state);
			return;
		}

		// Direct local struct moves, including invocation snapshots, must
		// retain field state rather than copy unavailable subobject bytes.
		if (BindingContext.TryGetCompatibilityDeclarationMove(varDecl, out var structMove)
			&& structMove is not null
			&& varDecl.Initializer is IdentifierExpressionSyntax or MemberAccessExpressionSyntax
			&& structMove.Equals(MovePathBuilder.TryBuild(varDecl.Initializer))
			&& structMove.ToFieldPathString() is { } structPath
			&& Function.VariableTypes.TryGetValue(structMove.Root, out var structSource) && structSource is StructTypeSymbol
			&& !Function.HeapAllocatedVars.Contains(structMove.Root)
			&& BindingContext.VariableSymbols.TryGetValue(varDecl, out var destination) && destination.Type is StructTypeSymbol structure
			&& cleanup.GetStructFieldStateCount(structure) > 0 && cleanup.HasStructFieldState(Function, structPath, structure))
		{
			var address = aggregates.GetFieldPointer(varDecl.Initializer).ptr;
			var (payload, state) = cleanup.StageStructOwner(Function, structPath, structure, address);
			Function.Locals[varDecl.Name] = memory.BuildEntryAlloca(codegen.Types.Lower(structure), varDecl.Name);
			Function.VariableTypes[varDecl.Name] = structure;
			cleanup.InstallStructOwner(Function, varDecl.Name, structure, payload, state);
			return;
		}

		// Record field-level source moves so projection-aware cleanup skips the moved-from field.
		if (BindingContext.TryGetCompatibilityDeclarationMove(varDecl, out var declarationMove) && declarationMove is not null)
		{
			if (declarationMove.Depth == 0)
			{
				if (Function.LiveFlags.ContainsKey(declarationMove.Root))
					cleanup.SetLiveFlag(Function, declarationMove.Root, false);
				// Whole-array moves transfer every live element. The source flags must be cleared
				// so its scope exit does not destroy values now owned by the destination.
				if (Function.VariableTypes.TryGetValue(declarationMove.Root, out var sourceType)
					&& sourceType is ArrayTypeSymbol sourceArray)
					cleanup.ClearAllElementFlags(Function, declarationMove.Root, sourceArray.Size);
			}
			else if (declarationMove.ToFieldPathString() is { } movedFieldPath)
			{
				cleanup.MarkFieldMoved(Function, movedFieldPath);
			}
		}

		TypeSymbol? typeSymbol = null;
		if (varDecl.Type is not null)
		{
			typeSymbol = codegen.BindingContext!.ResolveType(varDecl.Type);
		}

		// Handle References / Borrows
		if (varDecl.Type == "refvar" || varDecl.Type == "ref")
		{
			var val = EmitReferenceValue(varDecl.Initializer!);
			var valTy = expressionTypes.Resolve(varDecl.Initializer!);

			var innerType = valTy is PointerTypeSymbol ptrType ? ptrType.ReferencedType : valTy;
			var isMutable = varDecl.Type == "refvar";
			var pointerType = new PointerTypeSymbol(innerType, isMutable);

			var alloca = memory.BuildEntryAlloca(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), varDecl.Name);
			Function.Locals[varDecl.Name] = alloca;
			Function.VariableTypes[varDecl.Name] = pointerType;

			Builder.BuildStore(val, alloca);
			return;
		}

		if (varDecl.Initializer is HeapAllocationExpressionSyntax or HeapArrayAllocationExpressionSyntax)
		{
			EmitHeapVariableDeclaration(varDecl, varDecl.Initializer);
			return;
		}

		if (typeSymbol is not null)
		{
			var llvmType = codegen.Types.Lower(typeSymbol);
			var alloca = memory.BuildEntryAlloca(llvmType, varDecl.Name);
			Function.Locals[varDecl.Name] = alloca;
			Function.VariableTypes[varDecl.Name] = typeSymbol;

			// Runtime liveness flag: tracks whether this local currently owns a value that must
			// be destroyed. Initialized false; set true after a successful initializing store.
			var declaresOwned = cleanup.TypeRequiresDestruction(typeSymbol);
			if (declaresOwned)
				cleanup.GetOrCreateLiveFlag(Function, varDecl.Name);

			// Owned fixed arrays track liveness per element: each element starts Unavailable and
			// only becomes Live once actually initialized/moved into. Scope-exit cleanup and
			// element replacement consult these flags so uninitialized elements are never destroyed.
			if (declaresOwned && typeSymbol is ArrayTypeSymbol declaredArrayType)
				cleanup.GetOrCreateElementFlags(Function, varDecl.Name, declaredArrayType.Size);

			// Panic-safe zero-ing: a ResourceMove-style union local is pre-set to None so that if
			// a panic occurs while its constructor/initializer is still running, the unwinder (and
			// any tag-checked destructor) observes a None slot instead of uninitialized garbage.
			if (typeSymbol is UnionTypeSymbol zeroUnion && cleanup.UnionNeedsTagCheckedCleanup(zeroUnion))
			{
				var zeroNone = zeroUnion.NoneVariant is not null ? codegen.AggregateLayout.GetFieldIndex(zeroUnion, zeroUnion.NoneVariant.Name) : 0;
				var zeroTagPtr = codegen.GetUnionTagPointer(llvmType, alloca, "union_tag_ptr");
				Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, (ulong)zeroNone), zeroTagPtr);
			}

			// A bare Formatter local is not bound to any destination until it is configured by the
			// compiler. Null out the sink pair so writes through an unbound formatter are no-ops
			// instead of dereferencing uninitialized memory. The formatter pipeline guards every
			// write against the null sink pointer.
			if (typeSymbol is StructTypeSymbol { Name: "Formatter" } formatterStruct)
			{
				var formatterLayout = codegen.Types.Lower(formatterStruct);
				Builder.BuildStore(
					LLVMValueRef.CreateConstPointerNull(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0)),
					Builder.BuildGEP2(formatterLayout, alloca, new LLVMValueRef[]
					{
						LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
						LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0)
					}, "fmt_ctx_ptr"));
				Builder.BuildStore(
					LLVMValueRef.CreateConstPointerNull(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0)),
					Builder.BuildGEP2(formatterLayout, alloca, new LLVMValueRef[]
					{
						LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
						LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1)
					}, "fmt_sink_ptr"));
			}


			if (varDecl.Initializer is not null)
			{
				// Handle Null Initializers on Option Types (Lowers null to Option.None)
				if (varDecl.Initializer is NullLiteralExpressionSyntax && typeSymbol is UnionTypeSymbol optionUnion && optionUnion.IsOption)
				{
					// Null-Pointer Optimization: store flat nullptr (None == zero) instead of a tag.
					if (optionUnion.IsNpoEligible)
					{
						Builder.BuildStore(LLVMValueRef.CreateConstPointerNull(llvmType), alloca);
						return;
					}

					var fieldIndex = codegen.AggregateLayout.GetFieldIndex(optionUnion, "None");

					var tagPtr = codegen.GetUnionTagPointer(llvmType, alloca, "union_tag_ptr");
					Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, (ulong)fieldIndex), tagPtr);
					return;
				}

				var valTy = expressionTypes.Resolve(varDecl.Initializer);

				if (typeSymbol is SliceTypeSymbol && valTy is ArrayTypeSymbol)
				{
					var arrayPtr = emitExpression(varDecl.Initializer);
					var sliceVal = coercion.CoerceArrayToSlice(arrayPtr, valTy, (typeSymbol as SliceTypeSymbol)!);
					Builder.BuildStore(sliceVal, alloca);
					if (declaresOwned)
						cleanup.SetLiveFlag(Function, varDecl.Name, true);
					return;
				}

				if (varDecl.Initializer is StructInitializationExpressionSyntax structInit)
				{
					aggregates.EmitStructInitializationInPlace(structInit, alloca);
				}
				else if (varDecl.Initializer is ParenthesizedStructInitializerExpressionSyntax contextualInit)
				{
					aggregates.EmitParenthesizedStructInitializationInPlace(contextualInit, alloca);
				}
				else if (varDecl.Initializer is ArrayInitializationExpressionSyntax arrInit)
				{
					aggregates.EmitArrayInitializationInPlace(arrInit, alloca, (typeSymbol as ArrayTypeSymbol)!);
				}
				else if (varDecl.Initializer is ArrayReplicationExpressionSyntax arrRepl)
				{
					aggregates.EmitArrayReplicationInPlace(arrRepl, alloca, (typeSymbol as ArrayTypeSymbol)!);
				}
				else if (varDecl.Initializer is CallExpressionSyntax ctorCall && expressionTypes.IsConstructorCall(ctorCall, typeSymbol))
				{
					// 'var T v = T(args)': the constructor populates the variable's storage
					// in place via its implicit 'this' parameter; no value store follows.
					calls.Emit(ctorCall, alloca);
				}
				else
				{
					var value = typeSymbol is PointerTypeSymbol ? EmitReferenceValue(varDecl.Initializer) : emitExpression(varDecl.Initializer);
					var coerced = typeSymbol is not PointerTypeSymbol
						&& (varDecl.Initializer is MemberAccessExpressionSyntax or IndexExpressionSyntax)
						? coercion.CoerceReferenceToValue(value, expressionTypes.Resolve(varDecl.Initializer!))
						: value;
					if (BindingContext.TryGetResolvedValueConversion(varDecl, out var selectedConversion))
					{
						coerced = ApplySelectedNumericConversion(coerced, selectedConversion, "store_int_to_fp");
					}
					else
					{
						var initializerType = varDecl.Initializer is NullLiteralExpressionSyntax
							? typeSymbol
							: expressionTypes.Resolve(varDecl.Initializer!) ?? typeSymbol;
						coerced = coercion.CoerceIntegerToFloating(coerced, initializerType, typeSymbol, "store_int_to_fp");
						coerced = coercion.CoerceIntegerWidth(coerced, initializerType, typeSymbol);
						coerced = coercion.CoerceFloatWidth(coerced, initializerType, typeSymbol);
					}

					Builder.BuildStore(coerced, alloca);
				}

				if (declaresOwned)
				{
					cleanup.SetLiveFlag(Function, varDecl.Name, true);
					cleanup.InitializeFieldOwnership(Function, varDecl.Name, typeSymbol);
					// A fully-initialized owned fixed array (literal or replication) has every
					// element live; record that so scope-exit cleanup and replacement agree.
					if (typeSymbol is ArrayTypeSymbol initializedArrayType)
					{
						for (int elementIndex = 0; elementIndex < initializedArrayType.Size; elementIndex++)
							cleanup.SetElementFlag(Function, varDecl.Name, initializedArrayType.Size, elementIndex, true);
					}
				}
			}
			else if (declaresOwned)
			{
				// The finite struct's container exists, but none of its
				// resources are initialized. Reset every child flag on
				// each lexical activation, before any conditional store.
				if (cleanup.GetStructFieldStateCount(typeSymbol) > 0)
					cleanup.InitializeFieldOwnership(Function, varDecl.Name, typeSymbol, live: false);

				// Selected catch slots activate only on the selected edge.
				// Other owner families keep their existing root contract.
				cleanup.SetLiveFlag(Function, varDecl.Name, !BindingContext.IsSelectedCatchUninitializedSlot(varDecl));
			}
		}
		else
		{
			// Type Inference
			var valTy = expressionTypes.Resolve(varDecl.Initializer!);
			Function.VariableTypes[varDecl.Name] = valTy;

			var infersOwned = cleanup.TypeRequiresDestruction(valTy);
			if (infersOwned)
				cleanup.GetOrCreateLiveFlag(Function, varDecl.Name);

			if (varDecl.Initializer is CallExpressionSyntax ctorCall && expressionTypes.IsConstructorCall(ctorCall, valTy))
			{
				var llvmType = codegen.Types.Lower(valTy);
				var alloca = memory.BuildEntryAlloca(llvmType, varDecl.Name);
				Function.Locals[varDecl.Name] = alloca;

				// Panic-safe zero-ing for Unions initialized via Type Inference
				if (valTy is UnionTypeSymbol zeroUnion && cleanup.UnionNeedsTagCheckedCleanup(zeroUnion))
				{
					var zeroNone = zeroUnion.NoneVariant is not null ? codegen.AggregateLayout.GetFieldIndex(zeroUnion, zeroUnion.NoneVariant.Name) : 0;
					var zeroTagPtr = codegen.GetUnionTagPointer(llvmType, alloca, "union_tag_ptr");
					Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, (ulong)zeroNone), zeroTagPtr);
				}

				calls.Emit(ctorCall, alloca);
			}
			// Register Forwarding: If the aggregate is already allocated on the stack, forward its address
			// Safe tagged unions (like structs and raw unions) are emitted into a stack
			// temporary and represented by its address. Forward that address instead of
			// storing the pointer into the union slot; only NPO-eligible options lower to
			// a flat scalar value that must be stored directly.
			else if (valTy is StructTypeSymbol || valTy is ArrayTypeSymbol || valTy is UnionTypeSymbol { IsNpoEligible: false })
			{
				var val = emitExpression(varDecl.Initializer!);
				if (val.TypeOf.Kind == LLVMTypeKind.LLVMPointerTypeKind)
				{
					// Struct-init/ctor/sret-style expressions already return an alloca pointer:
					// forward it straight into Function.Locals so later GEPs/loads hit storage.
					Function.Locals[varDecl.Name] = val;
				}
				else
				{
					// Value-returning aggregates (e.g. typeof -> const System.Type value):
					// materialize into private storage; field access must GEP off a pointer.
					var llvmType = codegen.Types.Lower(valTy);
					var alloca = memory.BuildEntryAlloca(llvmType, varDecl.Name);
					Function.Locals[varDecl.Name] = alloca;
					Builder.BuildStore(val, alloca);
				}
			}
			else
			{
				var val = emitExpression(varDecl.Initializer!);
				var llvmType = codegen.Types.Lower(valTy);
				var alloca = memory.BuildEntryAlloca(llvmType, varDecl.Name);
				Function.Locals[varDecl.Name] = alloca;
				Builder.BuildStore(val, alloca);
			}

			if (infersOwned)
			{
				cleanup.SetLiveFlag(Function, varDecl.Name, true);
				cleanup.InitializeFieldOwnership(Function, varDecl.Name, valTy);
			}
		}
	}

	/// <summary>
	/// Prepares the destination before acquisition without exposing the
	/// new source binding during its own initializer. Current source
	/// projections admit only atomic publication; the backing and value
	/// flags therefore share storage. Physical reserve and publish remain
	/// distinct emission events.
	/// </summary>
	private void EmitHeapVariableDeclaration(VariableDeclarationSyntax declaration, ExpressionSyntax initializer)
	{
		var type = expressionTypes.Resolve(initializer);
		var layout = initializer is HeapAllocationExpressionSyntax
			? LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0) : codegen.Types.Lower(type);
		var storage = memory.BuildEntryAlloca(layout, declaration.Name);
		var activation = cleanup.GetOrCreateHeapActivation(Function, declaration.Name, independentPublication: false);

		emitHeapDeclaration(initializer, storage, () => cleanup.RecordHeapReservation(activation));

		Function.Locals[declaration.Name] = storage;
		Function.VariableTypes[declaration.Name] = type;
		Function.RegisterHeapOwner(declaration);
		cleanup.PublishHeapValue(activation);
	}

	/// <summary>
	/// Emits conditional control flow for an if/else statement and rejoins unterminated branches at a merge block.
	/// </summary>
	public void EmitIfStatement(IfStatementSyntax ifStmt)
	{
		var condition = emitExpression(ifStmt.Condition);

		var currentFunc = Builder.InsertBlock.Parent;
		var thenBlock = currentFunc.AppendBasicBlock("then");
		var elseBlock = currentFunc.AppendBasicBlock("else");
		var mergeBlock = currentFunc.AppendBasicBlock("ifend");

		Builder.BuildCondBr(condition, thenBlock, elseBlock);

		Builder.PositionAtEnd(thenBlock);
		if (ifStmt.Condition is IsPatternExpressionSyntax guard && BindingContext.GetUnboundCatchErrorOwner(guard) is { } errorOwner)
			cleanup.EmitScopeCleanup(Function, [errorOwner]);

		EmitStatement(ifStmt.ThenStatement);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
			Builder.BuildBr(mergeBlock);

		Builder.PositionAtEnd(elseBlock);
		if (ifStmt.Condition is IsPatternExpressionSyntax successGuard && BindingContext.GetDiscardedCatchSuccessOwner(successGuard) is { } successOwner)
			cleanup.EmitScopeCleanup(Function, [successOwner]);

		if (ifStmt.ElseClause is not null)
			EmitStatement(ifStmt.ElseClause.Body);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
			Builder.BuildBr(mergeBlock);

		Builder.PositionAtEnd(mergeBlock);
	}

	/// <summary>
	/// Emits a while loop, including labeled break/continue targets tracked by the current function context.
	/// </summary>
	public void EmitWhileStatement(WhileStatementSyntax whileStmt)
	{
		var currentFunc = Builder.InsertBlock.Parent;
		var prefix = !string.IsNullOrEmpty(whileStmt.Label) ? whileStmt.Label + "." : "";
		var condBlock = currentFunc.AppendBasicBlock(prefix + "whilecond");
		var bodyBlock = currentFunc.AppendBasicBlock(prefix + "whilebody");
		var endBlock = currentFunc.AppendBasicBlock(prefix + "whileend");

		var ctx = new LoopCodegenFrame(whileStmt.Label, endBlock, condBlock) { EnclosingBlockDepth = Function.LexicalBlocks.Count };
		Function.LoopContexts.Push(ctx);
		if (!string.IsNullOrEmpty(whileStmt.Label))
		{
			Function.LabeledBreaks.Push(new LabeledBreakCodegenFrame(whileStmt.Label!, endBlock) { EnclosingBlockDepth = ctx.EnclosingBlockDepth });
		}

		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(condBlock);
		var condition = emitExpression(whileStmt.Condition);
		Builder.BuildCondBr(condition, bodyBlock, endBlock);

		Builder.PositionAtEnd(bodyBlock);
		EmitStatement(whileStmt.Body);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			Builder.BuildBr(condBlock);
		}

		Function.LoopContexts.Pop();
		if (!string.IsNullOrEmpty(whileStmt.Label))
		{
			Function.LabeledBreaks.Pop();
		}

		Builder.PositionAtEnd(endBlock);
	}

	/// <summary>
	/// Emits a classic for loop while preserving the existing initializer, condition, increment, and label semantics.
	/// </summary>
	public void EmitForStatement(ForStatementSyntax forStmt)
	{
		EmitVariableDeclaration(forStmt.Initializer);
		var initializerScope = new List<string> { forStmt.Initializer.Name };
		Function.LexicalBlocks.Push(initializerScope);

		var currentFunc = Builder.InsertBlock.Parent;
		var prefix = !string.IsNullOrEmpty(forStmt.Label) ? forStmt.Label + "." : "";
		var condBlock = currentFunc.AppendBasicBlock(prefix + "forcond");
		var bodyBlock = currentFunc.AppendBasicBlock(prefix + "forbody");
		var incBlock = currentFunc.AppendBasicBlock(prefix + "forinc");
		var endBlock = currentFunc.AppendBasicBlock(prefix + "forend");

		var ctx = new LoopCodegenFrame(forStmt.Label, endBlock, incBlock) { EnclosingBlockDepth = Function.LexicalBlocks.Count };
		Function.LoopContexts.Push(ctx);
		if (!string.IsNullOrEmpty(forStmt.Label))
		{
			Function.LabeledBreaks.Push(new LabeledBreakCodegenFrame(forStmt.Label!, endBlock) { EnclosingBlockDepth = ctx.EnclosingBlockDepth });
		}

		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(condBlock);
		var condition = emitExpression(forStmt.Condition);
		Builder.BuildCondBr(condition, bodyBlock, endBlock);

		Builder.PositionAtEnd(bodyBlock);
		EmitStatement(forStmt.Body);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			Builder.BuildBr(incBlock);
		}

		Function.LoopContexts.Pop();
		if (!string.IsNullOrEmpty(forStmt.Label))
			Function.LabeledBreaks.Pop();

		Builder.PositionAtEnd(incBlock);
		EmitExpressionStatement(forStmt.Increment);
		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(endBlock);
		EmitNormalScopeCleanup(initializerScope.Where(Function.LiveFlags.ContainsKey).ToArray(), [forStmt.Initializer]);
		Function.LexicalBlocks.Pop();
	}

	/// <summary>
	/// Selects the existing foreach lowering strategy for arrays, slices, or protocol-style enumerators.
	/// </summary>
	public void EmitForEachStatement(ForEachStatementSyntax fe)
	{
		var rawCollectionType = expressionTypes.Resolve(fe.Collection);
		var underlyingCollectionType = rawCollectionType;
		if (underlyingCollectionType is PointerTypeSymbol colPtr)
		{
			underlyingCollectionType = colPtr.ReferencedType;
		}

		var itemTypeName = fe.ItemTypeName;
		var itemType = itemTypeName is not null
			? BindingContext.ResolveType(itemTypeName)
				?? throw new InvalidOperationException($"Foreach emission requires unresolved item type '{itemTypeName}'.")
			: underlyingCollectionType switch
			{
				ArrayTypeSymbol collectionArray => collectionArray.ElementType,
				SliceTypeSymbol collectionSlice => collectionSlice.ElementType,
				_ => throw new InvalidOperationException($"Foreach emission requires an item type for collection '{underlyingCollectionType.Name}'."),
			};

		var currentFunc = Builder.InsertBlock.Parent;
		var prefix = !string.IsNullOrEmpty(fe.Label) ? fe.Label + "." : "";

		if (underlyingCollectionType is ArrayTypeSymbol arrayType)
		{
			EmitForEachArray(fe, arrayType, itemType, currentFunc, prefix);
		}
		else if (underlyingCollectionType is SliceTypeSymbol sliceType)
		{
			EmitForEachSlice(fe, sliceType, itemType, currentFunc, prefix);
		}
		else
		{
			EmitForEachEnumerator(fe, underlyingCollectionType, itemType, currentFunc, prefix);
		}
	}

	/// <summary>
	/// Emits indexed foreach iteration over a fixed-size array and materializes either value or reference bindings.
	/// </summary>
	private void EmitForEachArray(ForEachStatementSyntax fe, ArrayTypeSymbol arrayType, TypeSymbol itemType, LLVMValueRef currentFunc, string prefix)
	{
		var (collectionAlloca, _, _, _) = aggregates.GetFieldPointer(fe.Collection);

		var counterAlloca = memory.BuildEntryAlloca(LLVMTypeRef.Int32, "__fe_i");
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0), counterAlloca);

		var itemSlotTy = fe.IsReferenceBinding ? LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0) : codegen.Types.Lower(itemType);
		var itemAlloca = memory.BuildEntryAlloca(itemSlotTy, fe.ItemName);
		Function.Locals[fe.ItemName] = itemAlloca;
		Function.VariableTypes[fe.ItemName] = fe.IsReferenceBinding ? new PointerTypeSymbol(itemType, isMutable: fe.BindingKind == ForEachVariableKind.RefVar) : itemType;

		var condBlock = currentFunc.AppendBasicBlock(prefix + "fecond");
		var bodyBlock = currentFunc.AppendBasicBlock(prefix + "febody");
		var incBlock = currentFunc.AppendBasicBlock(prefix + "feinc");
		var endBlock = currentFunc.AppendBasicBlock(prefix + "feend");

		var ctx = new LoopCodegenFrame(fe.Label, endBlock, incBlock) { EnclosingBlockDepth = Function.LexicalBlocks.Count };
		Function.LoopContexts.Push(ctx);
		if (!string.IsNullOrEmpty(fe.Label))
			Function.LabeledBreaks.Push(new LabeledBreakCodegenFrame(fe.Label!, endBlock) { EnclosingBlockDepth = ctx.EnclosingBlockDepth });

		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(condBlock);
		var iVal = Builder.BuildLoad2(LLVMTypeRef.Int32, counterAlloca, "__fe_i_val");
		var length = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, (ulong)arrayType.Size);
		var cmp = Builder.BuildICmp(LLVMIntPredicate.LLVMIntSLT, iVal, length, "__fe_cmp");
		Builder.BuildCondBr(cmp, bodyBlock, endBlock);

		Builder.PositionAtEnd(bodyBlock);
		var arrayLayout = codegen.Types.Lower(arrayType);
		var elemPtr = Builder.BuildGEP2(arrayLayout, collectionAlloca, new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0), iVal
		}, "__fe_elem_ptr");
		if (fe.IsReferenceBinding)
		{
			Builder.BuildStore(elemPtr, itemAlloca);
		}
		else
		{
			var elemVal = Builder.BuildLoad2(codegen.Types.Lower(itemType), elemPtr, "__fe_elem");
			Builder.BuildStore(elemVal, itemAlloca);
		}

		EmitStatement(fe.Body);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			Builder.BuildBr(incBlock);
		}

		Function.LoopContexts.Pop();
		if (!string.IsNullOrEmpty(fe.Label))
			Function.LabeledBreaks.Pop();

		Builder.PositionAtEnd(incBlock);
		var newI = Builder.BuildAdd(iVal, LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1), "__fe_new_i");
		Builder.BuildStore(newI, counterAlloca);
		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(endBlock);
	}

	/// <summary>
	/// Emits indexed foreach iteration over a slice using its existing pointer-and-length representation.
	/// </summary>
	private void EmitForEachSlice(ForEachStatementSyntax fe, SliceTypeSymbol sliceType, TypeSymbol itemType, LLVMValueRef currentFunc, string prefix)
	{
		var (collectionAlloca, _, _, _) = aggregates.GetFieldPointer(fe.Collection);
		var sliceLayout = codegen.Types.Lower(sliceType);

		var lenPtrField = Builder.BuildGEP2(sliceLayout, collectionAlloca, new LLVMValueRef[]
		{
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1)
		}, "__fe_len_field");
		var length = Builder.BuildLoad2(LLVMTypeRef.Int32, lenPtrField, "__fe_len");

		var counterAlloca = memory.BuildEntryAlloca(LLVMTypeRef.Int32, "__fe_i");
		Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0), counterAlloca);

		var itemSlotTy = fe.IsReferenceBinding ? LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0) : codegen.Types.Lower(itemType);
		var itemAlloca = memory.BuildEntryAlloca(itemSlotTy, fe.ItemName);
		Function.Locals[fe.ItemName] = itemAlloca;
		Function.VariableTypes[fe.ItemName] = fe.IsReferenceBinding ? new PointerTypeSymbol(itemType, isMutable: fe.BindingKind == ForEachVariableKind.RefVar) : itemType;

		var condBlock = currentFunc.AppendBasicBlock(prefix + "fecond");
		var bodyBlock = currentFunc.AppendBasicBlock(prefix + "febody");
		var incBlock = currentFunc.AppendBasicBlock(prefix + "feinc");
		var endBlock = currentFunc.AppendBasicBlock(prefix + "feend");

		var ctx = new LoopCodegenFrame(fe.Label, endBlock, incBlock) { EnclosingBlockDepth = Function.LexicalBlocks.Count };
		Function.LoopContexts.Push(ctx);
		if (!string.IsNullOrEmpty(fe.Label))
			Function.LabeledBreaks.Push(new LabeledBreakCodegenFrame(fe.Label!, endBlock) { EnclosingBlockDepth = ctx.EnclosingBlockDepth });

		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(condBlock);
		var iVal = Builder.BuildLoad2(LLVMTypeRef.Int32, counterAlloca, "__fe_i_val");
		var cmp = Builder.BuildICmp(LLVMIntPredicate.LLVMIntSLT, iVal, length, "__fe_cmp");
		Builder.BuildCondBr(cmp, bodyBlock, endBlock);

		Builder.PositionAtEnd(bodyBlock);
		var arrPtrField = Builder.BuildGEP2(sliceLayout, collectionAlloca, new LLVMValueRef[] {
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0)
		}, "__fe_arr_field");
		var dataPtr = Builder.BuildLoad2(LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0), arrPtrField, "__fe_data_ptr");
		var elemLlvmTy = codegen.Types.Lower(itemType);
		var elemPtr = Builder.BuildGEP2(elemLlvmTy, dataPtr, new LLVMValueRef[] { iVal }, "__fe_elem_ptr");
		if (fe.IsReferenceBinding)
		{
			Builder.BuildStore(elemPtr, itemAlloca);
		}
		else
		{
			var elemVal = Builder.BuildLoad2(elemLlvmTy, elemPtr, "__fe_elem");
			Builder.BuildStore(elemVal, itemAlloca);
		}

		EmitStatement(fe.Body);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			Builder.BuildBr(incBlock);
		}

		Function.LoopContexts.Pop();
		if (!string.IsNullOrEmpty(fe.Label))
			Function.LabeledBreaks.Pop();

		Builder.PositionAtEnd(incBlock);
		var newI = Builder.BuildAdd(iVal, LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 1), "__fe_new_i");
		Builder.BuildStore(newI, counterAlloca);
		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(endBlock);
	}

	/// <summary>
	/// Emits foreach iteration through compiler-resolved GetEnumerator, MoveNext, and Current functions and performs enumerator cleanup afterward.
	/// </summary>
	private void EmitForEachEnumerator(ForEachStatementSyntax fe, TypeSymbol collectionType, TypeSymbol itemType, LLVMValueRef currentFunc, string prefix)
	{
		var (collectionAlloca, _, _, _) = aggregates.GetFieldPointer(fe.Collection);

		var enumeratorTypeName = fe.EnumeratorTypeName;
		var enumeratorType = enumeratorTypeName is not null ? BindingContext.ResolveType(enumeratorTypeName) : null;
		if (enumeratorType is null)
		{
			return;
		}

		var requiresDestruction = cleanup.TypeRequiresDestruction(enumeratorType);
		if (Function.StructuralIterators is { Count: > 0 }
			&& (Function.StructuralIterators?.GetValueOrDefault(requiresDestruction ? fe : fe.ExecutionOrigin ?? fe) is not { } contract
				|| !contract.MatchesSelection(fe) || !contract.Type.Equals(enumeratorType.Identity)
				|| contract.RequiresDestruction != requiresDestruction))
			throw new InvalidOperationException("Structural iterator does not match its verified cleanup contract.");

		var enumeratorLlvmType = codegen.Types.Lower(enumeratorType);

		var getEnumeratorName = fe.GetEnumeratorFunctionName;
		var moveNextName = fe.MoveNextFunctionName;
		var currentName = fe.CurrentFunctionName;
		if (getEnumeratorName is null || moveNextName is null || currentName is null)
		{
			return;
		}

		var getEnumeratorCallee = codegen.Globals[getEnumeratorName];
		var getEnumeratorFuncType = codegen.FunctionTypes[getEnumeratorName];
		var receiverType = LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0);
		var getEnumeratorResult = Builder.BuildCall2(getEnumeratorFuncType, getEnumeratorCallee, new LLVMValueRef[] { collectionAlloca }, "__fe_enum");

		var enumeratorAlloca = memory.BuildEntryAlloca(enumeratorLlvmType, "__fe_enumerator");
		Builder.BuildStore(getEnumeratorResult, enumeratorAlloca);

		// Register the hidden owner in the same lexical cleanup domain as
		// source locals, so returns and jumps past this loop discharge it.
		var iteratorScope = new List<string>();
		if (requiresDestruction)
		{
			var iteratorName = $"<foreach.iterator.{Function.Locals.Count}>";
			Function.Locals.Add(iteratorName, enumeratorAlloca);
			Function.VariableTypes.Add(iteratorName, enumeratorType);
			cleanup.SetLiveFlag(Function, iteratorName, true);
			cleanup.InitializeFieldOwnership(Function, iteratorName, enumeratorType);
			iteratorScope.Add(iteratorName);
		}
		Function.LexicalBlocks.Push(iteratorScope);

		var itemSlotTy = fe.IsReferenceBinding ? LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0) : codegen.Types.Lower(itemType);
		var itemAlloca = memory.BuildEntryAlloca(itemSlotTy, fe.ItemName);
		Function.Locals[fe.ItemName] = itemAlloca;
		Function.VariableTypes[fe.ItemName] = fe.IsReferenceBinding ? new PointerTypeSymbol(itemType, isMutable: fe.BindingKind == ForEachVariableKind.RefVar) : itemType;

		var condBlock = currentFunc.AppendBasicBlock(prefix + "fecond");
		var bodyBlock = currentFunc.AppendBasicBlock(prefix + "febody");
		var endBlock = currentFunc.AppendBasicBlock(prefix + "feend");

		var ctx = new LoopCodegenFrame(fe.Label, endBlock, condBlock) { EnclosingBlockDepth = Function.LexicalBlocks.Count };
		Function.LoopContexts.Push(ctx);
		if (!string.IsNullOrEmpty(fe.Label))
		{
			Function.LabeledBreaks.Push(new LabeledBreakCodegenFrame(fe.Label!, endBlock) { EnclosingBlockDepth = ctx.EnclosingBlockDepth });
		}

		Builder.BuildBr(condBlock);

		Builder.PositionAtEnd(condBlock);
		var moveNextCallee = codegen.Globals[moveNextName];
		var moveNextFuncType = codegen.FunctionTypes[moveNextName];
		var hasMore = Builder.BuildCall2(moveNextFuncType, moveNextCallee, new LLVMValueRef[] { enumeratorAlloca }, "__fe_has_more");
		Builder.BuildCondBr(hasMore, bodyBlock, endBlock);

		Builder.PositionAtEnd(bodyBlock);
		var currentCallee = codegen.Globals[currentName];
		var currentFuncType = codegen.FunctionTypes[currentName];
		var currentVal = Builder.BuildCall2(currentFuncType, currentCallee, new LLVMValueRef[] { enumeratorAlloca }, "__fe_current");
		if (fe.IsReferenceBinding)
		{
			Builder.BuildStore(currentVal, itemAlloca);
		}
		else if (fe.CurrentReturnsReference)
		{
			var derefVal = Builder.BuildLoad2(codegen.Types.Lower(itemType), currentVal, "__fe_current_val");
			Builder.BuildStore(derefVal, itemAlloca);
		}
		else
		{
			Builder.BuildStore(currentVal, itemAlloca);
		}

		EmitStatement(fe.Body);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			Builder.BuildBr(condBlock);
		}

		Function.LoopContexts.Pop();
		if (!string.IsNullOrEmpty(fe.Label))
		{
			Function.LabeledBreaks.Pop();
		}

		Builder.PositionAtEnd(endBlock);

		EmitExitedOwnerCleanup(ctx.EnclosingBlockDepth - 1);
		Function.LexicalBlocks.Pop();
	}

	/// <summary>
	/// Normal block and iteration completion uses the checked release set
	/// for the actual declarations. A for initializer shares a guarded
	/// common exit with breaks; an already discharged flag makes it a no-op.
	/// Unrepresented source scopes retain the compatibility cleanup.
	/// </summary>
	private void EmitNormalScopeCleanup(IReadOnlyList<string> locals, IEnumerable<VariableDeclarationSyntax> declarations)
	{
		var owners = declarations.Where(declaration => Function.HeapAllocatedVars.Contains(declaration.Name)).Reverse().ToArray();
		var plans = Function.NormalHeapScopeReleases;
		var identities = owners.Select(owner => owner.CleanupOrigin ?? owner).ToArray();
		var completion = identities.Select(owner => plans?.GetValueOrDefault(owner)).FirstOrDefault(plan => plan is not null);
		if (plans is null || completion is null)
		{
			cleanup.EmitScopeCleanup(Function, locals);
			return;
		}

		if (!identities.SequenceEqual(completion.Owners, ReferenceEqualityComparer.Instance)
			|| owners.Any(owner => !Function.MatchesHeapOwner(owner)
				|| !Function.Locals.ContainsKey(owner.Name) || !Function.LiveFlags.ContainsKey(owner.Name))
			|| completion.ReleasedBackings.Any(owner => !Function.MatchesHeapOwner(owner))
			|| completion.UnresolvedBackings.Any(owner => !Function.MatchesHeapOwner(owner)
				|| !identities.Contains(owner, ReferenceEqualityComparer.Instance))
			|| completion.UnresolvedBackings.Distinct(ReferenceEqualityComparer.Instance).Count() != completion.UnresolvedBackings.Count
			|| completion.UnresolvedBackings.Intersect(completion.ReleasedBackings, ReferenceEqualityComparer.Instance).Any()
			|| identities.Any(owner => !ReferenceEquals(plans.GetValueOrDefault(owner), completion)))
			throw new InvalidOperationException("Verified normal cleanup does not match acquired lexical owners.");

		var released = completion.ReleasedBackings.Select(owner => owner.Name).ToHashSet(StringComparer.Ordinal);
		var selected = locals.Where(name => !Function.HeapAllocatedVars.Contains(name) || released.Contains(name)).ToArray();
		if (!selected.Reverse().Where(released.Contains).SequenceEqual(completion.ReleasedBackings.Select(owner => owner.Name)))
			throw new InvalidOperationException("Verified normal cleanup does not match lexical storage order.");

		cleanup.EmitScopeCleanup(Function, selected);
	}

	/// <summary>
	/// Runs one checked intermediate edge before its next action, not
	/// inside the action or after its drain. The runtime flags also guard
	/// later compatibility cleanup on the same executed path.
	/// </summary>
	private void EmitRoutedHeapCleanup(VerifiedHeapCleanupBoundary boundary)
	{
		var names = boundary.Owners.Select(owner => owner.Name).ToArray();
		var active = Function.LexicalBlocks.SelectMany(block => block).ToHashSet(StringComparer.Ordinal);
		if (names.Distinct(StringComparer.Ordinal).Count() != names.Length
			|| names.Any(name => !active.Contains(name) || !Function.Locals.ContainsKey(name) || !Function.LiveFlags.ContainsKey(name))
			|| boundary.ReleasedBackings.Any(owner => !Function.MatchesHeapOwner(owner))
			|| !names.Where(Function.HeapAllocatedVars.Contains).SequenceEqual(boundary.ReleasedBackings.Select(owner => owner.Name)))
			throw new InvalidOperationException("Verified routed cleanup does not match acquired lexical owners.");

		var unresolved = boundary.UnresolvedBackings.Select(owner => owner.Name).ToHashSet(StringComparer.Ordinal);
		if (unresolved.Count != boundary.UnresolvedBackings.Count || names.Any(unresolved.Contains)
			|| boundary.UnresolvedBackings.Any(owner => !active.Contains(owner.Name) || !Function.MatchesHeapOwner(owner)
				|| !Function.HeapAllocatedVars.Contains(owner.Name) || !Function.Locals.ContainsKey(owner.Name)
				|| !Function.LiveFlags.ContainsKey(owner.Name)))
			throw new InvalidOperationException("Unresolved routed backing does not match acquired lexical owner storage.");

		cleanup.EmitScopeCleanup(Function, names.Reverse());
	}

	/// <summary>
	/// Discharges the flagged owners in exactly the exited lexical blocks.
	/// The target may retain a loop-lifetime owner until its common exit.
	/// Runtime flags preserve sibling paths and prevent a later return
	/// from destroying the same storage again.
	/// </summary>
	private void EmitExitedOwnerCleanup(int retainedDepth, SyntaxNode? jump = null)
	{
		var exited = Function.LexicalBlocks.Take(Function.LexicalBlocks.Count - retainedDepth).Reverse();
		var owners = exited.SelectMany(locals => locals).Where(Function.LiveFlags.ContainsKey).ToArray();
		if (jump is not null && Function.DirectHeapJumpReleases?.GetValueOrDefault(jump) is { } releases)
		{
			if (Function.DirectHeapJumpUnresolved is { } partial)
			{
				if (!partial.TryGetValue(jump, out var unresolved))
					throw new InvalidOperationException("Verified jump is missing its unresolved backing dispositions.");

				var active = Function.LexicalBlocks.SelectMany(block => block).ToHashSet(StringComparer.Ordinal);
				var names = unresolved.Select(owner => owner.Name).ToHashSet(StringComparer.Ordinal);
				if (names.Count != unresolved.Count || releases.Any(owner => names.Contains(owner.Name))
					|| unresolved.Any(owner => !active.Contains(owner.Name) || !Function.MatchesHeapOwner(owner)
						|| !Function.HeapAllocatedVars.Contains(owner.Name) || !Function.Locals.ContainsKey(owner.Name)
						|| !Function.LiveFlags.ContainsKey(owner.Name)))
					throw new InvalidOperationException("Unresolved jump backing does not match acquired lexical owner storage.");
			}

			EmitVerifiedJumpCleanup(owners, releases);
			return;
		}

		cleanup.EmitScopeCleanup(Function, owners);
	}

	/// <summary>
	/// Selects heap destruction from the checked edge, keeping ordinary
	/// value cleanup in lexical order. A for-break can also release the
	/// initializer here; its guarded common exit then has nothing to drop.
	/// </summary>
	private void EmitVerifiedJumpCleanup(IReadOnlyList<string> owners, IReadOnlyList<VariableDeclarationSyntax> releases)
	{
		var names = releases.Select(owner => owner.Name).ToHashSet(StringComparer.Ordinal);
		if (names.Count != releases.Count || releases.Any(owner => !Function.MatchesHeapOwner(owner))
			|| names.Any(name => !Function.HeapAllocatedVars.Contains(name)
			|| !Function.Locals.ContainsKey(name) || !Function.LiveFlags.ContainsKey(name)))
			throw new InvalidOperationException("Verified jump release has no acquired owner storage.");

		var selected = owners.Where(name => !Function.HeapAllocatedVars.Contains(name)).Concat(names).ToHashSet(StringComparer.Ordinal);
		var locals = Function.LexicalBlocks.Reverse().SelectMany(block => block).Where(selected.Contains).ToArray();
		if (locals.Length != selected.Count || !locals.Reverse().Where(names.Contains).SequenceEqual(releases.Select(owner => owner.Name)))
			throw new InvalidOperationException("Verified jump release does not match lexical storage order.");

		cleanup.EmitScopeCleanup(Function, locals);
	}

	/// <summary>
	/// Emits a branch for labeled or unlabeled break statements using the active switch/loop/labeled-block frames.
	/// </summary>
	public void EmitBreakStatement(BreakStatementSyntax brk)
	{
		// A labeled break targets the innermost matching labeled construct (labeled block or
		// labeled loop) in lexical descent order; both kinds are tracked on Function.LabeledBreaks.
		if (brk.TargetLabel is not null)
		{
			foreach (var target in Function.LabeledBreaks)
			{
				if (target.Label == brk.TargetLabel)
				{
					if (target.EnclosingBlockDepth is { } depth)
						EmitExitedOwnerCleanup(depth, brk);

					Builder.BuildBr(target.BreakBlock);
					return;
				}
			}
		}

		// An unlabeled break exits the innermost switch frame first (C-style); otherwise the
		// nearest loop. With no frame at all the statement was rejected by validation
		// (CVL1070/CVL1066), so there is nothing meaningful to lower.
		if (Function.SwitchBreaks.Count > 0)
		{
			var target = Function.SwitchBreaks.Peek();
			EmitExitedOwnerCleanup(target.EnclosingBlockDepth, brk);
			Builder.BuildBr(target.Target);
			return;
		}

		if (Function.LoopContexts.Count > 0)
		{
			var target = Function.LoopContexts.Peek();
			EmitExitedOwnerCleanup(target.EnclosingBlockDepth, brk);
			Builder.BuildBr(target.BreakBlock);
		}
	}

	/// <summary>
	/// Emits a branch to the appropriate loop continue target, honoring an optional loop label.
	/// </summary>
	public void EmitContinueStatement(ContinueStatementSyntax cont)
	{
		if (Function.LoopContexts.Count == 0)
			return;

		if (cont.Label is not null)
		{
			foreach (var ctx in Function.LoopContexts)
			{
				if (ctx.Label == cont.Label)
				{
					EmitExitedOwnerCleanup(ctx.EnclosingBlockDepth, cont);
					Builder.BuildBr(ctx.ContinueBlock);
					return;
				}
			}
		}

		var target = Function.LoopContexts.Peek();
		EmitExitedOwnerCleanup(target.EnclosingBlockDepth, cont);
		Builder.BuildBr(target.ContinueBlock);
	}

	/// <summary>
	/// Emits enum or union switch control flow while preserving promoted case bindings and resource-move cleanup behavior.
	/// </summary>
	public void EmitSwitchStatement(SwitchStatementSyntax sw)
	{
		var switchTargetType = expressionTypes.Resolve(sw.Expression);
		EnumTypeSymbol? enumTarget = null;
		if (switchTargetType is EnumTypeSymbol et)
		{
			enumTarget = et;
		}
		else if (switchTargetType is PointerTypeSymbol pt && pt.ReferencedType is EnumTypeSymbol pet)
		{
			enumTarget = pet;
		}

		if (enumTarget is not null)
		{
			var value = emitExpression(sw.Expression);
			EmitEnumSwitch(sw, enumTarget, value);
			return;
		}

		var (targetVal, unionType, _, _) = aggregates.GetFieldPointer(sw.Expression);
		var isRefTarget = expressionTypes.Resolve(sw.Expression) is PointerTypeSymbol;
		var isMutableRef = expressionTypes.Resolve(sw.Expression) is PointerTypeSymbol ptrSymbol && ptrSymbol.IsMutable; // Capture original reference mutability

		if (unionType is PointerTypeSymbol ptr)
		{
			unionType = ptr.ReferencedType;
		}

		var unionLayout = codegen.Types.Lower(unionType);
		var isNpo = unionType is UnionTypeSymbol npoUt && npoUt.IsNpoEligible;

		// 1. Load the discriminator: for NPO unions this is the flat pointer value
		//    itself (None = null); for tagged unions it is the i8 tag after the payload.
		LLVMValueRef discriminator;
		if (isNpo)
		{
			discriminator = Builder.BuildLoad2(unionLayout, targetVal, "flat_ptr_val");
		}
		else
		{
			var tagPtr = codegen.GetUnionTagPointer(unionLayout, targetVal, "tag_ptr");
			discriminator = Builder.BuildLoad2(LLVMTypeRef.Int8, tagPtr, "tag_val");
		}

		var currentFunc = Builder.InsertBlock.Parent;
		var endBlock = currentFunc.AppendBasicBlock("sw_end");
		var nextCheckBlock = Builder.InsertBlock;
		Function.SwitchBreaks.Push((endBlock, Function.LexicalBlocks.Count));

		try
		{
			foreach (var c in sw.Cases)
			{
				Builder.PositionAtEnd(nextCheckBlock);

				if (c.IsDefault || c.VariantName == "_")
				{
					var bodyBlock = currentFunc.AppendBasicBlock("default_body");
					Builder.BuildBr(bodyBlock);

					Builder.PositionAtEnd(bodyBlock);
					EmitSwitchCaseBody(c, targetVal, unionType, "", isDefault: true, isRefTarget, isMutableRef);
					if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
						Builder.BuildBr(endBlock);

					break;
				}
				else
				{
					var unionTypeSym = unionType as UnionTypeSymbol;
					var fieldIndex = codegen.AggregateLayout.GetFieldIndex(unionTypeSym!, c.VariantName);

					var caseBodyBlock = currentFunc.AppendBasicBlock($"case_{c.VariantName}_body");
					nextCheckBlock = currentFunc.AppendBasicBlock($"case_{c.VariantName}_next");

					LLVMValueRef cond;
					if (isNpo)
					{
						// NPO: Some (payload) matches non-null; None (void) matches null.
						var isNone = unionTypeSym!.Fields[fieldIndex].IsVoidVariant;
						var nullConst = LLVMValueRef.CreateConstPointerNull(unionLayout);
						cond = isNone
							? Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, discriminator, nullConst, "npo_is_none")
							: Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, discriminator, nullConst, "npo_is_some");
					}
					else
					{
						cond = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, discriminator, LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, (ulong)fieldIndex), "tag_match");
					}

					Builder.BuildCondBr(cond, caseBodyBlock, nextCheckBlock);

					Builder.PositionAtEnd(caseBodyBlock);
					EmitSwitchCaseBody(c, targetVal, unionType, c.VariantName, isDefault: false, isRefTarget, isMutableRef);
					if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
						Builder.BuildBr(endBlock);
				}
			}
		}
		finally
		{
			Function.SwitchBreaks.Pop();
		}

		Builder.PositionAtEnd(nextCheckBlock);
		if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			Builder.BuildBr(endBlock);
		}

		Builder.PositionAtEnd(endBlock);
	}

	/// <summary>
	/// Emits the compare chain for an enum switch and traps when execution reaches an exhaustive switch without a default arm.
	/// </summary>
	private void EmitEnumSwitch(SwitchStatementSyntax sw, EnumTypeSymbol enumTarget, LLVMValueRef value)
	{
		var storageTy = codegen.Types.Lower(enumTarget);
		var currentFunc = Builder.InsertBlock.Parent;
		var endBlock = currentFunc.AppendBasicBlock("sw_end");
		var nextCheckBlock = Builder.InsertBlock;
		var hasDefault = false;
		Function.SwitchBreaks.Push((endBlock, Function.LexicalBlocks.Count));

		try
		{
			foreach (var c in sw.Cases)
			{
				Builder.PositionAtEnd(nextCheckBlock);

				if (c.IsDefault || c.VariantName == "_")
				{
					hasDefault = true;
					var bodyBlock = currentFunc.AppendBasicBlock("default_body");
					Builder.BuildBr(bodyBlock);

					Builder.PositionAtEnd(bodyBlock);
					EmitBlock(new BlockStatementSyntax(c.Span, c.Body));
					if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
						Builder.BuildBr(endBlock);

					break;
				}
				else
				{
					var variant = enumTarget.FindVariant(c.VariantName) ?? enumTarget.Variants[0];

					var caseBodyBlock = currentFunc.AppendBasicBlock($"enum_case_{c.VariantName}_body");
					nextCheckBlock = currentFunc.AppendBasicBlock($"enum_case_{c.VariantName}_next");

					var cond = Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, value,
						LLVMValueRef.CreateConstInt(storageTy, unchecked((ulong)variant.Value)), "enum_switch_match");
					Builder.BuildCondBr(cond, caseBodyBlock, nextCheckBlock);

					Builder.PositionAtEnd(caseBodyBlock);
					EmitBlock(new BlockStatementSyntax(c.Span, c.Body));
					if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
						Builder.BuildBr(endBlock);
				}
			}
		}
		finally
		{
			Function.SwitchBreaks.Pop();
		}

		Builder.PositionAtEnd(nextCheckBlock);
		if (!hasDefault)
		{
			emitTrapDefault();
		}
		else if (Builder.InsertBlock.Terminator.Handle == IntPtr.Zero)
		{
			Builder.BuildBr(endBlock);
		}

		Builder.PositionAtEnd(endBlock);
	}

	/// <summary>
	/// Materializes an optional union payload binding for a switch case and emits the case body.
	/// </summary>
	private void EmitSwitchCaseBody(SwitchCaseSyntax c, LLVMValueRef targetVal, TypeSymbol unionType, string variantName, bool isDefault, bool isRefTarget, bool isMutableRef)
	{
		var unionTypeSym = unionType as UnionTypeSymbol;

		if (c.VariableName is not null && !isDefault)
		{
			var fieldIndex = codegen.AggregateLayout.GetFieldIndex(unionTypeSym!, variantName);
			var field = unionTypeSym.Fields[fieldIndex];
			var isNpo = unionTypeSym.IsNpoEligible;

			LLVMValueRef payloadPtr;
			LLVMValueRef castPtr;
			if (isNpo)
			{
				// NPO: the payload IS the flat pointer slot itself (no tagged-union GEP, no bitcast).
				payloadPtr = targetVal;
				castPtr = targetVal;
			}
			else
			{
				var unionLayout = codegen.Types.Lower(unionType);
				payloadPtr = codegen.GetUnionPayloadPointer(unionLayout, targetVal, "union_payload_ptr");

				castPtr = Builder.BuildBitCast(payloadPtr, LLVMTypeRef.CreatePointer(codegen.Types.Lower(field.Type), 0), "payload_cast_ptr");
			}

			// Structurally mirror the target reference mutability. For NPO the payload is
			// already the inner reference, so the promoted variable is that same reference.
			var varType = isNpo ? field.Type : (isRefTarget ? new PointerTypeSymbol(field.Type, isMutable: isMutableRef) : field.Type);

			var alloca = Builder.BuildAlloca(codegen.Types.Lower(varType), c.VariableName);
			Function.Locals[c.VariableName] = alloca;
			Function.VariableTypes[c.VariableName] = varType;

			if (isNpo)
			{
				// NPO: the promoted variable holds the inner reference itself (the flat pointer
				// value), regardless of whether the target was taken by ref or by value.
				var val = Builder.BuildLoad2(codegen.Types.Lower(field.Type), targetVal, "flat_payload_val");
				Builder.BuildStore(val, alloca);
			}
			else if (isRefTarget)
			{
				Builder.BuildStore(castPtr, alloca);
			}
			else
			{
				var val = Builder.BuildLoad2(codegen.Types.Lower(field.Type), castPtr, "payload_val");
				Builder.BuildStore(val, alloca);

				// By-value switch over a ResourceMove-style union moves the payload into the case
				// binding (the sole owner now); reset the source slot to None so its own tag-checked
				// cleanup cannot drop the same resource a second time.
				if (cleanup.UnionNeedsTagCheckedCleanup(unionTypeSym!))
				{
					var srcLayout = codegen.Types.Lower(unionType);
					var srcTagPtr = codegen.GetUnionTagPointer(srcLayout, targetVal, "move_src_tag_ptr");
					var moveNoneIdx = unionTypeSym.NoneVariant is not null ? codegen.AggregateLayout.GetFieldIndex(unionTypeSym, unionTypeSym.NoneVariant.Name) : 0;
					Builder.BuildStore(LLVMValueRef.CreateConstInt(LLVMTypeRef.Int8, (ulong)moveNoneIdx), srcTagPtr);
				}
			}
		}

		EmitBlock(new BlockStatementSyntax(c.Span, c.Body));
	}

	/// <summary>
	/// Returns whether a syntax node ends in an explicit return according to the existing
	/// block-termination rule used by function and lexical-block emission.
	/// </summary>
	public static bool EndsWithReturn(SyntaxNode syntax) => syntax switch
	{
		BlockStatementSyntax block => block.Statements.Count > 0 && block.Statements[^1] is ReturnStatementSyntax,
		LabeledBlockStatementSyntax labeled => labeled.Body.Statements.Count > 0 && labeled.Body.Statements[^1] is ReturnStatementSyntax,
		ReturnStatementSyntax => true,
		_ => false,
	};

}
