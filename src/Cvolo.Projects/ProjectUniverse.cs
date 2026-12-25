using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Packages;
using Cvolo.Packaging;
using Cvolo.Syntax.Antlr;

namespace Cvolo.Projects;

/// <summary>
/// How an external (non-project-source) semantic unit participates in binding.
/// </summary>
public enum ExternalSemanticUnitKind
{
	/// <summary>A package API stub unit (Sector 1 metadata); no body.</summary>
	ExternalPackageApi,
	/// <summary>A package template/implementation unit compiled in the consumer.</summary>
	PackageTemplate,
}

/// <summary>
/// A parsed semantic unit that has no project source document (a package/artifact unit).
/// </summary>
public sealed record ExternalSemanticUnit(
	CompilationUnitSyntax Unit,
	ExternalSemanticUnitKind Kind,
	string? PackageId = null,
	string? PackageVersion = null,
	IReadOnlyDictionary<string, PackageApiDefaultability>? DefaultabilityCertificates = null,
	IReadOnlyDictionary<string, StructLayoutPlan>? StructLayouts = null,
	IReadOnlyDictionary<string, BoundDefaultArgument>? CallableDefaults = null,
	string? ArtifactFingerprint = null,
	IReadOnlyDictionary<string, string>? AbiContracts = null,
	IReadOnlyDictionary<string, UnionLayoutPlan>? UnionLayouts = null,
	IReadOnlyDictionary<string, string>? SpecializationEvidenceKeys = null,
	int SpecializationEvidenceSchemaVersion = 1)
{
	/// <summary>
	/// Recreates synthetic API syntax from its producer metadata without a lossy source round trip.
	/// Source-backed units use their frozen source instead.
	/// </summary>
	public Func<CompilationUnitSyntax>? SyntaxFactory { get; init; }

	/// <summary>
	/// Exact serialized producer API used to reconstruct synthetic declarations.
	/// Null means no verified serialized representation is available.
	/// </summary>
	public string? SerializedApi { get; init; }

	/// <summary>
	/// Creates a generation-owned syntax tree, preserving metadata and source provenance.
	/// </summary>
	public ExternalSemanticUnit CreateIndependentUnit()
	{
		CompilationUnitSyntax unit;
		if (SyntaxFactory is not null)
		{
			unit = SyntaxFactory();
		}
		else
		{
			var original = Unit.Context;
			var context = new CompilationContext(original.Source, original.FilePath) { Origin = original.Origin };
			unit = new AntlrSyntaxParser().Parse(context)
				?? throw new InvalidOperationException($"Cannot reconstruct external semantic unit '{original.FilePath}'.");
		}

		return this with { Unit = unit };
	}

	/// <summary>
	/// Projects imported defaultability certificates into the Analysis-owned
	/// neutral record so managed tooling never references packaging assemblies.
	/// </summary>
	public IReadOnlyDictionary<string, ImportedDefaultCertificate>? GetImportedDefaultabilityCertificates()
	{
		if (DefaultabilityCertificates is not { Count: > 0 } certificates)
			return null;

		return certificates.ToDictionary(
			pair => pair.Key,
			pair => new ImportedDefaultCertificate(pair.Value.State, pair.Value.Reason, pair.Value.Fingerprint),
			StringComparer.Ordinal);
	}

	/// <summary>
	/// Creates a package external unit from neutral tooling/Analysis contracts
	/// while keeping the Packaging-only certificate type behind the project boundary.
	/// </summary>
	public static ExternalSemanticUnit CreateNeutral(
		CompilationUnitSyntax unit,
		ExternalSemanticUnitKind kind,
		string? packageId,
		string? packageVersion,
		IReadOnlyDictionary<string, ImportedDefaultCertificate>? defaultabilityCertificates = null,
		IReadOnlyDictionary<string, StructLayoutPlan>? structLayouts = null,
		IReadOnlyDictionary<string, BoundDefaultArgument>? callableDefaults = null,
		IReadOnlyDictionary<string, string>? specializationEvidenceKeys = null,
		int specializationEvidenceSchemaVersion = 1)
	{
		var certificates = defaultabilityCertificates is { Count: > 0 }
			? defaultabilityCertificates.ToDictionary(
				pair => pair.Key,
				pair => new PackageApiDefaultability
				{
					State = pair.Value.State,
					Reason = pair.Value.Reason,
					Fingerprint = pair.Value.Fingerprint,
				},
				StringComparer.Ordinal)
			: null;
		return new ExternalSemanticUnit(unit, kind, packageId, packageVersion, certificates, structLayouts,
			callableDefaults, SpecializationEvidenceKeys: specializationEvidenceKeys,
			SpecializationEvidenceSchemaVersion: specializationEvidenceSchemaVersion);
	}
}

