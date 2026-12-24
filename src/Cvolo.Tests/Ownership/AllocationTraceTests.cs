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
