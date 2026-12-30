using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Link;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Packaging;

/// <summary>
/// The result of an in-process pack compile: the LLVM IR text, the project-only source
/// list (for the Sector 5 source buffer), and a scratch workspace for clang output.
/// </summary>
public sealed class PackCompileResult : IDisposable
{
	private readonly Dictionary<string, byte[]> _bitcodeByTarget = new(StringComparer.Ordinal);

	/// <summary>
	/// Initializes a pack compile result from the emitted IR, project units, publication facts,
	/// and the scratch workspace used for native artifact production.
	/// </summary>
	internal PackCompileResult(
		string llIr,
		string llFilePath,
		IReadOnlyList<string> sourceFiles,
		IReadOnlyList<CompilationUnitSyntax> projectUnits,
		string workingDirectory,
		IReadOnlyDictionary<string, PackageApiDefaultability>? defaultabilityCertificates = null,
		IReadOnlyDictionary<string, StructLayoutPlan>? structLayouts = null,
		IReadOnlyDictionary<string, BoundDefaultArgument>? callableDefaults = null,
		string? layoutTarget = null,
		int? layoutPointerBytes = null,
		IReadOnlyDictionary<string, string>? abiContracts = null,
		IReadOnlyDictionary<string, string>? deferredSdkContracts = null,
		IReadOnlyList<PackageImplementationInput>? verifiedDependencies = null,
		bool? requiresHostedRuntime = null,
		IReadOnlyDictionary<string, UnionLayoutPlan>? unionLayouts = null,
		IReadOnlyList<PackageSpecializationEvidence>? specializationEvidence = null,
		IReadOnlyList<PackageApiTargetLayout.PackageEffectSummaryPublication>? verifiedEffectSummaries = null,
		IReadOnlyList<PackageRuntimeRequirement>? runtimeRequirements = null,
		string? targetAbiMode = null,
		string? ncharSignedness = null,
		int charStorageBytes = PackageApiTargetLayout.CurrentCharStorageBytes,
		int ncharStorageBytes = PackageApiTargetLayout.CurrentNCharStorageBytes,
		string? stringAbi = null)
	{
		LlIr = llIr;
		LlFilePath = llFilePath;
		SourceFiles = sourceFiles;
		ProjectUnits = projectUnits;
		WorkingDirectory = workingDirectory;
		DefaultabilityCertificates = defaultabilityCertificates ?? new Dictionary<string, PackageApiDefaultability>(StringComparer.Ordinal);
		StructLayouts = structLayouts ?? new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal);
		UnionLayouts = unionLayouts ?? new Dictionary<string, UnionLayoutPlan>(StringComparer.Ordinal);
		CallableDefaults = callableDefaults ?? new Dictionary<string, BoundDefaultArgument>(StringComparer.Ordinal);
		SpecializationEvidence = specializationEvidence ?? [];
		VerifiedEffectSummaries = verifiedEffectSummaries;
		LayoutTarget = layoutTarget ?? "host";
		LayoutPointerBytes = layoutPointerBytes ?? IntPtr.Size;
		AbiContracts = abiContracts ?? new Dictionary<string, string>(StringComparer.Ordinal);
		DeferredSdkContracts = deferredSdkContracts;
		VerifiedDependencies = verifiedDependencies;
		RequiresHostedRuntime = requiresHostedRuntime;
		RuntimeRequirements = runtimeRequirements ?? [];
		TargetAbiMode = string.IsNullOrWhiteSpace(targetAbiMode)
			? Cvolo.Analysis.Layout.TargetAbiMode.StandardName
			: targetAbiMode;
		NCharSignedness = string.IsNullOrWhiteSpace(ncharSignedness)
			? TargetCharSignedness.Unspecified.ToString()
			: ncharSignedness;
		CharStorageBytes = charStorageBytes;
		NCharStorageBytes = ncharStorageBytes;
		StringAbi = string.IsNullOrWhiteSpace(stringAbi)
			? PackageApiTargetLayout.CurrentStringAbi
			: stringAbi;
	}

	/// <summary>
	/// The emitted LLVM IR as text.
	/// </summary>
	public string LlIr { get; }

	/// <summary>
	/// Absolute path of the .ll file in the scratch workspace.
	/// </summary>
	public string LlFilePath { get; }

	/// <summary>
	/// Project .cvl files (sorted by relative path) shipped in Sector 5 unless stripped.
	/// </summary>
	public IReadOnlyList<string> SourceFiles { get; }

	/// <summary>
	/// Lowered project compilation units used to derive language-level package API metadata.
	/// </summary>
	public IReadOnlyList<CompilationUnitSyntax> ProjectUnits { get; }

	/// <summary>
	/// Producer-side type-level defaultability proofs for the package's public
	/// non-generic structs/unions, keyed by namespace-qualified name.
	/// </summary>
	public IReadOnlyDictionary<string, PackageApiDefaultability> DefaultabilityCertificates { get; }

	/// <summary>
	/// Producer-side authoritative physical layouts, keyed by namespace-qualified type name.
	/// These are serialized into Sector 1 so consumers preserve the producer's ABI instead of
	/// deriving a second layout from rehydrated declarations.
	/// </summary>
	public IReadOnlyDictionary<string, StructLayoutPlan> StructLayouts { get; }

	/// <summary>
	/// Producer-side authoritative union layouts, keyed by namespace-qualified type name.
	/// </summary>
	public IReadOnlyDictionary<string, UnionLayoutPlan> UnionLayouts { get; }

	/// <summary>
	/// Canonical bound default arguments for public callables, keyed by declaration identity so
	/// package metadata never has to re-evaluate a producer expression or expose private symbols.
	/// </summary>
	public IReadOnlyDictionary<string, BoundDefaultArgument> CallableDefaults { get; }

	/// <summary>
	/// Stable external identities of evidence-specialized instances produced by this pack.
	/// </summary>
	public IReadOnlyList<PackageSpecializationEvidence> SpecializationEvidence { get; }

	/// <summary>
	/// Target triple and pointer width used for <see cref="StructLayouts"/>.
	/// </summary>
	public string LayoutTarget { get; }

	/// <summary>
	/// Pointer width in bytes used for <see cref="StructLayouts"/>.
	/// </summary>
	public int LayoutPointerBytes { get; }

	/// <summary>
	/// Durable ABI descriptors for concrete public callables produced by this target compilation.
	/// </summary>
	public IReadOnlyDictionary<string, string> AbiContracts { get; }

	/// <summary>
	/// Exact deferred SDK interfaces of a verified producer. Null denotes
	/// a transitional producer without this strict requirement inventory.
	/// </summary>
	internal IReadOnlyDictionary<string, string>? DeferredSdkContracts { get; }

	/// <summary>
	/// Slice-specific compiled dependency and runtime inventory from
	/// the verified producer, absent on the transitional route.
	/// </summary>
	internal IReadOnlyList<PackageImplementationInput>? VerifiedDependencies { get; }

	/// <summary>
	/// Whether the verified producer requires a hosted runtime.
	/// </summary>
	internal bool? RequiresHostedRuntime { get; }

	/// <summary>
	/// Retained producer runtime requirements, containing demand only and no
	/// selected final application provider.
	/// </summary>
	internal IReadOnlyList<PackageRuntimeRequirement> RuntimeRequirements { get; }

	/// <summary>
	/// Target ABI mode selected for the emitted artifacts.
	/// </summary>
	internal string TargetAbiMode { get; }

	/// <summary>
	/// Signedness of wide characters for the target.
	/// </summary>
	internal string NCharSignedness { get; }

	/// <summary>
	/// Storage size of char in bytes on the target.
	/// </summary>
	internal int CharStorageBytes { get; }

	/// <summary>
	/// Storage size of nchar in bytes on the target.
	/// </summary>
	internal int NCharStorageBytes { get; }

	/// <summary>
	/// String ABI name used by the emitted artifacts.
	/// </summary>
	internal string StringAbi { get; }

	/// <summary>
	/// Persisted effect summary subject/trust records produced only by the
	/// verified module publication path. Null on the legacy source route.
	/// </summary>
	internal IReadOnlyList<PackageApiTargetLayout.PackageEffectSummaryPublication>? VerifiedEffectSummaries { get; }

	/// <summary>
	/// Whether this compilation produced its publication facts from an
	/// admitted verified module rather than the gated legacy source route.
	/// </summary>
	internal bool IsVerifiedPublication => VerifiedDependencies is not null;

	/// <summary>
	/// The scratch workspace directory (cleaned up on Dispose).
	/// </summary>
	public string WorkingDirectory { get; }

	/// <summary>
	/// Compiles the emitted IR to a native object file for the given LLVM triple.
	/// </summary>
	/// <returns>
	/// The emitted native object file bytes.
	/// </returns>
	public byte[] ProduceObjectFile(string targetTriple)
	{
		RequireTarget(targetTriple);
		var clang = RequireClang();
		var output = Path.Combine(WorkingDirectory, $"module.{Sanitize(targetTriple)}.o");
		ProcessRunner.Run(clang, "clang", "-target", targetTriple, "-c", LlFilePath, "-o", output);

		return File.ReadAllBytes(output);
	}

	/// <summary>
	/// Compiles the emitted IR to target-specific bitcode and caches it per target triple.
	/// Requires clang (gcc cannot emit LLVM bitcode).
	/// </summary>
	/// <returns>
	/// The emitted LLVM bitcode bytes for <paramref name="targetTriple"/>.
	/// </returns>
	public byte[] ProduceBitcode(string targetTriple)
	{
		RequireTarget(targetTriple);
		if (_bitcodeByTarget.TryGetValue(targetTriple, out var cached))
			return cached;

		var clang = RequireClang();
		var output = Path.Combine(WorkingDirectory, $"module.{Sanitize(targetTriple)}.bc");
		ProcessRunner.Run(clang, "clang", "-target", targetTriple, "-emit-llvm", "-c", LlFilePath, "-o", output);
		var bitcode = File.ReadAllBytes(output);
		_bitcodeByTarget[targetTriple] = bitcode;

		return bitcode;
	}

	/// <summary>
	/// Ensures the requested target triple matches the triple the IR was emitted for.
	/// </summary>
	private void RequireTarget(string targetTriple)
	{
		if (!string.Equals(targetTriple, LayoutTarget, StringComparison.Ordinal))
		{
			var message = $"Compilation was emitted for '{LayoutTarget}' and cannot produce artifacts for '{targetTriple}'.";

			throw new InvalidOperationException(message);
		}
	}

	/// <summary>
	/// Deletes the scratch workspace directory when it exists, ignoring cleanup failures.
	/// </summary>
	public void Dispose()
	{
		try
		{
			if (!string.IsNullOrEmpty(WorkingDirectory) && Directory.Exists(WorkingDirectory))
			{
				Directory.Delete(WorkingDirectory, recursive: true);
			}
		}
		catch
		{
			// Best-effort cleanup of the scratch workspace.
		}
	}

	/// <summary>
	/// Resolves the clang executable path or throws when no compiler is available.
	/// </summary>
	/// <returns>
	/// The path to the clang executable.
	/// </returns>
	private static string RequireClang()
	{
		var clangPath = ClangTool.ResolvePath();
		if (clangPath is null)
		{
			var message = $"No clang compiler found. Install LLVM/Clang {ClangTool.RequiredLlvmMajorVersion}.x on PATH or place a bundled clang in the compiler directory or tooling directory.";

			throw new InvalidOperationException(message);
		}

		var versionFailureMessage = ClangTool.ValidateVersion(clangPath);
		if (versionFailureMessage is not null)
			throw new InvalidOperationException(versionFailureMessage);

		return clangPath;
	}

	/// <summary>
	/// Replaces characters that are not safe in file names within the target triple.
	/// </summary>
	/// <returns>
	/// A file-name-safe representation of the target triple.
	/// </returns>
	private static string Sanitize(string targetTriple)
	{
		return targetTriple.Replace(':', '_').Replace('/', '_');
	}
}

