using System.Text.Json;
using Blake3;
using Cvolo.Core.Packages;

namespace Cvolo.Packaging;

/// <summary>
/// Describes one package archive available in a local feed.
/// </summary>
/// <param name="Id">The package identifier declared by the archive.</param>
/// <param name="Version">The package version text declared by the archive.</param>
/// <param name="Hash">The expected blake3 content hash of the archive.</param>
/// <param name="File">The archive file name or relative path as stored in the feed entry.</param>
/// <param name="FullPath">The resolved absolute path of the archive file.</param>
/// <param name="Dependencies">The package dependencies declared by the archive metadata.</param>
public sealed record LocalFeedPackage(string Id, string Version, string Hash, string File, string FullPath, IReadOnlyList<PackageReference> Dependencies);

/// <summary>
/// Loads and queries a local package feed from an index file or a directory of .cvlib archives.
/// </summary>
public sealed class LocalFeed
{
	/// <summary>
	/// The buffer size used when streaming archive files into the blake3 hasher.
	/// </summary>
	private const int HashBufferSize = 81920;

	/// <summary>
	/// The loaded package entries exposed by the feed.
	/// </summary>
	private readonly List<LocalFeedPackage> _packages;

	/// <summary>
	/// Creates a feed over an already loaded package list.
	/// </summary>
	/// <param name="rootPath">The absolute root directory that package paths are resolved against.</param>
	/// <param name="packages">The ordered package entries exposed by the feed.</param>
	private LocalFeed(string rootPath, List<LocalFeedPackage> packages)
	{
		RootPath = rootPath;
		_packages = packages;
	}

	/// <summary>
	/// Gets the absolute root directory of the feed.
	/// </summary>
	public string RootPath { get; }

	/// <summary>
	/// Gets the package entries in the feed.
	/// </summary>
	public IReadOnlyList<LocalFeedPackage> Packages
	{
		get => _packages;
	}

	/// <summary>
	/// Loads a local feed from an explicit file:// source or directory path.
	/// </summary>
	/// <param name="source">The feed source path or file:// URI.</param>
	/// <param name="projectDirectory">The project directory used to resolve relative source paths.</param>
	/// <returns>
	/// The loaded feed with either indexed or scanned package entries.
	/// </returns>
	public static LocalFeed Load(string source, string projectDirectory)
	{
		var path = source.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? source[7..] : source;
		var root = Path.GetFullPath(path, projectDirectory);
		if (!Directory.Exists(root))
			throw new DirectoryNotFoundException($"Local feed '{root}' does not exist.");

		var indexPath = Path.Combine(root, "index.json");
		if (File.Exists(indexPath))
			return new LocalFeed(root, ReadIndex(root, indexPath));

		var packages = Directory.GetFiles(root, "*.cvlib", SearchOption.TopDirectoryOnly)
			.Select(ReadArchiveEntry)
			.OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
			.ThenBy(package => SemanticVersion.Parse(package.Version))
			.ToList();

		return new LocalFeed(root, packages);
	}

	/// <summary>
	/// Finds the highest-version package entry matching the identifier and version range.
	/// </summary>
	/// <param name="id">The package identifier to match case-insensitively.</param>
	/// <param name="range">The version range that candidate versions must satisfy.</param>
	/// <returns>
	/// The best matching package entry, or <see langword="null"/> when none matches.
	/// </returns>
	public LocalFeedPackage? FindBest(string id, string range)
	{
		var parsedRange = VersionRange.Parse(range);

		return _packages
			.Where(package => string.Equals(package.Id, id, StringComparison.OrdinalIgnoreCase))
			.Select(package => (Package: package, Version: SemanticVersion.Parse(package.Version)))
			.Where(candidate => parsedRange.Allows(candidate.Version))
			.OrderByDescending(candidate => candidate.Version)
			.Select(candidate => candidate.Package)
			.FirstOrDefault();
	}