/// <summary>
/// Packaging-neutral projection of one package source file for tooling snapshots.
/// </summary>
public sealed record ProjectPackageSource(string PackageId, string Version, string RelativePath, string FilePath, string Source);

/// <summary>
/// Inputs for building a project's semantic universe.
/// </summary>
public sealed record ProjectUniverseRequest(
	string InputPath,
	string? CompilerBaseDir = null,
	bool ForceShared = false,
	bool MergeProjectReferences = true,
	bool UseProjectReferencePackages = false,
	bool LoadPackages = true,
	bool IncludeSystem = true,
	bool Freestanding = false,
	string Configuration = BuildOutputLayout.DefaultConfiguration,
	PackageCache? PackageCache = null,
	IReadOnlyList<string>? LibraryPaths = null,
	bool RestorePackages = false,
	bool IgnoreAncestorProject = false,
	IReadOnlyDictionary<string, string>? SourceOverrides = null,
	bool RequireVerifiedProjectReferences = false);

/// <summary>
/// The complete semantic input universe of one project: the project configuration, its
/// source files (project + standard library + merged ProjectReference sources) and the
/// external package/artifact units, each classified exactly as binding expects. This is the
/// single authoritative answer to "what belongs to this project's compilation".
/// </summary>
public sealed class ProjectUniverse
{
	public CompilationProject Project { get; }

	public IReadOnlyList<string> SourceFiles => Project.SourceFiles;

	/// <summary>Resolved package/artifact inputs (compiler-side detail; unused by read-only consumers).</summary>
	public IReadOnlyList<ResolvedPackageArtifacts> PackageArtifacts { get; }

	/// <summary>Packaging-neutral package source projection consumed by managed tooling.</summary>
	public IReadOnlyList<ProjectPackageSource> PackageSources { get; }

	public IReadOnlyList<ExternalSemanticUnit> ExternalUnits { get; }

	internal ProjectUniverse(
		CompilationProject project,
		IReadOnlyList<ResolvedPackageArtifacts> packageArtifacts,
		IReadOnlyList<ExternalSemanticUnit> externalUnits)
	{
		Project = project;
		PackageArtifacts = packageArtifacts;
		PackageSources = packageArtifacts
			.SelectMany(artifact => artifact.SourceFiles ?? [])
			.Select(source => new ProjectPackageSource(source.PackageId, source.Version, source.RelativePath, source.FilePath, source.Source))
			.ToArray();
		ExternalUnits = externalUnits;
	}
}

/// <summary>
/// Builds a <see cref="ProjectUniverse"/> from a project input path. Both the compiler driver
/// and the language-server tooling call this so they observe the same semantic project universe.
/// </summary>
public static class ProjectUniverseLoader
{
	/// <summary>
	/// Packaging-neutral entry for tooling callers. The optional cache instance
	/// is validated and forwarded inside the Projects assembly so tooling does
	/// not acquire a compile-time reference to the Packaging assembly.
	/// </summary>
	public static ProjectUniverse LoadWorkspace(
		string inputPath,
		string? compilerBaseDir = null,
		bool loadPackages = true,
		object? packageCache = null,
		IReadOnlyList<string>? libraryPaths = null,
		bool restorePackages = false,
		bool ignoreAncestorProject = false,
		IReadOnlyDictionary<string, string>? sourceOverrides = null)
	{
		if (packageCache is not null and not PackageCache)
			throw new ArgumentException("Package cache must be a compiler package cache instance.", nameof(packageCache));
		return Load(new ProjectUniverseRequest(
			inputPath,
			CompilerBaseDir: compilerBaseDir,
			LoadPackages: loadPackages,
			PackageCache: packageCache as PackageCache,
			LibraryPaths: libraryPaths,
			RestorePackages: restorePackages,
			IgnoreAncestorProject: ignoreAncestorProject,
			SourceOverrides: sourceOverrides));
	}

	public static ProjectUniverse Load(ProjectUniverseRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);
		(ProjectManifest Manifest, LockFile LockFile)? packageState = null;

		PackageCache? packageCache = request.PackageCache;
		if (request.LoadPackages && request.RestorePackages && !request.IgnoreAncestorProject)
		{
			packageCache ??= new PackageCache();
			var installer = new PackageInstaller(packageCache);
			var restore = new PackageBuildRestoreService(new PackageRestoreService(installer));
			_ = restore.RestoreIfRequired(request.InputPath, noRestore: false);
		}

