using Cvolo.Packaging;
using Cvolo.Projects;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Internal bridge over the shared compiler project/universe loader: resolves a project input path
/// to the same semantic universe the compiler sees (project sources + standard library +
/// ProjectReference sources + package/.cvlib API units) while keeping compiler/packaging types out
/// of the public boundary. File-backed sources become <see cref="DocumentSnapshot"/>s; package
/// units are carried separately as <see cref="ExternalSemanticUnit"/>s.
/// </summary>
internal static class CompilerProjectAdapter
{
	/// <summary>
	/// Builds the snapshot documents and the external (non-file) semantic units for
	/// <paramref name="projectPath"/> using the compiler's own universe rules.
	/// </summary>
	public static (
		IReadOnlyDictionary<DocumentId, DocumentSnapshot> Documents,
		IReadOnlyList<ExternalSemanticUnit> ExternalUnits,
		IReadOnlyList<PackageSourceDocument> PackageSources,
		IReadOnlyList<string> BaseSourceFiles,
		IReadOnlyList<ToolingPackageFailure> PackageFailures) DiscoverDocuments(
		string projectPath,
		Func<DocumentId> allocateDocumentId,
		IReadOnlyList<string>? libraryPaths = null,
		PackageCache? packageCache = null,
		IReadOnlyDictionary<string, string>? sourceOverrides = null,
		IReadOnlyDictionary<string, DocumentId>? existingDocumentIds = null,
		bool allowRestore = true,
		Func<string, string>? readText = null,
		bool allowPartialPackageAnalysis = false)
	{
		var semanticRoot = Directory.Exists(projectPath)
			? Path.GetFullPath(projectPath)
			: Path.GetDirectoryName(Path.GetFullPath(projectPath))!;

		var manifestBacked = IsManifestBackedInput(projectPath);
		var resolvedLibraryPaths = manifestBacked
			? null
			: libraryPaths?
				.Where(path => !string.IsNullOrWhiteSpace(path))
				.Select(path => Path.IsPathRooted(path)
					? Path.GetFullPath(path)
					: Path.GetFullPath(path, semanticRoot))
				.ToArray();

		var universe = ProjectUniverseLoader.Load(new ProjectUniverseRequest(
			projectPath,
			CompilerBaseDir: AppContext.BaseDirectory,
			LoadPackages: true,
			PackageCache: packageCache,
			LibraryPaths: resolvedLibraryPaths,
			RestorePackages: manifestBacked && allowRestore,
			IgnoreAncestorProject: !manifestBacked,
			SourceOverrides: sourceOverrides)
		{
			AllowPartialPackageAnalysis = manifestBacked && allowPartialPackageAnalysis
		});

		var documents = new Dictionary<DocumentId, DocumentSnapshot>();

		foreach (var file in universe.SourceFiles)
		{
			var fullPath = Path.GetFullPath(file);
			var text = sourceOverrides is not null && sourceOverrides.TryGetValue(fullPath, out var overrideText)
				? overrideText
				: (readText ?? File.ReadAllText)(fullPath);
			var sourceText = SourceText.From(text);
			var docId = existingDocumentIds is not null && existingDocumentIds.TryGetValue(fullPath, out var existing)
				? existing
				: allocateDocumentId();
			documents[docId] = new DocumentSnapshot(docId, fullPath, sourceText, null);
		}

		var packageSources = universe.PackageArtifacts
			.SelectMany(artifact => artifact.SourceFiles ?? [])
			.Select(source => new PackageSourceDocument(
				source.PackageId,
				source.Version,
				source.RelativePath,
				source.FilePath,
				source.Source))
			.ToArray();

		var failures = universe.PackageFailures
			.Select(failure => new ToolingPackageFailure(failure.PackageId, failure.Version, failure.Code, failure.Message, failure.Detail))
			.ToArray();

		return (documents, universe.ExternalUnits, packageSources, universe.Project.BaseSourceFiles, failures);
	}
	private static bool IsManifestBackedInput(string projectPath)
	{
		if (File.Exists(projectPath))
			return string.Equals(Path.GetExtension(projectPath), ".cvlproj", StringComparison.OrdinalIgnoreCase);

		if (!Directory.Exists(projectPath))
			return false;

		return Directory.GetFiles(projectPath, "*.cvlproj", SearchOption.TopDirectoryOnly).Length == 1;
	}

}