using System.Diagnostics;
using Cvolo.Core.Diagnostics;
using Cvolo.Packaging;
using Cvolo.Projects;

namespace Cvolo.Strategies;

/// <summary>
/// A native link input lowered by the driver into exactly one of two shapes: an explicit file path
/// (application mapping or legacy source-level OS path) or a bare <c>-l</c> system name.
/// <paramref name="Origin"/> records which package (or "&lt;application&gt;") required the library so
/// CVL1704 diagnostics can point at the owner.
/// </summary>
/// <param name="LibraryName">
/// The logical [LibraryImport] name (ordinal, case-sensitive).
/// </param>
/// <param name="FullPath">
/// Explicit link input path; null when <paramref name="SystemName"/> is set.
/// </param>
/// <param name="SystemName">
/// Bare system library name passed as <c>-l&lt;name&gt;</c>; null when <paramref name="FullPath"/> is set.
/// </param>
/// <param name="Origin">
/// The originating package id or "&lt;application&gt;".
/// </param>
public sealed record NativeLinkInput(string LibraryName, string? FullPath, string? SystemName, string Origin)
{
	/// <summary>
	/// Origin value used when the application itself requires a native library.
	/// </summary>
	internal const string ApplicationOrigin = "<application>";
}

/// <summary>
/// Compiles and links generated LLVM IR with the selected linker while managing debug symbol outputs
/// and native library diagnostics.
/// </summary>
/// <param name="binDirectory">
/// Directory where the final binary and program database are written.
/// </param>
internal sealed class LinkStrategy(string binDirectory) : ICompilationStrategy
{
	/// <summary>
	/// Runs the configured linker for the generated module and reports failures through diagnostics.
	/// </summary>
	public int Execute(string llPath, CompilationProject project, string? linkerPath, string? linkerName, string optLevel = "Os", bool verbose = false, IEnumerable<NativeLinkInput>? nativeLibraries = null, string? targetOs = null, string? nativeTargetLabel = null, IEnumerable<string>? additionalInputs = null, DebugLinkOptions? debug = null)
	{
		if (linkerPath is null)
		{
			var compilerDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
			var clangName = OperatingSystem.IsWindows() ? "clang.exe" : "clang";
#if DEBUG
			var rid = OperatingSystem.IsWindows()
				? "win-x64"
				: OperatingSystem.IsMacOS()
					? "osx-arm64"
					: System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64
						? "linux-arm64"
						: "linux-x64";
			var missingLinkerMessage =
				$"Error: no compatible linker found (bundled clang, system clang, gcc, or g++). " +
				$"For development, restore the RID-specific tooling payload under 'src/Cvolo/tooling/{rid}' " +
				$"(for example '{clangName}' and its matching linker) so it is copied beside the compiler, " +
				$"or install LLVM or GCC tools so clang/gcc/g++ is available. Compiler directory: '{compilerDirectory}'.";
			Console.Error.WriteLine(missingLinkerMessage);
#else
			var missingLinkerMessage =
				$"Error: no compatible linker found (bundled clang, system clang, gcc, or g++). " +
				$"Install LLVM or GCC tools to compile, or place {clangName} (for example) and its matching linker " +
				$"in the compiler directory '{compilerDirectory}'.";
			Console.Error.WriteLine(missingLinkerMessage);
#endif

			return 1;
		}

		var binaryExt = project.IsShared
			? (OperatingSystem.IsWindows() ? ".dll" : ".so")
			: (OperatingSystem.IsWindows() ? ".exe" : "");
		var binaryPath = Path.Combine(binDirectory, project.OutputName + binaryExt);

		var typeFlag = project.IsShared ? " -shared" : "";
		var visibilityFlag = project.IsShared
			? (OperatingSystem.IsWindows() ? " -fvisibility=hidden" : " -fvisibility=hidden -fPIC")
			: "";

		// The IR is already optimized in-process via IrOptimizer; passing the same
		// -O level to the backend linker keeps instruction selection, scheduling,
		// and register allocation at matching aggressiveness instead of clang's
		// default -O0 codegen.
		var optFlag = $" -O{optLevel.TrimStart('-')[1..]}";

		// Subsystem flag is needed when using Clang (bundled or system) on Windows
		var isClang = linkerName == "bundled-clang" || linkerName == "clang";
		var subsystemFlag = "";

		if (isClang && OperatingSystem.IsWindows() && !project.IsShared)
		{
			subsystemFlag = " -Xlinker /subsystem:console";
		}

		// Debug symbols are a link-time product: the module only carries the CodeView or DWARF
		// metadata, and the linker decides where the resulting program database or .debug_* sections
		// land. Without this switch a Windows link silently produces no .pdb at all.
		var debugFlag = "";

		if (debug is { Enabled: true })
		{
			if (!isClang)
			{
				var unsupportedDebugLinkerMessage =
					$"error {DiagnosticIds.DebugLinkerUnsupported}: linker for triple '{debug.Triple ?? "unknown"}' has no debug-symbol support; " +
					"select the bundled clang or a system clang to use --debug.";
				Console.Error.WriteLine(unsupportedDebugLinkerMessage);

				return 1;
			}

			// PE targets need MSVC's /DEBUG (via the -Xlinker pass-through) plus an explicit program
			// database path; ELF and Mach-O only need -g.
			if (debug.IsWindowsMsvcTarget)
			{
				var pdbPath = Path.GetFullPath(Path.Combine(binDirectory, project.OutputName + ".pdb"));
				debugFlag = $" -g -Xlinker /DEBUG -Xlinker /PDB:\"{pdbPath}\"";
			}
			else
			{
				debugFlag = " -g";
			}
		}

		// Local Package Manager Phase 4 links the installed package's Sector 3 LLVM
		// bitcode directly with the application's IR. Preserve deterministic id@version order.
		var packageInputs = additionalInputs?
			.Select(Path.GetFullPath)
			.ToArray() ?? [];
		var hasBitcodeInput = packageInputs
			.Any(path => string.Equals(Path.GetExtension(path), ".bc", StringComparison.OrdinalIgnoreCase));
		if (hasBitcodeInput && !isClang)
		{
			var unsupportedBitcodeLinkerMessage =
				$"error {PackageDiagnosticIds.BitcodeLinkerUnavailable}: Package Sector 3 bitcode requires clang/LLVM; selected linker is '{linkerName}'.";
			Console.Error.WriteLine(unsupportedBitcodeLinkerMessage);

			return 1;
		}

		var packageInputFlags = string.Concat(packageInputs.Select(path => $" \"{path}\""));

		// FFI native libraries: the driver already lowered each logical [LibraryImport] requirement
		// into an explicit file path (application mapping or legacy source-level OS path) or a bare
		// -l system name. Paths are forwarded verbatim — no host-disk existence check, so cross
		// compilation is respected and a missing selected input surfaces as a CVL1704 from the linker.
		var libraryFlags = "";

		if (nativeLibraries is not null)
		{
			foreach (var lib in nativeLibraries)
			{
				if (!string.IsNullOrEmpty(lib.FullPath))
				{
					libraryFlags += $" \"{lib.FullPath}\"";
				}
				else if (!string.IsNullOrEmpty(lib.SystemName))
				{
					libraryFlags += $" -l{lib.SystemName}";
				}
				else
				{
					libraryFlags += $" -l{lib.LibraryName}";
				}
			}
		}

		if (verbose)
		{
			Console.WriteLine($"{AnsiConsoleStyle.Header("Linking using:")} {AnsiConsoleStyle.Value(linkerName ?? "<unknown>")}...");
		}

		// Always capture linker output, including verbose builds. Tests and IDE callers
		// redirect Console.Out/Error, but cannot capture a child process that inherits the
		// terminal directly. Keeping both pipes redirected also avoids losing the actual
		// LLVM/linker diagnostic when a package bitcode link fails.
		var linkerArguments = $"-o \"{binaryPath}\" \"{llPath}\"{packageInputFlags}{typeFlag}{visibilityFlag}{optFlag}{libraryFlags}{subsystemFlag}{debugFlag}";
		var psi = new ProcessStartInfo
		{
			FileName = linkerPath,
			Arguments = linkerArguments,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = !verbose
		};

		using var linkResult = Process.Start(psi);
		if (linkResult is null)
		{
			Console.Error.WriteLine($"Failed to start linker '{linkerName}'.");

			return 1;
		}

		// Drain both redirected streams concurrently. Waiting before reading stderr can
		// deadlock if clang fills its pipe while reporting a large LLVM/linker error.
		var stdoutTask = linkResult.StandardOutput.ReadToEndAsync();
		var stderrTask = linkResult.StandardError.ReadToEndAsync();

		const int linkerTimeoutMilliseconds = 60_000;
		if (!linkResult.WaitForExit(linkerTimeoutMilliseconds))
		{
			try
			{
				linkResult.Kill(entireProcessTree: true);
			}
			catch
			{
			}

			Console.Error.WriteLine($"Linking timed out after {linkerTimeoutMilliseconds / 1000} seconds.");

			return 1;
		}

		Task.WaitAll(stdoutTask, stderrTask);
		var linkerStdout = stdoutTask.Result;
		var linkerStderr = stderrTask.Result;

		if (linkResult.ExitCode == 0)
		{
			// Mach-O keeps debug information in an external bundle that the link itself does not
			// produce; dsymutil must run before the binary can be symbolicated.
			if (debug is { ExpectsDsymBundle: true })
			{
				if (!CreateDsymBundle(binaryPath, verbose))
				{
					var missingDsymMessage =
						$"error {DiagnosticIds.DebugSymbolBundleMissing}: dsymutil did not produce '{BuildOutputLayout.GetNativeDsymPath(binaryPath)}' for the debug build.";
					Console.Error.WriteLine(missingDsymMessage);

					return 1;
				}
			}

			if (verbose)
			{
				if (!string.IsNullOrWhiteSpace(linkerStdout))
				{
					Console.Write(linkerStdout);
				}

				if (!string.IsNullOrWhiteSpace(linkerStderr))
				{
					Console.Error.Write(linkerStderr);
				}

				Console.WriteLine($"{AnsiConsoleStyle.Success("Built:")} {AnsiConsoleStyle.Path(binaryPath)}");
			}

			return 0;
		}

		var inputs = nativeLibraries?.ToList() ?? [];
		var linkerOutput = linkerStdout + linkerStderr;
		if (IsMissingNativeLibraryFailure(inputs, linkerOutput))
		{
			// Recognized missing-native failure: raw linker output is hidden by default and only
			// shown before the Cvolo diagnostic when --verbose is requested.
			if (verbose)
			{
				if (!string.IsNullOrWhiteSpace(linkerStdout))
				{
					Console.Error.Write(linkerStdout);
				}

				Console.Error.Write(linkerStderr);
			}

			var targetLabel = nativeTargetLabel ?? ResolveTargetOs(targetOs);
			var os = targetLabel.Split('/')[0];

			foreach (var lib in inputs)
			{
				ReportNativeLibraryUnresolved(lib, targetLabel, os);
			}

			return 1;
		}

		Console.Error.WriteLine("Linking failed:");

		if (!string.IsNullOrWhiteSpace(linkerStdout))
		{
			Console.Error.Write(linkerStdout);
		}

		Console.Error.WriteLine(linkerStderr);

		return 1;
	}

