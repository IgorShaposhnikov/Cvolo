using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Cvolo.Benchmarks;

/// <summary>
/// Locates the Cvolo compiler and the Rust toolchain, builds scenario binaries
/// once and caches them, and executes a binary capturing stdout.
/// </summary>
internal static class Toolchains
{
	/// <summary>
	/// Synchronizes access to the cached executable paths.
	/// </summary>
	private static readonly object _sync = new();

	/// <summary>
	/// Cached build outputs keyed by scenario and configuration.
	/// </summary>
	private static readonly Dictionary<string, string> _executables = [];

	/// <summary>
	/// Cached benchmark root directory resolved from the output layout.
	/// </summary>
	private static string? _root;

	/// <summary>
	/// The directory that contains the <c>Scenarios</c> folder. BenchmarkDotNet runs
	/// the benchmarks from a generated temp project, so <c>AppContext.BaseDirectory</c>
	/// does not point at our output; resolve from the benchmark assembly location
	/// (which stays in our output folder) instead.
	/// </summary>
	public static string Root
	{
		get
		{
			if (_root is not null)
				return _root;

			var searchStarts = new[]
			{
				Path.GetDirectoryName(typeof(BenchmarkSuite).Assembly.Location),
				AppContext.BaseDirectory,
			};

			foreach (var searchStart in searchStarts)
			{
				var directory = new DirectoryInfo(searchStart!);

				while (directory is not null)
				{
					if (Directory.Exists(Path.Combine(directory.FullName, "Scenarios")))
						return _root = directory.FullName;

					directory = directory.Parent;
				}
			}

			var failureMessage = "Scenarios folder not found next to the benchmark assembly or application base directory.";

			throw new InvalidOperationException(failureMessage);
		}
	}

	/// <summary>
	/// Locates the built Cvolo compiler executable from the environment or repository layout.
	/// </summary>
	/// <returns>
	/// Path to the Cvolo executable.
	/// </returns>
	public static string LocateCvolo()
	{
		var environmentPath = Environment.GetEnvironmentVariable("CVOLO_EXE");
		if (!string.IsNullOrEmpty(environmentPath) && File.Exists(environmentPath))
			return environmentPath;

		var directory = new DirectoryInfo(Root);

		while (directory is not null)
		{
			var sourceDirectory = Path.Combine(directory.FullName, "src");
			if (Directory.Exists(Path.Combine(sourceDirectory, "Cvolo")))
			{
				var configurations = new[] { "Debug", "Release" };

				foreach (var configuration in configurations)
				{
					var candidate = Path.Combine(sourceDirectory, "Cvolo", "bin", configuration, "net10.0", "Cvolo.exe");
					if (File.Exists(candidate))
						return candidate;
				}
			}

			directory = directory.Parent;
		}

		var failureMessage = "Cvolo.exe not found. Build src/Cvolo.slnx first, or set the CVOLO_EXE environment variable.";

		throw new InvalidOperationException(failureMessage);
	}

	/// <summary>
	/// Optionally caches and builds the Cvolo binary for a scenario at an optimization level.
	/// </summary>
	/// <param name="baseDir">Benchmark root directory.</param>
	/// <param name="scenario">Scenario whose source is compiled.</param>
	/// <param name="optimization">Optimization level passed to the compiler.</param>
	/// <param name="noTbaa">Whether to disable TBAA metadata.</param>
	/// <returns>
	/// Path to the built executable.
	/// </returns>
	public static string BuildCvolo(string baseDir, Scenario scenario, string optimization, bool noTbaa)
	{
		var tbaaMode = noTbaa ? "notbaa" : "tbaa";
		var key = $"cvolo:{scenario.Name}:{optimization}:{tbaaMode}";
		var buildId = $"{scenario.Name}_{optimization}_{tbaaMode}";
		var buildDirectory = Path.Combine(ScenarioPaths.Directory(baseDir, scenario), "build_artifacts", buildId);
		Directory.CreateDirectory(buildDirectory);

		if (_executables.TryGetValue(key, out var cached))
			return cached;

		var workingDirectory = ScenarioPaths.Directory(baseDir, scenario);
		var executable = Path.Combine(workingDirectory, "bin", "Debug", scenario.Name + ".exe");
		var destination = Path.Combine(buildDirectory, scenario.Name + ".exe");

		var startInfo = CreateProcessStartInfo(LocateCvolo(), workingDirectory);
		startInfo.ArgumentList.Add("build");
		startInfo.ArgumentList.Add(ScenarioPaths.Cvl(baseDir, scenario));
		startInfo.ArgumentList.Add("-O");
		startInfo.ArgumentList.Add(optimization);

		if (noTbaa)
		{
			startInfo.ArgumentList.Add("--no-tbaa");
		}

		var (code, _, errorOutput) = Run(startInfo);
		if (code != 0)
		{
			var failureMessage = $"Cvolo build failed:\n{errorOutput}";

			throw new InvalidOperationException(failureMessage);
		}

		// Move the file from default location to unique build folder
		if (File.Exists(destination))
		{
			File.Delete(destination);
		}

		File.Move(executable, destination);

		_executables[key] = destination;

		return destination;
	}

