using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Loads developer-built ProjectReference .cvlib artifacts as ordinary Cvolo module inputs.
/// These artifacts bypass the package cache/lock file because their lifetime is the local
/// project graph, but they still use the same Sector 1 API metadata and Sector 3 bitcode model.
/// Metadata supplies only external interface and layout facts; the consuming compilation
/// conservatively re-admits its own MIR rather than accepting producer proof state.
/// </summary>
public static class ProjectReferenceArtifactLoader
{
	/// <summary>
	/// Loads the artifacts for every referenced project in the graph rooted at the given path.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory used to locate the root .cvlproj.
	/// </param>
	/// <param name="configuration">
	/// The build configuration used to locate referenced artifacts.
	/// </param>
	/// <param name="targetTriple">
	/// The target triple, or <see langword="null"/> to use the host triple.
	/// </param>
	/// <param name="pointerBytes">
	/// The target pointer width, or <see langword="null"/> to use the host pointer width.
	/// </param>
	/// <returns>
	/// The resolved artifacts for referenced projects, excluding the root project.
	/// </returns>
	public static IReadOnlyList<ResolvedPackageArtifacts> Load(
		string pathOrDirectory,
		string configuration = BuildOutputLayout.DefaultConfiguration,
		string? targetTriple = null,
		int? pointerBytes = null)
	{
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);
		var triple = targetTriple ?? TargetTriple.HostTriple();
		var effectivePointerBytes = pointerBytes ?? IntPtr.Size;
		var graph = ProjectGraph.Load(pathOrDirectory);
		if (graph.Nodes.Count <= 1)
			return [];

		var extractionRoot = Path.Combine(
			graph.ProjectDirectory,
			".cvolo",
			"build",
			"project-references",
			configuration);
		Directory.CreateDirectory(extractionRoot);

		var artifacts = new List<ResolvedPackageArtifacts>(graph.Nodes.Count - 1);

		foreach (var node in graph.Nodes)
		{
			if (string.Equals(node.ProjectPath, graph.RootProjectPath, StringComparison.OrdinalIgnoreCase))
				continue;

			var manifest = ProjectManifest.Load(node.ProjectPath);
			if (!manifest.IsLibrary)
			{
				var message = $"ProjectReference '{node.ProjectPath}' must be a library project to be consumed as a build artifact.";

				throw new InvalidOperationException(message);
			}

			var artifactPath = LibraryBuildPipeline.GetOutputPath(manifest, configuration, triple);
			if (!File.Exists(artifactPath))
			{
				var message = $"ProjectReference artifact '{artifactPath}' is missing. Build the referenced project first.";

				throw new FileNotFoundException(message, artifactPath);
			}

			artifacts.Add(LoadArtifact(manifest, artifactPath, extractionRoot, triple, effectivePointerBytes));
		}