		if (request.LoadPackages && !request.IgnoreAncestorProject)
		{
			packageState = TryResolvePackageState(request.InputPath);
		}

		var project = CompilationProject.Load(
			request.InputPath,
			request.CompilerBaseDir,
			request.ForceShared,
			mergeProjectReferences: !request.UseProjectReferencePackages,
			includeSystem: request.IncludeSystem,
			sourceOverrides: request.SourceOverrides,
			freestanding: request.Freestanding);

		var artifacts = new List<ResolvedPackageArtifacts>();

		if (request.LoadPackages && !request.IgnoreAncestorProject)
		{
			if (packageState is { } state)
			{
				var cache = packageCache ??= new PackageCache();
				var installer = new PackageInstaller(cache);
				artifacts.AddRange(new PackageDependencyLoader(cache, installer).Load(state.Manifest, state.LockFile));
			}

			if (request.UseProjectReferencePackages && project.ProjectReferences.Count > 0)
				artifacts.AddRange(ProjectReferenceArtifactLoader.Load(request.InputPath, request.Configuration));
		}

		if (request.LibraryPaths is { Count: > 0 })
		{
			artifacts.AddRange(LoadExplicitLibraries(request.LibraryPaths));
		}

		artifacts = ResolvedPackageSelection.Select(artifacts);

		var packageSystemNamespaces = PackageSdkDependencyResolver.Collect(artifacts);
		if (packageSystemNamespaces.Count > 0)
		{
			project = CompilationProject.Load(
				request.InputPath,
				request.CompilerBaseDir,
				request.ForceShared,
				mergeProjectReferences: !request.UseProjectReferencePackages,
				includeSystem: request.IncludeSystem,
				sourceOverrides: request.SourceOverrides,
				freestanding: request.Freestanding,
				extraSystemNamespaces: packageSystemNamespaces);
		}

		var externalUnits = new List<ExternalSemanticUnit>();
		foreach (var artifact in artifacts)
		{
			var certificates = artifact.ApiMetadata.GetDefaultabilityCertificates();
			var callableDefaults = artifact.ApiMetadata.GetCallableDefaults();
			var specializationEvidenceKeys = artifact.ApiMetadata.GetSpecializationEvidenceKeys();
			var skipGenericTemplates = artifact.TemplateUnits.Count > 0;
			var serializedApi = Convert.ToBase64String(artifact.ApiMetadata.Serialize());
			var packageUnits = artifact.ApiMetadata.CreateCompilationUnits(artifact.PackageId, artifact.Version, skipGenericTemplates);
			for (var index = 0; index < packageUnits.Count; index++)
			{
				var unitIndex = index;
				externalUnits.Add(new ExternalSemanticUnit(
					packageUnits[index],
					ExternalSemanticUnitKind.ExternalPackageApi,
					artifact.PackageId,
					artifact.Version,
					certificates,
					artifact.StructLayouts,
					callableDefaults,
					artifact.ArtifactFingerprint,
					artifact.ApiMetadata.GetAbiContracts(TargetTriple.HostTriple(), IntPtr.Size),
					artifact.UnionLayouts,
					specializationEvidenceKeys.Count > 0 ? specializationEvidenceKeys : null,
					artifact.ApiMetadata.EvidenceSchemaVersion)
				{
					SerializedApi = serializedApi,
					SyntaxFactory = () => artifact.ApiMetadata.CreateCompilationUnits(artifact.PackageId, artifact.Version, skipGenericTemplates)[unitIndex]
				});
			}

			foreach (var templateUnit in artifact.TemplateUnits)
				externalUnits.Add(new ExternalSemanticUnit(templateUnit, ExternalSemanticUnitKind.PackageTemplate, artifact.PackageId, artifact.Version, ArtifactFingerprint: artifact.ArtifactFingerprint, SpecializationEvidenceKeys: specializationEvidenceKeys.Count > 0 ? specializationEvidenceKeys : null, SpecializationEvidenceSchemaVersion: artifact.ApiMetadata.EvidenceSchemaVersion));
		}

