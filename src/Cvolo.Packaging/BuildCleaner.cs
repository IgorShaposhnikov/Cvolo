namespace Cvolo.Packaging;

/// <summary>
/// Removes generated build outputs without touching package restore/extraction state.
/// When a configuration is supplied, only that configuration's bin/obj directories
/// are removed; otherwise the complete build output roots are deleted.
/// </summary>
public static class BuildCleaner
{
	/// <summary>
	/// Deletes the build output directories for a project, either all build roots or
	/// only the bin and obj directories of one configuration.
	/// </summary>
	/// <param name="projectDirectory">
	/// The project directory whose build outputs are removed. It must exist on disk.
	/// </param>
	/// <param name="configuration">
	/// The configuration to clean, or <see langword="null"/> to remove the complete build roots.
	/// </param>
	/// <returns>
	/// The paths of the directories that were deleted, in deletion order.
	/// </returns>
	public static IReadOnlyList<string> Clean(string projectDirectory, string? configuration = null)
	{
		if (string.IsNullOrWhiteSpace(projectDirectory))
			throw new ArgumentException("Project directory cannot be empty.", nameof(projectDirectory));

		var root = Path.GetFullPath(projectDirectory);
		if (!Directory.Exists(root))
			throw new DirectoryNotFoundException($"Project directory '{root}' was not found.");

		string[] targets;

		if (configuration is null)
		{
			targets = [BuildOutputLayout.GetObjRoot(root), BuildOutputLayout.GetBinRoot(root)];
		}
		else
		{
			targets = GetConfigurationTargets(root, configuration);
		}

		var deleted = new List<string>(targets.Length);

		foreach (var target in targets)
		{
			if (!Directory.Exists(target))
				continue;

			Directory.Delete(target, recursive: true);
			deleted.Add(target);
		}

		return deleted;
	}

	/// <summary>
	/// Resolves the configuration-specific obj and bin directories after normalizing
	/// the configuration name so cleanup targets the same layout used by builds.
	/// </summary>
	/// <param name="projectDirectory">
	/// The project directory containing the configuration-specific output roots.
	/// </param>
	/// <param name="configuration">
	/// The configuration name to normalize before resolving its directories.
	/// </param>
	/// <returns>
	/// The obj and bin directory paths for the normalized configuration.
	/// </returns>
	private static string[] GetConfigurationTargets(string projectDirectory, string configuration)
	{
		var normalized = BuildOutputLayout.NormalizeConfiguration(configuration);

		return
		[
			BuildOutputLayout.GetObjDirectory(projectDirectory, normalized),
			BuildOutputLayout.GetBinDirectory(projectDirectory, normalized)
		];
	}
}