		return artifacts;
	}

	/// <summary>
	/// Validates and extracts one project artifact into the local extraction directory.
	/// </summary>
	/// <param name="manifest">
	/// The referenced project manifest declaring the expected package identity.
	/// </param>
	/// <param name="artifactPath">
	/// The path of the .cvlib artifact to load.
	/// </param>
	/// <param name="extractionRoot">
	/// The directory where extracted source and bitcode files are materialized.
	/// </param>
	/// <param name="triple">
	/// The target triple whose slice must be present in the archive.
	/// </param>
	/// <param name="pointerBytes">
	/// The target pointer width used for struct and union layout resolution.
	/// </param>
	/// <returns>
	/// The resolved artifacts for the referenced project.
	/// </returns>
	private static ResolvedPackageArtifacts LoadArtifact(ProjectManifest manifest, string artifactPath, string extractionRoot,
		string triple, int pointerBytes)
	{
		try
		{
			// Normal developer library builds are intentionally unsigned. Structural and Merkle
			// verification still run here; only the all-zero signature block is permitted.
			using var archive = CvlArchiveReader.Read(artifactPath, allowUnsigned: true);
			var rebuildMessage = $"Rebuild referenced project '{manifest.ProjectPath}' with the current compiler.";
			PackageBackendCompatibility.Validate(archive, manifest.PackageId, manifest.Version, rebuildMessage);
			ProjectReferenceBuildPipeline.ValidateVerifiedArtifact(archive, artifactPath, manifest);

			var slice = archive.Manifest.Slices.SingleOrDefault(entry =>
				string.Equals(entry.Triple, triple, StringComparison.Ordinal));
			if (slice is null || slice.Sector3.Length == 0 || archive.Sectors.Count < 3)
			{
				var message = $"ProjectReference '{manifest.PackageId}' has no Sector 3 bitcode for host triple '{triple}'.";
				var suggestion = $"Rebuild '{manifest.ProjectPath}' for the current host before building its consumer.";

				throw new PackageException(
					PackageDiagnosticIds.BitcodeUnavailable,
					message,
					suggestion);
			}

			var metadata = PackageMetadata.Read(archive);
			if (HasMismatchedIdentity(metadata, manifest))
			{
				var message = $"ProjectReference '{manifest.PackageId}@{manifest.Version}' contains an artifact for '{metadata.PackageId}@{metadata.Version}'. Rebuild the referenced project.";

				throw new InvalidOperationException(message);
			}

			var apiMetadata = PackageApiMetadata.Read(archive);
			var structLayouts = apiMetadata.ResolveStructLayouts(triple, pointerBytes);
			var unionLayouts = apiMetadata.ResolveUnionLayouts(triple, pointerBytes);
			var templateUnits = PackageTemplateSource.Read(archive, manifest.PackageId, manifest.Version);
			var projectKey = Convert.ToHexStringLower(archive.MerkleRootHash);
			var packageDirectory = Path.Combine(
				extractionRoot,
				Sanitize(manifest.PackageId),
				projectKey);
			Directory.CreateDirectory(packageDirectory);
			var sourceFiles = ExtractSourceFiles(archive, manifest.PackageId, manifest.Version, packageDirectory);

			var bitcodePath = Path.Combine(packageDirectory, manifest.OutputName + ".bc");
			var bitcodeFingerprint = VerifiedPackageSlice.Extract(
				archive,
				sectorIndex: 2,
				slice.Sector3,
				bitcodePath,
				manifest.PackageId,
				manifest.Version,
				"Sector 3 bitcode");

			string? objectPath = null;
			string? objectFingerprint = null;

			if (slice.Sector2.Length > 0 && archive.Sectors.Count >= 2)
			{
				var extension = OperatingSystem.IsWindows() ? ".obj" : ".o";
				objectPath = Path.Combine(packageDirectory, manifest.OutputName + extension);
				objectFingerprint = VerifiedPackageSlice.Extract(
					archive,
					sectorIndex: 1,
					slice.Sector2,
					objectPath,
					manifest.PackageId,
					manifest.Version,
					"Sector 2 native object");
			}

			return new ResolvedPackageArtifacts(
				manifest.PackageId,
				manifest.Version,
				objectPath,
				bitcodePath,
				apiMetadata,
				apiMetadata.NativeLibraries,
				templateUnits,
				[],
				UsesSourceFallback: false,
				sourceFiles,
				structLayouts,
				projectKey)
			{
				BitcodeFingerprint = bitcodeFingerprint,
				NativeObjectFingerprint = objectFingerprint,
				UnionLayouts = unionLayouts,
				ImplementationTriple = triple,
				ImplementationPointerBytes = pointerBytes,
				Authorization = ResolvedPackageArtifacts.CaptureAuthorization(
					manifest.PackageId,
					manifest.Version,
					projectKey,
					bitcodeFingerprint,
					triple,
					apiMetadata,
					pointerBytes)
			};
		}
		catch (CvlFormatException ex)
		{
			var message = $"ProjectReference artifact '{artifactPath}' failed archive verification.";

			throw new PackageException(
				ex.Code,
				message,
				ex.Detail);
		}
	}

	/// <summary>
	/// Checks whether an archive package identity differs from the referenced project manifest identity.
	/// </summary>
	/// <param name="metadata">
	/// The package metadata read from the archive.
	/// </param>
	/// <param name="manifest">
	/// The referenced project manifest supplying the expected identity.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the package ID or version differs; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasMismatchedIdentity(PackageMetadata metadata, ProjectManifest manifest)
	{
		if (!string.Equals(metadata.PackageId, manifest.PackageId, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		return !string.Equals(metadata.Version, manifest.Version, StringComparison.Ordinal);
	}

	/// <summary>
	/// Extracts bundled source files from the archive into the package extraction directory.
	/// </summary>
	/// <param name="archive">
	/// The opened project artifact archive.
	/// </param>
	/// <param name="packageId">
	/// The package ID recorded on each extracted source file.
	/// </param>
	/// <param name="version">
	/// The package version recorded on each extracted source file.
	/// </param>
	/// <param name="packageDirectory">
	/// The package-specific extraction directory.
	/// </param>
	/// <returns>
	/// The extracted source file records.
	/// </returns>
	private static IReadOnlyList<PackageSourceFile> ExtractSourceFiles(
		CvlArchive archive,
		string packageId,
		string version,
		string packageDirectory)
	{
		var sourceFiles = new List<PackageSourceFile>();
		var sourceRoot = Path.Combine(packageDirectory, "source");
		Directory.CreateDirectory(sourceRoot);

		foreach (var sourceFile in PackageSourceBundle.Parse(archive.ReadSourceBuffer()))
		{
			var relativePath = sourceFile.RelativePath.Replace('\\', '/');
			var filePath = Path.GetFullPath(
				Path.Combine(sourceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
			sourceFiles.Add(new PackageSourceFile(packageId, version, relativePath, filePath, sourceFile.Source));
		}

		return sourceFiles;
	}

	/// <summary>
	/// Replaces characters that are not valid in file names with underscores.
	/// </summary>
	/// <param name="value">
	/// The raw identifier used as a directory name.
	/// </param>
	/// <returns>
	/// A file-system-safe directory name.
	/// </returns>
	private static string Sanitize(string value)
	{
		foreach (var invalid in Path.GetInvalidFileNameChars())
		{
			value = value.Replace(invalid, '_');
		}

		return value;
	}
}
