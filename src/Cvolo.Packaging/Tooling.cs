using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Cvolo.Packaging;

/// <summary>
/// Locates clang for compiling emitted .ll into native objects and LLVM bitcode.
/// Package Sector 3 is LLVM bitcode, so GCC is not a valid packaging fallback.
/// Searches the compiler directory, bundled tooling, the user tooling directory,
/// PATH, and standard LLVM install locations in that order.
/// </summary>
internal static class ClangTool
{
	/// <summary>
	/// The minimum LLVM major version supported for linking emitted LLVM IR.
	/// </summary>
	internal const int RequiredLlvmMajorVersion = 20;

	/// <summary>
	/// The timeout used when reading the clang version output.
	/// </summary>
	private const int VersionTimeoutMilliseconds = 10_000;

	/// <summary>
	/// Names the executables probed through PATH and standard install locations.
	/// </summary>
	private static readonly string[] _candidates = ["clang"];

	/// <summary>
	/// Resolves the clang executable from the compiler directory, bundled tooling,
	/// user tooling, PATH, or standard LLVM install locations.
	/// </summary>
	/// <returns>
	/// The resolved clang path, or <see langword="null"/> when no executable is found.
	/// </returns>
	public static string? ResolvePath()
	{
		var localName = OperatingSystem.IsWindows() ? "clang.exe" : "clang";
		foreach (var directory in GetSearchDirectories())
		{
			var bundled = Path.Combine(directory, localName);
			if (File.Exists(bundled))
				return bundled;
		}

		foreach (var candidate in _candidates)
		{
			var found = FindOnPath(candidate);
			if (found is not null)
				return found;
		}

		return FindInStandardLocations("clang");
	}