/// <summary>
/// Runs the Cvolo front-end pipeline in-process (parse, rewrite, bind, emit IR) by mirroring
/// the CompilerDriver, then hands the IR to <see cref="PackCompileResult"/> for clang-backed
/// object/bitcode production.
/// </summary>
internal static class PackCompilation
{
	/// <summary>
	/// Runs the in-process pack compilation pipeline for the given manifest and returns the
	/// emitted IR together with the publication facts and scratch workspace.
	/// </summary>
	/// <returns>
	/// The completed pack compile result with emitted IR and publication metadata.
	/// </returns>
	public static PackCompileResult Compile(
		ProjectManifest manifest,
		bool verbose = false,
		string configuration = BuildOutputLayout.DefaultConfiguration,
		string? targetTriple = null)
	{
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);

		// Layouts, IR data layout and emitted objects must all describe the same ABI.
		// Resolve the requested target once through the shared managed profile and
		// thread that same target into binding and code generation.
		var target = targetTriple ?? TargetTriple.HostTriple();
		var targetContext = CompilationTargetProfile.Resolve(target, CompilationTargetProfile.ResolvePointerBytes(target));
		var pointerBytes = targetContext.PointerBytes;

		if (string.IsNullOrEmpty(targetContext.DataLayout))
		{
			// Some supported profiles (for example 32-bit x86) have no managed
			// data-layout constant; native emission still needs the exact LLVM layout
			// for the same target so verification and code generation agree.
			CodeGenerator.EnsureTargetsInitialized();
			targetContext = TargetContext.Create(target, pointerBytes, new TargetLayout().ResolveDataLayout(target));
		}

