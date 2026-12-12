using System.Diagnostics;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests;

/// <summary>
/// Verifies that integration process timeouts fail the actual case and
/// preserve ordinary exit codes and both redirected output streams.
/// </summary>
public sealed class CompilerHarnessTests
{
	[Fact]
	public void ProcessResultPreservesExitCodeAndOutput()
	{
		using var process = StartShell("echo ready& echo problem 1>&2& exit /b 7", "printf 'ready\\n'; printf 'problem\\n' >&2; exit 7");
		var result = CompilerHarness.ReadProcessResult(process, "ordinary process", TimeSpan.FromSeconds(15));

		Assert.Equal(7, result.ExitCode);
		Assert.Equal("ready", result.StdOut.Trim());
		Assert.Equal("problem", result.StdErr.Trim());
	}

	[Fact]
	public void TimedOutProcessFailsWithCaseIdentityAndTerminates()
	{
		using var process = StartShell("ping -n 30 127.0.0.1 >nul", "sleep 30");
		var error = Assert.Throws<TimeoutException>(() =>
			CompilerHarness.ReadProcessResult(process, "stalled test case", TimeSpan.FromSeconds(1)));

		Assert.Contains("stalled test case", error.Message);
		Assert.True(process.HasExited);
	}

	/// <summary>
	/// Uses a platform shell to exercise both ordinary output and a
	/// subprocess that cannot finish inside the supplied timeout.
	/// </summary>
	private static Process StartShell(string windowsCommand, string unixCommand)
	{
		var windows = OperatingSystem.IsWindows();
		var start = new ProcessStartInfo
		{
			FileName = windows ? "cmd.exe" : "/bin/sh",
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};

		if (windows)
			start.ArgumentList.Add("/d");

		start.ArgumentList.Add(windows ? "/c" : "-c");
		start.ArgumentList.Add(windows ? windowsCommand : unixCommand);
		return Process.Start(start) ?? throw new InvalidOperationException("Cannot start process test shell.");
	}
}
