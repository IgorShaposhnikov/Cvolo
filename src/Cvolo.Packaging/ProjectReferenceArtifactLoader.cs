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
	public static IReadOnlyList<ResolvedPackageArtifacts> Load(
		string pathOrDirectory,
		string configuration = BuildOutputLayout.DefaultConfiguration,
		bool requireVerifiedModule = false,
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
				throw new InvalidOperationException($"ProjectReference '{node.ProjectPath}' must be a library project to be consumed as a build artifact.");

			var artifactPath = LibraryBuildPipeline.GetOutputPath(manifest, configuration, triple);
			if (!File.Exists(artifactPath))
				throw new FileNotFoundException(
					$"ProjectReference artifact '{artifactPath}' is missing. Build the referenced project first.",
					artifactPath);

			artifacts.Add(LoadArtifact(manifest, artifactPath, extractionRoot, requireVerifiedModule, triple, effectivePointerBytes));
		}

		return artifacts;
	}

	private static ResolvedPackageArtifacts LoadArtifact(ProjectManifest manifest, string artifactPath, string extractionRoot,
		bool requireVerifiedModule, string triple, int pointerBytes)
	{
		try
		{
			// Normal developer library builds are intentionally unsigned. Structural and Merkle
			// verification still run here; only the all-zero signature block is permitted.
			using var archive = CvlArchiveReader.Read(artifactPath, allowUnsigned: true);
			PackageBackendCompatibility.Validate(archive, manifest.PackageId, manifest.Version,
				$"Rebuild referenced project '{manifest.ProjectPath}' with the current compiler.");
			if (requireVerifiedModule)
				ProjectReferenceBuildPipeline.ValidateVerifiedArtifact(archive, artifactPath, manifest);

			var slice = archive.Manifest.Slices.SingleOrDefault(entry =>
				string.Equals(entry.Triple, triple, StringComparison.Ordinal));
			if (slice is null || slice.Sector3.Length == 0 || archive.Sectors.Count < 3)
			{
				throw new PackageException(
					PackageDiagnosticIds.BitcodeUnavailable,
					$"ProjectReference '{manifest.PackageId}' has no Sector 3 bitcode for host triple '{triple}'.",
					$"Rebuild '{manifest.ProjectPath}' for the current host before building its consumer.");
			}

			var metadata = PackageMetadata.Read(archive);
			if (!string.Equals(metadata.PackageId, manifest.PackageId, StringComparison.OrdinalIgnoreCase)
				|| !string.Equals(metadata.Version, manifest.Version, StringComparison.Ordinal))
			{
				throw new InvalidOperationException($"ProjectReference '{manifest.PackageId}@{manifest.Version}' contains an artifact for '{metadata.PackageId}@{metadata.Version}'. Rebuild the referenced project.");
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
			var bitcodeFingerprint = VerifiedPackageSlice.Extract(archive, sectorIndex: 2, slice.Sector3, bitcodePath, manifest.PackageId, manifest.Version, "Sector 3 bitcode");

			string? objectPath = null;
			string? objectFingerprint = null;
			if (slice.Sector2.Length > 0 && archive.Sectors.Count >= 2)
			{
				var extension = OperatingSystem.IsWindows() ? ".obj" : ".o";
				objectPath = Path.Combine(packageDirectory, manifest.OutputName + extension);
				objectFingerprint = VerifiedPackageSlice.Extract(archive, sectorIndex: 1, slice.Sector2, objectPath, manifest.PackageId, manifest.Version, "Sector 2 native object");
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
				Authorization = ResolvedPackageArtifacts.CaptureAuthorization(manifest.PackageId, manifest.Version, projectKey, bitcodeFingerprint, triple, apiMetadata, pointerBytes)
			};
		}
		catch (CvlFormatException ex)
		{
			throw new PackageException(
				ex.Code,
				$"ProjectReference artifact '{artifactPath}' failed archive verification.",
				ex.Detail);
		}
	}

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
			var filePath = Path.GetFullPath(Path.Combine(sourceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
			sourceFiles.Add(new PackageSourceFile(packageId, version, relativePath, filePath, sourceFile.Source));
		}

		return sourceFiles;
	}

	private static string Sanitize(string value)
	{
		foreach (var invalid in Path.GetInvalidFileNameChars())
			value = value.Replace(invalid, '_');
		return value;
	}
}