		// 1. Disambiguate sources: everything still compiles with the standard library,
		//    but only project files (non-stdlib) are shipped in the package source buffer.
		var projectFiles = Directory.GetFiles(manifest.ProjectDirectory, "*.cvl", SearchOption.AllDirectories)
			.OrderBy(f => Path.GetRelativePath(manifest.ProjectDirectory, f), StringComparer.Ordinal)
			.ToList();
		if (projectFiles.Count == 0)
			throw new InvalidOperationException($"No .cvl source files found in '{manifest.ProjectDirectory}'.");

		var stdlibRoot = FindStdlibRoot(manifest.ProjectDirectory);
		var sdkResolution = stdlibRoot is null
			? null
			: SdkLibraryResolver.Resolve(stdlibRoot, projectFiles, includeSystem: true);
		var stdlibFiles = sdkResolution is null ? [] : sdkResolution.Sources;
		var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		// A workspace that carries its own stdlib tree also has those files matched by the
		// recursive project glob above. Deduplicate on the full path so every physical source
		// enters the compilation exactly once, stdlib entries winning by position.
		var sourceFiles = new List<string>(stdlibFiles.Count + projectFiles.Count);
		var seenSourcePaths = new HashSet<string>(pathComparer);

		foreach (var file in stdlibFiles.Concat(projectFiles))
		{
			var fullPath = Path.GetFullPath(file);
			var isNewSourcePath = seenSourcePaths.Add(fullPath);
			if (isNewSourcePath)
			{
				sourceFiles.Add(file);
			}
		}

		var baseSourceSet = sdkResolution is null
			? new HashSet<string>(pathComparer)
			: new HashSet<string>(sdkResolution.BaseSources.Select(Path.GetFullPath), pathComparer);
		var systemSourceSet = sdkResolution is null
			? new HashSet<string>(pathComparer)
			: new HashSet<string>(sdkResolution.SystemSources.Select(Path.GetFullPath), pathComparer);

		if (verbose)
		{
			Console.WriteLine(AnsiConsoleStyle.Header("Files selected for compilation:"));

			foreach (var file in sourceFiles)
			{
				Console.WriteLine($"  -> {AnsiConsoleStyle.Path(file)}");
			}

			Console.WriteLine();
		}

