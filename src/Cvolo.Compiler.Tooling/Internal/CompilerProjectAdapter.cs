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
		IReadOnlyList<string> BaseSourceFiles) DiscoverDocuments(
		string projectPath,
		Func<DocumentId> allocateDocumentId,
		IReadOnlyList<string>? libraryPaths = null,
		object? packageCache = null,
		IReadOnlyDictionary<string, string>? sourceOverrides = null,
		IReadOnlyDictionary<string, DocumentId>? existingDocumentIds = null,
		bool allowRestore = true,
		Func<string, string>? readText = null)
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

		var universe = ProjectUniverseLoader.LoadWorkspace(
			projectPath,
			compilerBaseDir: AppContext.BaseDirectory,
			loadPackages: true,
			packageCache: packageCache,
			libraryPaths: resolvedLibraryPaths,
			restorePackages: manifestBacked && allowRestore,
			ignoreAncestorProject: !manifestBacked,
			sourceOverrides: sourceOverrides);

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

		var packageSources = universe.PackageSources
			.Select(source => new PackageSourceDocument(
				source.PackageId,
				source.Version,
				source.RelativePath,
				source.FilePath,
				source.Source))
			.ToArray();

		return (documents, universe.ExternalUnits, packageSources, universe.Project.BaseSourceFiles);
	}

	/// <summary>
	/// Checks whether the project input is a manifest file or a directory containing exactly one
	/// project manifest.
	/// </summary>
	/// <param name="projectPath">
	/// The project file or directory path to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the input is backed by a single project manifest; otherwise
	/// <see langword="false"/>.
	/// </returns>
	private static bool IsManifestBackedInput(string projectPath)
	{
		if (File.Exists(projectPath))
			return string.Equals(Path.GetExtension(projectPath), ".cvlproj", StringComparison.OrdinalIgnoreCase);

		if (!Directory.Exists(projectPath))
			return false;

		return Directory.GetFiles(projectPath, "*.cvlproj", SearchOption.TopDirectoryOnly).Length == 1;
	}
}