	/// <summary>
	/// Checks whether a resolved executable belongs to the compiler or user tooling directories.
	/// </summary>
	/// <param name="executablePath">
	/// The resolved executable path.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the executable is bundled with the compiler or user tooling.
	/// </returns>
	public static bool IsBundledPath(string executablePath)
	{
		var comparison = OperatingSystem.IsWindows()
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;
		var fullPath = Path.GetFullPath(executablePath);
		foreach (var directory in GetSearchDirectories())
		{
			var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
			if (fullPath.StartsWith(fullDirectory + Path.DirectorySeparatorChar, comparison))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Validates that the selected clang executable matches the LLVM IR version Cvolo emits.
	/// </summary>
	/// <param name="clangPath">
	/// The resolved clang executable path.
	/// </param>
	/// <returns>
	/// A user-facing diagnostic when the compiler version is incompatible or cannot be determined;
	/// otherwise <see langword="null"/>.
	/// </returns>
	public static string? ValidateVersion(string clangPath)
	{
		var versionOutput = ReadVersionOutput(clangPath, out var readFailureMessage);
		if (versionOutput is null)
			return readFailureMessage;

		var versionLine = versionOutput
			.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
			.FirstOrDefault()
			?.Trim() ?? versionOutput.Trim();
		var majorVersion = ParseMajorVersion(versionLine);
		if (majorVersion is null)
		{
			var parseFailureMessage = $"Could not determine the clang version from '{clangPath}' ('{versionLine}'). Cvolo requires LLVM/Clang {RequiredLlvmMajorVersion} or newer.";

			return parseFailureMessage;
		}

		if (majorVersion < RequiredLlvmMajorVersion)
		{
			var versionFailureMessage = $"Clang '{clangPath}' reports '{versionLine}', but Cvolo requires LLVM/Clang {RequiredLlvmMajorVersion} or newer to match its bundled LLVM {RequiredLlvmMajorVersion}.1.2 IR. Install clang-{RequiredLlvmMajorVersion} or newer and make 'clang' resolve to that version.";

			return versionFailureMessage;
		}

		return null;
	}

	/// <summary>
	/// Enumerates compiler-bundled and user tooling directories in lookup order.
	/// </summary>
	/// <returns>
	/// Candidate directories that may contain a bundled clang executable.
	/// </returns>
	private static IEnumerable<string> GetSearchDirectories()
	{
		var baseDirectory = AppContext.BaseDirectory;
		var runtimeIdentifier = GetRuntimeIdentifier();
		yield return baseDirectory;
		yield return Path.Combine(baseDirectory, "tooling");
		yield return Path.Combine(baseDirectory, "tooling", runtimeIdentifier);

		var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (!string.IsNullOrEmpty(userProfile))
		{
			var userTooling = Path.Combine(userProfile, ".cvolo", "tooling");
			yield return userTooling;
			yield return Path.Combine(userTooling, runtimeIdentifier);
		}
	}

	/// <summary>
	/// Builds the runtime identifier used by bundled tooling directories.
	/// </summary>
	/// <returns>
	/// The runtime identifier such as <c>linux-x64</c> or <c>win-x64</c>.
	/// </returns>
	private static string GetRuntimeIdentifier()
	{
		string osName;
		if (OperatingSystem.IsWindows())
		{
			osName = "win";
		}
		else if (OperatingSystem.IsMacOS())
		{
			osName = "osx";
		}
		else
		{
			osName = "linux";
		}

		var architecture = RuntimeInformation.ProcessArchitecture switch
		{
			Architecture.X64 => "x64",
			Architecture.Arm64 => "arm64",
			Architecture.X86 => "x86",
			Architecture.Arm => "arm",
			_ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
		};

		return $"{osName}-{architecture}";
	}

	/// <summary>
	/// Parses the major clang version from the first line of <c>clang --version</c> output.
	/// </summary>
	/// <param name="versionLine">
	/// The version output line to parse.
	/// </param>
	/// <returns>
	/// The parsed major version, or <see langword="null"/> when no version number is present.
	/// </returns>
	private static int? ParseMajorVersion(string versionLine)
	{
		var markerIndex = versionLine.IndexOf("version", StringComparison.OrdinalIgnoreCase);
		if (markerIndex < 0)
			return null;

		var index = markerIndex + "version".Length;
		while (index < versionLine.Length && char.IsWhiteSpace(versionLine[index]))
			index++;

		var start = index;
		while (index < versionLine.Length && char.IsAsciiDigit(versionLine[index]))
			index++;

		if (index == start)
			return null;

		return int.TryParse(versionLine.AsSpan(start, index - start), NumberStyles.None, CultureInfo.InvariantCulture, out var majorVersion)
			? majorVersion
			: null;
	}

	/// <summary>
	/// Executes <c>clang --version</c> and captures its version output.
	/// </summary>
	/// <param name="clangPath">
	/// The resolved clang executable path.
	/// </param>
	/// <param name="failureMessage">
	/// A diagnostic when the version output cannot be read.
	/// </param>
	/// <returns>
	/// The captured version output, or <see langword="null"/> when the executable could not be queried.
	/// </returns>
	private static string? ReadVersionOutput(string clangPath, out string? failureMessage)
	{
		failureMessage = null;
		try
		{
			var startInfo = new ProcessStartInfo
			{
				FileName = clangPath,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true
			};
			startInfo.ArgumentList.Add("--version");

			using var process = Process.Start(startInfo);
			if (process is null)
			{
				failureMessage = $"Could not start '{clangPath} --version'. Cvolo requires LLVM/Clang {RequiredLlvmMajorVersion} or newer.";

				return null;
			}

			var standardOutput = process.StandardOutput.ReadToEndAsync();
			var standardError = process.StandardError.ReadToEndAsync();
			if (!process.WaitForExit(VersionTimeoutMilliseconds))
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch (InvalidOperationException)
				{
				}

				failureMessage = $"'{clangPath} --version' did not finish within {VersionTimeoutMilliseconds / 1000} seconds. Cvolo requires LLVM/Clang {RequiredLlvmMajorVersion} or newer.";

				return null;
			}

			Task.WaitAll(standardOutput, standardError);
			var output = standardOutput.Result.Trim();
			if (output.Length == 0)
				output = standardError.Result.Trim();

			if (process.ExitCode != 0 && output.Length == 0)
			{
				failureMessage = $"'{clangPath} --version' failed with exit code {process.ExitCode}. Cvolo requires LLVM/Clang {RequiredLlvmMajorVersion} or newer.";

				return null;
			}

			return output;
		}
		catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
		{
			failureMessage = $"Could not run '{clangPath} --version' ({ex.Message}). Cvolo requires LLVM/Clang {RequiredLlvmMajorVersion} or newer.";

			return null;
		}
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