		// 2. Parse.
		var asts = new List<CompilationUnitSyntax>();
		var projectUnits = new HashSet<CompilationUnitSyntax>();
		var projectFileSet = projectFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
		ISyntaxParser parser = new AntlrSyntaxParser();
		CompilationContext? firstContext = null;
		var sourceInputs = sourceFiles
			.Select(CreateSourceInput)
			.ToList();
		var projectReferenceArtifacts = new List<ResolvedPackageArtifacts>();
		var projectReferencePackages = new List<(ResolvedPackageArtifacts Artifact, List<CompilationUnitSyntax> ApiUnits)>();
		var hasProjectGraph = ProjectGraph.TryLoad(manifest.ProjectPath, out var projectGraph);
		if (hasProjectGraph && projectGraph is not null && projectGraph.Nodes.Count > 1)
		{
			// Developer ProjectReference builds currently produce host-only artifacts. Never
			// import their precompiled layouts or bitcode into a different target slice.
			if (!string.Equals(target, TargetTriple.HostTriple(), StringComparison.Ordinal))
			{
				var message = $"Cross-target packaging with ProjectReference artifacts is not supported for '{target}'. Build for the host or use target-specific package dependencies.";

				throw new InvalidOperationException(message);
			}

			projectReferenceArtifacts.AddRange(ResolvedPackageSelection.Select(ProjectReferenceArtifactLoader.Load(manifest.ProjectPath, configuration)));

			foreach (var artifact in projectReferenceArtifacts)
			{
				var apiUnits = artifact.ApiMetadata
					.CreateCompilationUnits(artifact.PackageId, artifact.Version, skipGenericTemplates: artifact.TemplateUnits.Count > 0)
					.ToList();
				projectReferencePackages.Add((artifact, apiUnits));
			}
		}

		var projectReferenceInputs = new List<CompilationPackageInput>();

		foreach (var (artifact, apiUnits) in projectReferencePackages)
		{
			var sortedDefaultabilityCertificates = artifact.ApiMetadata
				.GetDefaultabilityCertificates()
				.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.ToArray();
			var sortedStructLayouts = artifact.StructLayouts
				?.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.ToArray();
			var sortedUnionLayouts = artifact.UnionLayouts
				?.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.ToArray();
			var sortedCallableDefaults = artifact.ApiMetadata
				.GetCallableDefaults()
				.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.ToArray();
			var sortedAbiContracts = artifact.ApiMetadata
				.GetAbiContracts(target, pointerBytes)
				?.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.ToArray();
			var sortedSpecializationEvidence = artifact.ApiMetadata
				.GetSpecializationEvidenceKeys()
				.OrderBy(pair => pair.Key, StringComparer.Ordinal)
				.ToArray();
			var contracts = CompilationInputDomain.SerializeContracts(
				sortedDefaultabilityCertificates,
				sortedStructLayouts,
				sortedUnionLayouts,
				sortedCallableDefaults,
				sortedAbiContracts,
				sortedSpecializationEvidence);
			var apiPayload = Convert.ToBase64String(artifact.ApiMetadata.Serialize());
			var apiSource = string.Join("\n", apiUnits.Select(unit => unit.Context.Source));
			projectReferenceInputs.Add(new CompilationPackageInput(
				"ExternalPackageApi",
				artifact.PackageId,
				artifact.Version,
				artifact.ArtifactFingerprint,
				artifact.PackageId,
				apiSource,
				contracts)
			{
				Api = apiPayload,
				ImplementationRevision = artifact.BitcodeFingerprint ?? artifact.ArtifactFingerprint
			});

			foreach (var templateUnit in artifact.TemplateUnits)
			{
				projectReferenceInputs.Add(new CompilationPackageInput(
					"PackageTemplate",
					artifact.PackageId,
					artifact.Version,
					artifact.ArtifactFingerprint,
					templateUnit.Context.FilePath,
					templateUnit.Context.Source,
					contracts)
				{
					IsTemplate = true,
					Api = apiPayload,
					TemplateClosure = artifact.ArtifactFingerprint ?? apiPayload,
					ImplementationRevision = artifact.BitcodeFingerprint ?? artifact.ArtifactFingerprint
				});
			}
		}

		using var session = CompilationSession.Create(
			targetContext,
			sourceInputs,
			projectReferenceInputs,
			new CompilationSessionPolicy(manifest.StrictOption, LegacyVisibility: false, [.. baseSourceSet], [.. systemSourceSet]));
		var binder = session.CreateBinder();
		using var compilation = CompilationService.Attach(session, binder);
		binder.Context.SetProjectPackageModule(manifest.PackageId, manifest.Version);

		foreach (var input in sourceInputs)
		{
			var context = new CompilationContext(input.Source, input.ArtifactPath) { Origin = input.Origin };
			firstContext ??= context;

			var ast = parser.Parse(context);

			if (parser.Diagnostics.HasErrors)
			{
				throw new PackageException(
					"PARSE",
					"Parse error.",
					string.Join(Environment.NewLine, FormatDiagnostics(parser.Diagnostics.Diagnostics)));
			}

			asts.Add(ast!);

			if (projectFileSet.Contains(input.FilePath))
			{
				projectUnits.Add(ast!);
			}

			binder.Context.FileContexts[ast!] = context;
		}