	/// <summary>
	/// Checks whether linker output reports a missing native library that can be attributed to one of
	/// the requested native inputs, preserving the diagnostic classification order.
	/// </summary>
	private static bool IsMissingNativeLibraryFailure(IReadOnlyList<NativeLinkInput> inputs, string linkerOutput)
	{
		if (inputs.Count == 0)
			return false;

		if (!LooksLikeMissingNativeLibrary(linkerOutput))
			return false;

		return MissingNativeAttributedToInput(linkerOutput, inputs);
	}

	/// <summary>
	/// Reports a recognized missing-native failure as CVL1704, shaped by whether an explicit path
	/// was configured (show the path + its application-root resolution) or only a bare system name
	/// was attempted (recommend adding a mapping).
	/// </summary>
	private static void ReportNativeLibraryUnresolved(NativeLinkInput lib, string targetLabel, string os)
	{
		// Terminal diagnostics use the existing ANSI palette. Redirected output and
		// NO_COLOR stay plain text so the XML snippet is copyable and CI logs are stable.
		var useColor = ShouldUseColor();
		Console.Error.WriteLine(FormatNativeLibraryUnresolved(lib, targetLabel, os, useColor));
	}

	/// <summary>
	/// Checks whether terminal diagnostics can use ANSI styling without breaking redirected or plain output.
	/// </summary>
	private static bool ShouldUseColor()
	{
		if (Console.IsErrorRedirected)
			return false;

		if (Environment.GetEnvironmentVariable("NO_COLOR") is not null)
			return false;

		return !string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Formats the same diagnostic with or without ANSI styling. Only terminal presentation
	/// changes: native-library resolution, diagnostic ids and the suggested XML stay identical.
	/// </summary>
	private static string FormatNativeLibraryUnresolved(NativeLinkInput lib, string targetLabel, string os, bool useColor)
	{
		// Match the structured text diagnostic layout used by CompilationContext:
		// a red bracketed header and one numbered finding with an error rail.
		// Native linking has no source span, so never fabricate a source line or caret.

		// <summary>
		// Wraps diagnostic text with ANSI styling when color output is enabled.
		// </summary>
		static string Style(string text, string color, bool enabled)
		{
			if (!enabled)
			{
				return text;
			}

			return color + text + AnsiConsoleStyle.Reset;
		}

		var originLabel = lib.Origin == NativeLinkInput.ApplicationOrigin
			? "The application"
			: $"Package '{lib.Origin}'";
		const string darkGray = "\x1b[90m";
		const string red = "\x1b[31m";
		var header = Style($"[Compile Error {DiagnosticIds.NativeLibraryUnresolved}]:", red, useColor);
		var finding = Style($"  1. [Link {targetLabel}]: ", darkGray, useColor)
			+ Style($"Native library '{lib.LibraryName}' could not be resolved.", AnsiConsoleStyle.White, useColor);
		var emptyRail = Style("     |", darkGray, useColor);

		// <summary>
		// Prefixes one finding message with the error rail used by structured diagnostics.
		// </summary>
		string Error(string message)
		{
			return Style("     |-- error: ", darkGray, useColor) + message;
		}

		if (!string.IsNullOrEmpty(lib.FullPath))
		{
			var relative = TryMakeRelative(lib.FullPath);

			return string.Join(Environment.NewLine,
				header,
				finding,
				string.Empty,
				Error($"{originLabel} requires '{lib.LibraryName}' for '{targetLabel}'."),
				Style("     |   ", darkGray, useColor) + $"Configured path: '{lib.FullPath}'",
				Style("     |   ", darkGray, useColor) + $"From the application root: '{relative}'",
				emptyRail,
				string.Empty,
				"Verify that the native library exists and supports the selected target.",
				string.Empty);
		}

		// Keep the XML block in source form: a user must be able to copy it
		// into .cvlproj without first removing gutter prefixes or ANSI escapes.
		var xmlOs = System.Security.SecurityElement.Escape(os) ?? string.Empty;
		var xmlLibrary = System.Security.SecurityElement.Escape(lib.LibraryName) ?? string.Empty;
		var suggestedMapping = string.Join(Environment.NewLine,
			$"<NativeLibraries Target=\"{xmlOs}\">",
			$"    <NativeLibrary For=\"{xmlLibrary}\" Path=\"...\">",
			"        <RuntimeFile Path=\"...\" />",
			"    </NativeLibrary>",
			"</NativeLibraries>");

		return string.Join(Environment.NewLine,
			header,
			finding,
			string.Empty,
			Error($"{originLabel} requires '{lib.LibraryName}' for '{targetLabel}'."),
			emptyRail,
			string.Empty,
			"Add a mapping to the application .cvlproj:",
			string.Empty,
			suggestedMapping,
			string.Empty);
	}

	/// <summary>
	/// Reduces a configured native library path to its file name, falling back to the original path
	/// when it cannot be interpreted as a file system path.
	/// </summary>
	private static string TryMakeRelative(string fullPath)
	{
		try
		{
			return Path.GetFileName(fullPath);
		}
		catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
		{
			return fullPath;
		}
	}

	/// <summary>
	/// Confirms the missing-library signature actually references one of the native inputs (its path
	/// basename, system name, or logical name) so unrelated failures — a missing IR file, an object
	/// missing its own sibling, a plain link error — are never misclassified as missing native libs.
	/// </summary>
	private static bool MissingNativeAttributedToInput(string linkerStderr, IReadOnlyList<NativeLinkInput> inputs)
	{
		foreach (var library in inputs)
		{
			if (library.FullPath is not null)
			{
				var fileName = Path.GetFileName(library.FullPath);
				if (linkerStderr.Contains(fileName, StringComparison.OrdinalIgnoreCase))
					return true;
			}

			if (library.SystemName is not null)
			{
				if (linkerStderr.Contains(library.SystemName, StringComparison.OrdinalIgnoreCase))
					return true;
			}

			if (library.FullPath is null && library.SystemName is null)
			{
				if (linkerStderr.Contains(library.LibraryName, StringComparison.OrdinalIgnoreCase))
					return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Runs <c>dsymutil</c> over a freshly linked Mach-O binary and reports whether the expected
	/// <c>.dSYM</c> bundle now exists. A missing tool is treated the same as a missing bundle: either
	/// way the debug build cannot be symbolicated.
	/// </summary>
	private static bool CreateDsymBundle(string binaryPath, bool verbose)
	{
		var dsymutilPath = FindOnPath("dsymutil");
		if (dsymutilPath is null)
		{
			var missingDsymutilMessage = "error: dsymutil was not found on PATH; a Mach-O debug build cannot emit a .dSYM bundle.";
			Console.Error.WriteLine(missingDsymutilMessage);

			return false;
		}

		if (verbose)
		{
			Console.WriteLine($"Creating debug symbol bundle for {binaryPath}...");
		}

		using var bundle = Process.Start(new ProcessStartInfo
		{
			FileName = dsymutilPath,
			Arguments = $"\"{binaryPath}\"",
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = !verbose
		});
		if (bundle is null)
			return false;

		bundle.WaitForExit(60_000);

		if (verbose && !bundle.HasExited)
		{
			try
			{
				bundle.Kill(entireProcessTree: true);
			}
			catch
			{
			}
		}

		return Directory.Exists(BuildOutputLayout.GetNativeDsymPath(binaryPath));
	}

	/// <summary>
	/// Searches PATH and standard tool locations for the requested tool executable.
	/// </summary>
	private static string? FindOnPath(string toolName)
	{
		var pathVariable = Environment.GetEnvironmentVariable("PATH");
		if (string.IsNullOrEmpty(pathVariable))
			return null;

		string[] extensions;

		if (OperatingSystem.IsWindows())
		{
			var pathExt = Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT";
			extensions = pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries);
		}
		else
		{
			extensions = [string.Empty];
		}

		foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			foreach (var extension in extensions)
			{
				var candidate = Path.Combine(directory.Trim(), toolName + extension);
				if (File.Exists(candidate))
					return candidate;
			}
		}

		return Cvolo.Packaging.ClangTool.FindInStandardLocations(toolName);
	}

	/// <summary>
	/// Checks whether linker stderr contains any recognized missing native library signature.
	/// </summary>
	private static bool LooksLikeMissingNativeLibrary(string stderr)
	{
		if (string.IsNullOrWhiteSpace(stderr))
			return false;

		// MSVC link.exe / lld-link reports missing -l inputs as LNK1181 rather
		// than with the Unix "library not found" wording. Attribution to a
		// requested native input is still required before emitting CVL1704.
		var hasMsvcMissingInputCode = stderr.Contains("LNK1181", StringComparison.OrdinalIgnoreCase);
		if (hasMsvcMissingInputCode)
		{
			if (stderr.Contains("cannot open input file", StringComparison.OrdinalIgnoreCase))
				return true;
		}

		if (stderr.Contains("unable to find library", StringComparison.OrdinalIgnoreCase))
			return true;

		if (stderr.Contains("library not found", StringComparison.OrdinalIgnoreCase))
			return true;

		if (stderr.Contains("cannot find -l", StringComparison.OrdinalIgnoreCase))
			return true;

		if (stderr.Contains("could not open", StringComparison.OrdinalIgnoreCase))
			return true;

		if (stderr.Contains("cannot open file", StringComparison.OrdinalIgnoreCase))
			return true;

		if (stderr.Contains("no such file or directory", StringComparison.OrdinalIgnoreCase))
			return true;

		return false;
	}

	/// <summary>
	/// Resolves the target operating system label used in native library diagnostics.
	/// </summary>
	private static string ResolveTargetOs(string? targetOs)
	{
		if (string.IsNullOrWhiteSpace(targetOs) || targetOs.Equals("host", StringComparison.OrdinalIgnoreCase))
		{
			if (OperatingSystem.IsWindows())
				return "windows";

			if (OperatingSystem.IsLinux())
				return "linux";

			if (OperatingSystem.IsMacOS())
				return "macos";

			return "windows";
		}

		return targetOs.ToLowerInvariant() switch
		{
			"windows" or "win" or "win32" => "windows",
			"linux" => "linux",
			"macos" or "mac" or "osx" or "darwin" => "macos",
			_ => "windows"
		};
	}
}
