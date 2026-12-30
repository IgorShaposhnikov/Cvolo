using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Diagnostics.Reporters;
using Cvolo.Emitter.LLVM;
using Cvolo.Packaging;
using Cvolo.Projects;
using Cvolo.Strategies;
using Cvolo.Syntax;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Drivers;

/// <summary>
/// Manages the full systems compilation pipeline, translating front-end Cvolo ASTs into optimized native machine binaries.
/// </summary>
internal sealed class CompilerDriver(PackageCache packageCache) : ICompilerDriver
{
	/// <summary>
	/// Fallback linker executables searched on PATH when clang is unavailable.
	/// </summary>
	private static readonly string[] _linkerCandidates = ["gcc", "g++"];

	/// <summary>
	/// Compatibility marker; executable builds always consume verified MIR.
	/// </summary>
	internal bool RequireVerifiedModule { get; init; }

	/// <summary>
	/// Resolves the allocator selection from manifest and CLI values, rejecting ambiguous or malformed input.
	/// </summary>
	/// <returns>
	/// The explicit allocator selection, or <see cref="AllocatorSelection.Absent"/> when neither source configures one.
	/// </returns>
	private static AllocatorSelection ResolveAllocatorSelection(
		BindingContext context,
		RuntimeSelectionProperties configured,
		string? cliMirror,
		RuntimeTargetFacts facts)
	{
		var hasManifestValue = configured.HasDefaultAllocator;
		var hasCliValue = cliMirror is not null;
		if (!hasManifestValue && !hasCliValue)
			return AllocatorSelection.Absent;

		var raw = hasManifestValue ? configured.DefaultAllocator : cliMirror;
		if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsWhiteSpace))
			throw new InvalidOperationException("Explicit DefaultAllocator selection is empty or malformed.");

		var provider = RuntimeProviderResolver.ResolveAllocator(context, raw, facts, out var error);
		if (error is not null)
			throw new InvalidOperationException(error);

		return AllocatorSelection.Explicit(provider);
	}

	/// <summary>
	/// Resolves the panic handler selection from manifest and CLI values, rejecting ambiguous or malformed input.
	/// </summary>
	/// <returns>
	/// The explicit panic handler selection, or <see cref="PanicSelection.Absent"/> when neither source configures one.
	/// </returns>
	private static PanicSelection ResolvePanicSelection(
		BindingContext context,
		RuntimeSelectionProperties configured,
		string? cliMirror,
		RuntimeTargetFacts facts)
	{
		var hasManifestValue = configured.HasPanicHandler;
		var hasCliValue = cliMirror is not null;
		if (!hasManifestValue && !hasCliValue)
			return PanicSelection.Absent;

		var raw = hasManifestValue ? configured.PanicHandler : cliMirror;
		if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsWhiteSpace))
			throw new InvalidOperationException("Explicit PanicHandler selection is empty or malformed.");

		var provider = RuntimeProviderResolver.ResolvePanic(context, raw, facts, out var error);
		if (error is not null)
			throw new InvalidOperationException(error);

		return PanicSelection.Explicit(provider);
	}

	/// <summary>
	/// Runs the full compilation pipeline from project loading through binding, native emission, and optional execution.
	/// </summary>
	/// <returns>
	/// Zero on success, or a non-zero exit code when parsing, validation, configuration, or linking fails.
	/// </returns>
	public int Compile(
		string path,
		bool llvmOnly,
		bool isShared,
		bool emitIr,
		string optLevel,
		bool checkOnly = false,
		bool runAfterCompile = false,
		bool verbose = false,
		bool emitLowered = false,
		string? noWarn = null,
		bool suppressWarnings = false,
		bool legacyVisibility = false,
		bool strictOption = false,
		bool noTbaa = false,
		string? targetOs = null,
		bool checkedFfiBounds = false,
		string format = "text",
		string configuration = BuildOutputLayout.DefaultConfiguration,
		bool useProjectReferencePackages = false,
		bool freestanding = false,
		bool debug = false,
		bool requireVerifiedModule = false,
		bool emitHir = false,
		bool emitMir = false,
		bool emitCfg = false,
		string? defaultAllocator = null,
		string? panicHandler = null)
	{
		using var timings = CompilerPhaseTimings.Start();
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);

		// The driver itself is format-agnostic: it hands diagnostics to a
		// reporter and, for verbose chatter, asks whether the reporter owns
		// stdout exclusively. Concrete formats live in IDiagnosticReporter.
		var reporter = CreateReporter(format, suppressWarnings);
		var noWarnIds = noWarn?
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(diagnosticId => diagnosticId.ToUpperInvariant())
			.ToHashSet();

		// 1. Build the semantic project universe (project sources + standard library + merged
		// ProjectReference sources + package/.cvlib API units + compiler configuration). The same
		// loader is used by the language-server tooling, so both observe one authoritative universe.
		ProjectUniverse universe;

		try
		{
			universe = ProjectUniverseLoader.Load(new ProjectUniverseRequest(
				path,
				CompilerBaseDir: AppContext.BaseDirectory,
				ForceShared: isShared,
				MergeProjectReferences: !useProjectReferencePackages,
				UseProjectReferencePackages: useProjectReferencePackages,
				LoadPackages: !emitLowered,
				IncludeSystem: !freestanding,
				Freestanding: freestanding,
				Configuration: configuration,
				PackageCache: packageCache,
				RequireVerifiedProjectReferences: true));
		}
		catch (PackageException ex)
		{
			reporter.ReportSynthetic(ex.Code, "error", ex.Message, path);

			return 1;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
		{
			var message = $"Failed to prepare project dependencies: {ex.Message}";
			reporter.ReportSynthetic(PackageDiagnosticIds.LockOutOfSync, "error", message, path);

			return 1;
		}
		catch (Exception ex)
		{
			reporter.ReportSynthetic(null, "error", ex.Message, path);

			return 1;
		}

		timings.Mark("load_project");
		var project = universe.Project;
		var packageArtifacts = universe.PackageArtifacts;

		if (project.IsFreestanding && project.RequiredSystemNamespaces.Count > 0)
		{
			foreach (var requiredNamespace in project.RequiredSystemNamespaces)
			{
				var message = $"Namespace '{requiredNamespace}' is not available in a freestanding build; the System library is disabled.";
				reporter.ReportSynthetic(DiagnosticIds.SystemInFreestanding, "error", message, path);
			}

			return 1;
		}

		if (verbose && !reporter.Exclusive && packageArtifacts.Count > 0)
		{
			Console.WriteLine(AnsiConsoleStyle.Header("Package dependencies selected for build:"));

			foreach (var artifact in packageArtifacts)
			{
				var input = artifact.UsesSourceFallback
					? $"Sector 5 source fallback ({artifact.SourceFallbackUnits.Count} file(s))"
					: artifact.BitcodePath ?? "<no bitcode input>";
				Console.WriteLine($"  -> {AnsiConsoleStyle.Value($"{artifact.PackageId}@{artifact.Version}")}:");
				Console.WriteLine($"     {AnsiConsoleStyle.Path(input)}");
			}

			Console.WriteLine();
		}

		// 2. Instrument compiled files list only under verbose logging rules.
		// Machine reporters claim stdout, so verbose chatter is gated on !Exclusive.
		if (verbose && !checkOnly && !reporter.Exclusive)
		{
			Console.WriteLine(AnsiConsoleStyle.Header("Files selected for compilation:"));

			foreach (var file in project.SourceFiles)
			{
				Console.WriteLine($"  -> {AnsiConsoleStyle.Path(file)}");
			}

			Console.WriteLine();
		}

		// 3. Syntactic parsing pass. Check and compile share one managed target profile;
		// native emission later consumes the same resolved target facts.
		var targetTriple = TargetTriple.HostTriple();
		var pointerBytes = CompilationTargetProfile.ResolvePointerBytes(targetTriple);
		var targetContext = CompilationTargetProfile.Resolve(targetTriple, pointerBytes);
		var asts = new List<CompilationUnitSyntax>();
		var sourceNativeLibraryUsages = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
		ISyntaxParser parser = new AntlrSyntaxParser();
		CompilationContext? firstContext = null;
		var baseSourceSet = new HashSet<string>(
			project.BaseSourceFiles.Select(Path.GetFullPath),
			OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		var systemSourceSet = new HashSet<string>(
			project.SystemSourceFiles.Select(Path.GetFullPath),
			OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		// <summary>
		// Classifies a source path by whether it comes from the Base SDK, System SDK, or project.
		// </summary>
		SourceOrigin ResolveSourceOrigin(string fullPath)
		{
			if (baseSourceSet.Contains(fullPath))
			{
				return SourceOrigin.BaseSdk;
			}

			if (systemSourceSet.Contains(fullPath))
			{
				return SourceOrigin.SystemSdk;
			}

			return SourceOrigin.Project;
		}

		// <summary>
		// Reads one project source file and captures its path, content, and semantic origin.
		// </summary>
		CompilationSourceInput LoadPrimarySourceInput(string file)
		{
			var sourceCode = File.ReadAllText(file);
			var artifactPath = SourcePathRemapper.Map(file, project.ProjectDirectory, project.ProjectReferences);
			var fullPath = Path.GetFullPath(file);
			var origin = ResolveSourceOrigin(fullPath);

			return new CompilationSourceInput(file, artifactPath, sourceCode, origin);
		}

		// <summary>
		// Projects one external semantic unit into the immutable package input passed to the compilation session.
		// </summary>
		CompilationPackageInput CreateExternalPackageInput(ExternalSemanticUnit external)
		{
			return new CompilationPackageInput(
				external.Kind.ToString(),
				external.PackageId ?? $"external:{external.Unit.Context.FilePath}:{external.Kind}",
				external.PackageVersion ?? "0.0.0",
				external.ArtifactFingerprint,
				external.Unit.Context.FilePath,
				external.Unit.Context.Source,
				CompilationInputDomain.SerializeContracts(
					external.DefaultabilityCertificates?
						.OrderBy(entry => entry.Key, StringComparer.Ordinal)
						.ToArray(),
					external.StructLayouts?
						.OrderBy(entry => entry.Key, StringComparer.Ordinal)
						.ToArray(),
					external.UnionLayouts?
						.OrderBy(entry => entry.Key, StringComparer.Ordinal)
						.ToArray(),
					external.CallableDefaults?
						.OrderBy(entry => entry.Key, StringComparer.Ordinal)
						.ToArray(),
					external.AbiContracts?
						.OrderBy(entry => entry.Key, StringComparer.Ordinal)
						.ToArray(),
					external.SpecializationEvidenceKeys?
						.OrderBy(entry => entry.Key, StringComparer.Ordinal)
						.ToArray()))
			{
				IsTemplate = external.Kind == ExternalSemanticUnitKind.PackageTemplate,
				Api = external.SerializedApi,
				TemplateClosure = external.Kind == ExternalSemanticUnitKind.PackageTemplate ? external.ArtifactFingerprint : null,
				ImplementationRevision = external.ArtifactFingerprint
			};
		}

		var primarySourceInputs = project.SourceFiles
			.Select(LoadPrimarySourceInput)
			.ToList();
		var externalPackageInputs = universe.ExternalUnits
			.Select(CreateExternalPackageInput)
			.ToList();
		using var session = CompilationSession.Create(
			targetContext,
			primarySourceInputs,
			externalPackageInputs,
			new CompilationSessionPolicy(
				strictOption || project.StrictOption,
				legacyVisibility,
				[.. project.BaseSourceFiles.Select(Path.GetFullPath)],
				[.. project.SystemSourceFiles.Select(Path.GetFullPath)]));
		var binder = session.CreateBinder();
		using var compilation = CompilationService.Attach(session, binder);
		compilation.CheckedFfiBounds = checkedFfiBounds;
		compilation.Freestanding = project.IsFreestanding;

		foreach (var input in primarySourceInputs)
		{
			var context = new CompilationContext(input.Source, input.ArtifactPath) { Origin = input.Origin };
			firstContext ??= context;

			var ast = parser.Parse(context);

			if (parser.Diagnostics.HasErrors)
			{
				reporter.ReportErrors(parser.Diagnostics.Diagnostics, "Parse Error");

				return 1;
			}

			asts.Add(ast!);
			compilation.RegisterSourceUnit(ast!, context);

			if (verbose && !reporter.Exclusive)
			{
				CollectNativeLibraryUsages(ast!, context.FilePath, sourceNativeLibraryUsages);
			}
		}

		timings.Mark("parse_sources");

		// <summary>
		// Checks whether an external package API unit contributes imported layout plans.
		// </summary>
		bool RequiresProducerLayout(ExternalSemanticUnit external)
		{
			if (external.Kind != ExternalSemanticUnitKind.ExternalPackageApi)
			{
				return false;
			}

			if (external.StructLayouts is { Count: > 0 })
			{
				return true;
			}

			return external.UnionLayouts is { Count: > 0 };
		}

		// External package/artifact units contribute declarations to semantic analysis. They were
		// classified by the shared universe loader exactly as binding expects.
		foreach (var external in universe.ExternalUnits)
		{
			asts.Add(external.Unit);
			binder.Context.FileContexts[external.Unit] = external.Unit.Context;

			if (external.Kind == ExternalSemanticUnitKind.ExternalPackageApi)
			{
				binder.Context.ExternalPackageUnits.Add(external.Unit);

				if (external.DefaultabilityCertificates is { Count: > 0 } certificates)
				{
					foreach (var (typeName, certificate) in certificates)
					{
						binder.Context.ImportedDefaultCertificates[typeName] = new ImportedDefaultCertificate(
							certificate.State,
							certificate.Reason,
							certificate.Fingerprint);
					}
				}

				if (external.StructLayouts is { Count: > 0 } layouts)
				{
					foreach (var (_, plan) in layouts)
					{
						var packageId = external.PackageId ?? throw new InvalidOperationException("Resolved package ID is missing.");
						var packageVersion = external.PackageVersion ?? throw new InvalidOperationException("Resolved package version is missing.");
						binder.Context.LayoutService.RegisterImportedPlan(
							plan,
							new PackageModuleKey(packageId, packageVersion));
					}
				}

				if (external.UnionLayouts is { Count: > 0 } unions)
				{
					foreach (var (_, plan) in unions)
					{
						var packageId = external.PackageId ?? throw new InvalidOperationException("Resolved package ID is missing.");
						var packageVersion = external.PackageVersion ?? throw new InvalidOperationException("Resolved package version is missing.");
						binder.Context.LayoutService.RegisterImportedUnionPlan(
							plan,
							new PackageModuleKey(packageId, packageVersion));
					}
				}
			}
			else
			{
				binder.Context.PackageTemplateUnits.Add(external.Unit);
			}

			if (external.PackageId is { } externalPackageId && external.Unit.Context is { } externalContext)
			{
				binder.Context.RegisterPackageUnit(
					externalContext,
					externalPackageId,
					external.PackageVersion ?? throw new InvalidOperationException("Resolved package version is missing."),
					external.ArtifactFingerprint,
					requiresProducerLayout: RequiresProducerLayout(external));

				if (external.AbiContracts is not null)
				{
					binder.Context.RegisterImportedAbiContracts(externalContext, external.AbiContracts);
				}
			}
		}

		// Prepare executable sources through the shared managed binding entry.
		var effectiveStrictOption = strictOption || project.StrictOption;

		try
		{
			foreach (var artifact in packageArtifacts)
			{
				artifact.RegisterImplementation(binder.Context);
			}

			asts = compilation.PrepareExecutableSources(asts, parser, effectiveStrictOption);
		}
		catch (PackageException ex)
		{
			reporter.ReportSynthetic(ex.Code, "error", ex.Message, path);

			return 1;
		}
		catch (InvalidOperationException ex)
		{
			reporter.ReportSynthetic(null, "error", ex.Message, path);

			return 1;
		}

		timings.Mark("prepare_sources");

		// 4. Semantic analysis passes (Name resolution, types, moves, borrows, and lifetimes validation)
		binder.Context.LegacyVisibility = legacyVisibility;
		binder.Context.StrictOption = effectiveStrictOption;
		binder.Context.BaseSourcePaths.UnionWith(baseSourceSet);

		compilation.BindAndValidateImports(asts);
		timings.Mark("binding");

		if (binder.Diagnostics.HasErrors)
		{
			// Preserve the original behaviour: the whole bag (errors + warnings)
			// goes through the error channel when there is at least one error.
			reporter.ReportErrors(binder.Diagnostics.Diagnostics, "Analysis Error");

			if (emitHir || emitMir || emitCfg)
			{
				PrintManagedInspection(compilation, asts, emitHir, emitMir, emitCfg);
			}

			return 1;
		}

		if (emitHir || emitMir || emitCfg)
		{
			// Managed inspection prints only shared publication facts. It
			// deliberately stops before executable preparation, linking, and
			// LLVM availability so dumps never require or trigger a backend.
			PrintManagedInspection(compilation, asts, emitHir, emitMir, emitCfg);

			return 0;
		}

		// Check and compile share executable source expansion and the same
		// managed check/verification boundary before either can succeed.
		PreparedExecutableCompilation executable;
		VerifiedModule? verified = null;

		try
		{
			asts = compilation.LowerExecutableSources(asts);
			executable = compilation.PrepareEmission(asts);

			if (!emitLowered)
			{
				var semanticSnapshot = compilation.PublishSnapshot();
				var checkResult = compilation.Check(semanticSnapshot);
				var hasUsableVerification = checkResult.Succeeded && checkResult.UsesVerifiedModule;
				var hasVerificationDetails = semanticSnapshot.Verification.IsAvailable;
				if (!hasUsableVerification || !hasVerificationDetails)
				{
					reporter.ReportSynthetic(null, "error", checkResult.Reason ?? "Executable verification failed.", path);

					return 1;
				}

				verified = semanticSnapshot.Verification.Value!;
			}
		}
		catch (InvalidOperationException ex)
		{
			reporter.ReportSynthetic(null, "error", ex.Message, path);

			return 1;
		}

		timings.Mark("prepare_emission");

		// Warnings never fail compilation; they are printed and the pipeline continues.
		var warnings = binder.Diagnostics.Diagnostics
			.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning)
			.ToList();
		reporter.ReportWarnings(warnings, noWarnIds);

		// Resolve the final build configuration on the managed path as well.
		// A semantic check can validate selected inputs without invoking
		// clang or asserting that a system library is installed.
		VerifiedLinkPlan? verifiedLink = null;
		var linkInputs = new List<NativeLinkInput>();
		var legacyCopyPaths = new List<string>();
		var runtimePlan = new List<RuntimeStageEntry>();
		var (nativeTargetLabel, requestedArch, effectiveTargetOs) = ResolveRequestedTarget(targetOs, executable.Target.Triple);

		if (!emitLowered)
		{
			var verifiedModule = verified
				?? throw new InvalidOperationException("Native executable compilation requires an admitted verified module.");
			var distinctRequirements = PreparedLinkInputs.CollectRequirements(verifiedModule, packageArtifacts);
			// Application-level native mapping model: only project inputs load a .cvlproj manifest, and
			// the loader tolerates non-package applications (no <PackageId>). Bare .cvl files keep the
			// legacy source-level OS paths and bare system names unchanged.
			var nativeGroups = new List<NativeLibrariesGroup>();

			if (!path.EndsWith(".cvl", StringComparison.OrdinalIgnoreCase))
			{
				try
				{
					var (groups, manifestWarnings) = ProjectManifest.LoadNativeLibraries(project.ProjectDirectory);
					nativeGroups.AddRange(groups);

					foreach (var (code, message) in manifestWarnings)
					{
						reporter.ReportSynthetic(code, "warning", message, path);
					}
				}
				catch (FileNotFoundException)
				{
					// No .cvlproj reachable from the input; treat it as a source bundle without mappings.
				}
				catch (PackageException ex)
				{
					// <NativeLibraries> validation errors (CVLP31xx) are dedicated project-configuration
					// diagnostics: report and fail before any linker interaction.
					reporter.ReportSynthetic(ex.Code, "error", ex.Message, path);

					return 1;
				}
			}

			var nativeConfigurationFailed = false;

			foreach (var requirement in distinctRequirements)
			{
				if (!ResolveNativeRequirement(
					requirement,
					nativeGroups,
					effectiveTargetOs,
					requestedArch,
					configuration,
					nativeTargetLabel,
					project,
					linkInputs,
					legacyCopyPaths,
					runtimePlan,
					reporter,
					path))
				{
					nativeConfigurationFailed = true;
				}
			}

			if (nativeConfigurationFailed)
			{
				return 1;
			}

			if (verbose && !reporter.Exclusive && linkInputs.Count > 0)
			{
				var nativeLibraryUsages = MergeNativeLibraryUsages(binder.Context.NativeLibraryUsages, sourceNativeLibraryUsages);
				PrintNativeLibrariesSelectedForBuild(linkInputs, nativeLibraryUsages, nativeTargetLabel);
			}

			try
			{
				var runtimeEnvironment = freestanding || project.IsFreestanding
					? RuntimeEnvironmentKind.Freestanding
					: RuntimeEnvironmentKind.Hosted;
				var configuredRuntime = RuntimeSelectionProperties.None;

				if (!path.EndsWith(".cvl", StringComparison.OrdinalIgnoreCase))
				{
					configuredRuntime = ProjectManifest.LoadRuntimeSelection(project.ProjectDirectory);
				}

				if (!RuntimeTargetFacts.TryCreate(
					verifiedModule.Target,
					verifiedModule.Target.PointerBytes is 4 or 8,
					out var targetFacts))
				{
					throw new InvalidOperationException("Verified module has incomplete target facts.");
				}

				var allocatorSelection = ResolveAllocatorSelection(binder.Context, configuredRuntime, defaultAllocator, targetFacts);
				var panicSelection = ResolvePanicSelection(binder.Context, configuredRuntime, panicHandler, targetFacts);
				var runtimeInputs = new FinalRuntimeInputs(
					RuntimeArtifactKind.Executable,
					runtimeEnvironment,
					allocatorSelection,
					panicSelection,
					targetFacts);
				verifiedLink = VerifiedLinkPlan.Create(
					verifiedModule,
					packageArtifacts,
					linkInputs,
					runtimeInputs,
					deferFinalProviderResolution: checkOnly);
			}
			catch (PackageException ex)
			{
				reporter.ReportSynthetic(ex.Code, "error", ex.Message, path);

				return 1;
			}
			catch (InvalidOperationException ex)
			{
				reporter.ReportSynthetic(null, "error", ex.Message, path);

				return 1;
			}
		}

		timings.Mark("link_configuration");

		// 5. Check mode stops after managed preparation and available final configuration validation.
		if (checkOnly)
		{
			reporter.ReportCheckSuccess();

			return 0;
		}

		if (emitLowered)
		{
			foreach (var ast in asts)
			{
				Console.WriteLine(CvoloSourcePrinter.PrintLowered(ast, binder.Context.GetEffectiveCallArguments, binder.Context.GetEffectiveConstructorArguments));
			}

			if (asts.Count > 0)
			{
				PrintSelectedLoweredFacts(binder.Context, asts[0]);
			}

			// Terminate successfully before codegen or linking (post-binding dump).
			return 0;
		}

		// <summary>
		// Checks whether executable output is required and the compiled program lacks a suitable entry point.
		// </summary>
		bool IsEntryPointMissing()
		{
			if (project.IsShared || llvmOnly || emitIr)
			{
				return false;
			}

			return !EntryPointDiscovery.HasEntryPoint(binder.Context, asts);
		}

		// Enforce executable entry-point rules.
		if (IsEntryPointMissing())
		{
			var message = "Program does not contain a static 'main' method suitable for an entry point";
			reporter.ReportSynthetic(DiagnosticIds.MissingEntryPoint, "error", message, path);

			return 1;
		}

		// Keep final artifacts and compiler intermediates in the shared build layout.
		// Verification dumps are intermediates too, so they live below obj/<configuration> and
		// are removed by the same clean operation as generated LLVM IR.
		var objDirectory = BuildOutputLayout.GetObjDirectory(project.ProjectDirectory, configuration);
		var binDirectory = BuildOutputLayout.GetBinDirectory(project.ProjectDirectory, configuration);
		var compilationFailuresDirectory = BuildOutputLayout.GetCompilationFailuresDirectory(project.ProjectDirectory, configuration);

		Directory.CreateDirectory(objDirectory);
		Directory.CreateDirectory(binDirectory);

		var llPath = BuildOutputLayout.GetIntermediateIrPath(project.ProjectDirectory, project.OutputName, configuration);

		// Resolve optimization level flag
		if (!Enum.TryParse<OptimizationLevel>(optLevel, true, out var parsedLevel))
		{
			// Fall back to the size profile when the requested optimization level is unknown.
			parsedLevel = OptimizationLevel.Os;
		}

		// The compile unit is anchored on the first project source file rather than on whatever
		// source happened to be parsed first, which may be a Base or System SDK file. SDK code still
		// gets its own DIFile nodes, it just does not name the unit.
		string? primarySourcePath = null;

		foreach (var context in binder.Context.FileContexts.Values)
		{
			if (context.Origin is SourceOrigin.Project or SourceOrigin.Package)
			{
				primarySourcePath = context.FilePath;

				break;
			}
		}

		primarySourcePath ??= firstContext?.FilePath;

		var debugInfo = debug
			? new DebugInfoOptions
			{
				Enabled = true,
				Producer = BuildProducerString(),
				IsOptimized = parsedLevel != OptimizationLevel.O0,
				PrimarySourcePath = primarySourcePath
			}
			: null;

		// 6. Programmatic LLVM Code Generation pass (Triggers optimization passes internally)
		var targetLayout = new TargetLayout();
		var optimizer = new IrOptimizer(targetLayout, parsedLevel);
		var irVerifier = new IRVerifier(compilationFailuresDirectory);
		using var emitter = new CodeGenerator(
			"cvolo_module",
			targetLayout,
			optimizer,
			irVerifier,
			enableTbaa: !noTbaa,
			checkedFfiBounds: checkedFfiBounds,
			debugInfo: debugInfo,
			targetTriple: binder.Context.NativeTargetDisplay);
		string ir;
		var verifiedEmission = verified
			?? throw new InvalidOperationException("Native LLVM emission requires an admitted verified module.");

		if (verifiedLink is not null)
		{
			ir = emitter.Emit(
				verifiedEmission,
				firstContext!,
				verifiedLink.RuntimePlan,
				verifiedLink.RuntimeInputs);
		}
		else
		{
			ir = emitter.Emit(verifiedEmission, firstContext!);
		}

		File.WriteAllText(llPath, ir);
		timings.Mark("llvm_emission");

		if (emitIr)
		{
			Console.WriteLine(ir);

			return 0;
		}

		// 7. Resolve target linker path
		string? linkerPath = null;
		string? linkerName = null;
		var clangPath = ClangTool.ResolvePath();
		if (clangPath is not null)
		{
			var versionFailureMessage = ClangTool.ValidateVersion(clangPath);
			if (versionFailureMessage is not null)
			{
				reporter.ReportSynthetic(null, "error", versionFailureMessage, path);

				return 1;
			}

			linkerPath = clangPath;
			linkerName = ClangTool.IsBundledPath(clangPath) ? "bundled-clang" : "clang";
		}
		else
		{
			foreach (var candidate in _linkerCandidates)
			{
				var pathLinker = FindTool(candidate);
				if (pathLinker is not null)
				{
					linkerPath = pathLinker;
					linkerName = candidate;

					break;
				}
			}
		}

		if (verbose && linkerPath is not null && !reporter.Exclusive)
		{
			Console.WriteLine($"{AnsiConsoleStyle.Header("Linking using:")} {AnsiConsoleStyle.Value(linkerName ?? "<unknown>")}...");
		}

		// 8. Execute Strategy selection (IR only or full target linkage)
		ICompilationStrategy strategy = llvmOnly
			? new IrOnlyStrategy()
			: new LinkStrategy(binDirectory);

		// Revalidate the exact package bytes at the consumption boundary.
		string[] packageBitcodeInputs;

		try
		{
			packageBitcodeInputs = verifiedLink!.GetVerifiedBitcodePaths();
		}
		catch (PackageException ex)
		{
			reporter.ReportSynthetic(ex.Code, "error", ex.Message, path);

			return 1;
		}
		catch (InvalidOperationException ex)
		{
			reporter.ReportSynthetic(null, "error", ex.Message, path);

			return 1;
		}

		var linkResult = strategy.Execute(
			llPath,
			project,
			linkerPath,
			linkerName,
			optLevel,
			verbose,
			verifiedLink!.NativeBindings,
			targetOs,
			nativeTargetLabel,
			packageBitcodeInputs,
			new DebugLinkOptions(debug, targetLayout.ResolveTriple(targetOs), targetOs));

		timings.Mark("linking");

		if (linkResult != 0)
		{
			return linkResult;
		}

		// 8b. Copy native libraries to the output directory so the binary can find them at runtime:
		// legacy source-level OS paths keep their historical copy behavior (including the Windows
		// .lib → *.dll directory scan); project-level mappings stage only their explicit RuntimeFiles.
		CopyLegacyNativeLibrariesToOutput(legacyCopyPaths, binDirectory, effectiveTargetOs, verbose);

		if (StageProjectRuntimeFiles(runtimePlan, project, binDirectory, reporter, path) != 0)
		{
			return 1;
		}

		// 9. Execute immediate runtime execution if requested
		if (runAfterCompile)
		{
			var binaryPath = BuildOutputLayout.GetNativeOutputPath(
				project.ProjectDirectory, project.OutputName, project.IsShared, configuration);

			if (verbose && !reporter.Exclusive)
			{
				Console.WriteLine($"Running: {binaryPath}... \n\n");
			}

			var runResult = Process.Start(new ProcessStartInfo
			{
				FileName = binaryPath,
				UseShellExecute = false,
				CreateNoWindow = false
			});
			runResult?.WaitForExit();

			return runResult?.ExitCode ?? 0;
		}

		return 0;
	}

	/// <summary>
	/// Prints deterministic HIR/MIR/CFG inspection dumps from one shared
	/// managed publication. Only sealed, recovery, or explicit unavailable
	/// products are serialized; metadata comes from the exact captured
	/// session target/policy/revision and never from host process state.
	/// </summary>
	private static void PrintManagedInspection(
		CompilationService compilation,
		IReadOnlyList<CompilationUnitSyntax> asts,
		bool emitHir,
		bool emitMir,
		bool emitCfg)
	{
		SemanticSnapshot snapshot;

		try
		{
			snapshot = emitMir || emitCfg ? compilation.PublishInspectionSnapshot() : compilation.PublishSnapshot();
		}
		catch (InvalidOperationException ex)
		{
			var message = $"INSPECTION unavailable status=unavailable concrete=false verified=false reason={JsonSerializer.Serialize(ex.Message)}";
			Console.WriteLine(message);

			return;
		}

		var identity = InspectionDumpIdentity.From(snapshot);
		var printed = false;

		foreach (var unit in asts)
		{
			var declarations = SourceBodies(unit)
				.Select(declaration => (Declaration: declaration, Span: declaration.Span.Start))
				.OrderBy(declarationEntry => declarationEntry.Span)
				.ThenBy(declarationEntry => declarationEntry.Declaration.Kind)
				.ThenBy(declarationEntry => DescribeDeclaration(declarationEntry.Declaration), StringComparer.Ordinal)
				.ToArray();

			foreach (var (declaration, _) in declarations)
			{
				printed = true;

				if (emitHir)
				{
					Console.Write(HirDump.Write(snapshot.GetBoundBody(declaration).Value?.Result, identity));
				}

				if (emitMir || emitCfg)
				{
					var lowered = snapshot.GetInspectionMir(declaration);
					var effects = snapshot.GetInspectionEffects(declaration);

					if (emitMir)
					{
						var render = lowered ?? new MirUnavailableBody(
							MirUnavailableKind.UnavailableHir,
							default!,
							"Missing HIR publication.");
						Console.Write(MirDump.Write(
							render,
							unit.Context.Origin,
							unit.Context.FilePath,
							declaration.Span,
							effects,
							identity));
					}

					if (emitCfg)
					{
						Console.Write(MirControlFlowDump.Write(
							lowered,
							unit.Context.Origin,
							unit.Context.FilePath,
							declaration.Span,
							effects,
							identity));
					}
				}
			}
		}

		if (printed)
			return;

		if (emitHir)
		{
			Console.Write(HirDump.Write(null, identity));
		}

		if (emitMir)
		{
			var missing = new MirUnavailableBody(
				MirUnavailableKind.UnavailableHir,
				default!,
				"Missing HIR publication.");
			Console.Write(MirDump.Write(missing, identity: identity));
		}

		if (emitCfg)
		{
			Console.Write(MirControlFlowDump.Write((MirLoweringResult?)null, identity: identity));
		}
	}

	/// <summary>
	/// Enumerates syntax nodes with bodies across namespaces, functions, exported blocks, and extensions.
	/// </summary>
	/// <returns>
	/// A lazily evaluated sequence of body-bearing declarations in source order.
	/// </returns>
	private static IEnumerable<SyntaxNode> SourceBodies(CompilationUnitSyntax unit)
	{
		foreach (var member in unit.NamespaceDeclaration?.Members ?? unit.Members)
		{
			switch (member)
			{
				case FunctionDeclarationSyntax { HasBody: true, IsBuiltin: false } function:
					yield return function;

					break;
				case ExposeExternBlockSyntax exports:
					foreach (var exported in exports.Functions.Where(function => function.HasBody && !function.IsBuiltin))
					{
						yield return exported;
					}

					break;
				case ExtensionDeclarationSyntax extension:
					foreach (var method in extension.Methods.Where(function => function.HasBody && !function.IsBuiltin))
					{
						yield return method;
					}

					foreach (var operatorDeclaration in extension.Operators.Where(declaration => declaration.HasBody))
					{
						yield return operatorDeclaration;
					}

					foreach (var constructor in extension.Constructors.Where(declaration => !declaration.IsDeclarationOnly && !declaration.IsBuiltin))
					{
						yield return constructor;
					}

					foreach (var destructor in extension.Destructors.Where(declaration => !declaration.IsDeclarationOnly && !declaration.IsBuiltin))
					{
						yield return destructor;
					}

					break;
			}
		}
	}

	/// <summary>
	/// Builds a stable textual label for a declaration kind, name, and span.
	/// </summary>
	/// <returns>
	/// A label containing the declaration kind, display name, and source position.
	/// </returns>
	private static string DescribeDeclaration(SyntaxNode declaration)
	{
		var name = declaration switch
		{
			FunctionDeclarationSyntax function => function.Name,
			OperatorDeclarationSyntax operatorDeclaration => operatorDeclaration.DisplayName,
			ConstructorDeclarationSyntax constructor => constructor.StructName,
			DestructorDeclarationSyntax destructor => $"~{destructor.StructName}",
			_ => declaration.Kind.ToString()
		};
		var span = declaration.Span;

		return $"{declaration.Kind} {name} @{span.Start}+{span.Length - span.Start}";
	}

	/// <summary>
	/// Prints a comment-only view of the selected try plans for the lowered
	/// source dump. These lines are derived from bound plans and never create
	/// synthetic syntax consumed by validation or emission.
	/// </summary>
	private static void PrintSelectedLoweredFacts(
		BindingContext context,
		SyntaxNode root)
	{
		var emitted = new HashSet<TryStatementSyntax>(ReferenceEqualityComparer.Instance);

		foreach (var (attempt, plan) in context.GetBoundTryPlans())
		{
			PrintSelectedTryFacts(context, attempt, plan);
			emitted.Add(attempt);
		}

		// <summary>
		// Prints the bound plan of a pending try statement once and records it as emitted.
		// </summary>
		void PrintPendingTryFacts(TryStatementSyntax attempt)
		{
			if (emitted.Contains(attempt))
			{
				return;
			}

			if (context.GetTryPlan(attempt) is not { } plan)
			{
				return;
			}

			PrintSelectedTryFacts(context, attempt, plan);
			emitted.Add(attempt);
		}

		var pending = new Stack<SyntaxNode>();
		pending.Push(root);

		while (pending.TryPop(out var node))
		{
			if (node is TryStatementSyntax attempt)
			{
				PrintPendingTryFacts(attempt);
			}

			foreach (var child in node.GetChildren().Reverse())
			{
				pending.Push(child);
			}
		}
	}

	/// <summary>
	/// Emits the checked-try selection facts for one already bound plan.
	/// </summary>
	private static void PrintSelectedTryFacts(BindingContext context, TryStatementSyntax attempt, HirTryPlan plan)
	{
		var start = attempt.Span.Start;
		var failedName = $"__try_failed_bound_{start}";
		Console.WriteLine($"// var bool {failedName} = false; int __try_tag_bound_{start} = 0;");

		foreach (var errorName in attempt.CatchClauses
			.Select(clause => clause.ErrorTypeName)
			.Where(name => !string.IsNullOrEmpty(name))
			.Select(name => name!.Split('.', 2)[0])
			.Distinct(StringComparer.Ordinal))
		{
			Console.WriteLine($"// Option<{errorName}> __try_err_bound_{start};");
		}

		Console.WriteLine($"// if ({failedName}) {{");

		for (var index = 0; index < plan.Steps.Length; index++)
		{
			var selected = ExtractStepCall(attempt, plan.Steps[index]);
			var call = selected is null
				? "selected_result"
				: CvoloSourcePrinter.PrintLowered(
						selected,
						context.GetEffectiveCallArguments,
						context.GetEffectiveConstructorArguments)
					.Trim();
			Console.WriteLine($"// val __try_res_bound_{start}_{index} = {call};");
		}
	}

	/// <summary>
	/// Finds the direct call expression occupying one bound selected step.
	/// </summary>
	/// <returns>
	/// The first call expression in the selected step, or <see langword="null"/> when the step has no
	/// valid statement or call expression.
	/// </returns>
	private static CallExpressionSyntax? ExtractStepCall(TryStatementSyntax attempt, HirResultStep step)
	{
		if (step.StatementOrdinal < 0 || step.StatementOrdinal >= attempt.Body.Statements.Count)
		{
			return null;
		}

		var pending = new Stack<SyntaxNode>();
		pending.Push(attempt.Body.Statements[step.StatementOrdinal]);

		while (pending.TryPop(out var node))
		{
			if (node is CallExpressionSyntax call)
			{
				return call;
			}

			foreach (var child in node.GetChildren().Reverse())
			{
				pending.Push(child);
			}
		}

		return null;
	}

	/// <summary>
	/// Builds the <c>DICompileUnit</c> producer string recorded in debug information, so a debugger
	/// can report which compiler produced a module.
	/// </summary>
	/// <returns>
	/// The compiler name with its informational version when available.
	/// </returns>
	private static string BuildProducerString()
	{
		var version = System.Reflection.Assembly.GetEntryAssembly()?
			.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
			.OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
			.FirstOrDefault()?
			.InformationalVersion;

		return string.IsNullOrWhiteSpace(version)
			? "Cvolo"
			: $"Cvolo {version.Split('+')[0]}";
	}

	/// <summary>
	/// Creates the diagnostic reporter strategy for the requested output format; this is the single
	/// point where a format string becomes a reporting strategy, so new formats only add one
	/// implementation and one case here.
	/// </summary>
	/// <returns>
	/// A reporter matching <paramref name="format"/>, falling back to the text reporter for unknown formats.
	/// </returns>
	private static IDiagnosticReporter CreateReporter(string format, bool suppressWarnings)
	{
		return format.ToLowerInvariant() switch
		{
			"machine" => new MachineDiagnosticReporter(),
			"json" => new JsonDiagnosticReporter(),
			_ => new TextDiagnosticReporter(suppressWarnings)
		};
	}

	/// <summary>
	/// Loads and validates the package manifest and lock file for package-aware project inputs.
	/// </summary>
	/// <param name="valid">
	/// Set to <see langword="false"/> when a manifest or lock validation diagnostic was reported;
	/// otherwise <see langword="true"/>.
	/// </param>
	/// <returns>
	/// The validated manifest and lock file pair, or <see langword="null"/> when the input has no
	/// package dependencies or validation failed.
	/// </returns>
	private static (ProjectManifest Manifest, LockFile LockFile)? ValidatePackageLock(
		string path,
		IDiagnosticReporter reporter,
		out bool valid)
	{
		valid = true;

		if (File.Exists(path) && string.Equals(Path.GetExtension(path), ".cvl", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		var hasPackageReferences = HasPackageReferences(path);
		ProjectManifest manifest;

		try
		{
			manifest = ProjectManifest.Load(path);
		}
		catch (FileNotFoundException)
		{
			return null;
		}
		catch (PackageException ex) when ((ex.Code is PackageDiagnosticIds.MissingPackageId or PackageDiagnosticIds.MissingVersion) && !hasPackageReferences)
		{
			return null;
		}
		catch (PackageException ex)
		{
			reporter.ReportSynthetic(PackageDiagnosticIds.LockOutOfSync, "error", ex.Message, path);
			valid = false;

			return null;
		}
		catch (Exception ex) when (ex is IOException or XmlException or InvalidDataException)
		{
			var message = $"Cannot read project manifest: {ex.Message}";
			reporter.ReportSynthetic(PackageDiagnosticIds.LockOutOfSync, "error", message, path);
			valid = false;

			return null;
		}

		if (manifest.Dependencies.Count == 0)
			return null;

		var lockPath = LockFile.GetPath(manifest);
		if (!File.Exists(lockPath))
		{
			var missingLockMessage = "cvolo.lock.json is missing; run 'cvolo restore' or build/run without '--no-restore'.";
			ReportLockOutOfSync(reporter, path, missingLockMessage);
			valid = false;

			return null;
		}

		try
		{
			var lockFile = LockFile.Read(lockPath);
			if (!PackageLockValidator.Validate(manifest, lockFile, out var message))
			{
				var lockValidationMessage = $"{message} Run 'cvolo restore' or build/run without '--no-restore'.";
				ReportLockOutOfSync(reporter, path, lockValidationMessage);
				valid = false;

				return null;
			}

			return (manifest, lockFile);
		}
		catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or PackageException)
		{
			var invalidLockMessage = $"cvolo.lock.json is invalid: {ex.Message}";
			ReportLockOutOfSync(reporter, path, invalidLockMessage);
			valid = false;

			return null;
		}
	}

	/// <summary>
	/// Checks whether a project input declares any package references.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the manifest contains at least one package reference; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool HasPackageReferences(string path)
	{
		string? projectPath = null;

		if (Directory.Exists(path))
		{
			var projectFiles = Directory.GetFiles(
				Path.GetFullPath(path),
				"*.cvlproj",
				SearchOption.TopDirectoryOnly);
			projectPath = projectFiles.FirstOrDefault();
		}
		else if (string.Equals(Path.GetExtension(path), ".cvlproj", StringComparison.OrdinalIgnoreCase))
		{
			projectPath = Path.GetFullPath(path);
		}

		if (projectPath is null || !File.Exists(projectPath))
			return false;

		try
		{
			return XDocument.Load(projectPath)
				.Descendants("PackageReference")
				.Any();
		}
		catch (Exception ex) when (ex is IOException or XmlException or InvalidDataException)
		{
			return false;
		}
	}

	/// <summary>
	/// Reports the standard lock-out-of-sync diagnostic for a project or lock file path.
	/// </summary>
	private static void ReportLockOutOfSync(IDiagnosticReporter reporter, string path, string message)
	{
		reporter.ReportSynthetic(PackageDiagnosticIds.LockOutOfSync, "error", message, path);
	}

	/// <summary>
	/// Resolves one logical native-library requirement into a lowered link input (explicit path or
	/// bare system name) plus its runtime staging entries, following the application-native-library
	/// resolution order: 1) unique matching application mapping; 2) legacy source-level OS path
	/// (application plain sources only); 3) bare system lookup.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the requirement was lowered; <see langword="false"/> when a
	/// defensive ambiguity aborts the build.
	/// </returns>
	private bool ResolveNativeRequirement(
		NativeRequirement requirement,
		IReadOnlyList<NativeLibrariesGroup> groups,
		string effectiveTargetOs,
		string? requestedArch,
		string requestedConfiguration,
		string nativeTargetLabel,
		CompilationProject project,
		List<NativeLinkInput> inputs,
		List<string> legacyCopyPaths,
		List<RuntimeStageEntry> runtimePlan,
		IDiagnosticReporter reporter,
		string inputPath)
	{
		var library = requirement.Library;
		var forName = library.LibraryName;
		var target = effectiveTargetOs switch
		{
			"windows" => NativeLibraryTarget.Windows,
			"linux" => NativeLibraryTarget.Linux,
			_ => NativeLibraryTarget.MacOS
		};

		// 1. Application mapping — selected mapping is authoritative and never silently falls back.
		var selection = NativeLibrarySelector.Select(groups, forName, target, requestedArch, requestedConfiguration);
		if (selection.Kind == NativeLibraryMatchKind.Selected && selection.Declaration is not null)
		{
			var linkPath = Path.GetFullPath(selection.Declaration.Path, project.ProjectDirectory);
			inputs.Add(new NativeLinkInput(forName, linkPath, null, requirement.Origin));

			foreach (var runtimeFile in selection.Declaration.RuntimeFiles)
			{
				// CVL1707 must identify the failing runtime payload, not its link library.
				runtimePlan.Add(new RuntimeStageEntry(
					Path.GetFullPath(runtimeFile, project.ProjectDirectory),
					Path.GetFileName(runtimeFile),
					forName,
					runtimeFile));
			}

			return true;
		}

		if (selection.Kind == NativeLibraryMatchKind.Ambiguous)
		{
			// Load-time validation rejects ambiguity over declared selector combos; this defensive
			// branch covers a request outside the declared selector space and still fails loudly.
			var message = $"Native-library mappings for '{forName}' are ambiguous for {nativeTargetLabel}/{requestedConfiguration}: add an explicit mapping that dominates the conflicting alternatives.";
			reporter.ReportSynthetic(
				PackageDiagnosticIds.NativeLibrariesAmbiguous,
				"error",
				message,
				inputPath);

			return false;
		}

		// 2. Legacy source-level OS path (application plain sources only). Package-published paths
		// are never forced on consumers; packages carry logical requirements only.
		string? legacyPath = null;
		string? legacySystemName = null;

		if (requirement.Origin == NativeLinkInput.ApplicationOrigin)
		{
			var targetPath = effectiveTargetOs switch
			{
				"windows" => library.WinPath,
				"linux" => library.LinuxPath,
				"macos" => library.MacPath,
				_ => null
			};
			if (!string.IsNullOrEmpty(targetPath))
			{
				if (targetPath.Contains('/') || targetPath.Contains('\\'))
				{
					legacyPath = Path.GetFullPath(targetPath, project.ProjectDirectory);
				}
				else
				{
					// System marker: a separator-less legacy value like "opengl32.lib" is a bare
					// system-library name; strip the extension for the -l flag.
					legacySystemName = Path.GetFileNameWithoutExtension(targetPath);
				}
			}
		}

		if (legacyPath is not null)
		{
			inputs.Add(new NativeLinkInput(forName, legacyPath, null, requirement.Origin));
			legacyCopyPaths.Add(legacyPath);

			return true;
		}

		// 3. Bare logical name via the system linker search path.
		var systemName = legacySystemName ?? forName;
		inputs.Add(new NativeLinkInput(forName, null, systemName, requirement.Origin));

		// <summary>
		// Checks whether any application mapping declares this library for another selector.
		// </summary>
		bool IsMappedForOtherTarget(NativeLibrariesGroup group)
		{
			return group.Libraries.Any(mapping => mapping.For == forName);
		}

		if (groups.Any(IsMappedForOtherTarget))
		{
			var message = $"Native library '{forName}' is mapped in the application .cvlproj for some targets but not for '{nativeTargetLabel}'; falling back to system lookup ('-l{systemName}').";
			reporter.ReportSynthetic(
				DiagnosticIds.NativeLibraryFallbackWarning,
				"warning",
				message,
				inputPath);
		}

		return true;
	}

	/// <summary>
	/// Derives the requested target label ("windows/x64"), the requested architecture selector, and the
	/// canonical target OS from the compilation target. Cross compilation honors the requested
	/// triple's architecture; the host architecture is never substituted for a requested arch.
	/// </summary>
	/// <returns>
	/// The target label, requested architecture (or <see langword="null"/> when unknown), and
	/// canonical effective target OS.
	/// </returns>
	private static (string Label, string? Arch, string EffectiveOs) ResolveRequestedTarget(
		string? targetOs,
		string targetTriple)
	{
		var effectiveOs = ResolveTargetOs(targetOs);
		var arch = RequestedArchitecture(string.IsNullOrEmpty(targetOs) ? targetTriple : targetOs)
			?? RuntimeInformation.ProcessArchitecture switch
			{
				Architecture.X64 => "x64",
				Architecture.Arm64 => "arm64",
				Architecture.X86 => "x86",
				_ => null
			};

		return ($"{effectiveOs}/{arch ?? "any"}", arch, effectiveOs);
	}

	/// <summary>
	/// Prints the selected native link inputs and their source usage under verbose logging.
	/// </summary>
	private static void PrintNativeLibrariesSelectedForBuild(
		IReadOnlyList<NativeLinkInput> linkInputs,
		IReadOnlyDictionary<string, HashSet<string>> usages,
		string targetLabel)
	{
		Console.WriteLine(AnsiConsoleStyle.Header($"Native libraries selected for build ({targetLabel}):"));

		foreach (var input in linkInputs.OrderBy(nativeInput => nativeInput.LibraryName, StringComparer.Ordinal))
		{
			var selectedInput = input.FullPath is not null
				? input.FullPath
				: $"system lookup (-l{input.SystemName ?? input.LibraryName})";
			Console.WriteLine($"  -> {input.LibraryName}: {AnsiConsoleStyle.Path(selectedInput)}");

			if (input.Origin != NativeLinkInput.ApplicationOrigin)
			{
				Console.WriteLine($"     origin: {AnsiConsoleStyle.Value(input.Origin)}");
			}

			Console.WriteLine($"     {AnsiConsoleStyle.Header("used by:")}");

			if (usages.TryGetValue(input.LibraryName, out var files) && files.Count > 0)
			{
				foreach (var file in files.OrderBy(fileName => fileName, StringComparer.Ordinal))
				{
					Console.WriteLine($"       - {AnsiConsoleStyle.Path(file)}");
				}
			}
			else if (input.Origin != NativeLinkInput.ApplicationOrigin)
			{
				Console.WriteLine($"       - {AnsiConsoleStyle.Muted($"package metadata ({input.Origin})")}");
			}
			else
			{
				Console.WriteLine($"       - {AnsiConsoleStyle.Muted("<source file unavailable>")}");
			}
		}

		Console.WriteLine();
	}

	/// <summary>
	/// Merges binder-observed and source-scanned native library usages into one map keyed by library name.
	/// </summary>
	/// <returns>
	/// A mutable map from logical library names to the set of source files that use them.
	/// </returns>
	private static Dictionary<string, HashSet<string>> MergeNativeLibraryUsages(
		IReadOnlyDictionary<string, HashSet<string>> binderUsages,
		IReadOnlyDictionary<string, HashSet<string>> sourceUsages)
	{
		var merged = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

		foreach (var (libraryName, files) in binderUsages)
		{
			if (!merged.TryGetValue(libraryName, out var targetFiles))
			{
				targetFiles = new HashSet<string>(StringComparer.Ordinal);
				merged[libraryName] = targetFiles;
			}

			foreach (var file in files)
			{
				targetFiles.Add(file);
			}
		}

		foreach (var (libraryName, files) in sourceUsages)
		{
			if (!merged.TryGetValue(libraryName, out var targetFiles))
			{
				targetFiles = new HashSet<string>(StringComparer.Ordinal);
				merged[libraryName] = targetFiles;
			}

			foreach (var file in files)
			{
				targetFiles.Add(file);
			}
		}

		return merged;
	}

	/// <summary>
	/// Scans top-level foreign declarations in one compilation unit and records referenced native libraries.
	/// </summary>
	private static void CollectNativeLibraryUsages(
		CompilationUnitSyntax unit,
		string filePath,
		Dictionary<string, HashSet<string>> usages)
	{
		var members = unit.NamespaceDeclaration is { } namespaceDeclaration
			? namespaceDeclaration.Members
			: unit.Members;

		foreach (var member in members)
		{
			switch (member)
			{
				case ExternBlockSyntax block:
					RecordLibraryImportUsage(block.Attributes, filePath, usages);

					break;
				case GlobalVariableDeclarationSyntax global when global.IsForeign:
					RecordLibraryImportUsage(global.Attributes, filePath, usages);

					break;
			}
		}
	}

	/// <summary>
	/// Records the source file against a native library referenced by a LibraryImport attribute.
	/// </summary>
	private static void RecordLibraryImportUsage(
		IReadOnlyList<AttributeSyntax> attributes,
		string filePath,
		Dictionary<string, HashSet<string>> usages)
	{
		foreach (var attribute in attributes)
		{
			var name = attribute.Name.EndsWith("Attribute", StringComparison.Ordinal)
				? attribute.Name[..^"Attribute".Length]
				: attribute.Name;
			if (!string.Equals(name, "LibraryImport", StringComparison.Ordinal))
				continue;

			if (attribute.Arguments.Count == 0 || attribute.ArgumentNames[0] is not null)
				continue;

			if (attribute.Arguments[0] is not StringLiteralExpressionSyntax literal)
				continue;

			if (!usages.TryGetValue(literal.Value, out var files))
			{
				files = new HashSet<string>(StringComparer.Ordinal);
				usages[literal.Value] = files;
			}

			files.Add(filePath);
		}
	}

	/// <summary>
	/// Resolves the requested architecture selector from a target triple.
	/// </summary>
	/// <returns>
	/// The normalized architecture name, or <see langword="null"/> when the triple does not identify a
	/// supported architecture.
	/// </returns>
	private static string? RequestedArchitecture(string triple)
	{
		var normalized = triple.ToLowerInvariant();
		if (normalized.StartsWith("x86_64", StringComparison.Ordinal) || normalized.StartsWith("amd64", StringComparison.Ordinal))
			return "x64";

		if (normalized.StartsWith("aarch64", StringComparison.Ordinal) || normalized.StartsWith("arm64", StringComparison.Ordinal))
			return "arm64";

		if (normalized.StartsWith("i386", StringComparison.Ordinal))
			return "x86";

		if (normalized.StartsWith("i486", StringComparison.Ordinal))
			return "x86";

		if (normalized.StartsWith("i586", StringComparison.Ordinal))
			return "x86";

		if (normalized.StartsWith("i686", StringComparison.Ordinal))
			return "x86";

		if (normalized.StartsWith("x86-", StringComparison.Ordinal))
			return "x86";

		return null;
	}

	/// <summary>
	/// Legacy runtime copy: preserves the historical behavior for source-level OS paths, including
	/// the Windows import-library (.lib) → sibling *.dll directory scan. Project-level mappings
	/// never use this scan; they stage only explicit RuntimeFiles.
	/// </summary>
	private static void CopyLegacyNativeLibrariesToOutput(
		IReadOnlyList<string> legacyCopyPaths,
		string binDirectory,
		string effectiveTargetOs,
		bool verbose)
	{
		foreach (var fullPath in legacyCopyPaths)
		{
			if (!File.Exists(fullPath))
				continue;

			var destPath = Path.Combine(binDirectory, Path.GetFileName(fullPath));

			try
			{
				File.Copy(fullPath, destPath, overwrite: true);

				if (verbose)
				{
					var copyMessage = $"{AnsiConsoleStyle.Success("Copied native library:")} {AnsiConsoleStyle.Value(Path.GetFileName(fullPath))} -> {AnsiConsoleStyle.Path(binDirectory)}";
					Console.WriteLine(copyMessage);
				}
			}
			catch (Exception ex)
			{
				if (verbose)
				{
					var copyWarning = $"{AnsiConsoleStyle.Yellow}Warning:{AnsiConsoleStyle.Reset} Failed to copy {AnsiConsoleStyle.Path(fullPath)}: {ex.Message}";
					Console.Error.WriteLine(copyWarning);
				}
			}

			// On Windows, import libraries (.lib) need their matching DLL at runtime. The DLL may
			// have a different base name (e.g. glfw3dll.lib -> glfw3.dll), so scan the same
			// directory for DLL files to copy alongside the import library.
			if (effectiveTargetOs == "windows" && fullPath.EndsWith(".lib", StringComparison.OrdinalIgnoreCase))
			{
				var directoryPath = Path.GetDirectoryName(fullPath)!;

				try
				{
					foreach (var dllFile in Directory.GetFiles(directoryPath, "*.dll"))
					{
						var dllDest = Path.Combine(binDirectory, Path.GetFileName(dllFile));

						try
						{
							File.Copy(dllFile, dllDest, overwrite: true);

							if (verbose)
							{
								var dllCopyMessage = $"{AnsiConsoleStyle.Success("Copied native DLL:")} {AnsiConsoleStyle.Value(Path.GetFileName(dllFile))} -> {AnsiConsoleStyle.Path(binDirectory)}";
								Console.WriteLine(dllCopyMessage);
							}
						}
						catch (Exception ex)
						{
							if (verbose)
							{
								var dllCopyWarning = $"{AnsiConsoleStyle.Yellow}Warning:{AnsiConsoleStyle.Reset} Failed to copy {AnsiConsoleStyle.Path(dllFile)}: {ex.Message}";
								Console.Error.WriteLine(dllCopyWarning);
							}
						}
					}
				}
				catch (Exception ex)
				{
					if (verbose)
					{
						var scanWarning = $"{AnsiConsoleStyle.Yellow}Warning:{AnsiConsoleStyle.Reset} Failed to scan for DLLs in {AnsiConsoleStyle.Path(directoryPath)}: {ex.Message}";
						Console.Error.WriteLine(scanWarning);
					}
				}
			}
		}
	}

	/// <summary>
	/// Stages the explicit RuntimeFiles of selected project-level mappings next to the output.
	/// The entire plan is computed and validated BEFORE any copy: destination collisions (CVL1706)
	/// and missing/broken/unreadable sources (CVL1707) fail the build even when the link succeeded.
	/// </summary>
	/// <returns>
	/// Zero when every runtime file is staged; otherwise a non-zero exit code after reporting a diagnostic.
	/// </returns>
	private static int StageProjectRuntimeFiles(
		IReadOnlyList<RuntimeStageEntry> plan,
		CompilationProject project,
		string binDirectory,
		IDiagnosticReporter reporter,
		string inputPath)
	{
		if (plan.Count == 0)
			return 0;

		// Lexically normalize every source (collapse ./.., keep case, no symlink resolution).
		var entries = new List<(RuntimeStageEntry Entry, string NormalizedSource)>(plan.Count);

		foreach (var entry in plan)
		{
			try
			{
				entries.Add((entry, Path.GetFullPath(entry.SourcePath)));
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
			{
				var message = $"Native library '{entry.LogicalName}': runtime file '{entry.DeclaredPath}' is not a valid path ({ex.Message}).";
				reporter.ReportSynthetic(DiagnosticIds.NativeRuntimeUnstageable, "error", message, inputPath);

				return 1;
			}
		}

		// Destination owners: dedup identical (destination, normalized source) pairs; different
		// sources claiming the same destination filename is an error regardless of byte identity.
		var owners = new Dictionary<string, string>(StringComparer.Ordinal);
		var collided = new HashSet<string>(StringComparer.Ordinal);
		var copyDestinations = new List<string>();

		foreach (var (entry, normalizedSource) in entries)
		{
			var destination = Path.Combine(binDirectory, entry.DestinationName);
			if (owners.TryGetValue(destination, out var owner))
			{
				if (!string.Equals(owner, normalizedSource, StringComparison.Ordinal))
				{
					collided.Add(destination);
				}

				continue;
			}

			owners.Add(destination, normalizedSource);
			copyDestinations.Add(destination);
		}

		var errors = 0;

		foreach (var destination in collided)
		{
			var sources = entries
				.Where(stagedEntry => string.Equals(
					Path.Combine(binDirectory, stagedEntry.Entry.DestinationName),
					destination,
					StringComparison.Ordinal))
				.Select(stagedEntry => stagedEntry.NormalizedSource)
				.ToList();
			var message = $"Runtime file collision: '{sources[0]}' and '{sources[^1]}' both stage to destination '{Path.GetFileName(destination)}'. Update the RuntimeFile paths so every destination filename is unique.";
			reporter.ReportSynthetic(DiagnosticIds.NativeRuntimeDestinationCollision, "error", message, inputPath);
			errors++;
		}

		// Collisions with compiler-generated output artifacts are rejected before staging.
		var outputExt = project.IsShared
			? (OperatingSystem.IsWindows() ? ".dll" : ".so")
			: (OperatingSystem.IsWindows() ? ".exe" : "");
		var outputPath = Path.GetFullPath(Path.Combine(binDirectory, project.OutputName + outputExt));
		var pdbPath = Path.GetFullPath(Path.Combine(binDirectory, project.OutputName + ".pdb"));

		foreach (var destination in copyDestinations)
		{
			var full = Path.GetFullPath(destination);
			if (full.Equals(outputPath, StringComparison.Ordinal) || full.Equals(pdbPath, StringComparison.Ordinal))
			{
				var message = $"Runtime file '{Path.GetFileName(destination)}' collides with a compiler-generated output artifact; choose a different RuntimeFile name.";
				reporter.ReportSynthetic(DiagnosticIds.NativeRuntimeDestinationCollision, "error", message, inputPath);
				errors++;
			}
		}

		if (errors > 0)
			return 1;

		// Validate sources (existence + symlink resolution) before copying anything.
		foreach (var (entry, normalizedSource) in entries)
		{
			var destination = Path.Combine(binDirectory, entry.DestinationName);
			if (collided.Contains(destination))
				continue;

			try
			{
				var info = new FileInfo(normalizedSource);
				var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
				if (resolved is not null && !resolved.Exists)
				{
					var message = $"Native library '{entry.LogicalName}': runtime file '{entry.DeclaredPath}' resolves to missing target '{resolved.FullName}'.";
					reporter.ReportSynthetic(DiagnosticIds.NativeRuntimeUnstageable, "error", message, inputPath);

					return 1;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
			{
				var message = $"Native library '{entry.LogicalName}': runtime file '{entry.DeclaredPath}' cannot be stage-validated: {ex.Message}.";
				reporter.ReportSynthetic(DiagnosticIds.NativeRuntimeUnstageable, "error", message, inputPath);

				return 1;
			}
		}

		// Copy phase: follow symlinks to the final regular-file payload and copy its bytes; the
		// destination keeps the DECLARED basename, never the resolved target's name.
		foreach (var (entry, normalizedSource) in entries)
		{
			var destination = Path.Combine(binDirectory, entry.DestinationName);
			if (collided.Contains(destination))
				continue;

			try
			{
				var payload = new FileInfo(normalizedSource).ResolveLinkTarget(returnFinalTarget: true)?.FullName
					?? normalizedSource;

				using (var source = File.OpenRead(payload))
				using (var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
				{
					source.CopyTo(target);
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
			{
				var message = $"Native library '{entry.LogicalName}': failed to stage runtime file '{normalizedSource}' to '{destination}': {ex.Message}.";
				reporter.ReportSynthetic(DiagnosticIds.NativeRuntimeUnstageable, "error", message, inputPath);

				return 1;
			}
		}

		return 0;
	}

	/// <summary>
	/// Describes one runtime file staged next to the compiled output.
	/// </summary>
	private sealed record RuntimeStageEntry(string SourcePath, string DestinationName, string LogicalName, string DeclaredPath);

	/// <summary>
	/// Resolves the canonical target OS name from an explicit target or the host platform.
	/// </summary>
	/// <returns>
	/// One of "windows", "linux", or "macos".
	/// </returns>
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

	/// <summary>
	/// Locates a linker executable on PATH, falling back to standard installation locations.
	/// </summary>
	/// <returns>
	/// The resolved executable path, or <see langword="null"/> when no matching tool is found.
	/// </returns>
	private static string? FindTool(string name)
	{
		var which = OperatingSystem.IsWindows() ? "where" : "which";

		try
		{
			var proc = Process.Start(new ProcessStartInfo
			{
				FileName = which,
				Arguments = name,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true
			});
			if (proc is null)
				return ClangTool.FindInStandardLocations(name);

			var output = proc.StandardOutput.ReadToEnd().Trim();
			_ = proc.StandardError.ReadToEnd();
			proc.WaitForExit();

			if (proc.ExitCode == 0 && output.Length > 0)
			{
				return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
			}

			return ClangTool.FindInStandardLocations(name);
		}
		catch
		{
			return ClangTool.FindInStandardLocations(name);
		}
	}
}