		// ProjectReference libraries are consumed through the same language-level package
		// surface as installed .cvlib dependencies. Their implementations stay in their
		// own Sector 3 artifacts; this package emits only external declarations for them.
		foreach (var (artifact, apiUnits) in projectReferencePackages)
		{
			artifact.RegisterImplementation(binder.Context);

			foreach (var (typeName, cert) in artifact.ApiMetadata.GetDefaultabilityCertificates())
			{
				binder.Context.ImportedDefaultCertificates[typeName] = new ImportedDefaultCertificate(cert.State, cert.Reason, cert.Fingerprint);
			}

			if (artifact.StructLayouts is { } importedStructs)
			{
				foreach (var (typeName, plan) in importedStructs)
				{
					binder.Context.LayoutService.RegisterImportedPlan(plan, new PackageModuleKey(artifact.PackageId, artifact.Version));
				}
			}

			if (artifact.UnionLayouts is { } importedUnions)
			{
				foreach (var (typeName, plan) in importedUnions)
				{
					binder.Context.LayoutService.RegisterImportedUnionPlan(plan, new PackageModuleKey(artifact.PackageId, artifact.Version));
				}
			}

			foreach (var packageUnit in apiUnits)
			{
				asts.Add(packageUnit);
				binder.Context.FileContexts[packageUnit] = packageUnit.Context;
				binder.Context.ExternalPackageUnits.Add(packageUnit);

				if (artifact.PackageId is { } referencePackageId && packageUnit.Context is { } apiContext)
				{
					binder.Context.RegisterPackageUnit(
						apiContext,
						referencePackageId,
						artifact.Version,
						artifact.ArtifactFingerprint,
						requiresProducerLayout: artifact.StructLayouts is { Count: > 0 } || artifact.UnionLayouts is { Count: > 0 });

					if (artifact.ApiMetadata.GetAbiContracts(binder.Context.NativeTargetDisplay, binder.Context.NativePointerBytes) is { } contracts)
					{
						binder.Context.RegisterImportedAbiContracts(apiContext, contracts);
					}
				}
			}

			foreach (var templateUnit in artifact.TemplateUnits)
			{
				asts.Add(templateUnit);
				binder.Context.FileContexts[templateUnit] = templateUnit.Context;
				binder.Context.PackageTemplateUnits.Add(templateUnit);

				if (artifact.PackageId is { } templatePackageId && templateUnit.Context is { } templateContext)
				{
					binder.Context.RegisterPackageUnit(templateContext, templatePackageId, artifact.Version, artifact.ArtifactFingerprint);
				}
			}
		}

		// 3. Shared executable source preparation; preserve export membership.
		var effectiveStrictOption = manifest.StrictOption;

		try
		{
			asts = compilation.PrepareExecutableSources(asts, parser, effectiveStrictOption, projectUnits);
		}
		catch (InvalidOperationException ex)
		{
			throw new PackageException("REWRITE", "Source-level lowering failed.", ex.Message);
		}

		// 4. Semantic analysis.
		binder.Context.LegacyVisibility = false;
		binder.Context.StrictOption = effectiveStrictOption;

		if (sdkResolution is not null)
		{
			binder.Context.BaseSourcePaths.UnionWith(sdkResolution.BaseSources.Select(Path.GetFullPath));
		}

		// Definition authority must agree with the later package emission
		// schedule before flow, ownership or NoAlias inference runs.
		binder.ConfigurePackageDefinitionScope(asts, projectUnits);
		compilation.BindAndValidateImports(asts);

		var specializationEvidence = binder.Context.GetSpecializationEvidenceKeys()
			.Select(entry => new PackageSpecializationEvidence(entry.SymbolKey, entry.ExternalKey))
			.ToArray();

		// Capture callable defaults before AST-cloning lowering passes replace declaration nodes;
		// the bound symbols are keyed by these post-rewrite, pre-foreach declarations.
		var defaultRequests = CaptureCallableDefaultRequests(binder.Context, asts.Where(projectUnits.Contains));

		// Capture ownership while symbol DeclaringUnit still points at the post-rewrite,
		// pre-foreach units in projectUnits. The foreach lowering below replaces AST
		// instances, so classifying package globals after that point would lose provenance.
		var packageGlobalDefinitions = binder.Context.GlobalVariables
			.Where(entry => entry.Symbol.DeclaringUnit is not null && projectUnits.Contains(entry.Symbol.DeclaringUnit))
			.Select(entry => entry.Symbol.QualifiedGlobalName)
			.ToHashSet(StringComparer.Ordinal);

		if (binder.Diagnostics.HasErrors)
		{
			throw new PackageException(
				"ANALYSIS",
				"Package analysis failed.",
				string.Join(Environment.NewLine, FormatDiagnostics(binder.Diagnostics.Diagnostics)));
		}

		var publicCallables = CapturePublicCallableRequests(binder.Context, asts.Where(projectUnits.Contains));
		IReadOnlyDictionary<string, BoundDefaultArgument>? callableDefaults = null;
		IReadOnlyDictionary<string, string>? abiContracts = null;
		var typeRequests = PackageTypePublicationRequests.Capture(binder.Context, asts.Where(projectUnits.Contains));

		// 5. Shared post-binding executable expansion preserves export membership.
		asts = compilation.LowerExecutableSources(asts, projectUnits);

		// 6. Entry-point enforcement for executable packages.
		if (!manifest.IsLibrary && !EntryPointDiscovery.HasEntryPoint(binder.Context, asts))
		{
			throw new PackageException(
				"ENTRYPOINT",
				"Program does not contain a static 'main' method suitable for an entry point.");
		}

		// 7. Emit LLVM IR for the package's own bodies only. The standard library is
		// present above for parsing/binding, and its signatures must still be declared
		// because package code can call ordinary SDK functions. Mark non-project units
		// external for emission so declarations are available but bodies stay with the
		// final consumer compilation, avoiding duplicate System.* symbols.
		var packagedProjectUnits = asts.Where(projectUnits.Contains).ToArray();
		if (packagedProjectUnits.Length == 0)
			throw new InvalidOperationException("No project compilation units remained after lowering.");

		foreach (var ast in asts)
		{
			if (!projectUnits.Contains(ast))
			{
				binder.Context.ExternalPackageUnits.Add(ast);
			}
		}

		// Freeze the verified product after package body membership is selected;
		// no source-compatibility emitter route remains at this boundary.
		VerifiedModule? verified = null;
		VerifiedPackagePublication? publication = null;