		return new ProjectUniverse(project, artifacts, externalUnits);
	}

	private static IReadOnlyList<ResolvedPackageArtifacts> LoadExplicitLibraries(IReadOnlyList<string> libraryPaths)
	{
		var files = ExpandLibraryPaths(libraryPaths);
		var artifacts = new List<ResolvedPackageArtifacts>(files.Count);
		var identities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		foreach (var path in files)
		{
			try
			{
				using var archive = CvlArchiveReader.Read(path, allowUnsigned: true);
				var metadata = PackageMetadata.Read(archive);

				if (identities.TryGetValue(metadata.PackageId, out var existingVersion)
					&& !string.Equals(existingVersion, metadata.Version, StringComparison.Ordinal))
				{
					throw new InvalidOperationException(
						$"Library paths contain multiple versions of '{metadata.PackageId}': '{existingVersion}' and '{metadata.Version}'.");
				}

				identities[metadata.PackageId] = metadata.Version;
				var apiMetadata = PackageApiMetadata.Read(archive);
				// An API-only archive (no slices/bitcode) contributes declarations but no precompiled
				// ABI, so its types are laid out by this compiler. Only archives that carry native
				// implementation slices must pass the package layout revision gate.
				var hasPrecompiledSlice = archive.Manifest.Slices.Any(slice => slice.Sector2.Length > 0 || slice.Sector3.Length > 0);
				var structLayouts = hasPrecompiledSlice
					? apiMetadata.ResolveStructLayouts(TargetTriple.HostTriple(), IntPtr.Size)
					: new Dictionary<string, StructLayoutPlan>(StringComparer.Ordinal);
				var unionLayouts = hasPrecompiledSlice
					? apiMetadata.ResolveUnionLayouts(TargetTriple.HostTriple(), IntPtr.Size)
					: new Dictionary<string, UnionLayoutPlan>(StringComparer.Ordinal);
				var templateUnits = PackageTemplateSource.Read(archive, metadata.PackageId, metadata.Version);
				artifacts.Add(new ResolvedPackageArtifacts(
					PackageId: metadata.PackageId,
					Version: metadata.Version,
					NativeObjectPath: null,
					BitcodePath: null,
					ApiMetadata: apiMetadata,
					NativeLibraries: apiMetadata.NativeLibraries,
					TemplateUnits: templateUnits,
					SourceFallbackUnits: [],
					UsesSourceFallback: false,
					StructLayouts: structLayouts,
					ArtifactFingerprint: Convert.ToHexStringLower(archive.MerkleRootHash))
				{
					UnionLayouts = unionLayouts
				});
			}
			catch (CvlFormatException ex)
			{
				throw new PackageException(
					ex.Code,
					$"Explicit library '{path}' failed archive verification.",
					ex.Detail);
			}
		}

		return artifacts;
	}

	private static IReadOnlyList<string> ExpandLibraryPaths(IReadOnlyList<string> libraryPaths)
	{
		var files = new SortedSet<string>(
			OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		foreach (var entry in libraryPaths)
		{
			if (string.IsNullOrWhiteSpace(entry))
				continue;

			var fullPath = Path.GetFullPath(entry);
			if (File.Exists(fullPath))
			{
				if (!string.Equals(Path.GetExtension(fullPath), ".cvlib", StringComparison.OrdinalIgnoreCase))
					throw new ArgumentException($"Library path '{entry}' is not a .cvlib file.", nameof(libraryPaths));
				files.Add(fullPath);
				continue;
			}

			if (Directory.Exists(fullPath))
			{
				foreach (var cvlib in Directory.GetFiles(fullPath, "*.cvlib", SearchOption.TopDirectoryOnly))
					files.Add(Path.GetFullPath(cvlib));
				continue;
			}

			throw new FileNotFoundException($"Library path '{entry}' does not exist.", fullPath);
		}

		return files.ToArray();
	}

	private static (ProjectManifest Manifest, LockFile LockFile)? TryResolvePackageState(string inputPath)
	{
		if (File.Exists(inputPath) && inputPath.EndsWith(".cvl", StringComparison.OrdinalIgnoreCase))
			return null;

		ProjectManifest manifest;
		try
		{
			manifest = ProjectManifest.Load(inputPath);
		}
		catch (FileNotFoundException)
		{
			return null;
		}
		catch (PackageException ex) when (ex.Code is PackageDiagnosticIds.MissingPackageId or PackageDiagnosticIds.MissingVersion)
		{
			return null;
		}

		if (manifest.Dependencies.Count == 0)
			return null;

		var lockPath = LockFile.GetPath(manifest);
		if (!File.Exists(lockPath))
		{
			throw new PackageException(
				PackageDiagnosticIds.LockOutOfSync,
				"cvolo.lock.json is missing; run 'cvolo restore' or build/run without '--no-restore'.");
		}

		var lockFile = LockFile.Read(lockPath);
		if (!PackageLockValidator.Validate(manifest, lockFile, out var message))
		{
			throw new PackageException(
				PackageDiagnosticIds.LockOutOfSync,
				$"{message} Run 'cvolo restore' or build/run without '--no-restore'.");
		}

		return (manifest, lockFile);
	}
}
