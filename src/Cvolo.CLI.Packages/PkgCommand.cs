using System.CommandLine;
using System.Text.Json;
using Cvolo.Packaging;

namespace Cvolo.CLI.Packages;

/// <summary>
/// Command that manages package references, lock files, and cached packages.
/// </summary>
public sealed class PkgCommand : Command
{
	/// <summary>
	/// Cache that stores installed packages for reuse and pruning.
	/// </summary>
	private readonly PackageCache _cache;

	/// <summary>
	/// Installer used to install packages from archives or the cache.
	/// </summary>
	private readonly PackageInstaller _installer;

	/// <summary>
	/// Resolves the current working directory for manifest and lock discovery.
	/// </summary>
	private readonly Func<string> _workingDirectory;

	/// <summary>
	/// Writer that receives command output.
	/// </summary>
	private readonly TextWriter _stdout;

	/// <summary>
	/// Writer that receives command errors and warnings.
	/// </summary>
	private readonly TextWriter _stderr;

	/// <summary>
	/// Creates a package manager command that uses the standard console streams.
	/// </summary>
	/// <param name="cache">Cache that stores installed packages.</param>
	/// <param name="installer">Installer used to install packages.</param>
	public PkgCommand(PackageCache cache, PackageInstaller installer)
		: this(cache, installer, Directory.GetCurrentDirectory, Console.Out, Console.Error)
	{
	}