		try
		{
			compilation.PrepareEmission(asts, packageGlobalDefinitions);
			var snapshot = compilation.PublishSnapshot();
			var check = compilation.Check(snapshot);
			if (!check.Succeeded || !check.UsesVerifiedModule || !snapshot.Verification.IsAvailable)
				throw new InvalidOperationException(check.Reason ?? "Package executable verification failed.");

			verified = snapshot.Verification.Value!;
			publication = VerifiedPackagePublication.Capture(verified, publicCallables, defaultRequests, typeRequests!);
			abiContracts = publication.AbiContracts;
			callableDefaults = publication.CallableDefaults;
		}
		catch (InvalidOperationException ex)
		{
			throw new PackageException("ANALYSIS", $"Package executable preparation failed: {ex.Message}", ex.Message);
		}

		var targetLayout = new TargetLayout();
		var optimizer = new IrOptimizer(targetLayout, OptimizationLevel.Os);
		var irVerifier = new IRVerifier(BuildOutputLayout.GetCompilationFailuresDirectory(manifest.ProjectDirectory, configuration));
		using var emitter = new CodeGenerator(
			"cvolo_module",
			targetLayout,
			optimizer,
			irVerifier,
			enableTbaa: true,
			checkedFfiBounds: false,
			definedGlobalNames: packageGlobalDefinitions,
			targetTriple: target);

		var emitContext = binder.Context.FileContexts.TryGetValue(packagedProjectUnits[0], out var projectContext)
			? projectContext
			: firstContext!;
		var verifiedModule = verified!;
		var verifiedPublication = publication!;
		IReadOnlyDictionary<string, PackageApiDefaultability> certificates = verifiedPublication.DefaultabilityCertificates;
		IReadOnlyDictionary<string, StructLayoutPlan> structLayouts = verifiedPublication.StructLayouts;
		IReadOnlyDictionary<string, UnionLayoutPlan> unionLayouts = verifiedPublication.UnionLayouts;
		verifiedModule.ValidateForLink();

		var hasTargetFacts = RuntimeTargetFacts.TryCreate(
			verifiedModule.Target,
			verifiedModule.Target.PointerBytes is 4 or 8,
			out var producerTargetFacts);
		if (!hasTargetFacts)
			throw new InvalidOperationException("Package target facts are unavailable for producer runtime requirements.");

		var producerInputs = new FinalRuntimeInputs(
			RuntimeArtifactKind.Package,
			RuntimeEnvironmentKind.Hosted,
			AllocatorSelection.Absent,
			PanicSelection.Absent,
			producerTargetFacts);
		var producerPlan = RuntimePlanResolver.ValidateConfiguration(verifiedModule.RuntimeRequirements, producerInputs);
		producerPlan.RequireValid();

		var ir = emitter.Emit(verifiedModule, emitContext, producerPlan, producerInputs);
		verifiedModule.ValidateForLink();
		var effectSummaries = CaptureEffectSummaries(manifest, verifiedModule, verifiedPublication, ir);

		// 8. Materialize the scratch workspace.
		var workspace = Directory.CreateTempSubdirectory("cvolopack-").FullName;
		var llPath = Path.Combine(workspace, "module.ll");
		File.WriteAllText(llPath, ir, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

		return new PackCompileResult(
			ir,
			llPath,
			projectFiles,
			packagedProjectUnits,
			workspace,
			certificates,
			structLayouts,
			callableDefaults,
			verifiedModule.Target.Triple,
			verifiedModule.Target.PointerBytes,
			abiContracts,
			verifiedModule.DeferredSdkContracts,
			verifiedModule.PackageDependencies,
			verifiedModule.RequiresHostedRuntime,
			unionLayouts,
			specializationEvidence,
			effectSummaries,
			verifiedModule.RuntimeRequirements
				.Select(requirement => PackageRuntimeRequirement.FromRequirement(
					requirement,
					verifiedModule.Target.Triple,
					verifiedModule.Target.PointerBytes))
				.ToArray(),
			verifiedModule.Target.ToolchainAbiMode,
			verifiedModule.Target.PlainCharSignedness.ToString(),
			verifiedModule.Target.TryGetPrimitiveFacts(TypeSymbol.Char, out var charFacts)
				? charFacts.StorageBytes
				: PackageApiTargetLayout.CurrentCharStorageBytes,
			verifiedModule.Target.TryGetPrimitiveFacts(TypeSymbol.NChar, out var ncharFacts)
				? ncharFacts.StorageBytes
				: PackageApiTargetLayout.CurrentNCharStorageBytes,
			PackageApiTargetLayout.CurrentStringAbi);

		// <summary>
		// Builds a compilation source input with its mapped artifact path and resolved source origin.
		// </summary>
		CompilationSourceInput CreateSourceInput(string file)
		{
			var artifactPath = SourcePathRemapper.Map(file, manifest.ProjectDirectory);
			var sourceCode = File.ReadAllText(file);
			var fullPath = Path.GetFullPath(file);
			var origin = baseSourceSet.Contains(fullPath)
				? SourceOrigin.BaseSdk
				: systemSourceSet.Contains(fullPath)
					? SourceOrigin.SystemSdk
					: SourceOrigin.Project;

			return new CompilationSourceInput(file, artifactPath, sourceCode, origin);
		}
	}

