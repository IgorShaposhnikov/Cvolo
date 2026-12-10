using System.Text;
using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;
using Cvolo.Emitter.LLVM;
using Cvolo.Syntax;
using Cvolo.Syntax.Antlr;
using Cvolo.Syntax.Rewriters;

namespace Cvolo.Packaging;

/// <summary>
/// The result of an in-process pack compile: the LLVM IR text, the project-only source
/// list (for the Sector 5 source buffer), and a scratch workspace for clang output.
/// </summary>
public sealed class PackCompileResult : IDisposable
{
	private readonly Dictionary<string, byte[]> _bitcodeByTarget = new(StringComparer.Ordinal);

	internal PackCompileResult(string llIr, string llFilePath, IReadOnlyList<string> sourceFiles, IReadOnlyList<CompilationUnitSyntax> projectUnits, string workingDirectory,
		IReadOnlyDictionary<string, PackageApiDefaultability>? defaultabilityCertificates = null,
		IReadOnlyDictionary<string, StructLayoutPlan>? structLayouts = null,
		IReadOnlyDictionary<string, BoundDefaultArgument>? callableDefaults = null,
		string? layoutTarget = null,
		int? layoutPointerBytes = null,
		IReadOnlyDictionary<string, string>? abiContracts = null)
	{
		LlIr = llIr;
		LlFilePath = llFilePath;
		SourceFiles = sourceFiles;
		ProjectUnits = projectUnits;
		WorkingDirectory = workingDirectory;
		DefaultabilityCertificates = defaultabilityCertificates ?? new Dictionary<string, PackageApiDefaultability>(StringComparer.Ordinal);
		StructLayouts = structLayouts ?? new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal);
		CallableDefaults = callableDefaults ?? new Dictionary<string, BoundDefaultArgument>(StringComparer.Ordinal);
		LayoutTarget = layoutTarget ?? "host";
		LayoutPointerBytes = layoutPointerBytes ?? IntPtr.Size;
		AbiContracts = abiContracts ?? new Dictionary<string, string>(StringComparer.Ordinal);
	}

	/// <summary>The emitted LLVM IR as text.</summary>
	public string LlIr { get; }

	/// <summary>Absolute path of the .ll file in the scratch workspace.</summary>
	public string LlFilePath { get; }

	/// <summary>Project .cvl files (sorted by relative path) shipped in Sector 5 unless stripped.</summary>
	public IReadOnlyList<string> SourceFiles { get; }

	/// <summary>Lowered project compilation units used to derive language-level package API metadata.</summary>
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
	/// Canonical bound default arguments for public callables, keyed by declaration identity so
	/// package metadata never has to re-evaluate a producer expression or expose private symbols.
	/// </summary>
	public IReadOnlyDictionary<string, BoundDefaultArgument> CallableDefaults { get; }

	/// <summary>Target triple and pointer width used for <see cref="StructLayouts"/>.</summary>
	public string LayoutTarget { get; }
	public int LayoutPointerBytes { get; }

	/// <summary>
	/// Durable ABI descriptors for concrete public callables produced by this target compilation.
	/// </summary>
	public IReadOnlyDictionary<string, string> AbiContracts { get; }

	/// <summary>The scratch workspace directory (cleaned up on Dispose).</summary>
	public string WorkingDirectory { get; }

	/// <summary>
	/// Compiles the emitted IR to a native object file for the given LLVM triple.
	/// </summary>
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

	private void RequireTarget(string targetTriple)
	{
		if (!string.Equals(targetTriple, LayoutTarget, StringComparison.Ordinal))
		{
			throw new InvalidOperationException($"Compilation was emitted for '{LayoutTarget}' and cannot produce artifacts for '{targetTriple}'.");
		}
	}

	public void Dispose()
	{
		try
		{
			if (!string.IsNullOrEmpty(WorkingDirectory) && Directory.Exists(WorkingDirectory))
				Directory.Delete(WorkingDirectory, recursive: true);
		}
		catch
		{
			// Best-effort cleanup of the scratch workspace.
		}
	}

	private static string RequireClang()
	{
		return ClangTool.ResolvePath()
			?? throw new InvalidOperationException(
				"No clang compiler found. Install clang on PATH or place a bundled clang next to the compiler host.");
	}

	private static string Sanitize(string targetTriple) => targetTriple.Replace(':', '_').Replace('/', '_');
}