	/// <summary>
	/// Creates a package manager command with explicit working-directory and output dependencies.
	/// </summary>
	/// <param name="cache">Cache that stores installed packages.</param>
	/// <param name="installer">Installer used to install packages.</param>
	/// <param name="workingDirectory">Returns the current working directory.</param>
	/// <param name="stdout">Writer that receives command output.</param>
	/// <param name="stderr">Writer that receives command errors and warnings.</param>
	public PkgCommand(
		PackageCache cache,
		PackageInstaller installer,
		Func<string> workingDirectory,
		TextWriter stdout,
		TextWriter stderr)
		: base("pkg", "Cvolo package manager.")
	{
		_cache = cache;
		_installer = installer;
		_workingDirectory = workingDirectory ?? throw new ArgumentNullException(nameof(workingDirectory));
		_stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
		_stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));
		Add(CreateInstallCommand());
		Add(CreateAddCommand());
		Add(CreateRemoveCommand());
		Add(CreateListCommand());
		Add(CreateUpdateCommand());
		Add(CreateCacheCommand());
	}

	/// <summary>
	/// Creates the install subcommand for local archives or lock-file restores.
	/// </summary>
	/// <returns>
	/// Configured install subcommand.
	/// </returns>
	private Command CreateInstallCommand()
	{
		var command = new Command("install", "Install a local .cvlib archive, or install every package from cvolo.lock.json.");
		var path = new Argument<string?>("path")
		{
			Arity = ArgumentArity.ZeroOrOne,
			Description = "Local .cvlib archive. Omit to install from cvolo.lock.json."
		};
		command.Add(path);
		command.SetAction(parseResult => Run(() => Install(parseResult)));

		return command;

		// <summary>
		// Installs one archive, or restores every locked package when no path is supplied.
		// </summary>
		void Install(ParseResult parseResult)
		{
			var value = parseResult.GetValue(path);
			if (!string.IsNullOrWhiteSpace(value))
			{
				PrintInstall(_installer.InstallFromFile(value));

				return;
			}

			var manifest = ProjectManifest.Load(_workingDirectory());
			InstallFromLock(manifest);
		}
	}

	/// <summary>
	/// Creates the add subcommand that adds a reference and installs resolved packages.
	/// </summary>
	/// <returns>
	/// Configured add subcommand.
	/// </returns>
	private Command CreateAddCommand()
	{
		var command = new Command("add", "Add a package reference, resolve, lock, and install.");
		var id = new Argument<string>("id")
		{
			Description = "Package ID."
		};
		var version = new Option<string>("--version", "*")
		{
			Description = "Version range (exact, ^, ~, 1.*, 1.2.*)."
		};
		command.Add(id);
		command.Add(version);
		command.SetAction(parseResult => Run(() => AddPackage(parseResult)));

		return command;

		// <summary>
		// Adds the package reference, reloads the manifest, and installs the resolved graph.
		// </summary>
		void AddPackage(ParseResult parseResult)
		{
			var manifest = ProjectManifest.Load(_workingDirectory());
			var packageId = parseResult.GetValue(id)!;
			var versionRange = parseResult.GetValue(version) ?? "*";
			ProjectManifestWriter.AddPackageReference(manifest, packageId, versionRange);
			manifest = ProjectManifest.Load(manifest.ProjectPath);
			ResolveWriteAndInstall(manifest);
		}
	}

	/// <summary>
	/// Creates the remove subcommand that removes a reference and rewrites the lock file.
	/// </summary>
	/// <returns>
	/// Configured remove subcommand.
	/// </returns>
	private Command CreateRemoveCommand()
	{
		var command = new Command("remove", "Remove a package reference and rewrite the lock file.");
		var id = new Argument<string>("id")
		{
			Description = "Package ID."
		};
		command.Add(id);
		command.SetAction(parseResult => Run(() => RemovePackage(parseResult)));

		return command;

		// <summary>
		// Removes the package reference and rewrites the lock file when the reference exists.
		// </summary>
		void RemovePackage(ParseResult parseResult)
		{
			var manifest = ProjectManifest.Load(_workingDirectory());
			var value = parseResult.GetValue(id)!;
			if (!ProjectManifestWriter.RemovePackageReference(manifest, value))
			{
				var missingMessage = $"Project does not reference package '{value}'.";

				throw new PackageException(PackageDiagnosticIds.PackageNotReferenced, missingMessage);
			}

			manifest = ProjectManifest.Load(manifest.ProjectPath);
			ResolveAndWriteLock(manifest);
		}
	}

	/// <summary>
	/// Creates the list subcommand that prints direct and transitive locked packages.
	/// </summary>
	/// <returns>
	/// Configured list subcommand.
	/// </returns>
	private Command CreateListCommand()
	{
		var command = new Command("list", "List direct and transitive packages from cvolo.lock.json.");
		command.SetAction(_ => Run(() => ListPackages()));

		return command;

		// <summary>
		// Prints direct dependencies and transitive packages from the validated lock file.
		// </summary>
		void ListPackages()
		{
			var manifest = ProjectManifest.Load(_workingDirectory());
			var lockFile = ReadValidatedLock(manifest);
			_stdout.WriteLine("Direct dependencies:");

			var directDependencies = manifest.Dependencies
				.OrderBy(dependency => dependency.Id, StringComparer.OrdinalIgnoreCase);

			foreach (var dependency in directDependencies)
			{
				if (lockFile.Packages.TryGetValue(dependency.Id, out var locked))
				{
					_stdout.WriteLine($"  {dependency.Id} {dependency.Version} -> {locked.Resolved}");
				}
			}

			_stdout.WriteLine("Transitive dependencies:");

			var direct = manifest.Dependencies
				.Select(dependency => dependency.Id)
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
			var transitivePackages = lockFile.Packages
				.Where(package => !direct.Contains(package.Key))
				.OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase);

			foreach (var package in transitivePackages)
			{
				_stdout.WriteLine($"  {package.Key} {package.Value.Resolved} -> {package.Value.Resolved}");
			}
		}
	}

	/// <summary>
	/// Creates the update subcommand that re-resolves dependencies and rewrites the lock file.
	/// </summary>
	/// <returns>
	/// Configured update subcommand.
	/// </returns>
	private Command CreateUpdateCommand()
	{
		var command = new Command("update", "Re-resolve dependencies and rewrite cvolo.lock.json.");
		var id = new Argument<string?>("id")
		{
			Arity = ArgumentArity.ZeroOrOne,
			Description = "Optional direct package ID to update."
		};
		command.Add(id);
		command.SetAction(parseResult => Run(() => UpdatePackages(parseResult)));

		return command;

		// <summary>
		// Validates an explicitly requested package and rewrites the resolved lock file.
		// </summary>
		void UpdatePackages(ParseResult parseResult)
		{
			var manifest = ProjectManifest.Load(_workingDirectory());
			var value = parseResult.GetValue(id);
			if (!string.IsNullOrWhiteSpace(value))
			{
				var hasReference = manifest.Dependencies
					.Any(dependency => string.Equals(dependency.Id, value, StringComparison.OrdinalIgnoreCase));
				if (!hasReference)
				{
					var missingMessage = $"Project does not reference package '{value}'.";

					throw new PackageException(PackageDiagnosticIds.PackageNotReferenced, missingMessage);
				}
			}

			ResolveWriteAndInstall(manifest);
		}
	}

	/// <summary>
	/// Creates the cache subcommand with list, prune, and clear operations.
	/// </summary>
	/// <returns>
	/// Configured cache subcommand.
	/// </returns>
	private Command CreateCacheCommand()
	{
		var command = new Command("cache", "Manage the local package cache.");
		command.Add(CreateCacheListCommand());
		command.Add(CreateCachePruneCommand());
		command.Add(CreateCacheClearCommand());

		return command;
	}

	/// <summary>
	/// Creates the cache list subcommand that prints installed packages.
	/// </summary>
	/// <returns>
	/// Configured cache list subcommand.
	/// </returns>
	private Command CreateCacheListCommand()
	{
		var command = new Command("list", "List installed packages in the local cache.");
		command.SetAction(_ => Run(() => PrintCachedPackages()));

		return command;

		// <summary>
		// Prints metadata for every readable package in the local cache.
		// </summary>
		void PrintCachedPackages()
		{
			foreach (var package in ReadCachedPackages())
			{
				_stdout.WriteLine($"{package.Metadata.PackageId} {package.Metadata.Version} {package.Metadata.ContentHash}");
			}
		}
	}

	/// <summary>
	/// Creates the cache prune subcommand that removes selected cached packages.
	/// </summary>
	/// <returns>
	/// Configured cache prune subcommand.
	/// </returns>
	private Command CreateCachePruneCommand()
	{
		var command = new Command("prune", "Remove cached packages; without --unused, removes all cached packages.");
		var unused = new Option<bool>("--unused")
		{
			Description = "Only remove packages not referenced by lock files under the current directory."
		};
		command.Add(unused);
		command.SetAction(parseResult => Run(() => PruneCachedPackages(parseResult)));

		return command;

		// <summary>
		// Removes cached packages that are not retained and refreshes affected package indexes.
		// </summary>
		void PruneCachedPackages(ParseResult parseResult)
		{
			var keep = parseResult.GetValue(unused) ? ReadLockedPackageKeys(_workingDirectory()) : [];
			var removed = 0;
			var touchedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var package in ReadCachedPackages())
			{
				var key = PackageKey(package.Metadata.PackageId, package.Metadata.Version);
				if (keep.Contains(key))
					continue;

				var parentDirectory = Path.GetDirectoryName(package.Directory)!;
				touchedParents.Add(parentDirectory);
				Directory.Delete(package.Directory, true);
				removed++;
			}

			foreach (var parent in touchedParents)
			{
				RewritePackageIndex(parent);
			}

			_stdout.WriteLine($"Removed {removed} cached package(s).");
		}
	}

	/// <summary>
	/// Creates the cache clear subcommand that removes the package cache directory.
	/// </summary>
	/// <returns>
	/// Configured cache clear subcommand.
	/// </returns>
	private Command CreateCacheClearCommand()
	{
		var command = new Command("clear", "Remove all cached packages.");
		command.SetAction(_ => Run(() => ClearCache()));

		return command;

		// <summary>
		// Deletes the package cache directory when it exists and reports completion.
		// </summary>
		void ClearCache()
		{
			var directory = Path.Combine(_cache.RootPath, "pkg");
			if (Directory.Exists(directory))
			{
				Directory.Delete(directory, true);
			}

			_stdout.WriteLine("Package cache cleared.");
		}
	}

	/// <summary>
	/// Resolves dependencies, writes the lock file, and installs each resolved package.
	/// </summary>
	/// <param name="manifest">Project manifest whose dependencies are resolved.</param>
	private void ResolveWriteAndInstall(ProjectManifest manifest)
	{
		var graph = ResolveAndWriteLock(manifest);

		foreach (var package in graph.Packages.Values.OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase))
		{
			if (_installer.IsInstalled(package.Id, package.Version))
			{
				var installed = _installer.InstallFromCache(package.Id, package.Version);
				if (!string.Equals(installed.ContentHash, package.ContentHash, StringComparison.OrdinalIgnoreCase))
				{
					var mismatchMessage = $"Cached package '{package.Id}@{package.Version}' has content hash {installed.ContentHash}, but the resolved feed now provides {package.ContentHash}. Remove/reinstall the cached package before updating the lock.";

					throw new PackageException(
						PackageDiagnosticIds.CachedContentMismatch,
						mismatchMessage);
				}

				continue;
			}

			PrintInstall(_installer.InstallFromFile(package.Path));
		}
	}

	/// <summary>
	/// Resolves dependencies for a manifest and writes the resulting lock file.
	/// </summary>
	/// <param name="manifest">Project manifest whose dependencies are resolved.</param>
	/// <returns>
	/// The resolved dependency graph.
	/// </returns>
	private ResolvedGraph ResolveAndWriteLock(ProjectManifest manifest)
	{
		var feeds = LoadFeeds(manifest).ToList();
		var graph = new DependencyResolver().Resolve(manifest, feeds);
		DependencyResolver.ToLockFile(graph).Write(LockFile.GetPath(manifest));

		return graph;
	}

	/// <summary>
	/// Installs every package recorded in the project lock file.
	/// </summary>
	/// <param name="manifest">Project manifest whose lock file is restored.</param>
	private void InstallFromLock(ProjectManifest manifest)
	{
		var lockFile = ReadValidatedLock(manifest);
		var feeds = lockFile.Sources
			.Select(source => LocalFeed.Load(source, manifest.ProjectDirectory))
			.ToList();

		foreach (var package in lockFile.Packages.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
		{
			if (_installer.IsInstalled(package.Key, package.Value.Resolved))
			{
				var installed = _installer.InstallFromCache(package.Key, package.Value.Resolved);
				if (!string.Equals(installed.ContentHash, package.Value.ContentHash, StringComparison.OrdinalIgnoreCase))
				{
					var mismatchMessage = $"Cached package '{package.Key}@{package.Value.Resolved}' does not match the lock file.";

					throw new PackageException(PackageDiagnosticIds.CachedContentMismatch, mismatchMessage);
				}

				continue;
			}

			var feedPackage = feeds
				.Select(feed => feed.FindBest(package.Key, package.Value.Resolved))
				.FirstOrDefault(found => found is not null);
			if (feedPackage is null)
			{
				var missingMessage = $"Package '{package.Key}@{package.Value.Resolved}' was not found in locked feeds.";

				throw new PackageException(PackageDiagnosticIds.VersionConflict, missingMessage);
			}

			if (!string.Equals(feedPackage.Hash, package.Value.ContentHash, StringComparison.OrdinalIgnoreCase))
			{
				var mismatchMessage = $"Package '{package.Key}@{package.Value.Resolved}' feed hash does not match the lock file.";

				throw new PackageException(PackageDiagnosticIds.CachedContentMismatch, mismatchMessage);
			}

			PrintInstall(_installer.InstallFromFile(feedPackage.FullPath));
		}
	}

	/// <summary>
	/// Reads and validates the lock file for a project manifest.
	/// </summary>
	/// <param name="manifest">Project manifest whose lock file is validated.</param>
	/// <returns>
	/// The validated lock file.
	/// </returns>
	private static LockFile ReadValidatedLock(ProjectManifest manifest)
	{
		var lockFile = LockFile.Read(LockFile.GetPath(manifest));
		if (!PackageLockValidator.Validate(manifest, lockFile, out var message))
			throw new PackageException(PackageDiagnosticIds.LockOutOfSync, message);

		return lockFile;
	}

	/// <summary>
	/// Loads the project-local and user-level feed definitions.
	/// </summary>
	/// <param name="manifest">Project manifest supplying the local feed path.</param>
	/// <returns>
	/// Local feeds discovered for the project.
	/// </returns>
	private static IEnumerable<LocalFeed> LoadFeeds(ProjectManifest manifest)
	{
		if (!string.IsNullOrWhiteSpace(manifest.LocalFeed))
		{
			yield return LocalFeed.Load(manifest.LocalFeed, manifest.ProjectDirectory);
		}

		var global = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cvolo", "sources.json");
		if (File.Exists(global))
		{
			var sources = JsonSerializer.Deserialize<string[]>(File.ReadAllText(global)) ?? [];

			foreach (var source in sources)
			{
				yield return LocalFeed.Load(source, manifest.ProjectDirectory);
			}
		}
	}

	/// <summary>
	/// Reads and validates all package metadata files from the local cache.
	/// </summary>
	/// <returns>
	/// Cached packages ordered by package ID and semantic version.
	/// </returns>
	private IReadOnlyList<(string Directory, InstalledPackageMetadata Metadata)> ReadCachedPackages()
	{
		var root = Path.Combine(_cache.RootPath, "pkg");
		if (!Directory.Exists(root))
			return [];

		var packages = new List<(string Directory, InstalledPackageMetadata Metadata)>();

		foreach (var path in Directory.GetFiles(root, ".metadata.json", SearchOption.AllDirectories))
		{
			try
			{
				var metadata = JsonSerializer.Deserialize<InstalledPackageMetadata>(File.ReadAllText(path));
				if (metadata is null)
				{
					throw new InvalidDataException("Cache metadata deserialized to null.");
				}

				PackageMetadata.ValidateIdentity(metadata.PackageId, metadata.Version);
				_ = SemanticVersion.Parse(metadata.Version);
				packages.Add((Path.GetDirectoryName(path)!, metadata));
			}
			catch (Exception ex) when (
				ex is JsonException
					or IOException
					or InvalidDataException
					or PackageException)
			{
				var malformedMessage = $"warning: skipping malformed cache metadata '{path}': {ex.Message}";
				_stderr.WriteLine(malformedMessage);
			}
		}

		return packages
			.OrderBy(package => package.Metadata.PackageId, StringComparer.OrdinalIgnoreCase)
			.ThenBy(package => SemanticVersion.Parse(package.Metadata.Version))
			.ToArray();
	}

	/// <summary>
	/// Collects package keys referenced by lock files beneath a directory.
	/// </summary>
	/// <param name="root">Root directory searched for lock files.</param>
	/// <returns>
	/// Set of locked package keys.
	/// </returns>
	private static HashSet<string> ReadLockedPackageKeys(string root)
	{
		var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var path in Directory.GetFiles(root, "cvolo.lock.json", SearchOption.AllDirectories))
		{
			foreach (var package in LockFile.Read(path).Packages)
			{
				var key = PackageKey(package.Key, package.Value.Resolved);
				keys.Add(key);
			}
		}

		return keys;
	}

	/// <summary>
	/// Builds the case-insensitive identity key for a package version.
	/// </summary>
	/// <param name="id">Package identifier.</param>
	/// <param name="version">Resolved package version.</param>
	/// <returns>
	/// Normalized package key.
	/// </returns>
	private static string PackageKey(string id, string version)
	{
		return id.ToLowerInvariant() + "@" + version;
	}

	/// <summary>
	/// Rebuilds or removes the version index for a package directory.
	/// </summary>
	/// <param name="packageDirectory">Package directory whose index is updated.</param>
	private static void RewritePackageIndex(string packageDirectory)
	{
		if (!Directory.Exists(packageDirectory))
			return;

		var versions = Directory.GetDirectories(packageDirectory)
			.Where(directory => File.Exists(Path.Combine(directory, ".metadata.json")))
			.Select(Path.GetFileName)
			.Where(version => !string.IsNullOrWhiteSpace(version))
			.Order(StringComparer.Ordinal)
			.ToArray();
		var index = Path.Combine(packageDirectory, "index.json");

		if (versions.Length == 0)
		{
			if (File.Exists(index))
			{
				File.Delete(index);
			}

			return;
		}

		var temporaryIndex = index + ".tmp";
		File.WriteAllText(temporaryIndex, JsonSerializer.Serialize(versions));
		File.Move(temporaryIndex, index, true);
	}

	/// <summary>
	/// Executes a package command action and converts failures into a failure exit code.
	/// </summary>
	/// <param name="action">Action that performs the command work.</param>
	/// <returns>
	/// Zero on success; otherwise one.
	/// </returns>
	private int Run(Action action)
	{
		try
		{
			action();

			return 0;
		}
		catch (PackageException ex)
		{
			_stderr.WriteLine($"error: {ex.Message}");

			if (ex.Detail is not null)
			{
				_stderr.WriteLine(ex.Detail);
			}

			return 1;
		}
		catch (Exception ex)
		{
			_stderr.WriteLine($"error: {ex.Message}");

			return 1;
		}
	}

	/// <summary>
	/// Prints the result of a package installation.
	/// </summary>
	/// <param name="result">Installation result to report.</param>
	private void PrintInstall(InstallResult result)
	{
		var installedMessage = result.AlreadyInstalled
			? "Already installed."
			: $"Installed {result.PackageId} {result.Version} -> {result.OutputPath}";
		_stdout.WriteLine(installedMessage);
		_stdout.WriteLine($"  Source: {result.Source}");
		_stdout.WriteLine($"  Hash:   {result.ContentHash}");

		if (result.WasUnsigned)
		{
			var warningMessage = $"warning {PackageDiagnosticIds.UnsignedWarning}: Package '{result.PackageId}@{result.Version}' is unsigned; accepted because no trusted-key policy is configured.";
			_stderr.WriteLine(warningMessage);
		}
	}
}