	/// <summary>
	/// Reads the feed index and loads every package entry it references.
	/// </summary>
	/// <param name="root">The absolute feed root used to confine archive paths.</param>
	/// <param name="indexPath">The path of the index.json file to read.</param>
	/// <returns>
	/// The validated package entries listed by the index.
	/// </returns>
	private static List<LocalFeedPackage> ReadIndex(string root, string indexPath)
	{
		var index = JsonSerializer.Deserialize<FeedIndex>(
			File.ReadAllText(indexPath),
			new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
			?? throw new InvalidDataException("Invalid feed index.");
		if (!string.Equals(index.Format, "cvolo.feed.v1", StringComparison.Ordinal))
			throw new InvalidDataException("Unsupported feed index format.");

		return index.Packages
			.Select(entry => ReadIndexPackage(root, entry))
			.ToList();
	}

	/// <summary>
	/// Validates and loads one package entry referenced by the feed index.
	/// </summary>
	/// <param name="root">The absolute feed root used to confine archive paths.</param>
	/// <param name="entry">The index entry to verify against the archive contents.</param>
	/// <returns>
	/// The loaded package entry with its resolved absolute path and dependencies.
	/// </returns>
	private static LocalFeedPackage ReadIndexPackage(string root, FeedIndexPackage entry)
	{
		var fullPath = Path.GetFullPath(entry.File, root);
		if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException($"Feed package '{entry.File}' escapes the feed directory.");

		using var archive = CvlArchiveReader.Read(fullPath, verifySignature: false);
		var metadata = PackageMetadata.Read(archive);
		if (!string.Equals(entry.Id, metadata.PackageId, StringComparison.OrdinalIgnoreCase) || entry.Version != metadata.Version)
		{
			var message = $"Feed index entry '{entry.Id}@{entry.Version}' does not match archive '{metadata.PackageId}@{metadata.Version}'.";

			throw new PackageException(PackageDiagnosticIds.PackageIdMismatch, message);
		}

		var hash = ComputeHash(fullPath);
		if (!string.Equals(entry.Hash, hash, StringComparison.OrdinalIgnoreCase))
		{
			var message = $"Feed index hash for '{entry.Id}@{entry.Version}' does not match archive content.";

			throw new PackageException(PackageDiagnosticIds.CachedContentMismatch, message);
		}

		return new LocalFeedPackage(entry.Id, entry.Version, entry.Hash, entry.File, fullPath, metadata.Dependencies);
	}

	/// <summary>
	/// Loads one archive directly from the feed directory when no index file exists.
	/// </summary>
	/// <param name="path">The absolute path of the .cvlib archive to read.</param>
	/// <returns>
	/// The package entry built from the archive metadata.
	/// </returns>
	private static LocalFeedPackage ReadArchiveEntry(string path)
	{
		using var archive = CvlArchiveReader.Read(path, verifySignature: false);
		var metadata = PackageMetadata.Read(archive);

		return new LocalFeedPackage(
			metadata.PackageId,
			metadata.Version,
			ComputeHash(path),
			Path.GetFileName(path),
			path,
			metadata.Dependencies);
	}

	/// <summary>
	/// Computes the blake3 content hash used by feed entries and lock files.
	/// </summary>
	/// <param name="path">The path of the file to hash.</param>
	/// <returns>
	/// The lowercase hexadecimal hash prefixed with <c>blake3:</c>.
	/// </returns>
	public static string ComputeHash(string path)
	{
		using var stream = File.OpenRead(path);
		using var hasher = Hasher.New();
		var buffer = new byte[HashBufferSize];

		while (true)
		{
			var count = stream.Read(buffer);
			if (count == 0)
				break;

			hasher.Update(buffer.AsSpan(0, count));
		}

		return "blake3:" + Convert.ToHexStringLower(hasher.Finalize().AsSpan());
	}

	/// <summary>
	/// Represents the JSON index file stored in a local feed.
	/// </summary>
	/// <param name="Format">The feed index format identifier.</param>
	/// <param name="Packages">The package entries listed in the index.</param>
	private sealed record FeedIndex(string Format, IReadOnlyList<FeedIndexPackage> Packages);

	/// <summary>
	/// Represents one package entry stored in the feed index file.
	/// </summary>
	/// <param name="Id">The package identifier.</param>
	/// <param name="Version">The package version text.</param>
	/// <param name="Hash">The expected blake3 content hash.</param>
	/// <param name="File">The archive path relative to the feed root.</param>
	private sealed record FeedIndexPackage(string Id, string Version, string Hash, string File);
}
