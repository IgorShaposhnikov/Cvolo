namespace Cvolo.Packaging;

/// <summary>
/// Represents one package resolved to a concrete local feed archive.
/// </summary>
/// <param name="Id">The resolved package identifier.</param>
/// <param name="Version">The resolved package version text.</param>
/// <param name="ContentHash">The package content hash recorded by the feed entry.</param>
/// <param name="Path">The absolute archive path of the resolved package.</param>
/// <param name="Dependencies">The direct dependencies declared by the resolved package.</param>
public sealed record ResolvedPackage(string Id, string Version, string ContentHash, string Path, IReadOnlyList<PackageReference> Dependencies);

/// <summary>
/// Represents the complete resolved dependency graph and its package sources.
/// </summary>
/// <param name="Sources">The file:// feed source roots that supplied the packages.</param>
/// <param name="Packages">The resolved packages keyed by package identifier.</param>
public sealed record ResolvedGraph(IReadOnlyList<string> Sources, IReadOnlyDictionary<string, ResolvedPackage> Packages);

/// <summary>
/// Resolves version ranges across local feeds and builds lock-file models from the result.
/// </summary>
public sealed class DependencyResolver
{
	/// <summary>
	/// Resolves all direct and transitive dependencies declared by the project manifest.
	/// </summary>
	/// <param name="manifest">The project manifest whose dependencies seed the resolution queue.</param>
	/// <param name="feeds">The local feeds searched for matching package versions.</param>
	/// <returns>
	/// The resolved package graph and the feed source roots used to build it.
	/// </returns>
	/// <exception cref="PackageException">
	/// Thrown when a package cannot be found or its version conflicts with another requirement.
	/// </exception>
	public ResolvedGraph Resolve(ProjectManifest manifest, IEnumerable<LocalFeed> feeds)
	{
		var feedList = feeds.ToList();
		var resolved = new Dictionary<string, ResolvedPackage>(StringComparer.OrdinalIgnoreCase);
		var requirements = new Dictionary<string, List<(string Parent, string Range)>>(StringComparer.OrdinalIgnoreCase);
		var queue = new Queue<(string Id, string Range, string Parent)>();

		foreach (var dependency in manifest.Dependencies)
		{
			queue.Enqueue((dependency.Id, dependency.Version, manifest.PackageId));
		}

		while (queue.Count > 0)
		{
			var item = queue.Dequeue();
			if (!requirements.TryGetValue(item.Id, out var ranges))
			{
				ranges = [];
				requirements[item.Id] = ranges;
			}

			ranges.Add((item.Parent, item.Range));

			if (resolved.TryGetValue(item.Id, out var existing))
			{
				if (!VersionRange.Parse(item.Range).Allows(SemanticVersion.Parse(existing.Version)))
				{
					ThrowConflict(item.Id, ranges);
				}

				continue;
			}

			var parsedRange = VersionRange.Parse(item.Range);
			var selected = feedList
				.SelectMany(feed => feed.Packages)
				.Where(package => string.Equals(package.Id, item.Id, StringComparison.OrdinalIgnoreCase))
				.Select(package => (Package: package, Version: SemanticVersion.Parse(package.Version)))
				.Where(candidate => parsedRange.Allows(candidate.Version))
				.OrderByDescending(candidate => candidate.Version)
				.Select(candidate => candidate.Package)
				.FirstOrDefault();

			if (selected is null)
			{
				var message = $"Package '{item.Id}' satisfying '{item.Range}' was not found in local feeds.";

				throw new PackageException(PackageDiagnosticIds.VersionConflict, message);
			}

			foreach (var requirement in ranges)
			{
				if (!VersionRange.Parse(requirement.Range).Allows(SemanticVersion.Parse(selected.Version)))
				{
					ThrowConflict(item.Id, ranges);
				}
			}

			var package = new ResolvedPackage(selected.Id, selected.Version, selected.Hash, selected.FullPath, selected.Dependencies);
			resolved[selected.Id] = package;

			foreach (var dependency in selected.Dependencies)
			{
				queue.Enqueue((dependency.Id, dependency.Version, selected.Id));
			}
		}

		var sources = feedList
			.Select(feed => "file://" + feed.RootPath)
			.ToArray();

		return new ResolvedGraph(sources, resolved);
	}

	/// <summary>
	/// Converts a resolved graph into the lock file model.
	/// </summary>
	/// <param name="graph">The resolved graph to convert.</param>
	/// <returns>
	/// The lock file populated with sources and pinned package versions.
	/// </returns>
	public static LockFile ToLockFile(ResolvedGraph graph)
	{
		return new LockFile
		{
			Sources = graph.Sources,
			Packages = graph.Packages
				.ToDictionary(
					package => package.Key,
					package => new LockedPackage(
						package.Value.Version,
						package.Value.ContentHash,
						package.Value.Dependencies
							.ToDictionary(
								dependency => dependency.Id,
								dependency => dependency.Version,
								StringComparer.OrdinalIgnoreCase)),
					StringComparer.OrdinalIgnoreCase)
		};
	}

	/// <summary>
	/// Throws the version conflict diagnostic describing the incompatible requirements.
	/// </summary>
	/// <param name="id">The package identifier whose requirements conflict.</param>
	/// <param name="ranges">The collected parent requirements that must be checked for conflict.</param>
	private static void ThrowConflict(string id, List<(string Parent, string Range)> ranges)
	{
		var first = ranges[0];
		var second = ranges.FirstOrDefault(requirement => requirement.Range != first.Range);
		if (second == default)
		{
			second = ranges[^1];
		}

		var message = $"Version conflict: '{first.Parent}' requires '{id} {first.Range}', '{second.Parent}' requires '{id} {second.Range}'.";

		throw new PackageException(PackageDiagnosticIds.VersionConflict, message);
	}
}
