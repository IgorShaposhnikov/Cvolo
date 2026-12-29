using System.Diagnostics;
using System.Globalization;
using System.Text;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Projects;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Tests.Shared;

/// <summary>
/// Shared compiler integration harness. It owns single-file isolation, compiler invocation,
/// generated-artifact lookup and process execution for every test project that compiles Cvolo code.
/// </summary>
public sealed class CompilerHarness
{
	private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(2);
	private readonly string _isolationId = $"{Environment.ProcessId}-{Guid.NewGuid():N}";
	private readonly Dictionary<string, string> _isolatedCaseDirectories = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Analyzes the raw source view by default. Execution-oriented tests may
	/// opt into the compiler driver's prebinding rewrites and selected try
	/// execution contract without changing source-view tests.
	/// </summary>
	public (IReadOnlyList<CompilationUnitSyntax>? AST, BindingContext Context) AnalyzeProject(string relativePath, bool prepareExecution = false, bool lowerExecution = false)
	{
		if (lowerExecution && !prepareExecution)
			throw new ArgumentException("Post-binding lowering requires executable source preparation.", nameof(lowerExecution));

		var fullPath = TestCases.PathOf(relativePath);
		var project = CompilationProject.Load(fullPath);
		var parser = new AntlrSyntaxParser();

		var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		var baseSources = project.BaseSourceFiles.Select(Path.GetFullPath).ToHashSet(pathComparer);
		var systemSources = project.SystemSourceFiles.Select(Path.GetFullPath).ToHashSet(pathComparer);
		var parsedUnits = new List<(CompilationUnitSyntax Ast, CompilationContext Context)>();
		var sourceInputs = new List<CompilationSourceInput>();
		foreach (var file in project.SourceFiles)
		{
			var sourceCode = File.ReadAllText(file);
			var sourcePath = Path.GetFullPath(file);
			var context = new CompilationContext(sourceCode, file)
			{
				Origin = baseSources.Contains(sourcePath) ? SourceOrigin.BaseSdk
					: systemSources.Contains(sourcePath) ? SourceOrigin.SystemSdk : SourceOrigin.Project
			};
			var ast = parser.Parse(context);
			if (ast is null)
				continue;

			parsedUnits.Add((ast, context));
			sourceInputs.Add(new CompilationSourceInput(sourcePath, sourcePath, sourceCode, context.Origin));
		}

		var policy = new CompilationSessionPolicy(prepareExecution && project.StrictOption, false,
			[.. baseSources.OrderBy(path => path, StringComparer.Ordinal)],
			[.. systemSources.OrderBy(path => path, StringComparer.Ordinal)]);
		// The returned BindingContext owns the session snapshot reference; the harness has no
		// disposal surface, so the snapshot stays valid until the returned context is collected.
		var session = CompilationService.Create(CompilationTargetProfile.ResolveHost(), sourceInputs, policy: policy);
		var binder = session.Binder;
		var asts = parsedUnits.Select(item => item.Ast).ToList();
		foreach (var (ast, context) in parsedUnits)
		{
			session.RegisterSourceUnit(ast, context);
		}

		if (prepareExecution)
		{
			binder.Context.StrictOption = project.StrictOption;
			asts = session.PrepareExecutableSources(asts, parser, project.StrictOption);
		}

		binder.Context.BaseSourcePaths.UnionWith(project.BaseSourceFiles.Select(Path.GetFullPath));
		if (lowerExecution)
		{
			session.BindAndValidateImports(asts);
			if (!binder.Diagnostics.HasErrors)
			{
				asts = session.LowerExecutableSources(asts);
				var executable = session.PrepareEmission(asts);
				return (executable.Units, executable.Context);
			}
		}
		else
		{
			binder.Bind(asts);
		}

		return (asts, binder.Context);
	}

	public CompilerInvocationResult Build(string relativePath, params string[] extraArgs) =>
		RunCompiler(relativePath, useCheck: false, extraArgs);

	public CompilerInvocationResult Check(string relativePath, params string[] extraArgs) =>
		RunCompiler(relativePath, useCheck: true, extraArgs);

	public string GetOrCreateIsolatedCaseDirectory(string relativeSourcePath)
	{
		var key = NormalizeSourcePathKey(relativeSourcePath);
		if (_isolatedCaseDirectories.TryGetValue(key, out var existing))
			return existing;

		var sourceRoot = TestCases.Root;
		var isolatedDirectory = Path.GetFullPath(Path.Combine(
			sourceRoot,
			"_isolated",
			_isolationId,
			$"case{_isolatedCaseDirectories.Count + 1:000}"));

		Directory.CreateDirectory(isolatedDirectory);
		_isolatedCaseDirectories[key] = isolatedDirectory;
		return isolatedDirectory;
	}