	/// <summary>
	/// Optionally caches and builds the Rust binary for a scenario with a fixed optimized configuration.
	/// </summary>
	/// <param name="baseDir">Benchmark root directory.</param>
	/// <param name="scenario">Scenario whose Rust source is compiled.</param>
	/// <returns>
	/// Path to the built executable.
	/// </returns>
	public static string BuildRust(string baseDir, Scenario scenario)
	{
		lock (_sync)
		{
			var key = $"rust:{scenario.Name}";
			if (_executables.TryGetValue(key, out var cached))
				return cached;

			var rustBinaryDirectory = Path.Combine(baseDir, "rust-bin");
			Directory.CreateDirectory(rustBinaryDirectory);
			var executable = Path.Combine(rustBinaryDirectory, scenario.Name + ".exe");
			var startInfo = new ProcessStartInfo
			{
				FileName = "rustc",
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
			};
			startInfo.ArgumentList.Add("-C");
			startInfo.ArgumentList.Add("opt-level=3");
			startInfo.ArgumentList.Add("-C");
			startInfo.ArgumentList.Add("lto=fat");
			startInfo.ArgumentList.Add("-C");
			startInfo.ArgumentList.Add("codegen-units=1");
			startInfo.ArgumentList.Add("--edition");
			startInfo.ArgumentList.Add("2021");
			startInfo.ArgumentList.Add(ScenarioPaths.Rust(baseDir, scenario));
			startInfo.ArgumentList.Add("-o");
			startInfo.ArgumentList.Add(executable);
			var (code, _, errorOutput) = Run(startInfo);
			if (code != 0)
			{
				var failureMessage = $"rustc build failed for {scenario.Name}:\n{errorOutput}";

				throw new InvalidOperationException(failureMessage);
			}

			_executables[key] = executable;

			return executable;
		}
	}

	/// <summary>
	/// Runs a prebuilt binary with optional arguments and returns its trimmed stdout.
	/// </summary>
	/// <param name="baseDir">Benchmark root directory.</param>
	/// <param name="scenario">Scenario executed by the binary.</param>
	/// <param name="exe">Path to the executable.</param>
	/// <param name="args">Optional command-line arguments.</param>
	/// <returns>
	/// Trimmed standard output from the process.
	/// </returns>
	public static string RunExe(string baseDir, Scenario scenario, string exe, params string[] args)
	{
		var workingDirectory = Path.GetDirectoryName(exe)!;
		var startInfo = CreateProcessStartInfo(exe, workingDirectory);

		foreach (var argument in args)
		{
			startInfo.ArgumentList.Add(argument);
		}

		var (code, standardOutput, errorOutput) = Run(startInfo);
		if (code != 0)
		{
			var failureMessage = $"'{Path.GetFileName(exe)}' exited with {code}:\n{standardOutput}\n{errorOutput}";

			throw new InvalidOperationException(failureMessage);
		}

		return standardOutput.Trim();
	}

	/// <summary>
	/// Counts !tbaa occurrences in the -O0 emitted IR for a scenario and caches the result by name.
	/// </summary>
	/// <param name="baseDir">Benchmark root directory.</param>
	/// <param name="scenario">Scenario whose emitted IR is inspected.</param>
	/// <returns>
	/// Number of TBAA metadata occurrences.
	/// </returns>
	public static int CountTbaa(string baseDir, Scenario scenario)
	{
		lock (_sync)
		{
			var key = $"tbaa:{scenario.Name}";
			if (_executables.TryGetValue(key, out var cachedCount))
				return int.Parse(cachedCount);

			var workingDirectory = ScenarioPaths.Directory(baseDir, scenario);
			var startInfo = CreateProcessStartInfo(LocateCvolo(), workingDirectory);
			startInfo.ArgumentList.Add("build");
			startInfo.ArgumentList.Add(ScenarioPaths.Cvl(baseDir, scenario));
			startInfo.ArgumentList.Add("--llvm");
			startInfo.ArgumentList.Add("--emit-ir");
			startInfo.ArgumentList.Add("-O0");
			var (code, standardOutput, errorOutput) = Run(startInfo);
			if (code != 0)
			{
				var failureMessage = $"Cvolo IR emission failed for {scenario.Name}:\n{errorOutput}\n{standardOutput}";

				throw new InvalidOperationException(failureMessage);
			}

			var count = Regex.Matches(standardOutput, "\\!tbaa").Count;
			_executables[key] = count.ToString();

			return count;
		}
	}

	/// <summary>
	/// Starts a process, captures both output streams, and returns its exit code.
	/// </summary>
	/// <param name="startInfo">Process configuration to execute.</param>
	/// <returns>
	/// Exit code and captured standard output and error text.
	/// </returns>
	private static (int Code, string Out, string Err) Run(ProcessStartInfo startInfo)
	{
		using var process = Process.Start(startInfo)!;
		var standardOutput = process.StandardOutput.ReadToEndAsync();
		var standardError = process.StandardError.ReadToEndAsync();
		process.WaitForExit();

		return (process.ExitCode, standardOutput.Result, standardError.Result);
	}

	/// <summary>
	/// Creates process configuration that captures both output streams without a shell.
	/// </summary>
	/// <param name="executable">Executable to start.</param>
	/// <param name="workingDirectory">Working directory for the process.</param>
	/// <returns>
	/// Process configuration ready for arguments and execution.
	/// </returns>
	private static ProcessStartInfo CreateProcessStartInfo(string executable, string workingDirectory)
	{
		return new ProcessStartInfo
		{
			FileName = executable,
			WorkingDirectory = workingDirectory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
		};
	}
}