/// <summary>
/// Runs the Cvolo front-end pipeline in-process (parse, rewrite, bind, emit IR) by mirroring
/// the CompilerDriver, then hands the IR to <see cref="PackCompileResult"/> for clang-backed
/// object/bitcode production.
/// </summary>
internal static class PackCompilation
{
	public static PackCompileResult Compile(
		ProjectManifest manifest,
		bool verbose = false,
		string configuration = BuildOutputLayout.DefaultConfiguration,
		string? targetTriple = null)
	{
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);

		// Layouts, IR data layout and emitted objects must all describe the same ABI. Resolve the
		// requested target once here and thread it through binding and code generation.
		CodeGenerator.EnsureTargetsInitialized();
		var target = targetTriple ?? TargetTriple.HostTriple();
		var layoutProbe = new TargetLayout();
		var dataLayout = layoutProbe.ResolveDataLayout(target);
		var pointerBytes = TargetLayout.ResolvePointerBits(dataLayout) / 8;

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
			if (seenSourcePaths.Add(Path.GetFullPath(file)))
				sourceFiles.Add(file);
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
		var binder = new Binder();
		binder.Context.SetProjectPackageModule(manifest.PackageId, manifest.Version);
		binder.Context.ConfigureTarget(TargetContext.Create(target, pointerBytes, dataLayout));
		var asts = new List<CompilationUnitSyntax>();
		var projectUnits = new HashSet<CompilationUnitSyntax>();
		var projectFileSet = projectFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
		ISyntaxParser parser = new AntlrSyntaxParser();
		CompilationContext? firstContext = null;

		foreach (var file in sourceFiles)
		{
			var artifactPath = SourcePathRemapper.Map(file, manifest.ProjectDirectory);
			var context = new CompilationContext(File.ReadAllText(file), artifactPath);
			var fullPath = Path.GetFullPath(file);
			context.Origin = baseSourceSet.Contains(fullPath)
				? SourceOrigin.BaseSdk
				: systemSourceSet.Contains(fullPath) ? SourceOrigin.SystemSdk : SourceOrigin.Project;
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
			if (projectFileSet.Contains(file))
				projectUnits.Add(ast!);
			binder.Context.FileContexts[ast!] = context;
		}