	public string GetCompilationArtifactPath(string relativeSourcePath, params string[] relativeSegments)
	{
		var path = GetOrCreateIsolatedCaseDirectory(relativeSourcePath);
		foreach (var segment in relativeSegments)
			path = Path.Combine(path, segment);
		return path;
	}

	public ProcessResult ExecuteBinary(string binaryName, string folderPath, string? input = null)
	{
		var binaryPath = ResolveBinaryPath(binaryName, folderPath);
		// The isolated case directory nests the case name twice (folder + exe), which can push the
		// full path past the legacy 260-character MAX_PATH limit for long case names. CreateProcess
		// cannot reliably launch those (the extended-length "\\?\" prefix does not help here, either),
		// so run the binary from a short temporary copy and remove it afterwards.
		string? temporaryCopy = null;
		var launchPath = binaryPath;
		if (binaryPath.Length >= 248)
		{
			temporaryCopy = Path.Combine(
				Path.GetTempPath(),
				$"cvolotest_{Guid.NewGuid():N}{Path.GetExtension(binaryPath)}");
			File.Copy(binaryPath, temporaryCopy, overwrite: true);
			launchPath = temporaryCopy;
		}

		try
		{
			var psi = new ProcessStartInfo
			{
				FileName = launchPath,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				RedirectStandardInput = input is not null,
				StandardOutputEncoding = Encoding.UTF8,
				UseShellExecute = false,
				CreateNoWindow = true,
			};

			using var process = Process.Start(psi)
				?? throw new InvalidOperationException($"Failed to start compiled test binary '{binaryPath}'.");

			if (input is not null)
			{
				process.StandardInput.WriteLine(input);
				process.StandardInput.Flush();
				process.StandardInput.Close();
			}

			return ReadProcessResult(process, $"Test binary '{folderPath}/{binaryName}'", ProcessTimeout);
		}
		finally
		{
			if (temporaryCopy is not null)
			{
				try { File.Delete(temporaryCopy); }
				catch { /* best-effort cleanup */ }
			}
		}
	}

	private CompilerInvocationResult RunCompiler(string relativePath, bool useCheck, string[] extraArgs)
	{
		var compilerExecutable = Path.Combine(
			AppContext.BaseDirectory,
			OperatingSystem.IsWindows() ? "Cvolo.exe" : "Cvolo");
		var fullSourcePath = TestCases.PathOf(relativePath);

		if (Path.GetExtension(relativePath).Equals(".cvl", StringComparison.OrdinalIgnoreCase))
			fullSourcePath = IsolateSingleFileCase(relativePath);
		else if (Directory.Exists(fullSourcePath))
			fullSourcePath = IsolateFolderCase(relativePath);

		var psi = new ProcessStartInfo
		{
			FileName = compilerExecutable,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};
		psi.ArgumentList.Add(useCheck ? "check" : "build");
		psi.ArgumentList.Add(fullSourcePath);
		foreach (var argument in extraArgs)
			psi.ArgumentList.Add(argument);

		var operation = useCheck ? "check" : "build";
		var timingsPath = PrepareCompilerTimings(psi);
		var started = Stopwatch.GetTimestamp();
		using var process = Process.Start(psi)
			?? throw new InvalidOperationException($"Failed to start compiler '{compilerExecutable}'.");
		var result = ReadProcessResult(process, $"Compiler {operation} for '{relativePath}'", ProcessTimeout);
		if (timingsPath is not null)
		{
			var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture);
			File.AppendAllText(timingsPath, $"process_total\t{elapsed}\n");
		}

