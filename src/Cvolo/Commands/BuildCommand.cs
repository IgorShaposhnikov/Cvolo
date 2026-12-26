using System.CommandLine;
using Cvolo.Core.Diagnostics;
using Cvolo.Drivers;
using Cvolo.Packaging;
using Cvolo.Projects;

namespace Cvolo.Commands;

internal sealed class BuildCommand : Command
{
	private readonly ICompilerDriver _compilerDriver;
	private readonly PackageBuildRestoreService _buildRestore;
	public BuildCommand(ICompilerDriver compilerDriver, PackageBuildRestoreService buildRestore) : base("build", "Compiles Cvolo project files into target binaries.")
	{
		_compilerDriver = compilerDriver;
		_buildRestore = buildRestore;

		var pathArg = new Argument<string>("path") { Description = "The path to the Cvolo source file, directory, or .cvlproj file." };
		var llvmOption = new Option<bool>("--llvm") { Description = "Generate .ll LLVM IR only (no linking)" };
		var sharedOption = new Option<bool>("--shared") { Description = "Build a shared library (.dll/.so)" };
		var emitIrOption = new Option<bool>("--emit-ir") { Description = "Print generated IR directly to stdout" };
		var verboseOption = new Option<bool>("--verbose", "-v") { Description = "Show verbose compiler debug and linkage information." };
		var optOption = new Option<string>("--optimize", "-O", "Os") { Description = "Select optimization level (O0, O1, O2, O3, Os, Oz)" };
		var emitLoweredOption = new Option<bool>("--emit-lowered", "-l") { Description = "Print lowered Cvolo source code directly to stdout" };
		var emitHirOption = new Option<bool>("--emit-hir") { Description = "Print deterministic bound HIR operation and origin dumps to stdout without native code generation" };
		var emitMirOption = new Option<bool>("--emit-mir") { Description = "Print deterministic verified/recovery MIR inspection dumps to stdout without requiring LLVM" };
		var emitCfgOption = new Option<bool>("--emit-cfg") { Description = "Print deterministic MIR control-flow blocks, labeled edges, effects and cleanup obligations to stdout" };
		var defaultAllocatorOption = new Option<string>("--default-allocator") { Description = "Fully-qualified default allocator provider symbol; overridden by .cvlproj <DefaultAllocator>." };
		var panicHandlerOption = new Option<string>("--panic-handler") { Description = "Fully-qualified panic handler provider symbol; overridden by .cvlproj <PanicHandler>." };
		var nowarnOption = new Option<string>("--nowarn") { Description = "Comma-separated diagnostic ids whose warnings are suppressed (e.g. CVL1001)" };
		var legacyVisibilityOption = new Option<bool>("--legacy-visibility") { Description = "Disable the visibility system and treat all declarations as public (v0.2.0-alpha behavior)" };
		var strictOption = new Option<bool>("--strict-option") { Description = "Disable the '?' optional type syntax; require explicit Option<T> types" };
		var noTbaaOption = new Option<bool>("--no-tbaa") { Description = "Disable generation of !tbaa alias-analysis metadata nodes" };
		var freestandingOption = new Option<bool>("--freestanding") { Description = "Compile with only the Base SDK layer; System library dependencies are rejected." };
		var targetOption = new Option<string>("--target") { Description = "Target OS for native library resolution (host, windows, linux, macos). Controls which win:/linux:/mac: [LibraryImport] path is forwarded to the linker." };
		var checkedFfiBoundsOption = new Option<bool>("--checked-ffi-bounds") { Description = "Generate explicit null-check prologues in expose extern functions for debug builds" };
		var configurationOption = new Option<string>("--configuration", "-c", BuildOutputLayout.DefaultConfiguration) { Description = "Build configuration (Debug or Release)." };
		var noRestoreOption = new Option<bool>("--no-restore") { Description = "Do not restore package dependencies before building; require an existing in-sync lock and cache." };
		var debugOption = new Option<bool>("--debug", "-g") { Description = "Emit debug information (PDB on Windows, DWARF on ELF/Mach-O). Implies -O0 and --configuration Debug." };

		Add(pathArg);
		Add(llvmOption);
		Add(sharedOption);
		Add(emitIrOption);
		Add(optOption);
		Add(verboseOption);
		Add(emitLoweredOption);
		Add(emitHirOption);
		Add(emitMirOption);
		Add(emitCfgOption);
		Add(defaultAllocatorOption);
		Add(panicHandlerOption);
		Add(nowarnOption);
		Add(legacyVisibilityOption);
		Add(strictOption);
		Add(noTbaaOption);
		Add(freestandingOption);
		Add(targetOption);
		Add(checkedFfiBoundsOption);
		Add(configurationOption);
		Add(noRestoreOption);
		Add(debugOption);

		SetAction((ParseResult parseResult) =>
		{
			var path = parseResult.GetValue(pathArg)!;
			var llvmOnly = parseResult.GetValue(llvmOption);
			var isShared = parseResult.GetValue(sharedOption);
			var emitIrVal = parseResult.GetValue(emitIrOption);
			var optLevel = parseResult.GetValue(optOption) ?? "Os";
			var emitLoweredVal = parseResult.GetValue(emitLoweredOption);
			var emitHirVal = parseResult.GetValue(emitHirOption);
			var emitMirVal = parseResult.GetValue(emitMirOption);
			var emitCfgVal = parseResult.GetValue(emitCfgOption);
			var defaultAllocatorVal = parseResult.GetValue(defaultAllocatorOption);
			var panicHandlerVal = parseResult.GetValue(panicHandlerOption);
			var noWarnVal = parseResult.GetValue(nowarnOption);
			var legacyVisibilityVal = parseResult.GetValue(legacyVisibilityOption);
			var strictOptionVal = parseResult.GetValue(strictOption);
			var noTbaaVal = parseResult.GetValue(noTbaaOption);
			var freestandingVal = parseResult.GetValue(freestandingOption);
			var targetOsVal = parseResult.GetValue(targetOption);
			var checkedFfiBoundsVal = parseResult.GetValue(checkedFfiBoundsOption);
			var configurationVal = BuildOutputLayout.NormalizeConfiguration(parseResult.GetValue(configurationOption) ?? BuildOutputLayout.DefaultConfiguration);
			var noRestoreVal = parseResult.GetValue(noRestoreOption);
			var debugVal = parseResult.GetValue(debugOption);
			var verifiedVal = false;
			if (!DebugOptionResolver.TryResolve(debugVal, parseResult, optOption, optLevel, configurationVal, out var resolvedOptLevel, out var debugOptionError))
			{
				DebugOptionResolver.Report(debugOptionError!);
				return 1;
			}

			optLevel = resolvedOptLevel;

			try
			{
				var restore = _buildRestore.RestoreIfRequired(path, noRestoreVal);
				PrintRestoreSummary(restore, parseResult.GetValue(verboseOption));

				var incremental = TryPrepareIncrementalBuild(
					path, isShared, llvmOnly, emitIrVal, emitLoweredVal, emitHirVal, emitMirVal, emitCfgVal, optLevel, noWarnVal,
					legacyVisibilityVal, strictOptionVal, noTbaaVal, freestandingVal, targetOsVal, checkedFfiBoundsVal, configurationVal, debugVal, verifiedVal);
				var buildPlan = incremental is { } prepared
					? ProjectBuildPlan.Create(prepared.Graph, prepared.BuildKey, prepared.Configuration)
					: null;
				if (parseResult.GetValue(verboseOption) && buildPlan is not null)
					PrintProjectBuildPlan(buildPlan);

				if (incremental is { } cached && IncrementalBuildState.IsUpToDate(cached.Graph, cached.BuildKey, cached.OutputPath, cached.Configuration))
				{
					Console.WriteLine($"Up-to-date -> {cached.OutputPath}");
					return 0;
				}

				var useProjectReferenceArtifacts = false;
				if (incremental is { } graphBuild && buildPlan is not null)
				{
					var projectReferences = ProjectReferenceBuildPipeline.Prepare(
						graphBuild.Graph,
						buildPlan,
						graphBuild.BuildKey,
						graphBuild.Configuration,
						parseResult.GetValue(verboseOption));
					useProjectReferenceArtifacts = projectReferences.UseArtifacts;
					if (parseResult.GetValue(verboseOption) && projectReferences.UseArtifacts)
						Console.WriteLine($"{AnsiConsoleStyle.Header("ProjectReference artifacts:")} {AnsiConsoleStyle.Value(projectReferences.BuiltProjects.ToString())} built, {AnsiConsoleStyle.Value(projectReferences.ReusedProjects.ToString())} reused.\n");
				}

				var managedInspection = emitHirVal || emitMirVal || emitCfgVal;
				if (!managedInspection && LibraryBuildPipeline.TryBuild(path, isShared, llvmOnly, emitIrVal, emitLoweredVal, parseResult.GetValue(verboseOption), configurationVal, out var packageResult))
				{
					if (incremental is { } libraryBuild)
					{
						IncrementalBuildState.Record(libraryBuild.Graph, libraryBuild.BuildKey, packageResult!.OutputPath, libraryBuild.Configuration);
						ProjectBuildPlan.RecordSuccessful(libraryBuild.Graph, libraryBuild.BuildKey, libraryBuild.Configuration);
					}

					Console.WriteLine($"{AnsiConsoleStyle.Success("Built")} {AnsiConsoleStyle.Value(packageResult!.PackageId)} {AnsiConsoleStyle.Value(packageResult.Version.ToString())} -> {AnsiConsoleStyle.Path(packageResult.OutputPath)}");
					return 0;
				}

				var exitCode = _compilerDriver.Compile(path, llvmOnly, isShared, emitIrVal, optLevel, emitLowered: emitLoweredVal, noWarn: noWarnVal, verbose: parseResult.GetValue(verboseOption), legacyVisibility: legacyVisibilityVal, strictOption: strictOptionVal, noTbaa: noTbaaVal, targetOs: targetOsVal, checkedFfiBounds: checkedFfiBoundsVal, configuration: configurationVal, useProjectReferencePackages: useProjectReferenceArtifacts, freestanding: freestandingVal, debug: debugVal, requireVerifiedModule: verifiedVal, emitHir: emitHirVal, emitMir: emitMirVal, emitCfg: emitCfgVal, defaultAllocator: defaultAllocatorVal, panicHandler: panicHandlerVal);
				if (exitCode == 0 && incremental is { } compiledBuild)
				{
					IncrementalBuildState.Record(compiledBuild.Graph, compiledBuild.BuildKey, compiledBuild.OutputPath, compiledBuild.Configuration);
					ProjectBuildPlan.RecordSuccessful(compiledBuild.Graph, compiledBuild.BuildKey, compiledBuild.Configuration);
				}

				return exitCode;
			}
			catch (PackageException ex)
			{
				Console.Error.WriteLine($"error {ex.Code}: {FormatPackageExceptionMessage(ex)}");
				if (!string.IsNullOrWhiteSpace(ex.Detail))
					Console.Error.WriteLine(ex.Detail);
				return 1;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"error: {DescribeException(ex)}");
				return 1;
			}
		});
	}

	private static string FormatPackageExceptionMessage(PackageException ex)
	{
		var prefix = ex.Code + ": ";
		return ex.Message.StartsWith(prefix, StringComparison.Ordinal) ? ex.Message[prefix.Length..] : ex.Message;
	}

	private static string DescribeException(Exception exception)
	{
		var message = new System.Text.StringBuilder(exception.Message);
		for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
		{
			message.Append(" -> ").Append(inner.Message);
		}

		return message.ToString();
	}

	private static void PrintProjectBuildPlan(ProjectBuildPlan plan)
	{
		Console.WriteLine(AnsiConsoleStyle.Header("Project graph:"));
		foreach (var node in plan.Nodes)
		{
			var name = Path.GetFileNameWithoutExtension(node.Project.ProjectPath);
			var status = node.RequiresBuild
				? node.InputsChanged ? "dirty inputs" : "dirty dependency"
				: "up-to-date";
			Console.WriteLine($"  -> {AnsiConsoleStyle.Value(name)}: {AnsiConsoleStyle.Muted(status)}");
		}

		Console.WriteLine();
	}

	private static void PrintRestoreSummary(RestoreResult? restore, bool verbose)
	{
		if (restore is null)
			return;

		if (restore.LockFileUpdated || restore.InstalledPackages > 0)
		{
			Console.WriteLine($"{AnsiConsoleStyle.Header("Restored packages:")} {AnsiConsoleStyle.Value(restore.InstalledPackages.ToString())} installed, {AnsiConsoleStyle.Value(restore.CachedPackages.ToString())} cached.");
			return;
		}

		if (verbose)
		{
			Console.WriteLine(AnsiConsoleStyle.Muted("Restore up-to-date."));
		}
	}

	private static IncrementalBuild? TryPrepareIncrementalBuild(
		string path,
		bool forceShared,
		bool llvmOnly,
		bool emitIr,
		bool emitLowered,
		bool emitHir,
		bool emitMir,
		bool emitCfg,
		string optLevel,
		string? noWarn,
		bool legacyVisibility,
		bool strictOption,
		bool noTbaa,
		bool freestanding,
		string? targetOs,
		bool checkedFfiBounds,
		string configuration,
		bool debug,
		bool requireVerifiedModule)
	{
		// Output-only modes intentionally bypass the build cache. They are commonly used
		// for diagnostics or tooling and have no stable binary artifact to reuse.
		if (forceShared || llvmOnly || emitIr || emitLowered || emitHir || emitMir || emitCfg)
			return null;

		if (!ProjectBuildGraph.TryLoad(path, out var graph) || graph is null)
			return null;

		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);
		var outputPath = ResolveOutputPath(path, configuration);
		if (outputPath is null)
			return null;

		var buildKey = string.Join("|",
			"build-v2",
			$"configuration={configuration}",
			$"opt={optLevel}",
			$"nowarn={noWarn ?? string.Empty}",
			$"legacyVisibility={legacyVisibility}",
			$"strictOption={strictOption}",
			$"noTbaa={noTbaa}",
			$"freestanding={freestanding}",
			$"target={targetOs ?? "host"}",
			$"checkedFfiBounds={checkedFfiBounds}",
			$"debug={debug}",
			$"verified={requireVerifiedModule}");
		return new IncrementalBuild(graph, buildKey, outputPath, configuration);
	}

	private static string? ResolveOutputPath(string path, string configuration)
	{
		try
		{
			var manifest = ProjectManifest.Load(path);
			if (manifest.IsLibrary)
				return LibraryBuildPipeline.GetOutputPath(manifest, configuration, TargetTriple.HostTriple());
		}
		catch (PackageException ex) when (ex.Code is PackageDiagnosticIds.MissingPackageId or PackageDiagnosticIds.MissingVersion)
		{
			// Ordinary non-package library projects still go through the compiler path below.
		}
		catch (FileNotFoundException)
		{
			return null;
		}

		var project = CompilationProject.Load(path);
		return BuildOutputLayout.GetNativeOutputPath(project.ProjectDirectory, project.OutputName, project.IsShared, configuration);
	}

	private sealed record IncrementalBuild(ProjectBuildGraph Graph, string BuildKey, string OutputPath, string Configuration);
}