		// ProjectReference libraries are consumed through the same language-level package
		// surface as installed .cvlib dependencies. Their implementations stay in their
		// own Sector 3 artifacts; this package emits only external declarations for them.
		if (ProjectGraph.TryLoad(manifest.ProjectPath, out var projectGraph)
			&& projectGraph is not null
			&& projectGraph.Nodes.Count > 1)
		{
			// Developer ProjectReference builds currently produce host-only artifacts. Never
			// import their precompiled layouts or bitcode into a different target slice.
			if (!string.Equals(target, TargetTriple.HostTriple(), StringComparison.Ordinal))
			{
				throw new InvalidOperationException($"Cross-target packaging with ProjectReference artifacts is not supported for '{target}'. Build for the host or use target-specific package dependencies.");
			}

			var projectReferenceArtifacts = ProjectReferenceArtifactLoader.Load(manifest.ProjectPath, configuration);
			foreach (var artifact in ResolvedPackageSelection.Select(projectReferenceArtifacts))
			{
				foreach (var (typeName, cert) in artifact.ApiMetadata.GetDefaultabilityCertificates())
				{
					binder.Context.ImportedDefaultCertificates[typeName] = new ImportedDefaultCertificate(cert.State, cert.Reason, cert.Fingerprint);
				}

				foreach (var (typeName, plan) in artifact.StructLayouts)
				{
					binder.Context.LayoutService.RegisterImportedPlan(plan, new PackageModuleKey(artifact.PackageId, artifact.Version));
				}

				foreach (var packageUnit in artifact.ApiMetadata.CreateCompilationUnits(artifact.PackageId, artifact.Version, skipGenericTemplates: artifact.TemplateUnits.Count > 0))
				{
					asts.Add(packageUnit);
					binder.Context.FileContexts[packageUnit] = packageUnit.Context;
					binder.Context.ExternalPackageUnits.Add(packageUnit);
					if (artifact.PackageId is { } referencePackageId && packageUnit.Context is { } apiContext)
					{
						binder.Context.RegisterPackageUnit(apiContext, referencePackageId, artifact.Version, artifact.ArtifactFingerprint, requiresProducerLayout: artifact.StructLayouts.Count > 0);
						if (artifact.ApiMetadata.GetAbiContracts(binder.Context.NativeTargetDisplay, binder.Context.NativePointerBytes) is { } contracts)
							binder.Context.RegisterImportedAbiContracts(apiContext, contracts);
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
		}

		// 3. Cross-file declaration index + source-level lowering rewrites.
		binder.Context.EnableBoundTryExecution = true;
		var declarationIndex = DeclarationIndex.Build(asts);
		var effectiveStrictOption = manifest.StrictOption;
		var loweredAsts = new List<CompilationUnitSyntax>();
		try
		{
			foreach (var ast in asts)
			{
				if (binder.Context.ExternalPackageUnits.Contains(ast))
				{
					loweredAsts.Add(ast);
					continue;
				}

				var currentAst = ast;
				if (binder.Context.FileContexts.TryGetValue(ast, out var rewriteContext))
				{
					currentAst = (CompilationUnitSyntax)new TryCatchRewriter(binder.Diagnostics, rewriteContext, declarationIndex, preserveBoundTry: true).Rewrite(currentAst);
					currentAst = (CompilationUnitSyntax)new DeferRewriter(binder.Diagnostics, rewriteContext).Rewrite(currentAst);
				}

				currentAst = (CompilationUnitSyntax)new StringInterpolationRewriter(parser).Rewrite(currentAst);

				if (binder.Context.FileContexts.TryGetValue(ast, out var optionalContext))
				{
					currentAst = (CompilationUnitSyntax)new OptionalSyntaxRewriter(effectiveStrictOption, binder.Diagnostics, optionalContext).Rewrite(currentAst);
				}

				if (binder.Context.FileContexts.TryGetValue(ast, out var fileContext))
				{
					binder.Context.FileContexts[currentAst] = fileContext;
					binder.Context.FileContexts.Remove(ast);
				}

				if (projectUnits.Remove(ast))
				{
					projectUnits.Add(currentAst);
				}

				if (binder.Context.PackageTemplateUnits.Remove(ast))
				{
					binder.Context.PackageTemplateUnits.Add(currentAst);
				}

				loweredAsts.Add(currentAst);
			}
		}
		catch (InvalidOperationException ex)
		{
			throw new PackageException("REWRITE", "Source-level lowering failed.", ex.Message);
		}

		asts = loweredAsts;

		// 4. Semantic analysis.
		binder.Context.LegacyVisibility = false;
		binder.Context.StrictOption = effectiveStrictOption;
		if (sdkResolution is not null)
			binder.Context.BaseSourcePaths.UnionWith(sdkResolution.BaseSources.Select(Path.GetFullPath));

		binder.Bind(asts);
		binder.Context.ValidateImportedAbiContracts();

		// Capture callable defaults before AST-cloning lowering passes replace declaration nodes;
		// the bound symbols are keyed by these post-rewrite, pre-foreach declarations.
		var callableDefaults = ComputeCallableDefaults(binder.Context, asts.Where(projectUnits.Contains));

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

		var abiContracts = ComputeAbiContracts(binder.Context, asts.Where(projectUnits.Contains));

		// 5. Foreach lowering (source-level) after binding.
		{
			var expandedAsts = new List<CompilationUnitSyntax>();
			var foreachLoweringRewriter = new ForeachLoweringRewriter(binary =>
			binder.Context.RegisterCompilerGeneratedBinaryExpression(binary, TypeSymbol.Int, TypeSymbol.Int),
			binder.Context.TransferLoweredCallableBinding, binder.Context.TransferLoweredConstructorBinding, binder.Context.GetExecutableTry, binder.Context.GetExecutableCatchStatements);
			foreach (var ast in asts)
			{
				if (binder.Context.ExternalPackageUnits.Contains(ast))
				{
					expandedAsts.Add(ast);
					continue;
				}

				var expanded = (CompilationUnitSyntax)foreachLoweringRewriter.Rewrite(ast);
				if (binder.Context.FileContexts.TryGetValue(ast, out var expandedContext))
				{
					binder.Context.FileContexts[expanded] = expandedContext;
					binder.Context.FileContexts.Remove(ast);
				}

				if (projectUnits.Remove(ast))
					projectUnits.Add(expanded);
				if (binder.Context.PackageTemplateUnits.Remove(ast))
					binder.Context.PackageTemplateUnits.Add(expanded);

				expandedAsts.Add(expanded);
			}

			asts = expandedAsts;
		}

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
				binder.Context.ExternalPackageUnits.Add(ast);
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
		var ir = emitter.Emit(asts, emitContext, binder.Context);

		// 8. Materialize the scratch workspace.
		var workspace = Directory.CreateTempSubdirectory("cvolopack-").FullName;
		var llPath = Path.Combine(workspace, "module.ll");
		File.WriteAllText(llPath, ir, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

		var certificates = ComputeDefaultabilityCertificates(binder.Context, packagedProjectUnits);
		var structLayouts = ComputeStructLayouts(binder.Context, packagedProjectUnits);

		return new PackCompileResult(
			ir,
			llPath,
			projectFiles,
			packagedProjectUnits,
			workspace,
			certificates,
			structLayouts,
			callableDefaults,
			binder.Context.NativeTargetDisplay,
			binder.Context.NativePointerBytes,
			abiContracts);
	}

	/// <summary>
	/// Captures the concrete public callable transport before declaration nodes are cloned.
	/// Source-backed generic declarations do not have a single executable signature.
	/// </summary>
	private static IReadOnlyDictionary<string, string> ComputeAbiContracts(BindingContext context, IEnumerable<CompilationUnitSyntax> projectUnits)
	{
		var units = projectUnits.ToArray();
		var sourceBackedContractNames = PackageTemplateSource.CollectPublicContractNames(units);
		var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
		foreach (var unit in units)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
			foreach (var function in members.OfType<FunctionDeclarationSyntax>())
			{
				if (function.Visibility != Visibility.Public || function.GenericParameters.Count != 0
					|| function.Parameters.Any(parameter => PackageTemplateSource.ReferencesContract(parameter.Type, sourceBackedContractNames)))
					continue;

				var key = BindingContext.CallableAbiContractKey(ns?.Name, function);
				if (!context.DeclaredFunctionSymbols.TryGetValue(function, out var symbol))
					throw new PackageException("ANALYSIS", $"Missing bound public callable '{key}'.");

				var kind = symbol.IsNativeAbi || symbol.IsExported ? AbiSignatureKind.Native : AbiSignatureKind.Internal;
				if (!context.AbiPlans.TryGetSignature(symbol.ReturnType, symbol.Parameters.Select(parameter => parameter.Type).ToArray(), kind, symbol.CallingConvention, symbol.IsVariadic, out var plan)
					|| !plan.TryGetExternalContract(out var contract))
				{
					throw new PackageException("ANALYSIS", $"Public callable '{key}' has no serializable ABI contract.");
				}

				if (!result.TryAdd(key, contract))
					throw new PackageException("ANALYSIS", $"Duplicate public ABI contract for '{key}'.");
			}
		}

		return result;
	}

	/// <summary>
	/// Captures canonical bound default arguments from the declaration-bound function symbols. Only
	/// the serialized value and its public type spelling are exported; producer-local expression
	/// trees and private declaration-scope symbols never cross the package boundary.
	/// </summary>
	private static Dictionary<string, BoundDefaultArgument> ComputeCallableDefaults(
		BindingContext context,
		IEnumerable<CompilationUnitSyntax> projectUnits)
	{
		var result = new Dictionary<string, BoundDefaultArgument>(StringComparer.Ordinal);
		foreach (var unit in projectUnits)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
			foreach (var function in members.OfType<FunctionDeclarationSyntax>())
			{
				if (function.Parameters.Count == 0 || !context.DeclaredFunctionSymbols.TryGetValue(function, out var symbol))
					continue;

				var parameterTypes = function.Parameters.Select(parameter => parameter.Type).ToArray();
				for (var index = 0; index < function.Parameters.Count; index++)
				{
					var defaultArgument = symbol.Parameters
						.Skip(symbol.DeclaredParameterStart + index)
						.Select(parameter => parameter.DefaultArgument)
						.FirstOrDefault();
					if (defaultArgument is null)
						continue;

					var key = PackageApiMetadata.DefaultArgumentKey(ns?.Name, function.Name, parameterTypes, index);
					result[key] = defaultArgument;
				}
			}
		}

		return result;
	}

	/// <summary>
	/// Captures the authoritative plan for every non-generic struct in the package API. The plans
	/// come from the one <see cref="TypeLayoutService"/> used by semantic analysis and emission,
	/// including plans imported from dependencies, so the package never re-derives an ABI.
	/// </summary>
	private static Dictionary<string, StructLayoutPlan> ComputeStructLayouts(BindingContext context, IEnumerable<CompilationUnitSyntax> projectUnits)
	{
		var result = new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal);
		foreach (var unit in projectUnits)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
			foreach (var decl in members.OfType<StructDeclarationSyntax>())
			{
				if (decl.GenericParameters.Count > 0)
					continue;

				var mangled = context.GetMangledName(decl.Name, ns?.Name);
				if (context.StructTypes.TryGetValue(mangled, out var symbol))
				{
					result[mangled] = context.LayoutService.GetStructPlan(symbol);
				}
			}
		}

