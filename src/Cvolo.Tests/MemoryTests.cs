using System.Diagnostics;
using System.Text.RegularExpressions;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Statements;
using Cvolo.Emitter.LLVM;
using Cvolo.Emitter.LLVM.Codegen;
using Cvolo.Emitter.LLVM.Codegen.Emitters;
using Cvolo.Syntax.Rewriters;
using Cvolo.Tests.Core;
using LLVMSharp.Interop;
using CompilerHarness = Cvolo.Tests.Shared.CompilerHarness;
using NativeToolchain = Cvolo.Tests.Shared.NativeToolchain;
using TestCases = Cvolo.Tests.Shared.TestCases;

namespace Cvolo.Tests;

public sealed class MemoryTests : CompilerTestBase
{
	[Theory]
	[InlineData("HeapRaii", "100")]
	[InlineData("VerifiedVoidHeapCleanup", "20\n10\n20\n30\n10\n40\n50\n50\n60")]
	[InlineData("VerifiedProtectedHeapCleanup", "30\n20\n40\n10\n1\n30\n20\n40\n10\n2\n60\n70\n50\n4\n60\n70\n50\n3\n90\n80")]
	[InlineData("VerifiedIndexedForeachCleanup", "61\n62\n63\n90\n12\n61\n62\n90\n11\n61\n62\n90\n12\n71\n72\n73\n91\n22\n71\n72\n91\n21\n71\n72\n91\n22")]
	[InlineData("VerifiedStructuralForeachCleanup", "61\n62\n63\n80\n90\n12\n61\n62\n80\n90\n11\n61\n62\n80\n90\n12\n80\n90\n12")]
	[InlineData("ExactStructuralForeachCleanup", "61\n62\n63\n90\n12\n61\n62\n90\n11\n61\n62\n90\n12\n90\n12")]
	[InlineData("PartialStructuralForeachCleanup", "12\n61\n62\n63\n90\n13\n12\n61\n62\n90\n13\n12\n61\n62\n90\n13\n12\n90\n13")]
	[InlineData("HeapFormationEventOrder", "42\n2\n2\n42")]
	[InlineData("BorrowMutable", "100")]
	[InlineData("MoveReassign", "20")]
	[InlineData("DynamicHeapArray", "Buffer 0: 10, Buffer 4: 50, Length: 5")]
	[InlineData("SizeOf", "Int: 4\nDouble: 8\nPoint: 8\nSlice: 16")]
	[InlineData("LayoutOperators", "PairSize: 8\nPairAlign: 4\nBOffset: 4\nLengthOffset: 4\nUnionOffset: 0")]
	[InlineData("AutoDestructor", "Disposing resource handle: 100\nDisposing resource handle: 200\nDone!")]
	public void Execution(string caseName, string expected)
	{
		var fileName = $"Memory/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Memory");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Detached aggregate and Result return payloads survive destruction
	/// of the independent heap owner on both normal and error returns.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DetachedResultsRetainVerifiedHeapCleanup(string optimization)
	{
		const string name = "VerifiedDetachedResultHeapCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("10\n11\n20\n21\n20\n30", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// An ordinary heap receiver must pass the allocation address rather
	/// than its pointer slot, independently of reference-return inference.
	/// The same extension also accepts stack storage and reference aliases.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void HeapReceiverUsesAllocationAddress(string optimization)
	{
		const string name = "HeapReceiverAddress";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("31\n42\n53\n31\n42\n53\n90", runStdout.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Heap backing is freed on actual loop exits rather than retained
	/// until function return or freed again by a later cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void HeapLoopLifetime(string optimization)
	{
		const string name = "BoundHeapLoops";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// The physical cleanup primitive must distinguish acquisition from
	/// publication, while atomic source owners retain a single guard.
	/// Repeated cleanup observes the same discharged runtime state.
	/// </summary>
	[Theory]
	[InlineData("atomic", 2, 2)]
	[InlineData("conditional", 4, 2)]
	[InlineData("reserved", 2, 0)]
	public void HeapCleanupGuardsPreserveIndependentState(string mode, int branches, int destructions)
	{
		var llvm = LLVMContextRef.Global;
		var module = llvm.CreateModuleWithName("heap_cleanup_guards");
		var builder = llvm.CreateBuilder();
		try
		{
			module.DataLayout = "e-p:64:64";
			var codegen = new CodegenContext(llvm, module, builder, new TargetLayout());
			var memory = new MemoryEmitter(codegen);
			var cleanup = new CleanupEmitter(codegen, memory);
			var markerType = LLVMTypeRef.CreateFunction(LLVMTypeRef.Void, Array.Empty<LLVMTypeRef>(), false);
			var destroy = module.AddFunction("destroy_value", markerType);
			var release = module.AddFunction("release_backing", markerType);
			var signature = LLVMTypeRef.CreateFunction(LLVMTypeRef.Void, new[] { LLVMTypeRef.Int1, LLVMTypeRef.Int1 }, false);
			var function = module.AddFunction("run", signature);
			builder.PositionAtEnd(function.AppendBasicBlock("entry"));
			var backing = memory.BuildEntryAlloca(LLVMTypeRef.Int1, "backing");
			builder.BuildStore(function.GetParam(0), backing);
			LLVMValueRef? value = null;
			if (mode == "atomic")
			{
				value = backing;
			}
			else if (mode == "conditional")
			{
				value = memory.BuildEntryAlloca(LLVMTypeRef.Int1, "published");
				builder.BuildStore(function.GetParam(1), value.Value);
			}

			for (var iteration = 0; iteration < 2; iteration++)
			{
				cleanup.EmitGuardedHeapCleanup(backing, value,
					() => builder.BuildCall2(markerType, destroy, Array.Empty<LLVMValueRef>(), ""),
					() => builder.BuildCall2(markerType, release, Array.Empty<LLVMValueRef>(), ""));
			}

			builder.BuildRetVoid();
			module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
			var ir = module.PrintToString();
			Assert.Equal(branches, Regex.Matches(ir, @"\bbr i1\b").Count);
			Assert.Equal(destructions, Regex.Matches(ir, @"\bcall void @destroy_value\(").Count);
			Assert.Equal(2, Regex.Matches(ir, @"\bcall void @release_backing\(").Count);
			Assert.Equal(2, Regex.Matches(ir, @"store i1 false, ptr %backing\b").Count);
			Assert.Equal(mode == "conditional" ? 2 : 0, Regex.Matches(ir, @"store i1 false, ptr %published\b").Count);

			if (mode == "conditional")
			{
				// Every acquired path reaches release; only the nested
				// publication branch can reach the destructor.
				Assert.Matches(@"heap_backing_live_do[^:]*:\s*(?:;[^\r\n]*)?\s*%[^\r\n]+ = load i1, ptr %published", ir);
				Assert.Matches(@"heap_value_live_after[^:]*:\s*(?:;[^\r\n]*)?\s*call void @release_backing\(", ir);
			}
		}
		finally
		{
			builder.Dispose();
			module.Dispose();
		}
	}

	/// <summary>
	/// Reserve, publish and transfer are separate physical events.
	/// Atomic owners reuse one flag, while split formation keeps the
	/// acquired backing available before publication.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void HeapActivationEventsUseRequiredPhysicalFlags(bool independent)
	{
		var llvm = LLVMContextRef.Global;
		var module = llvm.CreateModuleWithName("heap_activation_events");
		var builder = llvm.CreateBuilder();
		try
		{
			module.DataLayout = "e-p:64:64";
			var codegen = new CodegenContext(llvm, module, builder, new TargetLayout());
			var cleanup = new CleanupEmitter(codegen, new MemoryEmitter(codegen));
			var frame = new FunctionCodegenContext();
			var signature = LLVMTypeRef.CreateFunction(LLVMTypeRef.Void, Array.Empty<LLVMTypeRef>(), false);
			var function = module.AddFunction("run", signature);
			builder.PositionAtEnd(function.AppendBasicBlock("entry"));

			var activation = cleanup.GetOrCreateHeapActivation(frame, "owner", independent);
			Assert.Equal(!independent, activation.IsAtomic);
			Assert.Equal(activation, cleanup.GetOrCreateHeapActivation(frame, "owner", independent));
			Assert.Equal(independent ? 1 : 0, frame.IndependentBackingFlags.Count);

			var reserve = function.AppendBasicBlock("reserve");
			var publish = function.AppendBasicBlock("publish");
			var transfer = function.AppendBasicBlock("transfer");
			builder.BuildBr(reserve);
			builder.PositionAtEnd(reserve);
			cleanup.RecordHeapReservation(activation);
			builder.BuildBr(publish);
			builder.PositionAtEnd(publish);
			cleanup.PublishHeapValue(activation);
			builder.BuildBr(transfer);
			builder.PositionAtEnd(transfer);
			cleanup.TransferHeapBacking(frame, "owner");
			builder.BuildRetVoid();

			module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
			var ir = module.PrintToString();
			Assert.Equal(independent ? 2 : 1, Regex.Matches(ir, @"\balloca i1\b").Count);
			Assert.Equal(independent ? 1 : 0, Regex.Matches(ir, @"store i1 true, ptr %backing_owner\b").Count);
			Assert.Single(Regex.Matches(ir, @"store i1 true, ptr %live_owner\b").Cast<Match>());
			Assert.Equal(2, Regex.Matches(ir, @"store i1 false, ptr %live_owner\b").Count);
			Assert.Equal(independent ? 2 : 0, Regex.Matches(ir, @"store i1 false, ptr %backing_owner\b").Count);
		}
		finally
		{
			builder.Dispose();
			module.Dispose();
		}
	}

	/// <summary>
	/// Observe the physical allocation and release identities in the
	/// generated O0 program, independently of destructor output and MIR
	/// projection assertions. Only the test runtime symbols are renamed;
	/// the real CRT allocator still performs every allocation and release.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapLoops", "alloc 1\nfree 1\nalloc 2\nfree 2\nalloc 3\nfree 3\nalloc 4\nfree 4\nalloc 5\nfree 5\nalloc 6\nfree 6\nalloc 7\nfree 7\nalloc 8\nfree 8\nalloc 9\nfree 9\nalloc 10\nfree 10")]
	[InlineData("BoundHeapBody", "alloc 1\nalloc 2\nfree 2\nfree 1")]
	[InlineData("BoundHeapDestructor", "alloc 1\n42\nfree 1\n42")]
	[InlineData("VerifiedDetachedResultHeapCleanup", "alloc 1\n10\nfree 1\n11\nalloc 2\n20\nfree 2\n21\nalloc 3\n20\nfree 3\n30")]
	[InlineData("VerifiedVoidHeapCleanup", "alloc 1\nalloc 2\n20\nfree 2\n10\nfree 1\nalloc 3\nalloc 4\n20\nfree 4\n30\n10\nfree 3\nalloc 5\n40\nfree 5\nalloc 6\n50\nfree 6\nalloc 7\n50\nfree 7\nalloc 8\n60\nfree 8")]
	[InlineData("VerifiedProtectedHeapCleanup", "alloc 1\nalloc 2\nalloc 3\n30\nfree 3\n20\nfree 2\nalloc 4\n40\nfree 4\n10\nfree 1\n1\nalloc 5\nalloc 6\nalloc 7\n30\nfree 7\n20\nfree 6\nalloc 8\n40\nfree 8\n10\nfree 5\n2\nalloc 9\nalloc 10\n60\nfree 10\nalloc 11\n70\nfree 11\n50\nfree 9\n4\nalloc 12\nalloc 13\n60\nfree 13\nalloc 14\n70\nfree 14\n50\nfree 12\n3\nalloc 15\nalloc 16\n90\nfree 16\n80\nfree 15")]
	[InlineData("VerifiedIndexedForeachCleanup", "alloc 1\nalloc 2\n61\nfree 2\nalloc 3\n62\nfree 3\nalloc 4\n63\nfree 4\n90\nfree 1\n12\nalloc 5\nalloc 6\n61\nfree 6\nalloc 7\n62\nfree 7\n90\nfree 5\n11\nalloc 8\nalloc 9\n61\nfree 9\nalloc 10\n62\nfree 10\n90\nfree 8\n12\nalloc 11\nalloc 12\n71\nfree 12\nalloc 13\n72\nfree 13\nalloc 14\n73\nfree 14\n91\nfree 11\n22\nalloc 15\nalloc 16\n71\nfree 16\nalloc 17\n72\nfree 17\n91\nfree 15\n21\nalloc 18\nalloc 19\n71\nfree 19\nalloc 20\n72\nfree 20\n91\nfree 18\n22")]
	[InlineData("VerifiedStructuralForeachCleanup", "alloc 1\nalloc 2\n61\nfree 2\nalloc 3\n62\nfree 3\nalloc 4\n63\nfree 4\n80\n90\nfree 1\n12\nalloc 5\nalloc 6\n61\nfree 6\nalloc 7\n62\nfree 7\n80\n90\nfree 5\n11\nalloc 8\nalloc 9\n61\nfree 9\nalloc 10\n62\nfree 10\n80\n90\nfree 8\n12\nalloc 11\n80\n90\nfree 11\n12")]
	[InlineData("HeapFormationEventOrder", "alloc 1\n42\n2\nalloc 2\n2\nfree 2\n42\nfree 1")]
	[InlineData("DirectHeapReturnCleanup", "alloc 1\nalloc 2\nalloc 3\n90\nfree 3\nfree 2\n10\nalloc 4\nalloc 5\nalloc 6\n90\nfree 6\nfree 4\n20")]
	[InlineData("InferredTryHeapReturnCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n70\nfree 4\nalloc 5\n80\nfree 5\n90\nfree 3\nfree 2\n10\nalloc 6\nalloc 7\nalloc 8\nalloc 9\n70\nfree 9\nalloc 10\n80\nfree 10\n90\nfree 8\nfree 6\n20")]
	[InlineData("PartialOpaqueHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n11\nalloc 3\nalloc 4\n20\n91\nfree 4\n21\nalloc 5\nalloc 6\n20\nalloc 7\n81\nfree 7\n91\nfree 6\n21")]
	[InlineData("PartialOpaqueLexicalHeapCleanup", "alloc 1\n30\nalloc 2\nalloc 3\n61\nfree 3\n60\nfree 2\n31\nalloc 4\n30\nalloc 5\nalloc 6\n61\nfree 6\n60\nfree 5\nalloc 7\n70\nfree 7\nalloc 8\n70\nfree 8\nalloc 9\n70\nfree 9\n31\nalloc 10\n40\nalloc 11\n80\nfree 11\n41\nalloc 12\n40\nalloc 13\n80\nfree 13\n41")]
	[InlineData("PartialOpaqueForeachHeapCleanup", "alloc 1\nalloc 2\n10\nalloc 3\n61\nfree 3\nalloc 4\n62\nfree 4\nalloc 5\n63\nfree 5\n90\nfree 2\n11\nalloc 6\nalloc 7\n10\nalloc 8\n61\nfree 8\nalloc 9\n62\nfree 9\n90\nfree 7\n11\nalloc 10\nalloc 11\n20\nalloc 12\n71\nfree 12\nalloc 13\n72\nfree 13\nalloc 14\n73\nfree 14\n91\nfree 11\n21\nalloc 15\nalloc 16\n20\nalloc 17\n71\nfree 17\nalloc 18\n72\nfree 18\n91\nfree 16\n21")]
	[InlineData("PartialOpaqueProtectedHeapCleanup", "alloc 1\nalloc 2\n10\nalloc 3\nalloc 4\n80\nfree 4\n70\nfree 3\nalloc 5\n60\nfree 5\n90\nfree 2\n11\nalloc 6\nalloc 7\n10\nalloc 8\nalloc 9\n80\nfree 9\n70\nfree 8\nalloc 10\n60\nfree 10\n90\nfree 7\n11\nalloc 11\nalloc 12\n20\nalloc 13\n71\nfree 13\nalloc 14\n81\nfree 14\n91\nfree 12\n21\nalloc 15\nalloc 16\n20\nalloc 17\n81\nfree 17\n91\nfree 16\n21\nalloc 18\n30\nalloc 19\n72\nfree 19\n31\nalloc 20\n30\nalloc 21\nalloc 22\n73\nfree 22\n72\nfree 21\n31\nalloc 23\n30\nalloc 24\nalloc 25\n73\nfree 25\n72\nfree 24\n31")]
	[InlineData("NullableHeapReturnCleanup", "alloc 1\nalloc 2\nalloc 3\n90\nfree 3\n80\nfree 2\n10\nalloc 4\nalloc 5\nalloc 6\n90\nfree 6\n80\nfree 5\nfree 4\n0\nalloc 7\n70\nfree 7\n0")]
	[InlineData("InferredResultHeapReturnCleanup", "alloc 1\nalloc 2\nalloc 3\n90\nfree 3\n80\nfree 2\n10\nalloc 4\nalloc 5\nalloc 6\n90\nfree 6\n80\nfree 5\nfree 4\n0")]
	[InlineData("PartialOpaqueCallbackHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n20\nalloc 3\nalloc 4\n20\n80\nfree 4\n30\nalloc 5\nalloc 6\n30\n39\n70\nfree 6\n40")]
	[InlineData("IndependentHeapReleaseCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n90\nfree 3\n11\nalloc 4\nalloc 5\nalloc 6\n10\n90\nfree 6\n20\nalloc 7\nalloc 8\nalloc 9\n61\nfree 9\nalloc 10\n62\nfree 10\nalloc 11\n63\nfree 11\n91\nfree 8\n30\nalloc 12\nalloc 13\n40\nalloc 14\n71\nfree 14\nalloc 15\n72\nfree 15\nalloc 16\n73\nfree 16\n92\nfree 13\n41\nalloc 17\nalloc 18\n40\nalloc 19\n71\nfree 19\nalloc 20\n72\nfree 20\n92\nfree 18\n41\nalloc 21\nalloc 22\n50\nalloc 23\n81\nfree 23\nalloc 24\n82\nfree 24\n93\nfree 22\n50")]
	[InlineData("PartialOpaqueReceiverHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n10\nalloc 3\nalloc 4\n20\n80\nfree 4\n21\nalloc 5\nalloc 6\n30\n31\n70\nfree 6\n30")]
	[InlineData("PartialOpaqueLambdaHeapCleanup", "alloc 1\nalloc 2\n9\n90\nfree 2\n10\nalloc 3\nalloc 4\n19\n80\nfree 4\n20\nalloc 5\nalloc 6\n29\n70\nfree 6\n30\nalloc 7\nalloc 8\n39\n60\nfree 8\n40")]
	[InlineData("IsolatedOpaqueHeapReturnCleanup", "10\nalloc 1\nalloc 2\n90\nfree 2\n11\nalloc 3\n80\nfree 3\n20\nalloc 4\nalloc 5\n70\nfree 5\n21\nalloc 6\nalloc 7\n30\n60\nfree 7\n31\nalloc 8\nalloc 9\n40\n41\n50\nfree 9\n42")]
	[InlineData("DetachedSnapshotHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n11\nalloc 3\nalloc 4\n20\n30\n91\nfree 4\n31")]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "alloc 1\nalloc 2\n10\n90\nfree 2\n11\nalloc 3\nalloc 4\n20\n30\n91\nfree 4\n31")]
	[InlineData("NestedHeapScalarCleanup", "alloc 1\nalloc 2\n10\nfree 2\n11\nalloc 3\nalloc 4\n20\n30\nfree 4\n31")]
	[InlineData("ExactStructuralForeachCleanup", "alloc 1\nalloc 2\nalloc 3\n61\nfree 3\nalloc 4\n62\nfree 4\nalloc 5\n63\nfree 5\n90\nfree 2\n12\nalloc 6\nalloc 7\nalloc 8\n61\nfree 8\nalloc 9\n62\nfree 9\n90\nfree 7\n11\nalloc 10\nalloc 11\nalloc 12\n61\nfree 12\nalloc 13\n62\nfree 13\n90\nfree 11\n12\nalloc 14\nalloc 15\n90\nfree 15\n12")]
	[InlineData("PartialStructuralForeachCleanup", "alloc 1\nalloc 2\n12\nalloc 3\n61\nfree 3\nalloc 4\n62\nfree 4\nalloc 5\n63\nfree 5\n90\nfree 2\n13\nalloc 6\nalloc 7\n12\nalloc 8\n61\nfree 8\nalloc 9\n62\nfree 9\n90\nfree 7\n13\nalloc 10\nalloc 11\n12\nalloc 12\n61\nfree 12\nalloc 13\n62\nfree 13\n90\nfree 11\n13\nalloc 14\nalloc 15\n12\n90\nfree 15\n13")]
	[InlineData("ExternalOpaqueHeapCleanup", "alloc 1\nalloc 2\n20\n90\nfree 2\n10\nalloc 3\n20\n80\nfree 3\n21\nalloc 4\nalloc 5\n21\n70\nfree 5\n30\nalloc 6\nalloc 7\n40\n21\n60\nfree 7\n41")]
	[InlineData("PrivateBackingAccessCleanup", "alloc 1\nalloc 2\nalloc 3\n10\nfree 3\n90\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n20\n60\n71\nfree 6\n21\nalloc 7\nalloc 8\nalloc 9\n30\n90\nfree 9\nfree 8\n31\nalloc 10\nalloc 11\nalloc 12\n40\n50\n60\nfree 12\n41\nalloc 13\nalloc 14\n60\n82\nfree 14\n61\nalloc 15\nalloc 16\nalloc 17\n70\n91\n100\nfree 17\n71")]
	[InlineData("ScalarReferenceLocalCleanup", "alloc 1\nalloc 2\n10\n81\nfree 2\n11")]
	[InlineData("ExtensionHeapReturnCleanup", "alloc 1\nalloc 2\n90\nfree 2\n11\nalloc 3\nalloc 4\n21\n80\nfree 4\n22\n11\nalloc 5\nalloc 6\n70\nfree 6\n50")]
	[InlineData("GenericExtensionHeapReturnCleanup", "alloc 1\nalloc 2\n90\nfree 2\n10\nalloc 3\nalloc 4\n80\nfree 4\n20\nalloc 5\nalloc 6\n70\nfree 6\n30\nalloc 7\nalloc 8\n60\nfree 8\n40")]
	[InlineData("PrivateScalarArrayCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\nalloc 5\n40\n10\n63\n90\nfree 5\nfree 4\nfree 2\n11\nalloc 6\nalloc 7\nalloc 8\nalloc 9\nfree 9\n91\nfree 8\n20\nalloc 10\nalloc 11\nalloc 12\nalloc 13\nfree 13\n91\nfree 12\n30")]
	[InlineData("PrivateWholeObjectLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n111\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n61\n30\n141\nfree 8\nfree 6\nfree 5\n31\nalloc 9\nalloc 10\nalloc 11\nalloc 12\n91\n70\n100\nfree 12\nfree 10\n71")]
	[InlineData("PrivateReboundLoanCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n90\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n10\n90\nfree 8\nfree 7\nfree 6\n11\nalloc 9\nalloc 10\nalloc 11\nalloc 12\nalloc 13\n60\n40\n100\nfree 13\nfree 12\nfree 10\n41\nalloc 14\nalloc 15\nalloc 16\nalloc 17\nalloc 18\n130\n110\n150\nfree 18\nfree 17\nfree 15\n111\nalloc 19\nalloc 20\nalloc 21\nalloc 22\nalloc 23\n171\n160\n200\nfree 23\nfree 22\n161")]
	[InlineData("PrivateScalarLoanAccessCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n111\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n41\n30\n81\nfree 6\n31")]
	[InlineData("PrivateReturnedLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31\nalloc 7\nalloc 8\nalloc 9\nalloc 10\n50\n160\nfree 10\nfree 9\nfree 8\n51\nalloc 11\nalloc 12\nalloc 13\nalloc 14\n50\n170\nfree 14\nfree 13\nfree 12\n51\nalloc 15\nalloc 16\nalloc 17\nalloc 18\n100\n80\n210\nfree 18\n81")]
	[InlineData("PrivateReceiverLoanCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n120\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n51\n40\n161\nfree 8\nfree 7\n41")]
	[InlineData("PrivateFieldReborrowCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateDescriptorLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n117\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n129\nfree 6\n31")]
	[InlineData("PrivateNullableLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateUnionLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateEmptyScopeReleaseCleanup", "alloc 1\nalloc 2\nalloc 3\n40\n10\n90\nfree 2\n11")]
	[InlineData("PrivateJumpDispositionCleanup", "alloc 1\nalloc 2\nalloc 3\n40\nalloc 4\n70\nfree 4\nalloc 5\n41\nalloc 6\n71\nfree 6\n10\n90\nfree 2\n11")]
	[InlineData("PrivateRoutedDispositionCleanup", "alloc 1\nalloc 2\n10\nalloc 3\n40\nalloc 4\nalloc 5\n80\nfree 5\n70\nfree 4\nalloc 6\n60\nfree 6\n90\nfree 2\n11\nalloc 7\nalloc 8\n10\nalloc 9\n40\nalloc 10\nalloc 11\n80\nfree 11\n70\nfree 10\nalloc 12\n60\nfree 12\n90\nfree 8\n11")]
	[InlineData("PrivateUnresolvedRoutedCleanup", "alloc 1\nalloc 2\n10\nalloc 3\n40\nalloc 4\n80\nfree 4\nalloc 5\n60\nfree 5\n90\nfree 2\n11\nalloc 6\nalloc 7\n10\nalloc 8\n40\nalloc 9\n80\nfree 9\nalloc 10\n60\nfree 10\n90\nfree 7\n11")]
	[InlineData("PrivateConditionalDispositionCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n20\n90\nfree 3\n11\nalloc 4\nalloc 5\nalloc 6\n10\n20\n90\nfree 6\n21")]
	[InlineData("PrivatePredecessorDispositionCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n20\n90\nfree 3\n21\nalloc 4\nalloc 5\nalloc 6\n10\n20\n90\nfree 6\n11")]
	[InlineData("PrivateResultLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n117\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n129\nfree 6\n31")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n120\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n132\nfree 6\n31")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n142\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n40\n30\n164\nfree 8\nfree 6\n31")]
	[InlineData("PrivateDescriptorReplacementCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n142\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n40\n30\n164\nfree 8\nfree 6\n31")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\n10\n162\nfree 4\nfree 3\nfree 2\n11\nalloc 5\nalloc 6\nalloc 7\nalloc 8\n40\n30\n199\nfree 8\nfree 6\n31")]
	[InlineData("PrivateUnresolvedOnlyCleanup", "alloc 1\n10\n11")]
	[InlineData("PrivateErrorDispositionCleanup", "alloc 1\n10\nalloc 2\n40\nalloc 3\n72\nfree 3\n11\nalloc 4\n10\nalloc 5\n40\nalloc 6\nalloc 7\n73\nfree 7\n72\nfree 6\n11\nalloc 8\n10\nalloc 9\n40\nalloc 10\nalloc 11\n73\nfree 11\n72\nfree 10\n11")]
	public void HeapReturnReleasesPhysicalBackingExactlyOnce(string name, string expected)
	{
		AssertPhysicalBackingTrace(name, expected, "-O0");
	}

	/// <summary>
	/// Optimized emission preserves the exact observable destructor and
	/// value trace for two live owners returned through alternative paths,
	/// detached Result payloads, and nested ownership. Allocation pairs
	/// whose addresses do not escape are legally elided by the optimizer;
	/// the baseline route retains the exact physical allocator trace.
	/// </summary>
	[Theory]
	[InlineData("DirectHeapReturnCleanup", "-O3", "90\n10\n90\n20")]
	[InlineData("VerifiedDetachedResultHeapCleanup", "-O3", "10\n11\n20\n21\n20\n30")]
	[InlineData("InferredResultHeapReturnCleanup", "-O3", "90\n80\n10\n90\n80\n0")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("NestedHeapScalarCleanup", "-O3", "10\n11\n20\n30\n31")]
	public void OptimizedHeapReturnPreservesObservableTrace(string name, string optimization, string expected)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}

	private void AssertPhysicalBackingTrace(string name, string expected, string optimization)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, "--llvm", "--emit-ir", optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var irPath = GetCompilationArtifactPath(file, "obj", "Debug", name + ".ll");
		var ir = File.ReadAllText(irPath);
		Assert.Matches(@"\bcall\b[^\r\n]*@malloc\(", ir);
		// A release-free trace still instruments every free call. Its
		// exact runtime oracle rejects any premature physical release.
		if (expected.Split('\n').Any(line => line.StartsWith("free ", StringComparison.Ordinal)))
			Assert.Matches(@"\bcall\b[^\r\n]*@free\(", ir);

		// Rename the native declarations and their references together.
		// The uninstrumented compiler IR remains available for inspection.
		var tracedIr = Regex.Replace(ir, @"@malloc(?=\()", "@CvoloTestAlloc");
		tracedIr = Regex.Replace(tracedIr, @"@free(?=\()", "@CvoloTestFree");
		var tracedPath = GetCompilationArtifactPath(file, "obj", "Debug", "traced.ll");
		File.WriteAllText(tracedPath, tracedIr);

		var clang = NativeToolchain.FindClang();
		Assert.NotNull(clang);
		var binary = GetCompilationArtifactPath(file, "bin", "Debug", name + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));
		var start = new ProcessStartInfo
		{
			FileName = clang,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		foreach (var argument in new[] { "-O0", tracedPath, TestCases.PathOf("Memory/Fixtures/backing_trace.c"), "-o", binary })
		{
			start.ArgumentList.Add(argument);
		}

		if (OperatingSystem.IsWindows())
		{
			start.ArgumentList.Add("-Xlinker");
			start.ArgumentList.Add("/subsystem:console");
		}

		using var linker = Process.Start(start) ?? throw new InvalidOperationException("Cannot start native backing trace linker.");
		var link = CompilerHarness.ReadProcessResult(linker, $"Backing trace for '{file}'", TimeSpan.FromMinutes(2));
		AssertCompilationSucceeded(link.ExitCode, link.StdOut, link.StdErr, file);

		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// The two return edges select different backing owners. Every
	/// unrelated heap object is destroyed on both paths.
	/// </summary>
	[Theory]
	[InlineData("DirectHeapReturnCleanup", "-O0")]
	[InlineData("DirectHeapReturnCleanup", "-O3")]
	[InlineData("AliasHeapReturnCleanup", "-O0")]
	[InlineData("AliasHeapReturnCleanup", "-O3")]
	[InlineData("ProjectedHeapReturnCleanup", "-O0")]
	[InlineData("ProjectedHeapReturnCleanup", "-O3")]
	[InlineData("MutatedHeapReturnCleanup", "-O0")]
	[InlineData("MutatedHeapReturnCleanup", "-O3")]
	[InlineData("CalledHeapReturnCleanup", "-O0")]
	[InlineData("CalledHeapReturnCleanup", "-O3")]
	[InlineData("CallbackHeapReturnCleanup", "-O0")]
	[InlineData("CallbackHeapReturnCleanup", "-O3")]
	[InlineData("ComputedHeapReturnCleanup", "-O0")]
	[InlineData("ComputedHeapReturnCleanup", "-O3")]
	[InlineData("InferredHeapReturnCleanup", "-O0")]
	[InlineData("InferredHeapReturnCleanup", "-O3")]
	public void DirectHeapReturnDischargesUnrelatedOwners(string name, string optimization)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n10\n90\n20", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Normal block exit and returning branches release exactly their
	/// active unrelated allocations; a tagged absent result retains none.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void LexicalHeapReturnReleasesUnrelatedOwners(string optimization)
	{
		const string name = "LexicalHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("70\n90\n80\n10\n70\n80\n20\n60\n0", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Each evaluated reference retains its actual backing after rebind;
	/// the unrelated resource is released on every return.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ReboundHeapReturnReleasesUnrelatedOwners(string optimization)
	{
		const string name = "ReboundHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n20\n90\n10\n90\n20\n90\n20\n90\n10\n90\n20\n90\n10\n90\n20\n90\n10\n90\n20\n90\n10", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A scalar signature does not prove that an opaque transitive
	/// implementation preserves the backing of an evaluated argument.
	/// </summary>
	[Theory]
	[InlineData("CalledHeapReturnCleanup")]
	[InlineData("CallbackHeapReturnCleanup")]
	[InlineData("ComputedHeapReturnCleanup")]
	public void OpaqueHeapLoanCallHasNoExactTransferPlan(string fixture)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}

	/// <summary>
	/// A directly invoked closed callback needs its exact forwarding
	/// target and caller-local descriptor evidence, not just its type.
	/// </summary>
	[Fact]
	public void DirectCallbackBackingTransferRequiresVerifiedTarget()
	{
		var (_, context) = AnalyzeProject("Memory/DirectCallbackHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var selection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[function].Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirDelegateInvoke>());
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "Increment"));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.True(context.HasInferredHeapReturnPlan(opaque));
		var opaqueSelection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[opaque].Returns).Value;
		Assert.Equal("selected", Assert.Single(opaqueSelection.Backings).Name);
		Assert.Empty(opaqueSelection.ReleasedBackings!);

		var opaqueSource = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(opaque));
		var opaqueGraph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(opaqueSource, effects)).Body;
		Assert.Single(opaqueGraph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirDelegateInvoke>());
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(opaqueGraph, effects));
		var missingOpaque = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "Observe"));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(opaqueGraph, missingOpaque));
	}

	/// <summary>
	/// Heap return selection can consume closed scalar closure and
	/// readonly receiver effects without extending their escape rights.
	/// The exact owner survives while the unrelated owner is released.
	/// </summary>
	[Theory]
	[InlineData("NoCapture")]
	[InlineData("Snapshot")]
	[InlineData("MovedScalar")]
	[InlineData("BoundReceiver")]
	public void DirectCapturedCallbackUsesVerifiedBackingCleanup(string functionName)
	{
		var (_, context) = AnalyzeProject("Memory/CapturedCallbackHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var selection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[function].Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal(functionName == "BoundReceiver" ? "receiver,unrelated" : "unrelated", string.Join(",", selection.ReleasedBackings!.Select(owner => owner.Name)));

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirDelegateInvoke>());
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));

		foreach (var name in new[] { "Opaque", "Borrowed" })
		{
			var isolated = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
			Assert.True(context.HasInferredHeapReturnPlan(isolated));
			var isolatedSelection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[isolated].Returns).Value;
			Assert.Equal("selected", Assert.Single(isolatedSelection.Backings).Name);
			Assert.Empty(isolatedSelection.ReleasedBackings!);
		}
	}

	/// <summary>
	/// Concrete generic return plans preserve their canonical identity and
	/// independently select only the acquired backing returned to the caller.
	/// </summary>
	[Fact]
	public void GenericHeapReturnUsesConcreteVerifiedPlans()
	{
		var (_, context) = AnalyzeProject("Memory/GenericHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var declarations = context.MonomorphizedFunctionDecls.Where(declaration => context.GetGeneratedFunctionSymbol(declaration).Name.StartsWith("Build<", StringComparison.Ordinal)).ToArray();
		Assert.Equal(2, declarations.Length);
		var template = context.GenericFunctionTemplates["Build"];
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		foreach (var type in new[] { Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, Cvolo.Analysis.Symbols.Base.TypeSymbol.Long })
		{
			var symbol = context.MonomorphizedFunctions[$"Build<{type.Name}>"];
			var declaration = Assert.Single(declarations, candidate => ReferenceEquals(context.GetGeneratedFunctionSymbol(candidate), symbol));
			Assert.True(context.HasInferredHeapReturnPlan(declaration));
			var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(declaration));
			Assert.Equal(context.GetFunctionSpecializationKey(template, [type]), source.Body.Specialization);
			var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
			Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
			Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));
			var selection = Assert.Single(plans[declaration].Returns).Value;
			Assert.Equal("selected", Assert.Single(selection.Backings).Name);
			Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);
		}
	}

	/// <summary>
	/// Generated instance and associated bodies retain their exact selected
	/// symbol, revision and independent backing plan. The ordinary closed
	/// Marker call requires caller evidence again at the emission boundary.
	/// </summary>
	[Fact]
	public void GenericExtensionHeapReturnUsesConcreteVerifiedPlans()
	{
		var (_, context) = AnalyzeProject("Memory/GenericExtensionHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var declarations = context.MonomorphizedExtensionDecls.OfType<FunctionDeclarationSyntax>()
			.Where(declaration => context.GetGeneratedFunctionSymbol(declaration).SafetyTier == Cvolo.Core.AST.Base.SafetyTier.Unbound).ToArray();
		Assert.Equal(4, declarations.Length);
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		foreach (var declaration in declarations)
		{
			var symbol = context.GetGeneratedFunctionSymbol(declaration);
			Assert.True(context.HasInferredHeapReturnPlan(declaration));
			var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(declaration));
			Assert.Equal(context.GetSelectedCallableIdentity(symbol), source.Body.Signature.Callable);
			Assert.Equal(symbol.IsInstanceExtension, source.Body.Receiver.HasValue);
			Assert.True(effects.AppliesTo(source.Body));
			var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
			Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
			Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));
			var selection = Assert.Single(plans[declaration].Returns).Value;
			Assert.Equal("selected", Assert.Single(selection.Backings).Name);
			Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);
		}

		Assert.Equal(4, declarations.Select(declaration => context.GetSelectedCallableIdentity(context.GetGeneratedFunctionSymbol(declaration))).Distinct().Count());
		Assert.Equal(4, declarations.Select(declaration => context.GetHirBody(declaration)!.Revision).Distinct().Count());
	}

	/// <summary>
	/// Terminal release order is the checked reverse lexical order, not
	/// an unordered set or the order of every slot ever emitted.
	/// </summary>
	[Fact]
	public void VerifiedTerminalBackingReleaseOrderIsLexical()
	{
		var (_, context) = AnalyzeProject("Memory/TerminalHeapReleaseOrder.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		var returns = context.PrepareVerifiedHeapCleanupPlans()[function].Returns.OrderBy(pair => pair.Key.Span.Start).ToArray();
		Assert.Equal(2, returns.Length);
		Assert.All(returns, pair => Assert.Equal("selected", Assert.Single(pair.Value.Backings).Name));
		Assert.Equal("nested,last,first", string.Join(",", returns[0].Value.ReleasedBackings!.Select(owner => owner.Name)));
		Assert.Equal("last,first", string.Join(",", returns[1].Value.ReleasedBackings!.Select(owner => owner.Name)));
	}

	/// <summary>
	/// An opaque scalar invocation cannot reach private heap backing
	/// before acquisition or through an exact local scalar-only boundary.
	/// Missing target evidence and actual heap exposure remain barriers.
	/// </summary>
	[Theory]
	[InlineData("Before", 1)]
	[InlineData("AfterCompletedScope", 1)]
	[InlineData("WithActiveBacking", 1)]
	[InlineData("WithScalarStackExposure", 2)]
	public void IsolatedOpaqueScalarInvocationAllowsExactTransfer(string functionName, int expectedCalls)
	{
		var (_, context) = AnalyzeProject("Memory/IsolatedOpaqueHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		var selection = Assert.Single(plan.Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);

		if (functionName == "AfterCompletedScope")
			Assert.Equal("prior", Assert.Single(plan.NormalScopeReleases.Keys).Name);

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		var calls = graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>().ToArray();
		Assert.Equal(expectedCalls, calls.Length);
		Assert.All(calls, call =>
		{
			Assert.False(effects.ProvesBackingPreservingCall(graph, call));
			Assert.Null(effects.WrittenParameters(graph, call));
		});
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));

		if (functionName is "WithActiveBacking" or "WithScalarStackExposure")
		{
			var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "Observe"));
			Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));
		}

		foreach (var name in new[] { "WithPreviouslyExposedBacking", "WithBorrowedArgument", "WithExposedStorage" })
		{
			var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
			Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		}
	}

	/// <summary>
	/// A detached aggregate argument and result carry no local backing.
	/// This permits exact or independent release evidence, but the
	/// actual heap loan and missing callable evidence remain barriers.
	/// </summary>
	[Theory]
	[InlineData("DetachedSnapshotHeapCleanup", "Exact", true)]
	[InlineData("DetachedSnapshotHeapCleanup", "Partial", false)]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "Exact", true)]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "Partial", false)]
	[InlineData("NestedHeapScalarCleanup", "Exact", true)]
	[InlineData("NestedHeapScalarCleanup", "Partial", false)]
	public void OpaqueDetachedSnapshotsPreserveIndependentBacking(string fixture, string name, bool exact)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		Assert.Equal(exact, context.HasInferredHeapReturnPlan(declaration));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[declaration];
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(function => function.Name != "Observe"));

		if (exact)
		{
			var selection = Assert.Single(plan.Returns).Value;
			Assert.Equal("selected", Assert.Single(selection.Backings).Name);
			Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);
			var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(declaration));
			var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
			var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>());
			Assert.False(effects.ProvesBackingPreservingCall(graph, call));
			Assert.Null(effects.WrittenParameters(graph, call));
			Assert.True(Cvolo.Analysis.MIR.MirCallEffects.IsDetachedSnapshot(graph, Assert.Single(graph.Signature.Parameters)));
			Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));
			return;
		}

		Assert.Empty(plan.Returns);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(plan.PartialTerminalReleases!).Value).Name);
		Assert.Equal("selected", Assert.Single(Assert.Single(plan.PartialTerminalUnresolved!).Value).Name);
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new Cvolo.Analysis.HIR.ScalarHirBuilder(context, context.FileContexts[unit].FilePath,
			ownershipReady: true, inferBackingTransfers: true);
		var provisional = builder.Build(declaration, callable);
		Assert.True(provisional is not null, builder.CaptureFailure);
		Assert.Null(Cvolo.Analysis.MIR.MirLowerer.InferBackingTransfers(Cvolo.Analysis.MIR.MirLegacyInferenceOptIn.Explicit, provisional!.Body, effects));
		Assert.NotNull(Cvolo.Analysis.MIR.MirLowerer.InferPrivateBackingReleases(Cvolo.Analysis.MIR.MirLegacyInferenceOptIn.Explicit, provisional.Body, effects));
		Assert.Null(Cvolo.Analysis.MIR.MirLowerer.InferPrivateBackingReleases(Cvolo.Analysis.MIR.MirLegacyInferenceOptIn.Explicit, provisional.Body, missing));
	}

	/// <summary>
	/// An opaque call may mutate a disjoint scalar stack slot without
	/// acquiring access to private heap owners. Actual heap exposure
	/// or missing target evidence must not authorize their disposition.
	/// </summary>
	[Fact]
	public void OpaqueScalarStackLoanDoesNotExposePrivateBackings()
	{
		var (_, context) = AnalyzeProject("Memory/DisjointOpaqueHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var selection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[function].Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>());
		Assert.False(effects.ProvesBackingPreservingCall(graph, call));
		Assert.Null(effects.WrittenParameters(graph, call));
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "ObserveScalar"));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));

		foreach (var name in new[] { "HeapLoan", "PreviouslyExposedHeap" })
		{
			var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
			Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		}
	}

	/// <summary>
	/// Independent terminal releases are available even when the
	/// exposed return owner has no exact transfer proof.
	/// </summary>
	[Theory]
	[InlineData("Build", "unrelated")]
	[InlineData("Choose", "first;last,first")]
	public void PrivateHeapReleaseDoesNotClaimOpaqueTransfer(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		Assert.False(context.PrepareVerifiedHeapReturnPlans().ContainsKey(function));

		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[function];
		Assert.Empty(plan.Returns);
		var releases = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(";", releases.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));

		var exposed = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Exposed");
		Assert.Null(context.GetDirectHeapReturnPlan(exposed));
		Assert.False(plans.ContainsKey(exposed));
	}

	/// <summary>
	/// A descriptor can carry local and external origins without granting
	/// a complete transfer claim across an opaque call. The independent
	/// release projection must also preserve absent tagged outcomes and
	/// unresolved-only exit reservations without claiming a release.
	/// </summary>
	[Theory]
	[InlineData("Mixed", "unrelated")]
	[InlineData("Tagged", "unrelated;unrelated")]
	public void PrivateHeapReleaseSupportsNonowningDescriptors(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueDescriptorHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		Assert.False(context.PrepareVerifiedHeapReturnPlans().ContainsKey(function));

		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[function];
		Assert.Empty(plan.Returns);
		var releases = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(";", releases.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));

		var exposed = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "OnlyExposed");
		Assert.Null(context.GetDirectHeapReturnPlan(exposed));
		var exposedPlan = plans[exposed];
		Assert.Empty(exposedPlan.Returns);
		var terminal = Assert.Single(exposedPlan.PartialTerminalReleases!);
		Assert.Empty(terminal.Value);
		var unresolved = Assert.Single(exposedPlan.PartialTerminalUnresolved!);
		Assert.Same(terminal.Key, unresolved.Key);
		Assert.Equal("selected", Assert.Single(unresolved.Value).Name);
	}

	/// <summary>
	/// Private lexical releases must survive callable lowering without
	/// promoting the opaque return owner to a verified transfer.
	/// </summary>
	[Theory]
	[InlineData("Nested", "iteration;second,first", "", 2)]
	[InlineData("Early", "nested", "nested;", 0)]
	public void PrivateHeapReleasesCoverLexicalExits(string name, string expectedScopes, string expectedReturns, int expectedJumps)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueLexicalHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[original];
		Assert.Same(plan, plans[lowered]);
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expectedReturns, string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));

		var groups = plan.NormalScopeReleases.Values.Select(completion => string.Join(",", completion.ReleasedBackings.Select(owner => owner.Name)))
			.Distinct(StringComparer.Ordinal).OrderBy(group => group, StringComparer.Ordinal);
		Assert.Equal(expectedScopes, string.Join(";", groups));
		Assert.All(plan.NormalScopeReleases.Values, completion => Assert.Empty(completion.UnresolvedBackings));
		Assert.Equal(expectedJumps, plan.DirectJumpReleases.Count);
		Assert.Equal(expectedJumps, plan.PartialDirectJumpUnresolved!.Count);
		Assert.All(plan.PartialDirectJumpUnresolved, pair => Assert.Empty(pair.Value));
		if (expectedJumps != 0)
		{
			Assert.Equal("iteration", Assert.Single(Assert.Single(plan.DirectJumpReleases, pair => pair.Key is ContinueStatementSyntax).Value).Name);
			Assert.Equal("iteration", Assert.Single(Assert.Single(plan.DirectJumpReleases, pair => pair.Key is BreakStatementSyntax).Value).Name);
		}
	}

	/// <summary>
	/// Partial cleanup must use the source cleanup splice and preserve
	/// the order of actions without publishing an opaque return owner.
	/// </summary>
	[Theory]
	[InlineData("Deferred", "root;root", "innerAction;nested;outerAction")]
	[InlineData("Protected", "root;root", "cleanup;temporary")]
	public void PrivateHeapReleasesCoverProtectedExits(string name, string expectedReturns, string expectedScopes)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueProtectedHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expectedReturns, string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));
		var scopes = plan.NormalScopeReleases.Keys.Select(owner => owner.Name).OrderBy(owner => owner, StringComparer.Ordinal);
		Assert.Equal(expectedScopes, string.Join(";", scopes));

		if (name == "Deferred")
		{
			var boundary = Assert.Single(plan.RoutedReleases).Value;
			Assert.Equal("nested", Assert.Single(boundary.ReleasedBackings).Name);
			Assert.Equal(boundary.Owners.ToArray(), boundary.ReleasedBackings.ToArray());
			Assert.Empty(boundary.UnresolvedBackings);
		}
	}

	/// <summary>
	/// Checked Err cleanup is projected to the exact generated exit of
	/// each selected call, including different acquisition prefixes.
	/// </summary>
	[Fact]
	public void PrivateHeapReleasesFollowSelectedErrorExits()
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueProtectedHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "BeforeError");
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Empty(plan.Returns);
		Assert.NotNull(plan.PartialTerminalReleases);
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.All(plan.DirectJumpReleases.Keys, syntax => Assert.True(context.IsSelectedResultErrorExit(Assert.IsType<BreakStatementSyntax>(syntax))));
		var groups = plan.DirectJumpReleases.Values.Select(owners => string.Join(",", owners.Select(owner => owner.Name)))
			.OrderBy(group => group, StringComparer.Ordinal);
		Assert.Equal(new[] { "later,temporary", "temporary" }, groups);
		Assert.Equal(plan.DirectJumpReleases.Count, plan.PartialDirectJumpUnresolved!.Count);
		Assert.All(plan.DirectJumpReleases.Keys, syntax => Assert.Empty(plan.PartialDirectJumpUnresolved[syntax]));
	}

	/// <summary>
	/// Each selected error exits with the active acquisition prefix.
	/// An exposed nested reservation is unresolved on both error edges,
	/// while independent resources retain their exact release order.
	/// </summary>
	[Fact]
	public void PrivateErrorDispositionsRetainUnresolvedOwner()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateErrorDispositionCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Empty(plan.Returns);
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.Equal(2, plan.PartialDirectJumpUnresolved!.Count);
		var exposed = Assert.Single(plan.PartialDirectJumpUnresolved.First().Value);
		Assert.Equal("exposed", exposed.Name);
		Assert.All(plan.DirectJumpReleases.Keys, syntax =>
		{
			Assert.True(context.IsSelectedResultErrorExit(Assert.IsType<BreakStatementSyntax>(syntax)));
			Assert.Same(exposed, Assert.Single(plan.PartialDirectJumpUnresolved[syntax]));
		});
		var groups = plan.DirectJumpReleases.Values.Select(owners => string.Join(",", owners.Select(owner => owner.Name)))
			.OrderBy(group => group, StringComparer.Ordinal);
		Assert.Equal(new[] { "later,temporary", "temporary" }, groups);
		Assert.All(plan.PartialTerminalUnresolved!.Values, owners => Assert.Equal("selected", Assert.Single(owners).Name));
	}

	/// <summary>
	/// Each dynamic action releases only its own acquired private backing.
	/// The staged opaque reference is not a complete transfer receipt.
	/// </summary>
	[Theory]
	[InlineData("Counted", "actionResource")]
	[InlineData("Stacked", "actionResource;secondResource")]
	public void PrivateHeapReleasesCoverDynamicCleanupActions(string name, string expectedScopes)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueTargetedDeferHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);
		var scopes = plan.NormalScopeReleases.Keys.Select(owner => owner.Name).OrderBy(owner => owner, StringComparer.Ordinal);
		Assert.Equal(expectedScopes, string.Join(";", scopes));
		Assert.All(plan.NormalScopeReleases, pair =>
		{
			Assert.Same(pair.Key, Assert.Single(pair.Value.Owners));
			Assert.Same(pair.Key, Assert.Single(pair.Value.ReleasedBackings));
		});
	}

	/// <summary>
	/// The lowered index loop preserves the exact private backing
	/// obligations of the original foreach, including direct jumps.
	/// </summary>
	[Theory]
	[InlineData("Array", 2)]
	[InlineData("Slice", 1)]
	public void PrivateHeapReleasesCoverIndexedForeach(string name, int expectedJumps)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueForeachHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		Assert.Same(plans[original], plan);
		Assert.Empty(plan.Returns);

		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("iteration,root;root", string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));
		var completion = Assert.Single(plan.NormalScopeReleases);
		Assert.Equal("iteration", completion.Key.Name);
		Assert.Same(completion.Key, Assert.Single(completion.Value.ReleasedBackings));
		Assert.Equal(expectedJumps, plan.DirectJumpReleases.Count);
		Assert.All(plan.DirectJumpReleases.Values, owners => Assert.Equal("iteration", Assert.Single(owners).Name));
	}

	/// <summary>
	/// Local callback identity can authorize independent releases even
	/// when the target has opaque effects. Unknown targets cannot.
	/// </summary>
	[Theory]
	[InlineData("Closed")]
	[InlineData("Snapshot")]
	[InlineData("Opaque")]
	public void PrivateHeapReleasesRequireLocalCallbackIdentity(string name)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueCallbackHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));

		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Unknown");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		Assert.False(plans.ContainsKey(opaque));
	}

	/// <summary>
	/// Opaque local receiver and bound-method targets authorize only
	/// independent releases, not a complete returned-backing selection.
	/// </summary>
	[Theory]
	[InlineData("ReadOnly")]
	[InlineData("Mutable")]
	[InlineData("Bound")]
	public void PrivateHeapReleasesUseSelectedOpaqueReceivers(string name)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueReceiverHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));

		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);
	}

	/// <summary>
	/// A checked scalar closure context isolated from every heap backing
	/// permits a complete transfer plan even if its effects remain opaque.
	/// </summary>
	[Theory]
	[InlineData("NoCapture")]
	[InlineData("Snapshot")]
	[InlineData("MovedScalar")]
	[InlineData("Borrowed")]
	public void IsolatedOpaqueLambdaContextsUseExactBackingCleanup(string name)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueLambdaHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.True(context.HasInferredHeapReturnPlan(function));

		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Null(plan.PartialTerminalReleases);
		var selection = Assert.Single(plan.Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// Incoming references do not identify their precise alias target,
	/// but complete external backing evidence must reach the production
	/// cleanup projection. A transported local loan still blocks a full plan.
	/// </summary>
	[Theory]
	[InlineData("Local", "selected", true)]
	[InlineData("Incoming", "", true)]
	[InlineData("Receiver", "selected", true)]
	[InlineData("Mixed", "", false)]
	public void ExternalOpaqueLoansPreserveLocalBackingDispositions(string name, string selected, bool exact)
	{
		var (_, context) = AnalyzeProject("Memory/ExternalOpaqueHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Equal(exact, context.HasInferredHeapReturnPlan(function));

		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		if (exact)
		{
			Assert.Null(plan.PartialTerminalReleases);
			var selection = Assert.Single(plan.Returns).Value;
			Assert.Equal(selected, string.Join(",", selection.Backings.Select(owner => owner.Name)));
			Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);
		}
		else
		{
			Assert.Null(context.GetDirectHeapReturnPlan(function));
			Assert.Empty(plan.Returns);
			var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
			Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);
		}
	}

	/// <summary>
	/// A may-origin join must not suppress independent terminal releases
	/// or manufacture a complete backing selection.
	/// </summary>
	[Fact]
	public void PrivateHeapReleasesDoNotRequireSingletonReturnOrigin()
	{
		var (_, context) = AnalyzeProject("Memory/IndependentHeapReleaseCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Joined");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);
	}

	/// <summary>
	/// Structural iteration uses either closed receiver effects or a
	/// selected detached iterator's isolation from every heap backing.
	/// </summary>
	[Theory]
	[InlineData("Exact", true, "root", 2)]
	[InlineData("Partial", false, "iteration,root;root", 1)]
	[InlineData("Opaque", true, "root", 0)]
	public void HeapReleasesUseSelectedStructuralIteratorEffects(string name, bool exact, string expectedReturns, int expectedJumps)
	{
		var (_, context) = AnalyzeProject("Memory/IndependentHeapReleaseCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		if (exact)
		{
			var callable = context.DeclaredFunctionSymbols[original];
			var unit = callable.DeclaringUnit!;
			context.CurrentUnit = unit;
			context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
			var builder = new Cvolo.Analysis.HIR.ScalarHirBuilder(context, context.FileContexts[unit].FilePath,
				ownershipReady: true, inferBackingTransfers: true);
			var provisional = builder.Build(original, callable);
			Assert.True(provisional is not null, builder.CaptureFailure);
			Assert.Empty(provisional!.Body.Operations.OfType<Cvolo.Analysis.HIR.HirCall>());
			Assert.Contains(provisional.Body.Operations, operation => operation is Cvolo.Analysis.HIR.HirForeach { Selection.Enumerator: not null });
		}

		Assert.Equal(exact, context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		Assert.Same(plans[original], plan);
		if (exact)
		{
			Assert.Null(plan.PartialTerminalReleases);
			var returned = Assert.Single(plan.Returns).Value;
			Assert.Equal("selected", Assert.Single(returned.Backings).Name);
			Assert.Equal(expectedReturns, Assert.Single(returned.ReleasedBackings!).Name);
		}
		else
		{
			Assert.Empty(plan.Returns);
			var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
			Assert.Equal(expectedReturns, string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
				.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));
		}

		var completion = Assert.Single(plan.NormalScopeReleases);
		Assert.Equal("iteration", completion.Key.Name);
		Assert.Same(completion.Key, Assert.Single(completion.Value.ReleasedBackings));
		Assert.Equal(expectedJumps, plan.DirectJumpReleases.Count);
		Assert.All(plan.DirectJumpReleases.Values, owners => Assert.Equal("iteration", Assert.Single(owners).Name));

		if (!exact)
			Assert.Null(context.GetDirectHeapReturnPlan(original));
	}

	/// <summary>
	/// Direct scalar access, non-retaining receivers and confined field
	/// loans preserve backing isolation. Any opaque loan of the same
	/// owner disqualifies it without suppressing independent releases.
	/// </summary>
	[Theory]
	[InlineData("Accessed", "unused,independent")]
	[InlineData("Borrowed", "independent")]
	[InlineData("Receiver", "independent,exposed")]
	[InlineData("OpaqueReceiver", "independent")]
	[InlineData("ConfinedLoan", "independent")]
	[InlineData("ConfinedAndOpaque", "independent")]
	public void PrivateHeapReleasesDistinguishAccessFromExposure(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateBackingAccessCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}

	/// <summary>
	/// Whole-object loans must have the same complete checked use set as
	/// scalar field loans. A private single-initializer reference slot can
	/// forward the loan, but an opaque use disqualifies the entire chain.
	/// </summary>
	[Theory]
	[InlineData("Direct", "unrelated,independent")]
	[InlineData("Mixed", "unrelated,stored,independent")]
	[InlineData("StoredOpaque", "unrelated,independent")]
	public void PrivateWholeObjectLoansRequireConfinedUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateWholeObjectLoanCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}

	/// <summary>
	/// A private slot with direct rebinds may transport confined loans
	/// across backedges. Ordinary predecessor paths select the reaching
	/// writes without admitting either branch's opaque reference use.
	/// </summary>
	[Theory]
	[InlineData("Confined", "unrelated,second,first")]
	[InlineData("Opaque", "unrelated,independent,first")]
	[InlineData("CrossBlockOpaque", "unrelated,independent,first")]
	[InlineData("BranchOpaque", "unrelated,independent")]
	public void PrivateReboundLoansRequireAllUsesConfined(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateReboundLoanCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}

	/// <summary>
	/// Scalar payload access through an exact loan must not publish the
	/// backing. A later opaque use of the same loan excludes that owner.
	/// </summary>
	[Theory]
	[InlineData("Confined", "unrelated,independent")]
	[InlineData("Mixed", "independent")]
	public void PrivateScalarLoanAccessRequiresConfinedUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateScalarLoanAccessCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}

	/// <summary>
	/// A closed instance call must account for the actual receiver loan
	/// and the declared argument loans. An opaque receiver use remains
	/// a barrier even when other uses of the same slot are checked.
	/// </summary>
	[Theory]
	[InlineData("Confined", "unrelated,source,independent")]
	[InlineData("Mixed", "unrelated,independent")]
	public void PrivateReceiverLoansRequireConfinedUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateReceiverLoanCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}

	/// <summary>
	/// A scalar field reborrow inherits its parent's backing dependency.
	/// A checked use permits independent release; an opaque use of the
	/// projected reference must exclude the original owner.
	/// </summary>
	[Theory]
	[InlineData("Confined", "unrelated,independent")]
	[InlineData("Mixed", "unrelated")]
	public void PrivateFieldReborrowsRequireConfinedUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateFieldReborrowCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}

	/// <summary>
	/// A closed single-loan descriptor and its copy preserve the same
	/// backing dependency. An opaque use of the extracted reference
	/// prevents release of the original backing.
	/// </summary>
	[Theory]
	[InlineData("PrivateDescriptorLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateDescriptorLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateDescriptorReplacementCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateDescriptorReplacementCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateNullableLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNullableLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateUnionLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateUnionLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateResultLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateResultLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateReturnedLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateReturnedLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateReturnedLoanCleanup", "ConfinedAlternatives", "unrelated,second,independent")]
	[InlineData("PrivateReturnedLoanCleanup", "MixedAlternatives", "unrelated")]
	public void PrivateDescriptorCopiesRequireConfinedUses(string fixture, string name, string expected)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		Assert.True(plans.TryGetValue(function, out var plan), $"No verified cleanup plan for {name}; see DescriptorBackingReleaseHasIndependentVerifiedGraph.");
		Assert.Empty(plan!.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		var terminal = Assert.Single(returns);
		Assert.Equal(expected, string.Join(",", terminal.Value.Select(owner => owner.Name)));
		var unresolved = Assert.Single(plan.PartialTerminalUnresolved!);
		Assert.Same(terminal.Key, unresolved.Key);
		var expectedUnresolved = name switch
		{
			"Mixed" => "exposed,selected",
			"MixedAlternatives" => "second,exposed,selected",
			_ => "selected"
		};
		Assert.Equal(expectedUnresolved, string.Join(",", unresolved.Value.Select(owner => owner.Name)));
		Assert.All(unresolved.Value, owner => Assert.Contains(owner, function.Body!.GetChildren()));
		Assert.Empty(terminal.Value.Intersect(unresolved.Value, ReferenceEqualityComparer.Instance));
		if (fixture == "PrivateReturnedLoanCleanup")
			Assert.True(plan.IsCompletePartialCleanup);
	}

	/// <summary>
	/// A complete ordinary projection is the only heap authority on its
	/// mapped exits. Neither it nor unresolved compatibility suppresses
	/// the separate ordinary value cleanup.
	/// </summary>
	[Theory]
	[InlineData(false, false, false, false, true)]
	[InlineData(true, false, false, false, false)]
	[InlineData(false, true, false, false, true)]
	[InlineData(false, false, true, false, false)]
	[InlineData(false, false, false, true, false)]
	[InlineData(false, true, false, true, false)]
	public void UnprojectedCleanupCannotAddVerifiedHeapReleases(bool complete, bool unresolved, bool exact, bool partial, bool releasesHeap)
	{
		var context = new FunctionCodegenContext
		{
			HasCompleteOrdinaryHeapCleanup = complete,
			HasCompleteExactHeapCleanup = exact,
			HasCompletePartialHeapCleanup = partial,
			OwnershipTransferFunction = unresolved
		};
		context.RegisterHeapOwner(new VariableDeclarationSyntax(default, true, "Point", "heap", null));
		var selected = context.SelectCompatibilityCleanupOwners(new[] { "heap", "stack" }).ToArray();
		Assert.Equal(releasesHeap ? new[] { "heap", "stack" } : new[] { "stack" }, selected);
	}

	/// <summary>
	/// A function-level transfer hint cannot remove an unrelated live heap
	/// owner from an unprojected cleanup edge.
	/// </summary>
	[Fact]
	public void CompatibilityTransferHintNeverSuppressesHeapOwnerCleanup()
	{
		var context = new FunctionCodegenContext { OwnershipTransferFunction = true };
		context.RegisterHeapOwner(new VariableDeclarationSyntax(default, true, "Point", "heap", null));
		var selected = context.SelectCompatibilityCleanupOwners(new[] { "heap", "stack" }).ToArray();
		Assert.Equal(new[] { "heap", "stack" }, selected);
	}

	/// <summary>
	/// Checked cleanup identifies the acquired declaration, not just its
	/// name or span. Generated copies preserve exactly the same identity.
	/// </summary>
	[Fact]
	public void VerifiedHeapOwnerRequiresExactDeclaration()
	{
		var context = new Cvolo.Emitter.LLVM.Codegen.FunctionCodegenContext();
		var original = new VariableDeclarationSyntax(default, true, "Point", "owner", null);
		var unrelated = new VariableDeclarationSyntax(default, true, "Point", "owner", null);
		var copy = new VariableDeclarationSyntax(default, true, "Point", "owner", null) { CleanupOrigin = original };

		Assert.False(context.MatchesHeapOwner(original));
		context.RegisterHeapOwner(original);
		Assert.True(context.MatchesHeapOwner(original));
		Assert.True(context.MatchesHeapOwner(copy));
		Assert.False(context.MatchesHeapOwner(unrelated));

		context.RegisterHeapOwner(copy);
		Assert.True(context.MatchesHeapOwner(original));
		Assert.False(context.MatchesHeapOwner(unrelated));

		context.RegisterHeapOwner(unrelated);
		Assert.False(context.MatchesHeapOwner(original));
		Assert.False(context.MatchesHeapOwner(copy));
		Assert.True(context.MatchesHeapOwner(unrelated));
	}

	/// <summary>
	/// A partial plan with no release is evidence about an active
	/// unresolved owner, not a complete transfer plan.
	/// </summary>
	[Fact]
	public void PrivateUnresolvedOnlyExitPublishesEmptyReleaseSet()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateUnresolvedOnlyCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var terminal = Assert.Single(plan.PartialTerminalReleases!);
		Assert.Empty(terminal.Value);
		var unresolved = Assert.Single(plan.PartialTerminalUnresolved!);
		Assert.Same(terminal.Key, unresolved.Key);
		Assert.Equal("selected", Assert.Single(unresolved.Value).Name);
		Assert.Empty(plan.DirectJumpReleases);
		Assert.Empty(plan.NormalScopeReleases);
		Assert.Empty(plan.RoutedReleases);
	}

	/// <summary>
	/// The intermediate return boundary retains the exposed reservation
	/// regardless of whether it has an independent backing release.
	/// </summary>
	[Theory]
	[InlineData("PrivateRoutedDispositionCleanup", true)]
	[InlineData("PrivateUnresolvedRoutedCleanup", false)]
	public void PrivateRoutedDispositionsRetainUnresolvedOwner(string name, bool releasesNestedOwner)
	{
		var (_, context) = AnalyzeProject($"Memory/{name}.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Empty(plan.Returns);
		var boundary = Assert.Single(plan.RoutedReleases).Value;
		if (releasesNestedOwner)
		{
			Assert.Equal("nested", Assert.Single(boundary.ReleasedBackings).Name);
			Assert.Same(Assert.Single(boundary.Owners), Assert.Single(boundary.ReleasedBackings));
		}
		else
		{
			Assert.Empty(boundary.ReleasedBackings);
			Assert.Empty(boundary.Owners);
		}

		var unresolved = Assert.Single(boundary.UnresolvedBackings);
		Assert.Equal("exposed", unresolved.Name);
		var scope = plan.NormalScopeReleases[unresolved];
		Assert.Same(unresolved, Assert.Single(scope.UnresolvedBackings));
		if (releasesNestedOwner)
			Assert.Equal("nested", Assert.Single(scope.ReleasedBackings).Name);
		else
			Assert.Empty(scope.ReleasedBackings);

		Assert.All(plan.PartialTerminalUnresolved!.Values, owners => Assert.Equal("selected", Assert.Single(owners).Name));
	}

	/// <summary>
	/// Both direct loop transfers carry the same exact unresolved and
	/// released declarations, without transferring either loop owner.
	/// </summary>
	[Fact]
	public void PrivateJumpDispositionsRetainUnresolvedOwner()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateJumpDispositionCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.Equal(2, plan.PartialDirectJumpUnresolved!.Count);
		Assert.Contains(plan.DirectJumpReleases.Keys, jump => jump is ContinueStatementSyntax);
		Assert.Contains(plan.DirectJumpReleases.Keys, jump => jump is BreakStatementSyntax);
		var first = Assert.Single(plan.DirectJumpReleases.First().Value);
		var unknown = Assert.Single(plan.PartialDirectJumpUnresolved.First().Value);
		Assert.Equal("iteration", first.Name);
		Assert.Equal("exposed", unknown.Name);
		Assert.All(plan.DirectJumpReleases, pair =>
		{
			Assert.Same(first, Assert.Single(pair.Value));
			Assert.Same(unknown, Assert.Single(plan.PartialDirectJumpUnresolved[pair.Key]));
		});
		Assert.Equal("unrelated", Assert.Single(Assert.Single(plan.PartialTerminalReleases!).Value).Name);
		Assert.Equal("selected", Assert.Single(Assert.Single(plan.PartialTerminalUnresolved!).Value).Name);
	}

	/// <summary>
	/// A checked empty lexical release is not a missing projection.
	/// The opaque owner remains unresolved, while the independently
	/// verified terminal obligation keeps its own declaration identity.
	/// </summary>
	[Fact]
	public void PrivateEmptyScopeReleaseRetainsCheckedIdentity()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateEmptyScopeReleaseCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var terminal = Assert.Single(plan.PartialTerminalReleases!);
		Assert.Equal("unrelated", Assert.Single(terminal.Value).Name);
		var unresolved = Assert.Single(plan.PartialTerminalUnresolved!);
		Assert.Same(terminal.Key, unresolved.Key);
		Assert.Equal("selected", Assert.Single(unresolved.Value).Name);

		var scope = Assert.Single(plan.NormalScopeReleases);
		Assert.Equal("exposed", scope.Key.Name);
		Assert.Same(scope.Key, Assert.Single(scope.Value.Owners));
		Assert.Empty(scope.Value.ReleasedBackings);
		Assert.Same(scope.Key, Assert.Single(scope.Value.UnresolvedBackings));
	}

	/// <summary>
	/// An ordinary extension uses the actual selected callable and
	/// receiver slot. Exact transfer and partial release must both keep
	/// caller storage outside the local allocation obligations.
	/// </summary>
	[Theory]
	[InlineData("Exact", true)]
	[InlineData("Partial", false)]
	[InlineData("Associated", true)]
	public void ExtensionHeapReturnUsesVerifiedLocalBackingPlans(string name, bool exact)
	{
		var (units, context) = AnalyzeProject("Memory/ExtensionHeapReturnCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(units.SelectMany(unit => unit.NamespaceDeclaration?.Members ?? unit.Members)
			.OfType<ExtensionDeclarationSyntax>().SelectMany(extension => extension.Methods), method => method.Name.TrimStart('.') == name);
		var symbol = context.FindDeclaredExtensionSymbol(declaration);
		Assert.NotNull(symbol);
		Assert.Equal(SafetyTier.Unbound, symbol.SafetyTier);
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var selected = plans.Where(pair => pair.Key.Name.TrimStart('.') == name
			&& context.FindDeclaredExtensionSymbol(pair.Key) is not null).ToArray();
		Assert.NotEmpty(selected);
		var plan = selected[0].Value;
		Assert.All(selected, pair => Assert.Same(plan, pair.Value));
		if (exact)
		{
			Assert.Null(plan.PartialTerminalReleases);
			var returned = Assert.Single(plan.Returns).Value;
			Assert.Equal("selected", Assert.Single(returned.Backings).Name);
			Assert.Equal("unrelated", Assert.Single(returned.ReleasedBackings!).Name);
		}
		else
		{
			Assert.Empty(plan.Returns);
			var releases = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
			Assert.Equal("unrelated", Assert.Single(Assert.Single(releases).Value).Name);
		}
	}

	/// <summary>
	/// Only privately used scalar arrays have release evidence. The
	/// opaque element loan and uncertain returned owner stay unselected.
	/// A call-free body must not lose its independent release projection.
	/// </summary>
	[Theory]
	[InlineData("Opaque", "unrelated,unused,accessed")]
	[InlineData("Joined", "values,unrelated")]
	public void PrivateHeapArraysRequireConfinedDescriptorUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateScalarArrayCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[original];
		Assert.Same(plan, plans[lowered]);
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}

	/// <summary>
	/// A selected scalar local read in a closed helper does not expose
	/// the unrelated heap owner passed to it through a confined field loan.
	/// </summary>
	[Fact]
	public void ScalarReferenceLocalReadPreservesIndependentHeapRelease()
	{
		var (_, context) = AnalyzeProject("Memory/ScalarReferenceLocalCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Acquire");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("independent", Assert.Single(Assert.Single(returns).Value).Name);
	}

	/// <summary>
	/// Independent value owners do not block a private heap release.
	/// A routed exit retains their order relative to the heap owner,
	/// rather than delaying their destruction until the terminal return.
	/// </summary>
	[Theory]
	[InlineData("Captured", "unrelated")]
	[InlineData("Routed", "unrelated;unrelated")]
	[InlineData("StackOnly", "unrelated;unrelated")]
	[InlineData("ArrayCapture", "unrelated")]
	[InlineData("NestedCapture", "unrelated")]
	[InlineData("TaggedCapture", "unrelated")]
	public void PrivateHeapReleasesPreserveIndependentValueCleanup(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueOwnerDeferHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		if (name is not ("Routed" or "StackOnly"))
			Assert.Same(plans[original], plan);

		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));

		if (name == "Routed")
		{
			var boundary = Assert.Single(plan.RoutedReleases).Value;
			Assert.Equal(new[] { "last", "nested", "first" }, boundary.Owners.Select(owner => owner.Name));
			Assert.Equal("nested", Assert.Single(boundary.ReleasedBackings).Name);
		}
		else if (name == "StackOnly")
		{
			var boundary = Assert.Single(plan.RoutedReleases).Value;
			Assert.Equal(new[] { "last", "first" }, boundary.Owners.Select(owner => owner.Name));
			Assert.Empty(boundary.ReleasedBackings);
		}
		else if (name == "Captured")
		{
			var completion = Assert.Single(plan.NormalScopeReleases);
			Assert.Equal("temporary", completion.Key.Name);
			Assert.Same(completion.Key, Assert.Single(completion.Value.ReleasedBackings));
		}
		else
		{
			Assert.Empty(plan.NormalScopeReleases);
			Assert.Empty(plan.RoutedReleases);
		}
	}

	/// <summary>
	/// Returning an absent descriptor does not prove that preceding
	/// opaque calls failed to retain its local allocations.
	/// </summary>
	[Fact]
	public void OpaqueCallBeforeAbsentReturnHasNoExactPlan()
	{
		var (_, context) = AnalyzeProject("Memory/EmptyHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}

	/// <summary>
	/// The closed definition graph includes actual receiver effects and
	/// local or incoming loans. Missing or opaque definition evidence
	/// must not authorize the same backing transfer.
	/// </summary>
	[Theory]
	[InlineData("Build", "selected")]
	[InlineData("BuildIncoming", "")]
	public void VerifiedReceiverAndIndependentLoanCallsPreserveBacking(string functionName, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/ReceiverHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var callable = context.DeclaredFunctionSymbols[function];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var builder = new Cvolo.Analysis.HIR.ScalarHirBuilder(context, context.FileContexts[unit].FilePath,
			ownershipReady: true, inferBackingTransfers: true);
		var provisional = builder.Build(function, callable);
		Assert.True(provisional is not null, $"Provisional HIR capture failed for {functionName}: {builder.CaptureFailure ?? "No body was formed."}");
		var source = provisional!.Body;
		var receiverCalls = source.Operations.OfType<Cvolo.Analysis.HIR.HirCall>().Where(call => call.ReceiverPlace.HasValue).ToArray();
		Assert.NotEmpty(receiverCalls);
		Assert.All(receiverCalls, call =>
		{
			var place = Assert.IsType<Cvolo.Analysis.HIR.HirLocalPlace>(source.GetOperation(call.ReceiverPlace!.Value));
			Assert.True(source.Locals[place.Local.Ordinal].IsHeapAllocated);
			var copy = new Cvolo.Analysis.HIR.HirLoad(call.Id, call.Origin, place.Type, place.Id);
			Assert.False(Cvolo.Analysis.HIR.HirVerifier.IsValid(source with
			{
				Operations = source.Operations.SetItem(call.Id.Ordinal, copy)
			}, inferBackingTransfers: true));
		});

		var inferred = Cvolo.Analysis.MIR.MirLowerer.InferBackingTransfers(Cvolo.Analysis.MIR.MirLegacyInferenceOptIn.Explicit, source, out var failure, effects);
		Assert.True(inferred.HasValue, failure);
		Assert.True(context.HasInferredHeapReturnPlan(function), $"Verified backing inference was not published for {functionName}.");
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal(expected, string.Join(",", Assert.Single(plan).Value.Backings.Select(owner => owner.Name)));

		var input = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(input, effects)).Body;
		var calls = graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>().ToArray();
		Assert.Contains(calls, call => call.Receiver.HasValue);
		Assert.Contains(calls, call => call.Receiver is null);
		Assert.All(calls, call => Assert.True(effects.ProvesBackingPreservingCall(graph, call)));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
	}

	/// <summary>
	/// A verified SDK integer console call transports a scalar, not the
	/// backing of the reference from which the scalar was obtained.
	/// This does not establish general memory purity or permit the same
	/// selected call without its checked definition evidence.
	/// </summary>
	[Theory]
	[InlineData("Build", "selected", 2)]
	[InlineData("Incoming", "", 1)]
	public void VerifiedScalarConsoleCallsPreserveBacking(string functionName, string expected, int callCount)
	{
		var (_, context) = AnalyzeProject("Memory/ConsoleHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal(expected, string.Join(",", Assert.Single(plan).Value.Backings.Select(owner => owner.Name)));

		var input = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(input, effects)).Body;
		var calls = graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>().ToArray();
		Assert.Equal(callCount, calls.Length);
		var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, [function]);
		Assert.All(calls, call =>
		{
			Assert.True(effects.ProvesScalarConsoleCall(graph, call));
			Assert.False(effects.ProvesBackingPreservingCall(graph, call));
			Assert.Null(effects.WrittenParameters(graph, call));
			Assert.False(missing.ProvesScalarConsoleCall(graph, call));
		});

		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));
		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
	}

	/// <summary>
	/// The previously opaque integer SDK calls now have an independent
	/// non-retention proof. Preserve the original scenarios, including
	/// deferred execution and tagged results, and separately exercise
	/// calls that still lack that proof.
	/// </summary>
	[Theory]
	[InlineData("InferredHeapReturnCleanup", "point", false)]
	[InlineData("InferredDeferHeapReturnCleanup", "selected", true)]
	[InlineData("InferredTaggedHeapReturnCleanup", "", false)]
	[InlineData("InferredResultHeapReturnCleanup", "selected", false)]
	public void VerifiedConsoleAndOpaqueEffectsRemainDistinct(string fixture, string expected, bool prepareExecution)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var verified = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "VerifiedConsole");
		Assert.True(context.HasInferredHeapReturnPlan(verified));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(verified));
		Assert.Equal(expected, string.Join(",", Assert.Single(plan).Value.Backings.Select(owner => owner.Name)));

		var input = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(verified));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(input, effects)).Body;
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		Assert.False(context.HasInferredHeapReturnPlan(opaque));
	}

	/// <summary>
	/// A call between the branch and return is outside the pure copy
	/// suffix contract. Never transfer both possible owners as a fallback.
	/// </summary>
	[Fact]
	public void ConflictingRebindWithOpaqueSuffixDoesNotProduceExactTransfer()
	{
		var (_, context) = AnalyzeProject("Memory/ReboundHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "NonAdjacentWithEffect");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}

	/// <summary>
	/// An opaque call between a conflicting branch and field store
	/// cannot reuse the exact predecessor suffix proof.
	/// </summary>
	[Fact]
	public void ProjectedStoreAfterConflictingComponentJoinRequiresEvidence()
	{
		var (_, context) = AnalyzeProject("Memory/ProjectedDescriptorHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "DifferentFieldsWithEffect");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}

	/// <summary>
	/// A changed backedge or a changed early exit is not an inductive
	/// exact backing proof, even if another path restores the entry fact.
	/// </summary>
	[Theory]
	[InlineData("ChangedBackedge")]
	[InlineData("ChangedBreak")]
	[InlineData("ChangedContinue")]
	public void LoopWithNonInvariantBackingHasNoExactPlan(string functionName)
	{
		var (_, context) = AnalyzeProject("Memory/LoopInvariantHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}

	/// <summary>
	/// Widening a loop header cannot retain a return proof from the
	/// first iteration when the selected slot is read before its reset.
	/// </summary>
	[Fact]
	public void LoopReturnBeforeRebindHasNoExactPlan()
	{
		var (_, context) = AnalyzeProject("Memory/LoopRecoveredHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "ReadBeforeRebind");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}

	/// <summary>
	/// A named continue cannot transfer a changed backing fact to an
	/// outer header, and a backing-changing increment is not scalar control.
	/// </summary>
	[Theory]
	[InlineData("ChangedNamedContinue")]
	[InlineData("ChangedIncrement")]
	public void ForWithNonInvariantBackingHasNoExactPlan(string functionName)
	{
		var (_, context) = AnalyzeProject("Memory/ForInvariantHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}

	/// <summary>
	/// The selection is bound to the actual declaration and return
	/// syntax. The source compatibility plan does not authorize
	/// arbitrary aliases or callback-mediated escapes.
	/// </summary>
	[Theory]
	[InlineData("DirectHeapReturnCleanup")]
	[InlineData("AliasHeapReturnCleanup")]
	[InlineData("ProjectedHeapReturnCleanup")]
	[InlineData("MutatedHeapReturnCleanup")]
	[InlineData("CalledHeapReturnCleanup")]
	[InlineData("CallbackHeapReturnCleanup")]
	[InlineData("ComputedHeapReturnCleanup")]
	public void DirectHeapReturnSelectsExactAllocationPerEdge(string name)
	{
		var (_, context) = AnalyzeProject($"Memory/{name}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Choose");
		var plan = context.GetDirectHeapReturnPlan(function);
		Assert.NotNull(plan);
		Assert.Equal(2, plan!.Count);
		Assert.All(plan.Values, selection => Assert.Null(selection.ElseBackings));
		Assert.Equal(new[] { "first", "second" }, plan.Values.SelectMany(selection => selection.Backings).Select(owner => owner.Name).Order().ToArray());
	}

	/// <summary>
	/// The source adapter excludes non-int/bool parameters. The typed
	/// MIR inference has no such scalar syntax restriction, but must
	/// resolve exact predecessor origins independently and still reject
	/// an opaque call.
	/// </summary>
	[Fact]
	public void MirInfersDirectHeapReturnWithoutSourceSelection()
	{
		var (_, context) = AnalyzeProject("Memory/InferredHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Choose");
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		Assert.Equal(2, plan.Count);
		Assert.Equal(new[] { "first", "second" }, plan.Values.Select(selection => Assert.Single(selection.Backings).Name).Order().ToArray());
		var body = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function)).Body;
		Assert.True(Cvolo.Analysis.HIR.HirVerifier.IsValid(body));
		Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(new Cvolo.Analysis.HIR.HirConcreteBody(body)));
		var joined = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Ambiguous");
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, joined,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(joined));
		var joinedPlan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(joined));
		var selection = Assert.Single(joinedPlan).Value;
		Assert.True(selection.SplitPredecessor);
		Assert.Empty(selection.PredecessorStatements);
		Assert.Equal("second", Assert.Single(selection.Backings).Name);
		Assert.NotNull(selection.ElseBackings);
		Assert.Equal("first", Assert.Single(selection.ElseBackings!).Name);

		var rejected = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(rejected));
		Assert.False(context.HasInferredHeapReturnPlan(rejected));
	}

	/// <summary>
	/// Component origins and an absent nullable payload independently
	/// determine the inferred backing set without the source adapter.
	/// </summary>
	[Theory]
	[InlineData("BuildPair", "first,second")]
	[InlineData("BuildNullable", "first;")]
	[InlineData("BuildAbsent", "")]
	public void MirInfersDescriptorHeapReturnsWithoutSourceSelection(string functionName, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/InferredDescriptorHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var selections = plan.OrderBy(pair => pair.Key.Span.Start).Select(pair => string.Join(",", pair.Value.Backings.Select(owner => owner.Name)));
		Assert.Equal(expected, string.Join(";", selections));
		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source));
	}

	/// <summary>
	/// Inferred composite and empty transfers release independent owners
	/// through the actual LLVM pipeline at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void InferredDescriptorHeapReturnReleasesUnrelatedOwners(string optimization)
	{
		const string name = "InferredDescriptorHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n30\n90\n10\n90\n0\n90\n0", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Independent inference uses converged loop facts and actual closed
	/// implementations, rather than replaying the source transfer proof.
	/// </summary>
	[Theory]
	[InlineData("Choose", "first;second", true)]
	[InlineData("Run", "first", false)]
	[InlineData("RunFor", "second", false)]
	public void MirInfersHeapReturnsThroughLoopsAndClosedCalls(string functionName, string expected, bool needsEffects)
	{
		var (_, context) = AnalyzeProject("Memory/InferredLoopHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var selections = plan.OrderBy(pair => pair.Key.Span.Start).Select(pair => string.Join(",", pair.Value.Backings.Select(owner => owner.Name)));
		Assert.Equal(expected, string.Join(";", selections));

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects));
		if (needsEffects)
		{
			Assert.IsType<Cvolo.Analysis.MIR.MirUnavailableBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source));
			var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(candidate => candidate.Name != "Update"));
			Assert.IsType<Cvolo.Analysis.MIR.MirUnavailableBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, missing));
		}

		foreach (var name in new[] { "AmbiguousLoop", "Opaque" })
		{
			var rejected = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
			Assert.Null(context.GetDirectHeapReturnPlan(rejected));
		}
	}

	/// <summary>
	/// Actual LLVM exits release iteration-local owners and preserve the
	/// inferred result backing at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void InferredLoopHeapReturnReleasesUnrelatedOwners(string optimization)
	{
		const string name = "InferredLoopHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n10\n90\n20\n90\n10\n70\n70\n90\n10\n80\n80\n90\n20", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Independent MIR inference precedes source transfer analysis.
	/// Both conditional and finite predecessor replay use verified MIR.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapReturn", "Choose", true)]
	[InlineData("BoundHeapReturn", "ChooseAlias", true)]
	[InlineData("BoundAggregateHeapReturn", "BuildPair", true)]
	[InlineData("BoundAggregateHeapReturn", "BuildAbsent", true)]
	[InlineData("LoopRecoveredHeapReturnCleanup", "Run", true)]
	[InlineData("CalledHeapReturnCleanup", "Choose", true)]
	[InlineData("ReboundHeapReturnCleanup", "Ambiguous", true)]
	[InlineData("ReboundHeapReturnCleanup", "NonAdjacent", true)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "DifferentFields", true)]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "Build", true)]
	[InlineData("BoundAggregateHeapReturn", "BuildDistinct", true)]
	[InlineData("BoundAggregateHeapReturn", "BuildMaybe", true)]
	public void MirInferencePrecedesSourceTransferFallback(string fixture, string functionName, bool inferred)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var source = HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context));
		Assert.NotNull(source);
		var selected = context.GetDirectHeapReturnPlan(function);
		Assert.NotNull(selected);
		Assert.Equal(inferred, context.HasInferredHeapReturnPlan(function));
		Assert.Equal(source!.Count, selected!.Count);
		foreach (var (returned, claim) in source)
		{
			var actual = selected[returned];
			Assert.Equal(claim.Backings.ToArray(), actual.Backings.ToArray());
			Assert.Equal(claim.ElseBackings?.ToArray(), actual.ElseBackings?.ToArray());
			Assert.Equal(claim.SplitPredecessor, actual.SplitPredecessor);
		}
	}

	/// <summary>
	/// Unequal conditional origins must be inferred independently for
	/// both terminal arms, even when source selection is unavailable.
	/// </summary>
	[Theory]
	[InlineData("Build", "first", "second")]
	[InlineData("BuildMaybe", "first", "")]
	public void MirInfersConditionalHeapReturnsWithoutSourceSelection(string functionName, string thenBacking, string elseBacking)
	{
		var (_, context) = AnalyzeProject("Memory/InferredConditionalHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var selection = Assert.Single(plan).Value;
		Assert.False(selection.SplitPredecessor);
		Assert.Equal(thenBacking, string.Join(",", selection.Backings.Select(owner => owner.Name)));
		Assert.NotNull(selection.ElseBackings);
		Assert.Equal(elseBacking, string.Join(",", selection.ElseBackings!.Select(owner => owner.Name)));
	}

	/// <summary>
	/// The replay adapter preserves the written suffix identities while
	/// MIR independently selects the backing for each predecessor.
	/// </summary>
	[Theory]
	[InlineData("Select", "second", "first", 0)]
	[InlineData("Copy", "second", "first", 2)]
	[InlineData("Project", "first,second", "second", 0)]
	public void MirInfersPredecessorReturnsWithoutSourceSelection(string functionName, string thenBacking, string elseBacking, int copies)
	{
		var (_, context) = AnalyzeProject("Memory/InferredPredecessorHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var selection = Assert.Single(plan).Value;
		Assert.True(selection.SplitPredecessor);
		Assert.Equal(copies, selection.PredecessorCopies);
		Assert.Equal(functionName == "Project" ? 1 : copies, selection.PredecessorStatements.Count);
		Assert.Equal(thenBacking, string.Join(",", selection.Backings.Select(owner => owner.Name)));
		Assert.NotNull(selection.ElseBackings);
		Assert.Equal(elseBacking, string.Join(",", selection.ElseBackings!.Select(owner => owner.Name)));

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
	}

	/// <summary>
	/// Migration gate for every ordinary function admitted by the old
	/// transfer analyzer in the existing positive fixture corpus. Check
	/// actual declaration identities and both terminal sets, not only
	/// the presence of a compatibility plan. A common backing set may
	/// use either a single exit or two equivalent terminal alternatives.
	/// </summary>
	[Theory]
	[InlineData("AggregateHeapReturnCleanup")]
	[InlineData("AliasHeapReturnCleanup")]
	[InlineData("BoundAggregateHeapReturn")]
	[InlineData("BoundHeapReturn")]
	[InlineData("CallbackHeapReturnCleanup")]
	[InlineData("CalledHeapReturnCleanup")]
	[InlineData("ComputedHeapReturnCleanup")]
	[InlineData("ConditionalDistinctHeapReturnCleanup")]
	[InlineData("ConditionalHeapReturnCleanup")]
	[InlineData("DefaultHeapReturnCleanup")]
	[InlineData("DirectHeapReturnCleanup")]
	[InlineData("EmptyHeapReturnCleanup")]
	[InlineData("ForInvariantHeapReturnCleanup")]
	[InlineData("LexicalHeapReturnCleanup")]
	[InlineData("LocalAggregateHeapReturnCleanup")]
	[InlineData("LoopInvariantHeapReturnCleanup")]
	[InlineData("LoopRecoveredHeapReturnCleanup")]
	[InlineData("MutableDescriptorHeapReturnCleanup")]
	[InlineData("MutatedHeapReturnCleanup")]
	[InlineData("NullableHeapReturnCleanup")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup")]
	[InlineData("ProjectedHeapReturnCleanup")]
	[InlineData("ReboundHeapReturnCleanup")]
	[InlineData("TaggedHeapReturnCleanup")]
	public void LegacyHeapTransferFixtureHasIndependentMirSelection(string fixture)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		Cvolo.Analysis.MIR.MirCallEffects? effects = null;
		var admitted = 0;
		var gaps = new List<string>();
		foreach (var function in context.DeclaredFunctionSymbols.Keys)
		{
			var source = HistoricalHeapReturnOracle.TryBind(context, function,
				() => effects ??= Cvolo.Analysis.MIR.MirCallEffects.Analyze(context));
			if (source is null)
				continue;

			admitted++;
			var selected = context.GetDirectHeapReturnPlan(function);
			if (!context.HasInferredHeapReturnPlan(function) || selected is null)
			{
				gaps.Add(function.Name);
				continue;
			}

			Assert.Equal(source.Count, selected.Count);
			foreach (var (returned, claim) in source)
			{
				var actual = selected[returned];
				Assert.Equal(claim.Backings.ToArray(), actual.Backings.ToArray());
				Assert.Equal((claim.ElseBackings ?? claim.Backings).ToArray(), (actual.ElseBackings ?? actual.Backings).ToArray());
			}
		}

		Assert.True(admitted > 0, $"No compatibility selection was exercised in {fixture}.");
		Assert.True(gaps.Count == 0, $"AST-only transfer selections in {fixture}: {string.Join(", ", gaps)}");
	}

	/// <summary>
	/// A tagged non-owning result carries only its active payload's
	/// backing. Scalar aggregates carry none, but still require
	/// independent non-retention checks before releasing owners.
	/// </summary>
	[Theory]
	[InlineData("Build", "selected;")]
	[InlineData("BuildScalar", "")]
	public void MirInfersTaggedAndIndependentHeapReturns(string functionName, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/InferredTaggedHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal(expected, string.Join(";", plan.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Backings.Select(owner => owner.Name)))));
		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
	}

	/// <summary>
	/// A canonical Result has an independent plan for both explicit outcomes.
	/// An unknown call still prevents exact backing selection.
	/// </summary>
	[Fact]
	public void MirInfersResultHeapReturnsWithoutSourceSelection()
	{
		var (_, context) = AnalyzeProject("Memory/InferredResultHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal(2, plan.Count);
		Assert.Equal(";selected", string.Join(";", plan.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Backings.Select(owner => owner.Name)))));
		Assert.All(plan.Values, selection => Assert.Null(selection.ElseBackings));
		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		Assert.False(context.HasInferredHeapReturnPlan(opaque));
	}

	/// <summary>
	/// Ordinary lexical defer can retain a staged return without giving
	/// an opaque deferred invocation permission to retain backing.
	/// </summary>
	[Fact]
	public void MirInfersHeapReturnThroughLexicalDefer()
	{
		var (_, context) = AnalyzeProject("Memory/InferredDeferHeapReturnCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal("selected", Assert.Single(Assert.Single(plan).Value.Backings).Name);
		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		Assert.False(context.HasInferredHeapReturnPlan(opaque));
	}

	/// <summary>
	/// The production LLVM adapter consumes an independent projection of
	/// the verified graph, not the source plan instance. Both original
	/// and rebuilt callable containers retain the exact syntax identities.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapReturn", "Choose")]
	[InlineData("BoundHeapReturn", "ChooseAlias")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "RetainSibling")]
	[InlineData("LexicalHeapReturnCleanup", "Absent")]
	[InlineData("CalledHeapReturnCleanup", "Choose")]
	[InlineData("ReboundHeapReturnCleanup", "Ambiguous")]
	[InlineData("ReboundHeapReturnCleanup", "AmbiguousWithElse")]
	[InlineData("ReboundHeapReturnCleanup", "NonAdjacent")]
	[InlineData("MutableDescriptorHeapReturnCleanup", "SelectNullable")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "DifferentFields")]
	[InlineData("BoundAggregateHeapReturn", "BuildDistinct")]
	[InlineData("BoundAggregateHeapReturn", "BuildMaybe")]
	[InlineData("ConditionalHeapReturnCleanup", "Build")]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "Build")]
	[InlineData("InferredHeapReturnCleanup", "Choose")]
	[InlineData("InferredHeapReturnCleanup", "Ambiguous")]
	[InlineData("InferredDescriptorHeapReturnCleanup", "BuildPair")]
	[InlineData("InferredDescriptorHeapReturnCleanup", "BuildNullable")]
	[InlineData("InferredDescriptorHeapReturnCleanup", "BuildAbsent")]
	[InlineData("InferredLoopHeapReturnCleanup", "Choose")]
	[InlineData("InferredLoopHeapReturnCleanup", "Run")]
	[InlineData("InferredLoopHeapReturnCleanup", "RunFor")]
	[InlineData("InferredConditionalHeapReturnCleanup", "Build")]
	[InlineData("InferredConditionalHeapReturnCleanup", "BuildMaybe")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "Select")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "Copy")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "Project")]
	[InlineData("InferredTaggedHeapReturnCleanup", "Build")]
	[InlineData("InferredTaggedHeapReturnCleanup", "BuildScalar")]
	[InlineData("InferredResultHeapReturnCleanup", "Build")]
	[InlineData("InferredDeferHeapReturnCleanup", "Build", true)]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "Counted", true)]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "Stacked", true)]
	[InlineData("InferredTryHeapReturnCleanup", "Build", true)]
	[InlineData("InferredOwnerDeferHeapReturnCleanup", "Build", true)]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "Array", true)]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "Nested", true)]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "Tagged", true)]
	[InlineData("ExternalHeapReturnCleanup", "Choose")]
	[InlineData("ExternalHeapReturnCleanup", "FromGlobal")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "CopyIncoming")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "CopyGlobal")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "BuildPair")]
	[InlineData("HeapSliceReturnCleanup", "Object")]
	[InlineData("HeapSliceReturnCleanup", "Incoming")]
	[InlineData("ReceiverHeapReturnCleanup", "Build")]
	[InlineData("ReceiverHeapReturnCleanup", "BuildIncoming")]
	[InlineData("ConsoleHeapReturnCleanup", "Build")]
	[InlineData("ConsoleHeapReturnCleanup", "Incoming")]
	public void VerifiedHeapReturnPlanSurvivesCallableLowering(string fixture, string function, bool prepareExecution = false)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == function);
		var source = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(original));
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapReturnPlans();
		var verified = plans[lowered];
		Assert.Same(verified, plans[original]);
		Assert.NotSame(source, verified);
		Assert.Equal(source.Count, verified.Count);
		foreach (var (returned, selection) in source)
		{
			var actual = verified[returned];
			Assert.NotSame(selection, actual);
			Assert.Equal(selection.Backings.ToArray(), actual.Backings.ToArray());
			Assert.NotSame(selection.Backings, actual.Backings);
			Assert.NotNull(selection.ReleasedBackings);
			Assert.NotNull(actual.ReleasedBackings);
			Assert.Equal(selection.ReleasedBackings.ToArray(), actual.ReleasedBackings.ToArray());
			Assert.NotSame(selection.ReleasedBackings, actual.ReleasedBackings);
			Assert.DoesNotContain(actual.ReleasedBackings, owner => actual.Backings.Contains(owner));
			Assert.Equal(selection.SplitPredecessor, actual.SplitPredecessor);
			Assert.Equal(selection.PredecessorStatements.ToArray(), actual.PredecessorStatements.ToArray());
			if (selection.ElseBackings is null)
			{
				Assert.Null(actual.ElseBackings);
				Assert.Null(actual.ElseReleasedBackings);
			}
			else
			{
				Assert.NotNull(actual.ElseBackings);
				Assert.NotSame(selection.ElseBackings, actual.ElseBackings);
				Assert.Equal(selection.ElseBackings.ToArray(), actual.ElseBackings!.ToArray());
				Assert.NotNull(selection.ElseReleasedBackings);
				Assert.NotNull(actual.ElseReleasedBackings);
				Assert.Equal(selection.ElseReleasedBackings.ToArray(), actual.ElseReleasedBackings.ToArray());
				Assert.DoesNotContain(actual.ElseReleasedBackings, owner => actual.ElseBackings.Contains(owner));
			}
		}
	}

	/// <summary>
	/// Direct loop jumps carry their own checked backing releases. A
	/// continue preserves the selected loop initializer, while a break
	/// also releases it, including when crossing an inner loop.
	/// </summary>
	[Theory]
	[InlineData("LoopInvariantHeapReturnCleanup", "Run", "iteration", "iteration")]
	[InlineData("ForInvariantHeapReturnCleanup", "Run", "iteration", "iteration,initializer")]
	[InlineData("ForInvariantHeapReturnCleanup", "Nested", "innerIteration,innerInitializer,outerIteration", "innerIteration,innerInitializer,outerIteration,outerInitializer")]
	public void VerifiedDirectJumpReleasesSurviveCallableLowering(string fixture, string functionName, string continued, string broken)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[original];
		Assert.Same(plan, plans[lowered]);
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.Equal(continued, string.Join(",", Assert.Single(plan.DirectJumpReleases, pair => pair.Key is ContinueStatementSyntax).Value.Select(owner => owner.Name)));
		Assert.Equal(broken, string.Join(",", Assert.Single(plan.DirectJumpReleases, pair => pair.Key is BreakStatementSyntax).Value.Select(owner => owner.Name)));
		Assert.All(plan.DirectJumpReleases.Keys, jump => Assert.Contains(jump, Descendants(lowered.Body!)));

		static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
		{
			yield return node;
			foreach (var child in node.GetChildren())
			{
				foreach (var descendant in Descendants(child))
				{
					yield return descendant;
				}
			}
		}
	}

	/// <summary>
	/// Normal block exit, loop backedge and condition exhaustion project
	/// the exact acquired declarations, not the rebuilt source containers.
	/// Terminal-only owners must not acquire a normal completion plan.
	/// </summary>
	[Theory]
	[InlineData("LexicalHeapReturnCleanup", "Choose", "temporary")]
	[InlineData("NormalScopeHeapReturnCleanup", "Choose", "elseOwner;second,first")]
	[InlineData("LoopInvariantHeapReturnCleanup", "Run", "iteration")]
	[InlineData("ForInvariantHeapReturnCleanup", "Run", "initializer;iteration")]
	[InlineData("ForInvariantHeapReturnCleanup", "ReturnInitializer", "iteration;selected")]
	public void VerifiedNormalScopeReleasesSurviveCallableLowering(string fixture, string functionName, string expected)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[original];
		Assert.Same(plan, plans[lowered]);
		var groups = plan.NormalScopeReleases.Values.Select(completion => string.Join(",", completion.ReleasedBackings.Select(owner => owner.Name)))
			.Distinct(StringComparer.Ordinal).OrderBy(group => group, StringComparer.Ordinal);
		Assert.Equal(expected, string.Join(";", groups));
		foreach (var (owner, completion) in plan.NormalScopeReleases)
		{
			Assert.Contains(owner, completion.Owners);
			Assert.Equal(completion.Owners.ToArray(), completion.ReleasedBackings.ToArray());
			Assert.All(completion.Owners, declaration => Assert.Same(completion, plan.NormalScopeReleases[declaration]));
			Assert.Contains(owner, Descendants(lowered.Body!));
		}

		static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
		{
			yield return node;
			foreach (var child in node.GetChildren())
			{
				foreach (var descendant in Descendants(child))
				{
					yield return descendant;
				}
			}
		}
	}

	/// <summary>
	/// Shared cleanup bodies retain the checked local releases across all
	/// invocation copies, including the normal and explicit finally routes.
	/// The source identity is independent of the generated declaration.
	/// </summary>
	[Theory]
	[InlineData("RoutedActionHeapCleanup", "Build", "innerResource;outerResource", 2)]
	[InlineData("InferredDeferHeapReturnCleanup", "Build", "innerResource;outerResource", 1)]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "Counted", "actionResource", 1)]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "Stacked", "actionResource;secondResource", 1)]
	[InlineData("InferredTryHeapReturnCleanup", "Build", "cleanup;temporary", 2)]
	public void VerifiedSharedCleanupReleasesSurviveActionCopies(string fixture, string functionName, string expected, int minimumCopies)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Equal(expected, string.Join(";", plan.NormalScopeReleases.Keys.Select(owner => owner.Name).OrderBy(name => name, StringComparer.Ordinal)));
		var declarations = Descendants(lowered.Body!).OfType<VariableDeclarationSyntax>().ToArray();
		foreach (var (identity, completion) in plan.NormalScopeReleases)
		{
			var copies = declarations.Where(declaration => ReferenceEquals(declaration.CleanupOrigin ?? declaration, identity)).ToArray();
			Assert.NotEmpty(copies);
			Assert.Contains(identity, completion.ReleasedBackings);
			if (copies.Any(copy => copy.CleanupOrigin is not null))
			{
				Assert.True(copies.Length >= minimumCopies);
				Assert.All(copies, copy => Assert.Same(identity, copy.CleanupOrigin));
			}
		}

		static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
		{
			yield return node;
			foreach (var child in node.GetChildren())
			{
				foreach (var descendant in Descendants(child))
				{
					yield return descendant;
				}
			}
		}
	}

	/// <summary>
	/// The inner owner's backing is discharged before the outer action,
	/// independently of the final return or loop jump edge.
	/// </summary>
	[Theory]
	[InlineData("Build", 1)]
	[InlineData("Run", 2)]
	public void VerifiedRoutedCleanupReleasesBeforeNextAction(string functionName, int count)
	{
		var (_, context) = AnalyzeProject("Memory/RoutedOuterOwnerCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Equal(count, plan.RoutedReleases.Count);
		foreach (var (site, boundary) in plan.RoutedReleases)
		{
			Assert.Equal("nested", Assert.Single(boundary.ReleasedBackings).Name);
			Assert.Equal(functionName == "Build" ? 1 : 0, site.Ordinal);
			Assert.Contains(Descendants(lowered.Body!), node => node is BlockStatementSyntax block && block.CleanupExit == site);
		}

		if (functionName == "Run")
		{
			Assert.Equal(2, plan.DirectJumpReleases.Count);
			Assert.All(plan.DirectJumpReleases.Values, releases => Assert.Equal("iteration", Assert.Single(releases).Name));
		}

		static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
		{
			yield return node;
			foreach (var child in node.GetChildren())
			{
				foreach (var descendant in Descendants(child))
				{
					yield return descendant;
				}
			}
		}
	}

	/// <summary>
	/// A changed terminal owner selection cannot be projected for LLVM even
	/// when the original body has a valid independent MIR publication.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void VerifiedHeapReturnProjectionRejectsChangedTerminalSelection(bool changeRelease)
	{
		var (_, context) = AnalyzeProject("Memory/InferredHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Ambiguous");
		Assert.True(context.HasInferredHeapReturnPlan(function));
		Assert.True(context.PrepareVerifiedHeapReturnPlans().ContainsKey(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var (returned, selection) = Assert.Single(plan);
		Assert.NotNull(selection.ElseBackings);
		context.DirectHeapReturnPlans[function] = new Dictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>(ReferenceEqualityComparer.Instance)
		{
			[returned] = changeRelease
				? selection with { ReleasedBackings = [], ElseReleasedBackings = [] }
				: selection with { Backings = selection.ElseBackings!, ElseBackings = selection.Backings }
		};

		Assert.False(context.PrepareVerifiedHeapReturnPlans().ContainsKey(function));
	}

	/// <summary>
	/// The production foreach adapter rebuilds callable containers even without
	/// a foreach loop. The actual return edges and acquired owner declarations
	/// must retain their exact checked plan, including an empty transfer on None.
	/// </summary>
	[Theory]
	[InlineData("DirectHeapReturnCleanup", "Choose", 2)]
	[InlineData("AliasHeapReturnCleanup", "Choose", 2)]
	[InlineData("ProjectedHeapReturnCleanup", "Choose", 2)]
	[InlineData("ProjectedHeapReturnCleanup", "ChooseAlias", 2)]
	[InlineData("MutatedHeapReturnCleanup", "Choose", 2)]
	[InlineData("CalledHeapReturnCleanup", "Choose", 2)]
	[InlineData("CallbackHeapReturnCleanup", "Choose", 2)]
	[InlineData("ComputedHeapReturnCleanup", "Choose", 2)]
	[InlineData("EmptyHeapReturnCleanup", "Build", 2)]
	[InlineData("EmptyHeapReturnCleanup", "Absent", 1)]
	[InlineData("LexicalHeapReturnCleanup", "Choose", 2)]
	[InlineData("LexicalHeapReturnCleanup", "Absent", 1)]
	[InlineData("DefaultHeapReturnCleanup", "Build", 2)]
	[InlineData("DefaultHeapReturnCleanup", "Absent", 1)]
	[InlineData("ReboundHeapReturnCleanup", "Choose", 2)]
	[InlineData("ReboundHeapReturnCleanup", "Join", 1)]
	[InlineData("ReboundHeapReturnCleanup", "Snapshot", 1)]
	[InlineData("ReboundHeapReturnCleanup", "Ambiguous", 1)]
	[InlineData("ReboundHeapReturnCleanup", "AmbiguousWithElse", 1)]
	[InlineData("ReboundHeapReturnCleanup", "NonAdjacent", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Replace", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Snapshot", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Join", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Select", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "SelectNullable", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "ClearNullable", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "ReplaceBoth", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "RetainSibling", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "Snapshot", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "Select", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "DifferentFields", 1)]
	[InlineData("LoopInvariantHeapReturnCleanup", "Run", 1)]
	[InlineData("LoopInvariantHeapReturnCleanup", "RunDescriptor", 1)]
	[InlineData("LoopInvariantHeapReturnCleanup", "ReturnInside", 2)]
	[InlineData("ForInvariantHeapReturnCleanup", "Run", 1)]
	[InlineData("ForInvariantHeapReturnCleanup", "ReturnInitializer", 2)]
	[InlineData("ForInvariantHeapReturnCleanup", "Nested", 1)]
	[InlineData("LoopRecoveredHeapReturnCleanup", "Run", 1)]
	[InlineData("LoopRecoveredHeapReturnCleanup", "RunDescriptor", 1)]
	[InlineData("LoopRecoveredHeapReturnCleanup", "RunEarly", 2)]
	[InlineData("AggregateHeapReturnCleanup", "Build", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildPair", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildOptional", 2)]
	[InlineData("BoundAggregateHeapReturn", "BuildNullable", 2)]
	[InlineData("BoundAggregateHeapReturn", "BuildAbsent", 1)]
	[InlineData("NullableHeapReturnCleanup", "Build", 2)]
	[InlineData("NullableHeapReturnCleanup", "Absent", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildLocalPair", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildLocalNullable", 2)]
	[InlineData("BoundAggregateHeapReturn", "BuildLocalAbsent", 1)]
	[InlineData("LocalAggregateHeapReturnCleanup", "Build", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildConditional", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildConditionalNullable", 1)]
	[InlineData("ConditionalHeapReturnCleanup", "Build", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildDistinct", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildMaybe", 1)]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "Build", 1)]
	public void PostBindingLoweringPreservesBackingTransferPlan(string name, string functionName, int returnCount)
	{
		var (_, context) = AnalyzeProject($"Memory/{name}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var plan = context.GetDirectHeapReturnPlan(original);
		Assert.NotNull(plan);

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		Assert.NotSame(original, lowered);
		Assert.Same(plan, context.GetDirectHeapReturnPlan(lowered));

		var nodes = Descendants(lowered.Body).ToArray();
		var returns = nodes.OfType<ReturnStatementSyntax>().ToArray();
		Assert.Equal(returnCount, returns.Length);
		Assert.Equal(returnCount, plan!.Count);
		foreach (var returned in returns)
		{
			Assert.True(plan.TryGetValue(returned, out var owners));
			Assert.NotNull(owners);
			foreach (var owner in owners!.Backings.Concat(owners.ElseBackings ?? []))
			{
				Assert.Contains(nodes, candidate => ReferenceEquals(candidate, owner));
			}

			if (functionName is "Ambiguous" or "AmbiguousWithElse" or "NonAdjacent")
			{
				Assert.True(owners.SplitPredecessor);
				Assert.Equal(functionName == "NonAdjacent" ? 2 : 0, owners.PredecessorCopies);
				Assert.Equal("second", Assert.Single(owners.Backings).Name);
				Assert.Equal("first", Assert.Single(owners.ElseBackings!).Name);
			}

			if (name == "MutableDescriptorHeapReturnCleanup" && functionName is "Select" or "SelectNullable")
			{
				Assert.True(owners.SplitPredecessor);
				Assert.Equal("second", Assert.Single(owners.Backings).Name);
				Assert.NotNull(owners.ElseBackings);
				if (functionName == "SelectNullable")
					Assert.Empty(owners.ElseBackings!);
				else
					Assert.Equal("first", Assert.Single(owners.ElseBackings!).Name);
			}

			if (functionName == "DifferentFields")
			{
				Assert.True(owners.SplitPredecessor);
				Assert.Equal(0, owners.PredecessorCopies);
				Assert.IsType<ExpressionStatementSyntax>(Assert.Single(owners.PredecessorStatements));
				Assert.Equal(new[] { "first", "second" }, owners.Backings.Select(owner => owner.Name));
				Assert.Equal("second", Assert.Single(owners.ElseBackings!).Name);
			}

			if (functionName is "BuildDistinct" or "BuildMaybe" || name == "ConditionalDistinctHeapReturnCleanup")
			{
				Assert.Single(owners.Backings);
				Assert.NotNull(owners.ElseBackings);
				Assert.Equal(functionName == "BuildMaybe" || name == "ConditionalDistinctHeapReturnCleanup" ? 0 : 1, owners.ElseBackings!.Count);
			}
		}

		if (functionName is "BuildOptional" or "BuildNullable" or "BuildAbsent" or "Absent" or "BuildLocalNullable" or "BuildLocalAbsent"
			|| name is "NullableHeapReturnCleanup" or "DefaultHeapReturnCleanup" || functionName == "ClearNullable")
			Assert.Single(plan.Values, owners => owners.Backings.Count == 0 && owners.ElseBackings is null);

		static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
		{
			yield return node;
			foreach (var child in node.GetChildren())
			{
				foreach (var descendant in Descendants(child))
				{
					yield return descendant;
				}
			}
		}
	}

	/// <summary>
	/// A tagged aggregate transfers only its active backing references.
	/// None retains no backing obligation, and unrelated owners on both
	/// branches are destroyed in reverse acquisition order.
	/// </summary>
	[Theory]
	[InlineData("NormalScopeHeapReturnCleanup", "-O0", "80\n70\n90\n10\n60\n90\n10")]
	[InlineData("NormalScopeHeapReturnCleanup", "-O3", "80\n70\n90\n10\n60\n90\n10")]
	[InlineData("TaggedHeapReturnCleanup", "-O0", "90\n80\n10\n90\n80\n0")]
	[InlineData("TaggedHeapReturnCleanup", "-O3", "90\n80\n10\n90\n80\n0")]
	[InlineData("InferredTaggedHeapReturnCleanup", "-O0", "90\n10\n90\n0\n70\n7")]
	[InlineData("InferredTaggedHeapReturnCleanup", "-O3", "90\n10\n90\n0\n70\n7")]
	[InlineData("InferredResultHeapReturnCleanup", "-O0", "90\n80\n10\n90\n80\n0")]
	[InlineData("InferredResultHeapReturnCleanup", "-O3", "90\n80\n10\n90\n80\n0")]
	[InlineData("InferredTryHeapReturnCleanup", "-O0", "70\n80\n90\n10\n70\n80\n90\n20")]
	[InlineData("InferredTryHeapReturnCleanup", "-O3", "70\n80\n90\n10\n70\n80\n90\n20")]
	[InlineData("InferredOwnerDeferHeapReturnCleanup", "-O0", "90\n10\n12\n2\n11\n1\n90\n10")]
	[InlineData("InferredOwnerDeferHeapReturnCleanup", "-O3", "90\n10\n12\n2\n11\n1\n90\n10")]
	[InlineData("PartialOpaqueOwnerDeferHeapCleanup", "-O0", "10\n90\n11\n10\n12\n2\n11\n1\n90\n11\n20\n80\n72\n71\n70\n60\n91\n21\n20\n80\n72\n71\n70\n60\n91\n21\n40\n80\n72\n70\n60\n92\n41\n40\n80\n72\n70\n60\n92\n41\n10\n2\n13\n12\n11\n3\n1\n90\n11\n20\n21\n31\n32\n33\n22\n23\n90\n21\n30\n53\n52\n51\n43\n42\n41\n90\n31")]
	[InlineData("PartialOpaqueOwnerDeferHeapCleanup", "-O3", "10\n90\n11\n10\n12\n2\n11\n1\n90\n11\n20\n80\n72\n71\n70\n60\n91\n21\n20\n80\n72\n71\n70\n60\n91\n21\n40\n80\n72\n70\n60\n92\n41\n40\n80\n72\n70\n60\n92\n41\n10\n2\n13\n12\n11\n3\n1\n90\n11\n20\n21\n31\n32\n33\n22\n23\n90\n21\n30\n53\n52\n51\n43\n42\n41\n90\n31")]
	[InlineData("ExternalHeapReturnCleanup", "-O0", "90\n10\n90\n20\n80\n30")]
	[InlineData("ExternalHeapReturnCleanup", "-O3", "90\n10\n90\n20\n80\n30")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "-O0", "90\n20\n80\n30\n70\n30")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "-O3", "90\n20\n80\n30\n70\n30")]
	[InlineData("HeapSliceReturnCleanup", "-O0", "70\n80")]
	[InlineData("HeapSliceReturnCleanup", "-O3", "70\n80")]
	[InlineData("PartialOpaqueHeapCleanup", "-O0", "10\n90\n11\n20\n91\n21\n20\n81\n91\n21")]
	[InlineData("PartialOpaqueHeapCleanup", "-O3", "10\n90\n11\n20\n91\n21\n20\n81\n91\n21")]
	[InlineData("PartialOpaqueLexicalHeapCleanup", "-O0", "30\n61\n60\n31\n30\n61\n60\n70\n70\n70\n31\n40\n80\n41\n40\n80\n41")]
	[InlineData("PartialOpaqueLexicalHeapCleanup", "-O3", "30\n61\n60\n31\n30\n61\n60\n70\n70\n70\n31\n40\n80\n41\n40\n80\n41")]
	[InlineData("PartialOpaqueDescriptorHeapCleanup", "-O0", "10\n90\n41\n20\n80\n21\n7\n20\n80\n0")]
	[InlineData("PartialOpaqueDescriptorHeapCleanup", "-O3", "10\n90\n41\n20\n80\n21\n7\n20\n80\n0")]
	[InlineData("PartialOpaqueProtectedHeapCleanup", "-O0", "10\n80\n70\n60\n90\n11\n10\n80\n70\n60\n90\n11\n20\n71\n81\n91\n21\n20\n81\n91\n21\n30\n72\n31\n30\n73\n72\n31\n30\n73\n72\n31")]
	[InlineData("PartialOpaqueProtectedHeapCleanup", "-O3", "10\n80\n70\n60\n90\n11\n10\n80\n70\n60\n90\n11\n20\n71\n81\n91\n21\n20\n81\n91\n21\n30\n72\n31\n30\n73\n72\n31\n30\n73\n72\n31")]
	[InlineData("DisjointOpaqueHeapCleanup", "-O0", "10\n90\n11")]
	[InlineData("DisjointOpaqueHeapCleanup", "-O3", "10\n90\n11")]
	[InlineData("IsolatedOpaqueHeapReturnCleanup", "-O0", "10\n90\n11\n80\n20\n70\n21\n30\n60\n31\n40\n41\n50\n42")]
	[InlineData("IsolatedOpaqueHeapReturnCleanup", "-O3", "10\n90\n11\n80\n20\n70\n21\n30\n60\n31\n40\n41\n50\n42")]
	[InlineData("DetachedSnapshotHeapCleanup", "-O0", "10\n90\n11\n20\n30\n91\n31")]
	[InlineData("DetachedSnapshotHeapCleanup", "-O3", "10\n90\n11\n20\n30\n91\n31")]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "-O0", "10\n90\n11\n20\n30\n91\n31")]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "-O3", "10\n90\n11\n20\n30\n91\n31")]
	[InlineData("NestedHeapScalarCleanup", "-O0", "10\n11\n20\n30\n31")]
	[InlineData("NestedHeapScalarCleanup", "-O3", "10\n11\n20\n30\n31")]
	[InlineData("ExactStructuralForeachCleanup", "-O0", "61\n62\n63\n90\n12\n61\n62\n90\n11\n61\n62\n90\n12\n90\n12")]
	[InlineData("ExactStructuralForeachCleanup", "-O3", "61\n62\n63\n90\n12\n61\n62\n90\n11\n61\n62\n90\n12\n90\n12")]
	[InlineData("PartialStructuralForeachCleanup", "-O0", "12\n61\n62\n63\n90\n13\n12\n61\n62\n90\n13\n12\n61\n62\n90\n13\n12\n90\n13")]
	[InlineData("PartialStructuralForeachCleanup", "-O3", "12\n61\n62\n63\n90\n13\n12\n61\n62\n90\n13\n12\n61\n62\n90\n13\n12\n90\n13")]
	[InlineData("TerminalHeapReleaseOrder", "-O0", "60\n70\n80\n90\n10\n70\n80\n90\n10")]
	[InlineData("TerminalHeapReleaseOrder", "-O3", "60\n70\n80\n90\n10\n70\n80\n90\n10")]
	[InlineData("GenericHeapReturnCleanup", "-O0", "90\n10\n80\n20")]
	[InlineData("GenericHeapReturnCleanup", "-O3", "90\n10\n80\n20")]
	[InlineData("CapturedCallbackHeapReturnCleanup", "-O0", "90\n10\n80\n20\n70\n30\n60\n40")]
	[InlineData("CapturedCallbackHeapReturnCleanup", "-O3", "90\n10\n80\n20\n70\n30\n60\n40")]
	[InlineData("DirectCallbackHeapReturnCleanup", "-O0", "90\n10")]
	[InlineData("DirectCallbackHeapReturnCleanup", "-O3", "90\n10")]
	[InlineData("ReceiverHeapReturnCleanup", "-O0", "90\n20\n80\n10")]
	[InlineData("ReceiverHeapReturnCleanup", "-O3", "90\n20\n80\n10")]
	[InlineData("ConsoleHeapReturnCleanup", "-O0", "100\n90\n10\n30\n80\n30")]
	[InlineData("ConsoleHeapReturnCleanup", "-O3", "100\n90\n10\n30\n80\n30")]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "-O0", "90\n10\n2\n13\n12\n11\n3\n1\n90\n10\n21\n31\n32\n33\n22\n23\n90\n20\n53\n52\n51\n43\n42\n41\n90\n30")]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "-O3", "90\n10\n2\n13\n12\n11\n3\n1\n90\n10\n21\n31\n32\n33\n22\n23\n90\n20\n53\n52\n51\n43\n42\n41\n90\n30")]
	[InlineData("RoutedOuterOwnerCleanup", "-O0", "80\n70\n60\n90\n10\n80\n70\n60\n90\n10\n40\n50\n60\n40\n50\n60\n90\n20")]
	[InlineData("RoutedOuterOwnerCleanup", "-O3", "80\n70\n60\n90\n10\n80\n70\n60\n90\n10\n40\n50\n60\n40\n50\n60\n90\n20")]
	[InlineData("RoutedActionHeapCleanup", "-O0", "80\n70\n90\n10\n80\n70\n90\n10")]
	[InlineData("RoutedActionHeapCleanup", "-O3", "80\n70\n90\n10\n80\n70\n90\n10")]
	[InlineData("InferredDeferHeapReturnCleanup", "-O0", "80\n70\n90\n10")]
	[InlineData("InferredDeferHeapReturnCleanup", "-O3", "80\n70\n90\n10")]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "-O0", "90\n10\n60\n60\n90\n10\n90\n20\n71\n80\n70\n90\n20")]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "-O3", "90\n10\n60\n60\n90\n10\n90\n20\n71\n80\n70\n90\n20")]
	[InlineData("PartialOpaqueTargetedDeferHeapCleanup", "-O0", "10\n90\n11\n10\n60\n60\n90\n11\n20\n90\n21\n20\n71\n80\n70\n90\n21")]
	[InlineData("PartialOpaqueTargetedDeferHeapCleanup", "-O3", "10\n90\n11\n10\n60\n60\n90\n11\n20\n90\n21\n20\n71\n80\n70\n90\n21")]
	[InlineData("PartialOpaqueForeachHeapCleanup", "-O0", "10\n61\n62\n63\n90\n11\n10\n61\n62\n90\n11\n20\n71\n72\n73\n91\n21\n20\n71\n72\n91\n21")]
	[InlineData("PartialOpaqueForeachHeapCleanup", "-O3", "10\n61\n62\n63\n90\n11\n10\n61\n62\n90\n11\n20\n71\n72\n73\n91\n21\n20\n71\n72\n91\n21")]
	[InlineData("PartialOpaqueCallbackHeapCleanup", "-O0", "10\n90\n20\n20\n80\n30\n30\n39\n70\n40")]
	[InlineData("PartialOpaqueCallbackHeapCleanup", "-O3", "10\n90\n20\n20\n80\n30\n30\n39\n70\n40")]
	[InlineData("IndependentHeapReleaseCleanup", "-O0", "10\n90\n11\n10\n90\n20\n61\n62\n63\n91\n30\n40\n71\n72\n73\n92\n41\n40\n71\n72\n92\n41\n50\n81\n82\n93\n50")]
	[InlineData("IndependentHeapReleaseCleanup", "-O3", "10\n90\n11\n10\n90\n20\n61\n62\n63\n91\n30\n40\n71\n72\n73\n92\n41\n40\n71\n72\n92\n41\n50\n81\n82\n93\n50")]
	[InlineData("PartialOpaqueReceiverHeapCleanup", "-O0", "10\n90\n10\n20\n80\n21\n30\n31\n70\n30")]
	[InlineData("PartialOpaqueReceiverHeapCleanup", "-O3", "10\n90\n10\n20\n80\n21\n30\n31\n70\n30")]
	[InlineData("PartialOpaqueLambdaHeapCleanup", "-O0", "9\n90\n10\n19\n80\n20\n29\n70\n30\n39\n60\n40")]
	[InlineData("PartialOpaqueLambdaHeapCleanup", "-O3", "9\n90\n10\n19\n80\n20\n29\n70\n30\n39\n60\n40")]
	[InlineData("ExternalOpaqueHeapCleanup", "-O0", "20\n90\n10\n20\n80\n21\n21\n70\n30\n40\n21\n60\n41")]
	[InlineData("ExternalOpaqueHeapCleanup", "-O3", "20\n90\n10\n20\n80\n21\n21\n70\n30\n40\n21\n60\n41")]
	[InlineData("ScalarReferenceLocalCleanup", "-O0", "10\n81\n11")]
	[InlineData("ScalarReferenceLocalCleanup", "-O3", "10\n81\n11")]
	[InlineData("ExtensionHeapReturnCleanup", "-O0", "90\n11\n21\n80\n22\n11\n70\n50")]
	[InlineData("ExtensionHeapReturnCleanup", "-O3", "90\n11\n21\n80\n22\n11\n70\n50")]
	[InlineData("GenericExtensionHeapReturnCleanup", "-O0", "90\n10\n80\n20\n70\n30\n60\n40")]
	[InlineData("GenericExtensionHeapReturnCleanup", "-O3", "90\n10\n80\n20\n70\n30\n60\n40")]
	[InlineData("PrivateScalarArrayCleanup", "-O0", "40\n10\n63\n90\n11\n91\n20\n91\n30")]
	[InlineData("PrivateScalarArrayCleanup", "-O3", "40\n10\n63\n90\n11\n91\n20\n91\n30")]
	[InlineData("PrivateBackingAccessCleanup", "-O0", "10\n90\n11\n20\n60\n71\n21\n30\n90\n31\n40\n50\n60\n41\n60\n82\n61\n70\n91\n100\n71")]
	[InlineData("PrivateBackingAccessCleanup", "-O3", "10\n90\n11\n20\n60\n71\n21\n30\n90\n31\n40\n50\n60\n41\n60\n82\n61\n70\n91\n100\n71")]
	[InlineData("PrivateWholeObjectLoanCleanup", "-O0", "10\n111\n11\n61\n30\n141\n31\n91\n70\n100\n71")]
	[InlineData("PrivateWholeObjectLoanCleanup", "-O3", "10\n111\n11\n61\n30\n141\n31\n91\n70\n100\n71")]
	[InlineData("PrivateReboundLoanCleanup", "-O0", "10\n90\n11\n10\n90\n11\n60\n40\n100\n41\n130\n110\n150\n111\n171\n160\n200\n161")]
	[InlineData("PrivateReboundLoanCleanup", "-O3", "10\n90\n11\n10\n90\n11\n60\n40\n100\n41\n130\n110\n150\n111\n171\n160\n200\n161")]
	[InlineData("PrivateScalarLoanAccessCleanup", "-O0", "10\n111\n11\n41\n30\n81\n31")]
	[InlineData("PrivateScalarLoanAccessCleanup", "-O3", "10\n111\n11\n41\n30\n81\n31")]
	[InlineData("PrivateReturnedLoanCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31\n50\n160\n51\n50\n170\n51\n100\n80\n210\n81")]
	[InlineData("PrivateReturnedLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31\n50\n160\n51\n50\n170\n51\n100\n80\n210\n81")]
	[InlineData("PrivateReceiverLoanCleanup", "-O0", "10\n120\n11\n51\n40\n161\n41")]
	[InlineData("PrivateReceiverLoanCleanup", "-O3", "10\n120\n11\n51\n40\n161\n41")]
	[InlineData("PrivateFieldReborrowCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateFieldReborrowCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateDescriptorLoanCleanup", "-O0", "10\n117\n11\n40\n30\n129\n31")]
	[InlineData("PrivateNullableLoanCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateUnionLoanCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateResultLoanCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "-O0", "10\n117\n11\n40\n30\n129\n31")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "-O0", "10\n120\n11\n40\n30\n132\n31")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "-O0", "10\n142\n11\n40\n30\n164\n31")]
	[InlineData("PrivateDescriptorReplacementCleanup", "-O0", "10\n142\n11\n40\n30\n164\n31")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "-O0", "10\n162\n11\n40\n30\n199\n31")]
	[InlineData("PrivateDescriptorLoanCleanup", "-O3", "10\n117\n11\n40\n30\n129\n31")]
	[InlineData("PrivateNullableLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateUnionLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateEmptyScopeReleaseCleanup", "-O0", "40\n10\n90\n11")]
	[InlineData("PrivateEmptyScopeReleaseCleanup", "-O3", "40\n10\n90\n11")]
	[InlineData("PrivateJumpDispositionCleanup", "-O0", "40\n70\n41\n71\n10\n90\n11")]
	[InlineData("PrivateJumpDispositionCleanup", "-O3", "40\n70\n41\n71\n10\n90\n11")]
	[InlineData("PrivateRoutedDispositionCleanup", "-O0", "10\n40\n80\n70\n60\n90\n11\n10\n40\n80\n70\n60\n90\n11")]
	[InlineData("PrivateRoutedDispositionCleanup", "-O3", "10\n40\n80\n70\n60\n90\n11\n10\n40\n80\n70\n60\n90\n11")]
	[InlineData("PrivateUnresolvedRoutedCleanup", "-O0", "10\n40\n80\n60\n90\n11\n10\n40\n80\n60\n90\n11")]
	[InlineData("PrivateUnresolvedRoutedCleanup", "-O3", "10\n40\n80\n60\n90\n11\n10\n40\n80\n60\n90\n11")]
	[InlineData("PrivateConditionalDispositionCleanup", "-O0", "10\n20\n90\n11\n10\n20\n90\n21")]
	[InlineData("PrivateConditionalDispositionCleanup", "-O3", "10\n20\n90\n11\n10\n20\n90\n21")]
	[InlineData("PrivatePredecessorDispositionCleanup", "-O0", "10\n20\n90\n21\n10\n20\n90\n11")]
	[InlineData("PrivatePredecessorDispositionCleanup", "-O3", "10\n20\n90\n21\n10\n20\n90\n11")]
	[InlineData("PrivateUnresolvedOnlyCleanup", "-O0", "10\n11")]
	[InlineData("PrivateUnresolvedOnlyCleanup", "-O3", "10\n11")]
	[InlineData("PrivateErrorDispositionCleanup", "-O0", "10\n40\n72\n11\n10\n40\n73\n72\n11\n10\n40\n73\n72\n11")]
	[InlineData("PrivateErrorDispositionCleanup", "-O3", "10\n40\n72\n11\n10\n40\n73\n72\n11\n10\n40\n73\n72\n11")]
	[InlineData("PrivateResultLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "-O3", "10\n117\n11\n40\n30\n129\n31")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "-O3", "10\n120\n11\n40\n30\n132\n31")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "-O3", "10\n142\n11\n40\n30\n164\n31")]
	[InlineData("PrivateDescriptorReplacementCleanup", "-O3", "10\n142\n11\n40\n30\n164\n31")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "-O3", "10\n162\n11\n40\n30\n199\n31")]
	[InlineData("NullableHeapReturnCleanup", "-O0", "90\n80\n10\n90\n80\n0\n70\n0")]
	[InlineData("NullableHeapReturnCleanup", "-O3", "90\n80\n10\n90\n80\n0\n70\n0")]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "-O0", "90\n10\n90\n0")]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "-O3", "90\n10\n90\n0")]
	[InlineData("InferredConditionalHeapReturnCleanup", "-O0", "90\n10\n90\n20\n90\n10\n90\n0")]
	[InlineData("InferredConditionalHeapReturnCleanup", "-O3", "90\n10\n90\n20\n90\n10\n90\n0")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "-O0", "90\n20\n90\n10\n90\n20\n90\n10\n90\n30\n90\n40")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "-O3", "90\n20\n90\n10\n90\n20\n90\n10\n90\n30\n90\n40")]
	[InlineData("DefaultHeapReturnCleanup", "-O0", "90\n10\n90\n0\n70\n0")]
	[InlineData("DefaultHeapReturnCleanup", "-O3", "90\n10\n90\n0\n70\n0")]
	[InlineData("MutableDescriptorHeapReturnCleanup", "-O0", "90\n20\n90\n10\n90\n20\n90\n20\n90\n20\n90\n10\n90\n20\n90\n0\n90\n0")]
	[InlineData("MutableDescriptorHeapReturnCleanup", "-O3", "90\n20\n90\n10\n90\n20\n90\n20\n90\n20\n90\n10\n90\n20\n90\n0\n90\n0")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "-O0", "90\n40\n90\n30\n90\n20\n90\n30\n90\n20\n90\n30\n90\n40")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "-O3", "90\n40\n90\n30\n90\n20\n90\n30\n90\n20\n90\n30\n90\n40")]
	[InlineData("LoopInvariantHeapReturnCleanup", "-O0", "90\n10\n70\n70\n70\n90\n10\n80\n80\n90\n10\n60\n60\n10\n60\n20\n10")]
	[InlineData("LoopInvariantHeapReturnCleanup", "-O3", "90\n10\n70\n70\n70\n90\n10\n80\n80\n90\n10\n60\n60\n10\n60\n20\n10")]
	[InlineData("ForInvariantHeapReturnCleanup", "-O0", "80\n90\n10\n70\n70\n70\n80\n90\n10\n60\n60\n10\n60\n20\n40\n50\n70\n40\n50\n70\n80\n90\n10")]
	[InlineData("ForInvariantHeapReturnCleanup", "-O3", "80\n90\n10\n70\n70\n70\n80\n90\n10\n60\n60\n10\n60\n20\n40\n50\n70\n40\n50\n70\n80\n90\n10")]
	[InlineData("LoopRecoveredHeapReturnCleanup", "-O0", "90\n10\n70\n70\n90\n10\n90\n20\n80\n80\n90\n20\n60\n90\n10\n60\n60\n90\n20")]
	[InlineData("LoopRecoveredHeapReturnCleanup", "-O3", "90\n10\n70\n70\n90\n10\n90\n20\n80\n80\n90\n20\n60\n90\n10\n60\n60\n90\n20")]
	[InlineData("EmptyHeapReturnCleanup", "-O0", "90\n10\n8\n90\n0\n70\n0")]
	[InlineData("EmptyHeapReturnCleanup", "-O3", "90\n10\n8\n90\n0\n70\n0")]
	public void TaggedHeapReturnDischargesUnrelatedOwners(string name, string optimization, string expected)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Forming a reference-bearing aggregate transfers all distinct
	/// selected backing objects and frees an unrelated resource.
	/// </summary>
	[Theory]
	[InlineData("AggregateHeapReturnCleanup", "-O0")]
	[InlineData("AggregateHeapReturnCleanup", "-O3")]
	[InlineData("LocalAggregateHeapReturnCleanup", "-O0")]
	[InlineData("LocalAggregateHeapReturnCleanup", "-O3")]
	public void AggregateHeapReturnDischargesUnrelatedOwners(string name, string optimization)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n30", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Different field origins on the two arms can still transfer the
	/// same backing set. The unrelated resource must drop on either arm.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalHeapReturnTransfersCommonBacking(string optimization)
	{
		const string name = "ConditionalHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n10\n20\n90\n20\n10", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Heap resource destruction happens once on ordinary scope exit.
	/// The object's fields remain accessible until that invocation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void HeapDestructorExecutesBeforeBackingRelease(string optimization)
	{
		const string name = "BoundHeapDestructor";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("42\n42", output.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("MoveFail", "Use of moved variable 'r1'")]
	[InlineData("BorrowFail", "Cannot borrow 'p' because an incompatible borrow is already active")]
	[InlineData("DanglingFail", "Cannot return reference to local variable 'p'")]
	[InlineData("HeapSliceDirectReturnFail", "reference 'values' targets local variable 'values' (dangling reference)")]
	[InlineData("HeapSliceAliasReturnFail", "Cannot return reference to local variable 'copied'")]
	[InlineData("MoveHeapArrayFail", "Use of moved variable 'buffer'")]
	public void SafetyRejections(string caseName, string expectedError)
	{
		var fileName = $"Memory/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		// Assert that compilation correctly fails
		Assert.Equal(1, exitCode);

		// Assert that the exact security error is printed
		Assert.Contains(expectedError, stderr);
	}

	[Fact]
	public void E2E_Qualified_Namespace_Call_Should_Resolve_And_Execute()
	{
		// 1. Compile the entire namespace directory
		var fileName = "Modular/ConsoleNamespace";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		// 2. Execute the output binary (takes the folder name 'ConsoleNamespace')
		var (runCode, runStdout) = ExecuteBinary("ConsoleNamespace", "Modular/ConsoleNamespace");
		Assert.Equal(0, runCode);
		Assert.Contains("Value: 123", runStdout);
	}
}