	/// <summary>
	/// Builds immutable subject-keyed trust records from the same verified
	/// module bodies and emitted implementation. Each record binds the exact
	/// verified body revision and callable signature to truthful conservative
	/// baseline effects; no synthetic placeholder digest is published.
	/// </summary>
	/// <returns>
	/// The verified effect summary records ordered by subject key.
	/// </returns>
	private static IReadOnlyList<PackageApiTargetLayout.PackageEffectSummaryPublication> CaptureEffectSummaries(
		ProjectManifest manifest, VerifiedModule module, VerifiedPackagePublication publication, string ir)
	{
		var artifactFingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ir)));
		var target = module.Target;
		var records = new List<PackageApiTargetLayout.PackageEffectSummaryPublication>();
		var dependencies = module.PackageDependencies
			.OrderBy(dependency => dependency.PackageId, StringComparer.OrdinalIgnoreCase)
			.Select(dependency => new PackageApiTargetLayout.PackageEffectDependencyPublication
			{
				PackageId = dependency.PackageId,
				Version = dependency.Version,
				ArchiveFingerprint = dependency.ArchiveFingerprint,
				BitcodeFingerprint = dependency.BitcodeFingerprint,
				TargetTriple = dependency.TargetTriple,
				PointerBytes = dependency.PointerBytes,
				ImplementationRevision = dependency.Version + ":" + dependency.BitcodeFingerprint,
				EffectSchemaRevision = EffectTrustEvidence.CurrentSchemaRevision
			})
			.ToArray();
		var dependencyRecords = dependencies
			.Select(dependency => new EffectDependencyRecord(
				dependency.PackageId,
				dependency.Version,
				dependency.ArchiveFingerprint,
				dependency.BitcodeFingerprint,
				dependency.TargetTriple,
				dependency.PointerBytes,
				dependency.ImplementationRevision,
				dependency.EffectSchemaRevision))
			.ToImmutableList();
		var artifact = new EffectArtifactIdentity(
			manifest.PackageId,
			manifest.Version,
			artifactFingerprint,
			artifactFingerprint,
			target.Triple,
			target.PointerBytes);

		foreach (var published in publication.EffectSubjects.OrderBy(item => item.Key, StringComparer.Ordinal))
		{
			var effectSubject = new EffectSubject(published.ImplementationId, published.Revision, published.EffectiveSignature);
			var context = new EffectTrustContext(
				effectSubject,
				artifact,
				target.Triple,
				target.PointerBytes,
				AbiSignaturePlan.ContractRevision,
				PackageApiTargetLayout.CurrentSemanticPolicyRevision,
				dependencyRecords);
			var summary = ExternalEffectSummaryTrust.CreateConservativeUnknownSummary(
				effectSubject,
				context,
				EffectTrustAuthority.ApprovedLanguageBoundary);
			var validation = MirCallEffects.ValidateEffectSummary(summary, context, requireExactCoverage: false);
			if (!validation.IsValid)
			{
				var message = $"Published effect summary for '{published.Key}' failed verification: {string.Join("; ", validation.Errors)}";

				throw new PackageException(
					"ANALYSIS",
					message);
			}

			records.Add(new PackageApiTargetLayout.PackageEffectSummaryPublication
			{
				RecordVersion = summary.Trust.RecordVersion,
				SubjectImplementation = effectSubject.ImplementationId,
				SubjectRevision = effectSubject.Revision,
				EffectiveSignature = effectSubject.EffectiveSignature,
				PackageId = manifest.PackageId,
				Version = manifest.Version,
				ArchiveFingerprint = artifactFingerprint,
				BitcodeFingerprint = artifactFingerprint,
				TargetTriple = target.Triple,
				PointerBytes = target.PointerBytes,
				AbiRevision = AbiSignaturePlan.ContractRevision,
				EffectSchemaRevision = summary.Trust.EffectSchemaRevision,
				SemanticPolicyRevision = summary.Trust.SemanticPolicyRevision,
				OwnershipPolicyRevision = PackageApiTargetLayout.CurrentOwnershipPolicyRevision,
				TrustAuthority = summary.Trust.Authority.ToString(),
				ProofDigest = summary.Trust.ProofDigest,
				OutcomesExhaustive = summary.OutcomeCoverage.IsExhaustive,
				Outcomes = summary.Outcomes.Keys
					.Select(key => key.ToString())
					.ToArray(),
				Dependencies = dependencies
			});
		}

		return records;
	}

	/// <summary>
	/// Captures public callable keys and exact bound declarations before
	/// source expansion. Source-backed generics have no single ABI slice.
	/// </summary>
	/// <returns>
	/// A key-sorted map from callable ABI contract keys to bound function symbols.
	/// </returns>
	private static IReadOnlyDictionary<string, FunctionSymbol> CapturePublicCallableRequests(BindingContext context, IEnumerable<CompilationUnitSyntax> projectUnits)
	{
		var units = projectUnits.ToArray();
		var sourceBackedContractNames = PackageTemplateSource.CollectPublicContractNames(units);
		var result = new SortedDictionary<string, FunctionSymbol>(StringComparer.Ordinal);

		foreach (var unit in units)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;

			foreach (var function in members.OfType<FunctionDeclarationSyntax>())
			{
				if (function.Visibility != Visibility.Public)
					continue;

				if (function.GenericParameters.Count != 0)
					continue;

				var hasContractParameter = function.Parameters
					.Any(parameter => PackageTemplateSource.ReferencesContract(parameter.Type, sourceBackedContractNames));
				if (hasContractParameter)
					continue;

				var key = BindingContext.CallableAbiContractKey(ns?.Name, function);
				if (!context.DeclaredFunctionSymbols.TryGetValue(function, out var symbol))
					throw new PackageException("ANALYSIS", $"Missing bound public callable '{key}'.");

				if (result.ContainsKey(key))
					throw new PackageException("ANALYSIS", $"Duplicate public ABI contract for '{key}'.");

				result.Add(key, symbol);
			}
		}

		return result;
	}

	/// <summary>
	/// Capture the declaration and ordinary parameter index before AST
	/// expansion. Public spelling is a serialization key, not an
	/// alternative lookup for the selected callable.
	/// </summary>
	/// <returns>
	/// A map from default-argument keys to bound declarations and parameter indexes.
	/// </returns>
	private static Dictionary<string, (FunctionSymbol Declaration, int Index)> CaptureCallableDefaultRequests(
		BindingContext context, IEnumerable<CompilationUnitSyntax> projectUnits)
	{
		var result = new Dictionary<string, (FunctionSymbol Declaration, int Index)>(StringComparer.Ordinal);

		foreach (var unit in projectUnits)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;

			foreach (var function in members.OfType<FunctionDeclarationSyntax>())
			{
				if (function.Parameters.Count == 0)
					continue;

				if (!context.DeclaredFunctionSymbols.TryGetValue(function, out var symbol))
					continue;

				var parameterTypes = function.Parameters.Select(parameter => parameter.Type).ToArray();

				for (var index = 0; index < function.Parameters.Count; index++)
				{
					var slot = symbol.DeclaredParameterStart + index;
					if (slot >= symbol.Parameters.Count || symbol.Parameters[slot].DefaultArgument is null)
						continue;

					var key = PackageApiMetadata.DefaultArgumentKey(ns?.Name, function.Name, parameterTypes, index);
					result[key] = (symbol, index);
				}
			}
		}

		return result;
	}

	/// <summary>
	/// Locates the standard library root for the project, preferring a local tree inside the
	/// project directory and falling back to the host or current directory.
	/// </summary>
	/// <returns>
	/// The standard library root path, or <see langword="null"/> when no tree is found.
	/// </returns>
	private static string? FindStdlibRoot(string projectDirectory)
	{
		var local = CompilationProjectLibraries.FindStandardLibraryPath(projectDirectory);
		if (local is not null && IsPathUnder(projectDirectory, local))
			return local;

		return CompilationProjectLibraries.FindStandardLibraryPath(AppContext.BaseDirectory)
			?? CompilationProjectLibraries.FindStandardLibraryPath(Directory.GetCurrentDirectory());
	}

	/// <summary>
	/// Checks whether the given path is the root itself or resides beneath it.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when <paramref name="path"/> is under <paramref name="root"/>; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsPathUnder(string path, string root)
	{
		var fullPath = Path.GetFullPath(path);
		var fullRoot = Path.GetFullPath(root);
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if (fullPath.Equals(fullRoot, comparison))
			return true;

		var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
			? fullRoot
			: fullRoot + Path.DirectorySeparatorChar;

		return fullPath.StartsWith(rootWithSeparator, comparison);
	}

	/// <summary>
	/// Formats each diagnostic as one or more human-readable lines for package error reporting.
	/// </summary>
	/// <returns>
	/// A lazy sequence of formatted diagnostic lines in the original diagnostic order.
	/// </returns>
	private static IEnumerable<string> FormatDiagnostics(IEnumerable<Diagnostic> diagnostics)
	{
		foreach (var diagnostic in diagnostics)
		{
			var label = diagnostic.Id is null
				? (diagnostic.Severity == DiagnosticSeverity.Warning
					? "Analysis Warning"
					: "Compile Error")
				: (diagnostic.Severity == DiagnosticSeverity.Warning
					? $"Analysis Warning {diagnostic.Id}"
					: $"Compile Error {diagnostic.Id}");

			foreach (var line in diagnostic.Context.FormatDiagnostic(label, diagnostic.Message, diagnostic.Span, compact: diagnostic.Severity == DiagnosticSeverity.Warning))
			{
				yield return line;
			}
		}
	}
}

