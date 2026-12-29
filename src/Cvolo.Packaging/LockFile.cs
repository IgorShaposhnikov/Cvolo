using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cvolo.Packaging;

/// <summary>
/// Represents the pinned resolution of one package in the lock file.
/// </summary>
/// <param name="Resolved">The resolved package version text.</param>
/// <param name="ContentHash">The expected content hash of the resolved package.</param>
/// <param name="Dependencies">The dependency version ranges keyed by package identifier.</param>
public sealed record LockedPackage(string Resolved, string ContentHash, IReadOnlyDictionary<string, string> Dependencies);

/// <summary>
/// Reads and writes the cvolo.lock.json dependency lock file.
/// </summary>
public sealed class LockFile
{
	/// <summary>
	/// The shared serializer options used for reading and writing cvolo.lock.json.
	/// </summary>
	private static readonly JsonSerializerOptions _options = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	/// <summary>
	/// Gets the lock file format version.
	/// </summary>
	public int Version { get; init; } = 1;

	/// <summary>
	/// Gets the package sources recorded in the lock file.
	/// </summary>
	public IReadOnlyList<string> Sources { get; init; } = [];

	/// <summary>
	/// Gets the pinned packages keyed by package identifier.
	/// </summary>
	public IReadOnlyDictionary<string, LockedPackage> Packages { get; init; } = new SortedDictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Gets the lock file path inside the project directory.
	/// </summary>
	/// <param name="manifest">The manifest whose project directory owns the lock file.</param>
	/// <returns>
	/// The cvolo.lock.json path for the project.
	/// </returns>
	public static string GetPath(ProjectManifest manifest)
	{
		return Path.Combine(manifest.ProjectDirectory, "cvolo.lock.json");
	}

	/// <summary>
	/// Reads and validates a cvolo.lock.json file.
	/// </summary>
	/// <param name="path">The lock file path to read.</param>
	/// <returns>
	/// The validated lock file with case-insensitive package dictionaries.
	/// </returns>
	public static LockFile Read(string path)
	{
		var lockFile = JsonSerializer.Deserialize<LockFile>(File.ReadAllText(path), _options)
			?? throw new InvalidDataException("Invalid cvolo.lock.json.");
		if (lockFile.Version != 1)
			throw new InvalidDataException($"Unsupported cvolo.lock.json version {lockFile.Version}.");

		if (lockFile.Sources is null)
			throw new InvalidDataException("cvolo.lock.json is missing sources.");

		if (lockFile.Packages is null)
			throw new InvalidDataException("cvolo.lock.json is missing packages.");

		foreach (var package in lockFile.Packages)
		{
			if (string.IsNullOrWhiteSpace(package.Key))
				throw new InvalidDataException("cvolo.lock.json contains a package with an empty id.");

			if (string.IsNullOrWhiteSpace(package.Value.Resolved))
				throw new InvalidDataException($"cvolo.lock.json package '{package.Key}' is missing resolved.");

			if (string.IsNullOrWhiteSpace(package.Value.ContentHash))
				throw new InvalidDataException($"cvolo.lock.json package '{package.Key}' is missing contentHash.");

			if (package.Value.Dependencies is null)
				throw new InvalidDataException($"cvolo.lock.json package '{package.Key}' is missing dependencies.");
		}

		return new LockFile
		{
			Version = lockFile.Version,
			Sources = lockFile.Sources.ToArray(),
			Packages = lockFile.Packages
				.ToDictionary(
					package => package.Key,
					package => new LockedPackage(
						package.Value.Resolved,
						package.Value.ContentHash,
						package.Value.Dependencies
							.ToDictionary(
								dependency => dependency.Key,
								dependency => dependency.Value,
								StringComparer.OrdinalIgnoreCase)),
					StringComparer.OrdinalIgnoreCase)
		};
	}

	/// <summary>
	/// Writes the lock file with normalized source and package ordering.
	/// </summary>
	/// <param name="path">The destination cvolo.lock.json path.</param>
	public void Write(string path)
	{
		var normalized = new LockFile
		{
			Version = Version,
			Sources = Sources
				.Order(StringComparer.Ordinal)
				.ToArray(),
			Packages = Packages
				.OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(
					package => package.Key,
					package => new LockedPackage(
						package.Value.Resolved,
						package.Value.ContentHash,
						package.Value.Dependencies
							.OrderBy(dependency => dependency.Key, StringComparer.OrdinalIgnoreCase)
							.ToDictionary(
								dependency => dependency.Key,
								dependency => dependency.Value,
								StringComparer.OrdinalIgnoreCase)),
					StringComparer.OrdinalIgnoreCase)
		};

		File.WriteAllText(path, JsonSerializer.Serialize(normalized, _options) + Environment.NewLine);
	}
}