		return new CompilerInvocationResult(result.ExitCode, result.StdOut, result.StdErr, fullSourcePath);
	}

	/// <summary>
	/// Gives each compiler process its own timing file, even when test
	/// collections run concurrently. The normal local harness is unchanged.
	/// </summary>
	private static string? PrepareCompilerTimings(ProcessStartInfo start)
	{
		var directory = Environment.GetEnvironmentVariable("CVOLO_TEST_TIMINGS_DIRECTORY");
		if (string.IsNullOrWhiteSpace(directory))
			return null;

		Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, $"{Guid.NewGuid():N}.tsv");
		start.Environment["CVOLO_COMPILER_TIMINGS_PATH"] = path;
		return path;
	}

	/// <summary>
	/// Bounds both process execution and redirected output collection. A
	/// timed-out case is a test failure, not a successful compiler exit.
	/// Kill the running process tree so a stalled compiler or linker does
	/// not prevent unrelated tests from running.
	/// </summary>
	internal static ProcessResult ReadProcessResult(Process process, string description, TimeSpan timeout)
	{
		var stdout = process.StandardOutput.ReadToEndAsync();
		var stderr = process.StandardError.ReadToEndAsync();
		try
		{
			Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).WaitAsync(timeout).GetAwaiter().GetResult();
		}
		catch (TimeoutException error)
		{
			try
			{
				if (!process.HasExited)
					process.Kill(entireProcessTree: true);
			}
			catch (InvalidOperationException) when (process.HasExited)
			{
				// The process exited concurrently with the timeout.
			}

			if (!process.WaitForExit(5000))
				throw new TimeoutException($"{description} exceeded {timeout} and did not exit after termination.", error);

			throw new TimeoutException($"{description} exceeded {timeout}.", error);
		}

		return new ProcessResult(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
	}

	private string IsolateSingleFileCase(string relativeSourcePath)
	{
		var fullSourcePath = TestCases.PathOf(relativeSourcePath);
		var caseName = Path.GetFileNameWithoutExtension(relativeSourcePath);
		var isolatedDirectory = GetOrCreateIsolatedCaseDirectory(relativeSourcePath);

		// Repeated compiles inside one test instance reuse the same root so companion .obj/.o files
		// survive. Compiler output alone is reset between invocations.
		foreach (var outputDirectoryName in new[] { "obj", "bin" })
		{
			var outputDirectory = Path.Combine(isolatedDirectory, outputDirectoryName);
			if (Directory.Exists(outputDirectory))
				TestFileSystem.DeleteDirectory(outputDirectory);
		}

		var stagedSource = Path.Combine(isolatedDirectory, caseName + ".cvl");
		File.Copy(fullSourcePath, stagedSource, overwrite: true);
		File.SetLastWriteTimeUtc(stagedSource, DateTime.UtcNow);
		return stagedSource;
	}

	/// <summary>
	/// Copies a directory-based test case into this harness instance's
	/// isolated directory so parallel theory cases and repeated compilations
	/// never share mutable compiler output under the test bin directory.
	/// </summary>
	private string IsolateFolderCase(string relativePath)
	{
		var sourceDirectory = TestCases.PathOf(relativePath);
		var isolatedRoot = GetOrCreateIsolatedCaseDirectory(relativePath);
		var normalizedRelative = relativePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		var isolatedDirectory = Path.Combine(isolatedRoot, Path.GetFileName(normalizedRelative));
		_isolatedCaseDirectories[NormalizeSourcePathKey(relativePath)] = isolatedDirectory;
		Directory.CreateDirectory(isolatedDirectory);
		foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
		{
			var relativeFile = Path.GetRelativePath(sourceDirectory, sourceFile);
			var firstSegment = relativeFile.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
			var isGeneratedOutput = firstSegment is "bin" or "obj" or "_isolated";
			if (isGeneratedOutput)
				continue;

			var destination = Path.Combine(isolatedDirectory, relativeFile);
			Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
			File.Copy(sourceFile, destination, overwrite: true);
			File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
		}

		return isolatedDirectory;
	}

	private string ResolveBinaryPath(string binaryName, string folderPath)
	{
		var binaryFileName = binaryName + (OperatingSystem.IsWindows() ? ".exe" : string.Empty);
		if (_isolatedCaseDirectories.TryGetValue(NormalizeSourcePathKey(folderPath), out var isolatedFolder))
			return Path.Combine(isolatedFolder, "bin", "Debug", binaryFileName);

		var logicalSource = NormalizeSourcePathKey(Path.Combine(folderPath, binaryName + ".cvl"));
		if (_isolatedCaseDirectories.TryGetValue(logicalSource, out var isolatedDirectory))
		{
			var isolatedPath = Path.Combine(isolatedDirectory, "bin", "Debug", binaryFileName);
			if (File.Exists(isolatedPath))
				return isolatedPath;
		}

		return Path.GetFullPath(Path.Combine(TestCases.Root, folderPath, "bin", "Debug", binaryFileName));
	}

	private static string NormalizeSourcePathKey(string sourcePath) =>
		sourcePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
			.TrimStart(Path.DirectorySeparatorChar);
}

public sealed record CompilerInvocationResult(
	int ExitCode,
	string StdOut,
	string StdErr,
	string CompiledPath);

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
