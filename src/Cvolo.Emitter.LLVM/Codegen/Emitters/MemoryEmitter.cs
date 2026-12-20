using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Emits low-level LLVM memory operations shared by higher-level code generation components.
/// </summary>
/// <remarks>
/// This emitter intentionally contains only storage mechanics. It does not decide Cvolo expression
/// semantics, aggregate initialization rules, ownership, or native ABI classification. Higher-level
/// emitters choose what must be allocated or cleared and delegate the corresponding LLVM operations
/// here.
/// </remarks>
/// <remarks>
/// Creates a memory emitter backed by the module-lifetime LLVM context.
/// </remarks>
/// <param name="codegen">Shared LLVM and module state for the current emission run.</param>
internal sealed class MemoryEmitter(CodegenContext codegen)
{
	private LLVMBuilderRef Builder => codegen.Builder;

	/// <summary>
	/// Allocates unmanaged storage large enough for one value using the authoritative planned
	/// object size.
	/// </summary>
	/// <param name="byteCount">Planned object size in bytes, including target padding.</param>
	/// <param name="name">IR name assigned to the emitted allocation call.</param>
	/// <returns>The raw pointer returned by <c>malloc</c>.</returns>
	public LLVMValueRef AllocateHeap(long byteCount, string name = "heap_alloc")
	{
		var allocationSize = LLVMValueRef.CreateConstInt(
			LLVMTypeRef.Int64,
			(ulong)Math.Max(1, byteCount));

		var mallocFunc = codegen.Globals["malloc"];
		var mallocType = codegen.FunctionTypes["malloc"];
		return Builder.BuildCall2(mallocType, mallocFunc, new LLVMValueRef[] { allocationSize }, name);
	}

	/// <summary>
	/// Allocates unmanaged storage for a runtime number of elements using the authoritative planned
	/// element size. The element size is materialized as a plain integer constant so the
	/// total-size multiplication never folds into an unsupported LLVM constant expression.
	/// </summary>
	/// <param name="elementByteSize">Planned element size in bytes, including target padding.</param>
	/// <param name="elementCount">Runtime element count produced by expression emission.</param>
	/// <param name="name">IR name assigned to the emitted allocation call.</param>
	/// <returns>The raw pointer returned by <c>malloc</c>.</returns>
	public LLVMValueRef AllocateHeapArray(long elementByteSize, LLVMValueRef elementCount, string name = "heap_arr_alloc")
	{
		var count64 = Builder.BuildZExt(elementCount, LLVMTypeRef.Int64, "count_64");

		var elementSize64 = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int64, (ulong)elementByteSize);
		var totalSize = Builder.BuildMul(count64, elementSize64, "total_alloc_size");

		var mallocFunc = codegen.Globals["malloc"];
		var mallocType = codegen.FunctionTypes["malloc"];
		return Builder.BuildCall2(mallocType, mallocFunc, new LLVMValueRef[] { totalSize }, name);
	}

	/// <summary>
	/// Allocates storage for a compiler-generated node that has no semantic source type.
	/// </summary>
	/// <remarks>
	/// The defer-registration node built by the legacy source adapter is synthesized from capture
	/// types and cleanup masks rather than a Cvolo declaration, so it has no authoritative layout
	/// plan yet. This transitional query reads the module data layout and disposes the borrowed
	/// target data. It is owned by the source-adapter defer lowering and retires at the 11.8
	/// verified-module cutover, when the node receives a prepared layout receipt or is sized from
	/// planned capture facts.
	/// </remarks>
	/// <param name="nodeType">Synthetic LLVM type of the compiler-generated node.</param>
	/// <param name="name">IR name assigned to the emitted allocation call.</param>
	/// <returns>The raw pointer returned by <c>malloc</c>.</returns>
	public unsafe LLVMValueRef AllocateSyntheticHeap(LLVMTypeRef nodeType, string name = "synthetic_heap")
	{
		var targetData = LLVMTargetDataRef.FromStringRepresentation(codegen.Module.DataLayout);
		long byteCount;
		try
		{
			byteCount = (long)targetData.StoreSizeOfType(nodeType);
		}
		finally
		{
			LLVMSharp.Interop.LLVM.DisposeTargetData(targetData);
		}

		var allocationSize = LLVMValueRef.CreateConstInt(LLVMTypeRef.Int64, (ulong)Math.Max(1, byteCount));

		var mallocFunc = codegen.Globals["malloc"];
		var mallocType = codegen.FunctionTypes["malloc"];
		return Builder.BuildCall2(mallocType, mallocFunc, new LLVMValueRef[] { allocationSize }, name);
	}

	/// <summary>
	/// Emits an alloca in the entry block of the current function, then restores the builder's
	/// original insertion point.
	/// </summary>
	/// <param name="type">LLVM type of the stack slot.</param>
	/// <param name="name">IR name assigned to the alloca.</param>
	/// <returns>The pointer produced by the entry-block alloca.</returns>
	public LLVMValueRef BuildEntryAlloca(LLVMTypeRef type, string name)
	{
		var currentBlock = Builder.InsertBlock;
		var currentFunc = currentBlock.Parent;
		var entryBlock = currentFunc.EntryBasicBlock;

		if (entryBlock.FirstInstruction.Handle != IntPtr.Zero)
			Builder.PositionBefore(entryBlock.FirstInstruction);
		else
			Builder.PositionAtEnd(entryBlock);

		var alloca = Builder.BuildAlloca(type, name);
		Builder.PositionAtEnd(currentBlock);
		return alloca;
	}

	/// <summary>
	/// Emits a store in the function entry block and restores the builder's original insertion
	/// point. Used for lazy ownership-flag initialization so the zero stores dominate every use
	/// and are not re-executed on loop backedges.
	/// </summary>
	public void BuildEntryStore(LLVMValueRef value, LLVMValueRef pointer)
	{
		var currentBlock = Builder.InsertBlock;
		var entryBlock = currentBlock.Parent.EntryBasicBlock;
		var restoreInsertionPoint = currentBlock.Handle != entryBlock.Handle;
		var terminator = entryBlock.Terminator;
		if (terminator.Handle != IntPtr.Zero)
			Builder.PositionBefore(terminator);
		else
			Builder.PositionAtEnd(entryBlock);

		Builder.BuildStore(value, pointer);
		if (restoreInsertionPoint)
			Builder.PositionAtEnd(currentBlock);
	}

	/// <summary>
	/// Clears a contiguous storage region through the module's existing runtime <c>memset</c>
	/// declaration.
	/// </summary>
	/// <param name="destination">Pointer to the first byte of the storage region.</param>
	/// <param name="byteCount">Number of bytes to clear; non-positive sizes emit no call.</param>
	public void ZeroMemory(LLVMValueRef destination, long byteCount)
	{
		if (byteCount <= 0)
			return;

		var memsetFunc = codegen.Globals["memset"];
		var memsetType = codegen.FunctionTypes["memset"];
		var destinationBytes = Builder.BuildBitCast(
			destination,
			LLVMTypeRef.CreatePointer(LLVMTypeRef.Int8, 0),
			"zero_dest");
		Builder.BuildCall2(memsetType, memsetFunc, new LLVMValueRef[]
		{
			destinationBytes,
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int32, 0),
			LLVMValueRef.CreateConstInt(LLVMTypeRef.Int64, (ulong)byteCount)
		}, "");
	}
}
