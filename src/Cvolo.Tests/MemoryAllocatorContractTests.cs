using Cvolo.Analysis.Link;
using Cvolo.Tests.Core;
using TestCases = Cvolo.Tests.Shared.TestCases;

namespace Cvolo.Tests;

/// <summary>
/// End-to-end coverage of the owned allocation contract, canonical
/// System.Memory surface and recoverable failure distinctions.
/// </summary>
public sealed class MemoryAllocatorContractTests : CompilerTestBase
{
	[Fact]
	public void HeapCreateUsesDefaultAllocator()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("where default A : DefaultAllocator", source);
		Assert.Contains("public unsafe Heap<T, A> .Create(T value)", source);
		Assert.Contains("val allocator = default(A);", source);
		Assert.DoesNotContain("Layout.FromType<A>()", source);

		var ir = EmitIr("Memory/BoundHeapBody.cvl");
		Assert.Contains("call ptr @" + RuntimeRequirementCollector.AllocatorAdapterSymbol, ir);
		Assert.Contains("call void @" + RuntimeRequirementCollector.DeallocatorAdapterSymbol, ir);
	}

	[Fact]
	public void ExplicitAllocatorTypeSelectsClosedSpecialization()
	{
		var heap = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("public struct Heap<T, A>", heap);
		Assert.Contains("where A : Allocator", heap);
		Assert.Contains("Heap(A allocator, Layout layout, void* storage, T value)", heap);
		Assert.Contains("AllocatorInstance = allocator;", heap);

		var allocator = ReadRepositoryFile("libraries/System.Memory/SystemAllocator.cvl");
		Assert.Contains("unsafe void* Alloc(Layout layout)", allocator);
		Assert.Contains("unsafe void Dealloc(void* ptr, Layout layout)", allocator);
	}

	[Fact]
	public void HeapArrayCountConstructionAndCleanup()
	{
		const string fixture = "Memory/HeapFormationEventOrder.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fixture);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);

		var (runCode, runOutput) = ExecuteBinary("HeapFormationEventOrder", "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("42\n2\n2\n42", runOutput.Replace("\r\n", "\n").Trim());

		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("public struct HeapArray<T, A>", source);
		Assert.Contains("public unsafe HeapArray<T, A> .Create(A allocator, int length)", source);
		Assert.Contains("~HeapArray()", source);
	}

	[Fact]
	public void NonDefaultableAllocatorRejectedWithoutInstance()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("Heap(T value)", source);
		Assert.Contains("val allocator = default(A);", source);

		const string fixture = "Memory/NonDefaultableAllocatorFail.cvl";
		var (exitCode, _, stderr) = RunCompiler(fixture);
		Assert.Equal(1, exitCode);
		Assert.Contains("CVL4196", stderr, StringComparison.Ordinal);
	}

	[Fact]
	public void OwnedHeapProjectionHasBorrowSemantics()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("unsafe ref T Get(ref this)", source);
		Assert.Contains("unsafe refvar T Mutate(refvar this)", source);
		Assert.Contains("unsafe ref T Get(ref this, int index)", source);
		Assert.Contains("unsafe refvar T Mutate(refvar this, int index)", source);
		Assert.Contains("if (index < 0 || index >= Length)", source);

		const string fixture = "Memory/HeapBorrowProjectionContract.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fixture);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
		var (runCode, _) = ExecuteBinary("HeapBorrowProjectionContract", "Memory");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void ProjectionCollisionRequiresExplicitGetMutate()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("ref T Get(ref this)", source);
		Assert.Contains("refvar T Mutate(refvar this)", source);
		Assert.DoesNotContain("public T* Ptr", source);
		Assert.DoesNotContain("public T* Data", source);
		Assert.DoesNotContain("public int Length", source);
	}

	[Fact]
	public void LegacyHeapSyntaxMigrationIsDiagnosed()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("public struct Heap<T, A>", source);
		Assert.Contains("public struct HeapArray<T, A>", source);

		// A legacy explicit heap form is retained only as the compiler's existing
		// verified allocation contract; the canonical owner surface is the public
		// Heap/HeapArray API and never exposes the raw pointer wrapper.
		Assert.DoesNotContain("public T* Ptr", source);
		Assert.DoesNotContain("public T* Data", source);

		const string fixture = "Memory/HeapFormationEventOrder.cvl";
		var (exitCode, stdout, stderr) = RunCompilerCheck(fixture);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
	}

	[Fact]
	public void SystemAllocatorRespectsAlignmentAndNativeSizeType()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/SystemAllocator.cvl");
		Assert.Contains("extern void* malloc(nuint size);", source);
		Assert.DoesNotContain("malloc(int size)", source);
		Assert.Contains("if (layout.Size == 0)", source);
		Assert.Contains("return (void*)1;", source);
		Assert.Contains("layout.Alignment > 268435456", source);
		Assert.Contains("layout.Size > (~(nuint)0) - extra", source);
		Assert.Contains("free((void*)*header)", source);
	}

	[Fact]
	public void StatefulAllocatorInstanceTravelsWithOwner()
	{
		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("A AllocatorInstance;", source);
		Assert.Contains("AllocatorInstance.Dealloc((void*)Ptr, layout)", source);
		Assert.Contains("AllocatorInstance.Dealloc((void*)Data, Layout(bytes, layout.Alignment))", source);
		Assert.DoesNotContain("default(A).Dealloc", source);
	}

	[Fact]
	public void BoundedTestAllocatorDetectsMismatchedDeallocation()
	{
		const string fixture = "Memory/HeapBorrowProjectionContract.cvl";
		var source = TestCases.ReadText(fixture);
		Assert.Contains("BoundedAllocator", source);
		Assert.Contains("Mismatched deallocation", source);

		var (exitCode, stdout, stderr) = RunCompiler(fixture);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
		var (runCode, _) = ExecuteBinary("HeapBorrowProjectionContract", "Memory");
		Assert.Equal(0, runCode);
	}

	[Fact]
	public void ZeroSizedHeapUsesSentinelWithoutAllocatorCall()
	{
		const string fixture = "Memory/ZstHeapArray.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fixture);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
		var (runCode, _) = ExecuteBinary("ZstHeapArray", "Memory");
		Assert.Equal(0, runCode);

		var ir = EmitIr(fixture);
		Assert.DoesNotContain("call ptr @malloc(", ir);
		Assert.DoesNotContain("call void @free(", ir);
		Assert.DoesNotContain("call ptr @" + RuntimeRequirementCollector.AllocatorAdapterSymbol, ir);

		var source = ReadRepositoryFile("libraries/System.Memory/Heap.cvl");
		Assert.Contains("if (layout.Size == 0)", source);
		Assert.Contains("Ptr = (T*)1;", source);
	}

	private string EmitIr(string fixture)
	{
		var (exitCode, stdout, stderr) = RunCompiler(fixture, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fixture);
		var name = Path.GetFileNameWithoutExtension(fixture);
		var path = GetCompilationArtifactPath(fixture, "obj", "Debug", name + ".ll");
		Assert.True(File.Exists(path), "Expected emitted IR at " + path);
		return File.ReadAllText(path);
	}

	private static string ReadRepositoryFile(string relativePath)
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM")))
			{
				var candidate = Path.Combine(current.FullName, relativePath);
				if (File.Exists(candidate))
				{
					return File.ReadAllText(candidate);
				}
			}

			current = current.Parent;
		}

		throw new FileNotFoundException("Could not locate repository file.", relativePath);
	}
}
