using System.Text.Json;

namespace Cvolo.Packaging;

/// <summary>
/// Result of restoring the package graph for a project.
/// </summary>
/// <param name="LockFilePath">
/// Path of the lock file used for the restore.
/// </param>
/// <param name="LockFileUpdated">
/// <see langword="true"/> when the lock file was resolved and rewritten; otherwise <see langword="false"/>.
/// </param>
/// <param name="InstalledPackages">
/// Number of packages installed from feed files during the restore.
/// </param>
/// <param name="CachedPackages">
/// Number of packages already available in the local cache.
/// </param>
public sealed record RestoreResult(
	string LockFilePath,
	bool LockFileUpdated,
	int InstalledPackages,
	int CachedPackages);

/// <summary>
/// Restores the package graph declared by a project. An existing in-sync lock file is
/// authoritative; a missing or out-of-sync lock file is resolved again from configured
/// local feeds and rewritten before packages are installed into the local cache.
/// </summary>
/// <param name="installer">
/// Installer used to populate the local package cache from verified package artifacts.
/// </param>
public sealed class PackageRestoreService(PackageInstaller installer)
{
	/// <summary>
	/// Restores the package graph described by the manifest and returns the install counts.
	/// </summary>
	/// <param name="manifest">
	/// Project manifest whose dependencies are restored.
	/// </param>
	/// <returns>
	/// The lock file path, update flag, and install counts for the restore.
	/// </returns>
	public RestoreResult Restore(ProjectManifest manifest)
	{
		ArgumentNullException.ThrowIfNull(manifest);

		var lockPath = LockFile.GetPath(manifest);
		var lockFileUpdated = false;
		LockFile lockFile;

		if (File.Exists(lockPath))
		{
			lockFile = LockFile.Read(lockPath);

			if (!PackageLockValidator.Validate(manifest, lockFile, out _))
			{
				lockFile = ResolveAndWriteLock(manifest, lockPath);
				lockFileUpdated = true;
			}
		}
		else
		{
			lockFile = ResolveAndWriteLock(manifest, lockPath);
			lockFileUpdated = true;
		}

		var (installed, cached) = InstallLockedPackages(manifest, lockFile);

		return new RestoreResult(lockPath, lockFileUpdated, installed, cached);
	}

	/// <summary>
	/// Resolves the dependency graph from configured feeds and writes the resulting lock file.
	/// </summary>
	/// <param name="manifest">
	/// Project manifest whose dependencies are resolved.
	/// </param>
	/// <param name="lockPath">
	/// Destination path of the lock file to write.
	/// </param>
	/// <returns>
	/// The newly written lock file.
	/// </returns>
	private static LockFile ResolveAndWriteLock(ProjectManifest manifest, string lockPath)
	{
		var feeds = LoadConfiguredFeeds(manifest).ToList();
		var graph = new DependencyResolver().Resolve(manifest, feeds);
		var lockFile = DependencyResolver.ToLockFile(graph);
		lockFile.Write(lockPath);

		return lockFile;
	}

	/// <summary>
	/// Installs every locked package from the local cache or the feeds recorded by the lock file.
	/// </summary>
	/// <param name="manifest">
	/// Project manifest providing the project directory for feed resolution.
	/// </param>
	/// <param name="lockFile">
	/// Lock file whose package entries are installed.
	/// </param>
	/// <returns>
	/// Counts of packages installed from feeds and packages served from the cache.
	/// </returns>
	private (int Installed, int Cached) InstallLockedPackages(ProjectManifest manifest, LockFile lockFile)
	{
		List<LocalFeed>? lockedFeeds = null;
		var installedCount = 0;
		var cachedCount = 0;

		foreach (var package in lockFile.Packages.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase))
		{
			if (installer.IsInstalled(package.Key, package.Value.Resolved))
			{
				var cached = installer.InstallFromCache(package.Key, package.Value.Resolved);
				if (!string.Equals(cached.ContentHash, package.Value.ContentHash, StringComparison.OrdinalIgnoreCase))
				{
					var message = $"Cached package '{package.Key}@{package.Value.Resolved}' does not match cvolo.lock.json.";

					throw new PackageException(PackageDiagnosticIds.CachedContentMismatch, message);
				}

				cachedCount++;

				continue;
			}

			lockedFeeds ??= lockFile.Sources
				.Select(source => LocalFeed.Load(source, manifest.ProjectDirectory))
				.ToList();

			var feedPackage = lockedFeeds
				.Select(feed => feed.FindBest(package.Key, package.Value.Resolved))
				.FirstOrDefault(candidate => candidate is not null);
			if (feedPackage is null)
			{
				var message = $"Package '{package.Key}@{package.Value.Resolved}' was not found in the feeds recorded by cvolo.lock.json.";

				throw new PackageException(PackageDiagnosticIds.VersionConflict, message);
			}

			if (!string.Equals(feedPackage.Hash, package.Value.ContentHash, StringComparison.OrdinalIgnoreCase))
			{
				var message = $"Package '{package.Key}@{package.Value.Resolved}' feed content does not match cvolo.lock.json.";

				throw new PackageException(PackageDiagnosticIds.CachedContentMismatch, message);
			}

			installer.InstallFromFile(feedPackage.FullPath);
			installedCount++;
		}

		return (installedCount, cachedCount);
	}

	/// <summary>
	/// Enumerates the local feeds configured explicitly on the manifest and in the user source list.
	/// </summary>
	/// <param name="manifest">
	/// Project manifest providing the configured local feed.
	/// </param>
	/// <returns>
	/// A lazy sequence of configured local feeds.
	/// </returns>
	private static IEnumerable<LocalFeed> LoadConfiguredFeeds(ProjectManifest manifest)
	{
		if (!string.IsNullOrWhiteSpace(manifest.LocalFeed))
		{
			yield return LocalFeed.Load(manifest.LocalFeed, manifest.ProjectDirectory);
		}

		var globalSourcesPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cvolo", "sources.json");
		if (!File.Exists(globalSourcesPath))
			yield break;

		var configuredSources = JsonSerializer.Deserialize<string[]>(File.ReadAllText(globalSourcesPath)) ?? [];

		foreach (var source in configuredSources)
		{
			yield return LocalFeed.Load(source, manifest.ProjectDirectory);
		}
	}
}