		return result;
	}

	/// <summary>
	/// Computes a build-scoped type-level defaultability certificate for every public,
	/// non-generic struct/union in the package. These are serialized into Sector 1 API metadata so
	/// consumers can default eligible imported types and fail closed (Unverified) otherwise.
	/// </summary>
	private static Dictionary<string, PackageApiDefaultability> ComputeDefaultabilityCertificates(BindingContext context, IEnumerable<CompilationUnitSyntax> projectUnits)
	{
		var result = new Dictionary<string, PackageApiDefaultability>(StringComparer.Ordinal);
		var analyzer = new DefaultabilityAnalyzer();
		foreach (var unit in projectUnits)
		{
			var ns = unit.NamespaceDeclaration;
			var members = ns is null ? unit.Members : ns.Members;
			foreach (var decl in members.OfType<StructDeclarationSyntax>())
			{
				if (decl.Visibility != Visibility.Public || decl.GenericParameters.Count > 0)
					continue;

				var mangled = context.GetMangledName(decl.Name, ns?.Name);
				if (context.StructTypes.TryGetValue(mangled, out var symbol))
				{
					result[mangled] = BuildCertificate(analyzer, symbol);
				}
			}

			foreach (var decl in members.OfType<UnionDeclarationSyntax>())
			{
				if (decl.Visibility != Visibility.Public || decl.GenericParameters.Count > 0)
					continue;

				var mangled = context.GetMangledName(decl.Name, ns?.Name);
				if (context.UnionTypes.TryGetValue(mangled, out var symbol))
				{
					result[mangled] = BuildCertificate(analyzer, symbol);
				}
			}
		}

		return result;
	}

	private static PackageApiDefaultability BuildCertificate(DefaultabilityAnalyzer analyzer, TypeSymbol symbol)
	{
		var plan = analyzer.GetDefaultPlan(symbol, GeneralFormationContext.Instance, SafetyTier.Safe, isImportedType: null);

		var state = plan.State switch
		{
			DefaultabilityState.Eligible => PackageApiDefaultability.Eligible,
			DefaultabilityState.Ineligible => PackageApiDefaultability.Ineligible,
			_ => PackageApiDefaultability.Unverified
		};

		return new PackageApiDefaultability
		{
			State = state,
			Reason = plan.Reason
		};
	}

	private static string? FindStdlibRoot(string projectDirectory)
	{
		var local = CompilationProjectLibraries.FindStandardLibraryPath(projectDirectory);
		if (local is not null && IsPathUnder(projectDirectory, local))
			return local;

		return CompilationProjectLibraries.FindStandardLibraryPath(AppContext.BaseDirectory)
			?? CompilationProjectLibraries.FindStandardLibraryPath(Directory.GetCurrentDirectory());
	}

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

	private static IEnumerable<string> FormatDiagnostics(IEnumerable<Diagnostic> diagnostics)
	{
		foreach (var diagnostic in diagnostics)
		{
			var label = diagnostic.Id is null
				? (diagnostic.Severity == DiagnosticSeverity.Warning ? "Analysis Warning" : "Compile Error")
				: (diagnostic.Severity == DiagnosticSeverity.Warning ? $"Analysis Warning {diagnostic.Id}" : $"Compile Error {diagnostic.Id}");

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
	public static bool IsStandardLibraryTree(string libraryRoot)
	{
		if (!Directory.Exists(libraryRoot))
			return false;

		foreach (var moduleDirectory in Directory.EnumerateDirectories(libraryRoot))
		{
			var name = Path.GetFileName(moduleDirectory);
			if (!string.Equals(name, "Base", StringComparison.Ordinal) &&
				!name.StartsWith("Base.", StringComparison.Ordinal))
			{
				continue;
			}

			if (Directory.EnumerateFiles(moduleDirectory, "*.cvl", SearchOption.AllDirectories).Any() ||
				Directory.EnumerateFiles(moduleDirectory, "*.cv", SearchOption.AllDirectories).Any())
			{
				return true;
			}
		}

		return false;
	}
}
