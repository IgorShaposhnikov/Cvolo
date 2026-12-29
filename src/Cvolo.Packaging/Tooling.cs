using System.Diagnostics;

namespace Cvolo.Packaging;

/// <summary>
/// Locates clang for compiling emitted .ll into native objects and LLVM bitcode.
/// Package Sector 3 is LLVM bitcode, so GCC is not a valid packaging fallback.
/// Prefers a bundled compiler next to the compiler host; falls back to PATH.
/// </summary>
internal static class ClangTool
{
	/// <summary>
	/// Names the executables probed through PATH and standard install locations.
	/// </summary>
	private static readonly string[] _candidates = ["clang"];

	/// <summary>
	/// Resolves the clang executable from the host bundle, PATH, or standard LLVM install locations.
	/// </summary>
	/// <returns>
	/// The resolved clang path, or <see langword="null"/> when no executable is found.
	/// </returns>
	public static string? ResolvePath()
	{
		var localName = OperatingSystem.IsWindows() ? "clang.exe" : "clang";
		var bundled = Path.Combine(AppContext.BaseDirectory, localName);
		if (File.Exists(bundled))
			return bundled;

		foreach (var candidate in _candidates)
		{
			var found = FindOnPath(candidate);
			if (found is not null)
				return found;
		}

		return FindInStandardLocations("clang");
	}

	/// <summary>
	/// Searches standard LLVM and compiler install locations after PATH.
	/// Hosts with LLVM installed but not added to PATH still resolve clang.
	/// </summary>
	/// <param name="executable">
	/// The executable name without a platform extension.
	/// </param>
	/// <returns>
	/// The resolved executable path, or <see langword="null"/> when no standard location contains it.
	/// </returns>
	internal static string? FindInStandardLocations(string executable)
	{
		var withExtension = executable;

		if (OperatingSystem.IsWindows() && !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
		{
			withExtension += ".exe";
		}

		var directories = new List<string>();

		if (OperatingSystem.IsWindows())
		{
			var llvmRootVariables = new[] { "LLVM_HOME", "LLVM_DIR" };

			foreach (var variable in llvmRootVariables)
			{
				var root = Environment.GetEnvironmentVariable(variable);
				if (!string.IsNullOrWhiteSpace(root))
				{
					directories.Add(Path.Combine(root, "bin"));
					directories.Add(root);
				}
			}

			var programFilesVariables = new[] { "ProgramFiles", "ProgramFiles(x86)" };

			foreach (var variable in programFilesVariables)
			{
				var root = Environment.GetEnvironmentVariable(variable);
				if (!string.IsNullOrWhiteSpace(root))
				{
					directories.Add(Path.Combine(root, "LLVM", "bin"));
				}
			}

			directories.Add(@"C:\Program Files\LLVM\bin");
			directories.Add(@"C:\Program Files (x86)\LLVM\bin");
		}
		else
		{
			directories.Add("/usr/bin");
			directories.Add("/usr/local/bin");
			directories.Add("/usr/lib/llvm/bin");
		}

		foreach (var directory in directories)
		{
			try
			{
				var candidate = Path.Combine(directory, withExtension);
				if (File.Exists(candidate))
					return candidate;
			}
			catch (Exception ex) when (ex is ArgumentException or PathTooLongException or UnauthorizedAccessException)
			{
				// Skip malformed install roots.
			}
		}

		return null;
	}

	/// <summary>
	/// Scans the PATH environment variable for an executable.
	/// </summary>
	/// <param name="executable">
	/// The executable name to look for on PATH.
	/// </param>
	/// <returns>
	/// The resolved executable path, or <see langword="null"/> when PATH does not contain it.
	/// </returns>
	private static string? FindOnPath(string executable)
	{
		var pathEnv = Environment.GetEnvironmentVariable("PATH");
		if (string.IsNullOrEmpty(pathEnv))
			return null;

		var withExtension = OperatingSystem.IsWindows() ? executable + ".exe" : executable;

		foreach (var dir in pathEnv.Split(Path.PathSeparator))
		{
			if (string.IsNullOrEmpty(dir))
				continue;

			try
			{
				var candidate = Path.Combine(dir, withExtension);
				if (File.Exists(candidate))
					return candidate;
			}
			catch (Exception ex) when (ex is ArgumentException or PathTooLongException or UnauthorizedAccessException)
			{
				// Skip unreadable PATH entries.
			}
		}

		return null;
	}
}

/// <summary>
/// Runs an external tool with captured output, throwing on a nonzero exit code.
/// </summary>
internal static class ProcessRunner
{
	/// <summary>
	/// Runs an external tool and waits for completion while draining its output streams.
	/// </summary>
	/// <param name="toolPath">
	/// The full path of the executable to start.
	/// </param>
	/// <param name="toolName">
	/// The display name used in failure diagnostics.
	/// </param>
	/// <param name="args">
	/// The arguments passed to the tool.
	/// </param>
	public static void Run(string toolPath, string toolName, params string[] args)
	{
		var psi = new ProcessStartInfo
		{
			FileName = toolPath,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false
		};

		foreach (var arg in args)
		{
			psi.ArgumentList.Add(arg);
		}

		using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{toolName}'.");

		// Begin draining both redirected streams before waiting for process exit. Reading
		// one stream synchronously while the child fills the other can deadlock once the
		// OS pipe buffer is full (most visible when clang emits a large diagnostic).
		var stdoutTask = process.StandardOutput.ReadToEndAsync();
		var stderrTask = process.StandardError.ReadToEndAsync();

		const int timeoutMilliseconds = 60_000;
		if (!process.WaitForExit(timeoutMilliseconds))
		{
			try
			{
				process.Kill(entireProcessTree: true);
			}
			catch
			{
			}

			var timeoutMessage = $"'{toolName}' did not exit within {timeoutMilliseconds / 1000} seconds.";

			throw new TimeoutException(timeoutMessage);
		}

		Task.WaitAll(stdoutTask, stderrTask);
		var stdout = stdoutTask.Result;
		var stderr = stderrTask.Result;

		if (process.ExitCode != 0)
		{
			var failureMessage = $"'{toolName}' failed (exit code {process.ExitCode}).\n{stderr.Trim()}\n{stdout.Trim()}";

			throw new InvalidOperationException(failureMessage);
		}
	}
}
