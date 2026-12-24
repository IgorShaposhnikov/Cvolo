using System.Diagnostics;
using System.Text.RegularExpressions;
using Cvolo.Tests.Shared;
using CompilerHarness = Cvolo.Tests.Shared.CompilerHarness;
using NativeToolchain = Cvolo.Tests.Shared.NativeToolchain;
using TestCases = Cvolo.Tests.Shared.TestCases;

namespace Cvolo.Tests;

public abstract class MemoryTestBase : CompilerTestBase
{
	protected void AssertPhysicalBackingTrace(string name, string expected, string optimization)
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
}

