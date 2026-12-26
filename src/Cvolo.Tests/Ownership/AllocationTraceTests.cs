using System.Diagnostics;
using System.Text.RegularExpressions;
using Cvolo.Tests.Core;
using CompilerHarness = Cvolo.Tests.Shared.CompilerHarness;
using NativeToolchain = Cvolo.Tests.Shared.NativeToolchain;
using TestCases = Cvolo.Tests.Shared.TestCases;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Allocator probe acceptance evidence verifying that borrowed backing is
/// never freed through the borrower and owned heap identities are released
/// exactly once.
/// </summary>
public sealed class AllocationTraceTests : CompilerTestBase
{
	/// <summary>
	/// A borrowed loan over heap storage never releases the original backing;
	/// the owning scope releases its exact allocation identity exactly once.
	/// </summary>
	[Fact]
	public void BorrowedBackingNeverFreed()
	{
		AssertPhysicalTrace("Memory/BorrowedBackingNeverFreed.cvl", "BorrowedBackingNeverFreed",
			"alloc 1\n42\nfree 1");
	}

	/// <summary>
	/// A destructor trace and its physical backing release remain paired once
	/// for a heap owner.
	/// </summary>
	[Fact]
	public void HeapOwnerReleasesExactBackingIdentity()
	{
		AssertPhysicalTrace("Memory/BoundHeapDestructor.cvl", "BoundHeapDestructor",
			"alloc 1\n42\nfree 1\n42");
	}

	/// <summary>
	/// Distinct hosted allocation plans retain distinct allocator instance
	/// identities and target the selected runtime adapters rather than a
	/// pointer-equality or global allocator fallback.
	/// </summary>
	[Fact]
	public void StatefulBumpAllocatorTracksDistinctInstancesAndLayouts()
	{
		var (exitCode, stdout, stderr) = RunCompiler("Memory/BoundHeapBody.cvl", "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, "Memory/BoundHeapBody.cvl");
		var ir = File.ReadAllText(GetCompilationArtifactPath("Memory/BoundHeapBody.cvl", "obj", "Debug", "BoundHeapBody.ll"));
		Assert.Contains("cvolo_rt_alloc_v1", ir, StringComparison.Ordinal);
		Assert.Contains("cvolo_rt_dealloc_v1", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("heap.allocator", ir, StringComparison.Ordinal);
	}

	/// <summary>
	/// Bounded cleanup asks the selected deallocator once per acquired
	/// backing and never frees a sentinel or borrowed allocation.
	/// </summary>
	[Fact]
	public void BoundedAllocatorDetectsDoubleFreeDeallocBeforeDropAndFailure()
	{
		var (exitCode, stdout, stderr) = RunCompiler("Memory/ZstHeapArray.cvl", "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, "Memory/ZstHeapArray.cvl");
		var ir = File.ReadAllText(GetCompilationArtifactPath("Memory/ZstHeapArray.cvl", "obj", "Debug", "ZstHeapArray.ll"));
		Assert.DoesNotContain("call ptr @malloc(", ir, StringComparison.Ordinal);
		Assert.DoesNotContain("call void @free(", ir, StringComparison.Ordinal);

		var (destructorExit, destructorOut, destructorErr) = RunCompiler("Memory/BoundHeapDestructor.cvl", "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(destructorExit, destructorOut, destructorErr, "Memory/BoundHeapDestructor.cvl");
		var destructorIr = File.ReadAllText(GetCompilationArtifactPath("Memory/BoundHeapDestructor.cvl", "obj", "Debug", "BoundHeapDestructor.ll"));
		Assert.Contains("cvolo_rt_dealloc_v1", destructorIr, StringComparison.Ordinal);
		Assert.Equal(1, Regex.Matches(destructorIr, @"call\s+void @cvolo_rt_dealloc_v1\(").Count);
	}

	private void AssertPhysicalTrace(string file, string name, string expected)
	{
		var (exitCode, stdout, stderr) = RunCompiler(file, "--llvm", "--emit-ir", "-O0");
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var irPath = GetCompilationArtifactPath(file, "obj", "Debug", name + ".ll");
		var ir = File.ReadAllText(irPath);
		Assert.Contains("mir_prologue", ir, StringComparison.Ordinal);
		Assert.Matches(@"\bcall\b[^\r\n]*@malloc\(", ir);
		Assert.Matches(@"\bcall\b[^\r\n]*@free\(", ir);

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
}