/// <summary>
/// Replicates CompilationProject's standard-library discovery (walking up the tree) without
/// referencing the Cvolo executable project.
/// </summary>
internal static class CompilationProjectLibraries
{
	/// <summary>
	/// Walks upward from the start directory to find the nearest valid standard library tree.
	/// </summary>
	/// <returns>
	/// The path to the standard library root, or <see langword="null"/> when none is found.
	/// </returns>
	public static string? FindStandardLibraryPath(string startDir)
	{
		var dir = new DirectoryInfo(startDir);

		while (dir is not null)
		{
			var libPath = Path.Combine(dir.FullName, "libraries");
			// Same criterion as CompilationProject: the folder name alone never identifies the
			// SDK. A tree only counts when it carries Base-tier sources, so an arbitrary
			// project-owned "libraries" folder cannot shadow the bundled standard library.
			if (Directory.Exists(libPath) && IsStandardLibraryTree(libPath))
				return libPath;

			dir = dir.Parent;
		}

		return null;
	}

	/// <summary>
	/// Mirrors <c>CompilationProject.IsStandardLibraryTree</c>: at least one Base-tier source
	/// under a <c>Base</c> or <c>Base.*</c> module directory.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the directory contains a Base-tier module source; otherwise <see langword="false"/>.
	/// </returns>
	public static bool IsStandardLibraryTree(string libraryRoot)
	{
		if (!Directory.Exists(libraryRoot))
			return false;

		foreach (var moduleDirectory in Directory.EnumerateDirectories(libraryRoot))
		{
			var name = Path.GetFileName(moduleDirectory);
			if (!IsBaseModuleDirectory(name))
				continue;

			if (Directory.EnumerateFiles(moduleDirectory, "*.cvl", SearchOption.AllDirectories).Any())
				return true;

			if (Directory.EnumerateFiles(moduleDirectory, "*.cv", SearchOption.AllDirectories).Any())
				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether a module directory name denotes the standard library Base tier.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> for <c>Base</c> or <c>Base.*</c> directory names; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsBaseModuleDirectory(string moduleName)
	{
		if (string.Equals(moduleName, "Base", StringComparison.Ordinal))
			return true;

		return moduleName.StartsWith("Base.", StringComparison.Ordinal);
	}
}
