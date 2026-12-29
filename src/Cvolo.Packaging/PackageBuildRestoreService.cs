using System.Xml;
using System.Xml.Linq;

namespace Cvolo.Packaging;

/// <summary>
/// Bridges normal build/run commands with package restore. Direct source-file
/// compilations and projects without PackageReference entries keep their existing
/// compiler-only behavior; package projects are restored before the build graph is
/// fingerprinted or compilation starts.
/// </summary>
/// <param name="restoreService">
/// Package restore service invoked when the build target requires restore.
/// </param>
public sealed class PackageBuildRestoreService(PackageRestoreService restoreService)
{
	/// <summary>
	/// Restores packages when the target is a package project and restore was not disabled.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// Source file, project file, or directory passed to the build or run command.
	/// </param>
	/// <param name="noRestore">
	/// <see langword="true"/> when the caller explicitly disabled package restore.
	/// </param>
	/// <returns>
	/// The restore result when restore ran; otherwise <see langword="null"/>.
	/// </returns>
	public RestoreResult? RestoreIfRequired(string pathOrDirectory, bool noRestore)
	{
		if (noRestore || IsDirectSourceFile(pathOrDirectory))
			return null;

		var projectPath = FindProjectFile(pathOrDirectory);
		if (projectPath is null || !HasPackageReferences(projectPath))
			return null;

		return restoreService.Restore(ProjectManifest.Load(projectPath));
	}

	/// <summary>
	/// Checks whether the path names a direct Cvolo source file rather than a project target.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// Path passed to the build or run command.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the path is an existing .cvl source file; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsDirectSourceFile(string pathOrDirectory)
	{
		if (!File.Exists(pathOrDirectory))
			return false;

		return string.Equals(Path.GetExtension(pathOrDirectory), ".cvl", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Resolves the single project file represented by the command path.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// Project file path or directory containing one .cvlproj file.
	/// </param>
	/// <returns>
	/// The full project file path, or <see langword="null"/> when no project file exists.
	/// </returns>
	private static string? FindProjectFile(string pathOrDirectory)
	{
		if (File.Exists(pathOrDirectory))
		{
			if (string.Equals(Path.GetExtension(pathOrDirectory), ".cvlproj", StringComparison.OrdinalIgnoreCase))
				return Path.GetFullPath(pathOrDirectory);
		}

		if (!Directory.Exists(pathOrDirectory))
			return null;

		var candidates = Directory.GetFiles(Path.GetFullPath(pathOrDirectory), "*.cvlproj", SearchOption.TopDirectoryOnly);
		if (candidates.Length > 1)
		{
			var message = $"Multiple .cvlproj files found in '{pathOrDirectory}'. Pass the project file explicitly.";

			throw new InvalidOperationException(message);
		}

		return candidates.SingleOrDefault();
	}

	/// <summary>
	/// Checks whether the project file declares at least one PackageReference entry.
	/// </summary>
	/// <param name="projectPath">
	/// Project file path whose XML content is inspected.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the project contains a PackageReference element; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasPackageReferences(string projectPath)
	{
		try
		{
			return XDocument.Load(projectPath).Descendants("PackageReference").Any();
		}
		catch (Exception ex) when (ex is IOException or XmlException or InvalidDataException)
		{
			var message = $"Cannot inspect package references in '{Path.GetFileName(projectPath)}'.";

			throw new PackageException(PackageDiagnosticIds.LockOutOfSync, message, ex.Message);
		}
	}
}
