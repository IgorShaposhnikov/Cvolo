using System.Xml.Linq;

namespace Cvolo.Packaging;

/// <summary>
/// Canonical dependency-first view of a .cvlproj ProjectReference graph.
/// This is the shared graph model for compilation, incremental fingerprinting,
/// and future per-project build scheduling.
/// </summary>
public sealed class ProjectGraph
{
	/// <summary>
	/// Creates a dependency-first project graph with the root node as the last element.
	/// </summary>
	/// <param name="rootProjectPath">
	/// The absolute path of the root .cvlproj file.
	/// </param>
	/// <param name="nodes">
	/// The dependency-first ordered project nodes.
	/// </param>
	private ProjectGraph(string rootProjectPath, IReadOnlyList<ProjectGraphNode> nodes)
	{
		RootProjectPath = rootProjectPath;
		ProjectDirectory = Path.GetDirectoryName(rootProjectPath)!;
		Nodes = nodes;
		Root = nodes[^1];
	}

	/// <summary>
	/// The absolute path of the root project file.
	/// </summary>
	public string RootProjectPath { get; }

	/// <summary>
	/// The directory containing the root project file.
	/// </summary>
	public string ProjectDirectory { get; }

	/// <summary>
	/// The project nodes in dependency-first order, with the root last.
	/// </summary>
	public IReadOnlyList<ProjectGraphNode> Nodes { get; }

	/// <summary>
	/// The root project node, which is the last node in dependency-first order.
	/// </summary>
	public ProjectGraphNode Root { get; }

	/// <summary>
	/// Attempts to locate and load the project graph for the given path or directory.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory starting point.
	/// </param>
	/// <param name="graph">
	/// The loaded graph when a project is located; otherwise <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a project was found and loaded; otherwise <see langword="false"/>.
	/// </returns>
	public static bool TryLoad(string pathOrDirectory, out ProjectGraph? graph)
	{
		graph = null;
		var projectPath = LocateProject(pathOrDirectory);
		if (projectPath is null)
			return false;

		graph = LoadProject(projectPath);

		return true;
	}

	/// <summary>
	/// Locates and loads the project graph for the given path or directory.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory starting point.
	/// </param>
	/// <returns>
	/// The loaded project graph.
	/// </returns>
	public static ProjectGraph Load(string pathOrDirectory)
	{
		var projectPath = LocateProject(pathOrDirectory);
		if (projectPath is null)
		{
			var message = $"Could not locate a .cvlproj for '{pathOrDirectory}'.";

			throw new FileNotFoundException(message);
		}

		return LoadProject(projectPath);
	}

	/// <summary>
	/// Loads the dependency-first graph by recursively visiting project references.
	/// </summary>
	/// <param name="rootProjectPath">
	/// The absolute path of the root project file.
	/// </param>
	/// <returns>
	/// The loaded project graph.
	/// </returns>
	private static ProjectGraph LoadProject(string rootProjectPath)
	{
		rootProjectPath = Path.GetFullPath(rootProjectPath);
		var visited = new Dictionary<string, ProjectGraphNode>(StringComparer.OrdinalIgnoreCase);
		var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var stack = new List<string>();
		var ordered = new List<ProjectGraphNode>();

		Visit(rootProjectPath);

		return new ProjectGraph(rootProjectPath, ordered);

		// <summary>
		// Recursively visits a project and its references, appending each node after its dependencies.
		// </summary>
		ProjectGraphNode Visit(string projectPath)
		{
			projectPath = Path.GetFullPath(projectPath);

			if (visited.TryGetValue(projectPath, out var existing))
				return existing;

			var isNewPath = active.Add(projectPath);
			if (!isNewPath)
			{
				var cycleStart = stack.FindIndex(path => string.Equals(path, projectPath, StringComparison.OrdinalIgnoreCase));
				var cycle = stack
					.Skip(Math.Max(0, cycleStart))
					.Append(projectPath)
					.Select(Path.GetFileNameWithoutExtension);
				var message = $"ProjectReference cycle detected: {string.Join(" -> ", cycle)}";

				throw new InvalidOperationException(message);
			}

			stack.Add(projectPath);
			var doc = XDocument.Load(projectPath);
			var projectDirectory = Path.GetDirectoryName(projectPath)!;
			var references = new List<string>();
			var referenceElements = doc.Root
				?.Elements("ItemGroup")
				.Elements("ProjectReference")
				?? [];

			foreach (var reference in referenceElements)
			{
				var include = ((string?)reference.Attribute("Include"))?.Trim();
				if (string.IsNullOrWhiteSpace(include))
					continue;

				var normalizedInclude = include
					.Replace('\\', Path.DirectorySeparatorChar)
					.Replace('/', Path.DirectorySeparatorChar);
				var referencePath = Path.GetFullPath(normalizedInclude, projectDirectory);
				if (IsMissingProjectReference(referencePath))
				{
					var message = $"ProjectReference '{include}' from '{projectPath}' was not found.";

					throw new FileNotFoundException(message, referencePath);
				}

				references.Add(referencePath);
				Visit(referencePath);
			}

			var node = new ProjectGraphNode(projectPath, EnumerateProjectSources(projectDirectory, references).ToArray(), references);
			visited.Add(projectPath, node);
			// Dependency-first because each ProjectReference is visited first.
			ordered.Add(node);
			stack.RemoveAt(stack.Count - 1);
			active.Remove(projectPath);

			return node;
		}
	}

	/// <summary>
	/// Locates the nearest project file from an explicit file, directory, or starting path.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory starting point.
	/// </param>
	/// <returns>
	/// The located project file path, or <see langword="null"/> when none is found.
	/// </returns>
	private static string? LocateProject(string pathOrDirectory)
	{
		if (string.IsNullOrWhiteSpace(pathOrDirectory))
			return null;

		var fullPath = Path.GetFullPath(pathOrDirectory);
		if (File.Exists(fullPath))
		{
			var isProjectFile = string.Equals(
				Path.GetExtension(fullPath),
				".cvlproj",
				StringComparison.OrdinalIgnoreCase);

			return isProjectFile ? fullPath : null;
		}

		if (!Directory.Exists(fullPath))
			return null;

		var candidates = Directory.GetFiles(fullPath, "*.cvlproj", SearchOption.TopDirectoryOnly);
		if (candidates.Length > 1)
		{
			var message = $"Multiple .cvlproj files found in '{pathOrDirectory}'. Pass the project file explicitly.";

			throw new InvalidOperationException(message);
		}

		return candidates.SingleOrDefault();
	}

	/// <summary>
	/// Checks whether a resolved project reference path is missing or has the wrong extension.
	/// </summary>
	/// <param name="referencePath">
	/// The resolved absolute path of the referenced project file.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the file is missing or has the wrong extension; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsMissingProjectReference(string referencePath)
	{
		if (!File.Exists(referencePath))
		{
			return true;
		}

		return !string.Equals(
			Path.GetExtension(referencePath),
			".cvlproj",
			StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Enumerates source files under the project directory excluding generated and referenced paths.
	/// </summary>
	/// <param name="projectDirectory">
	/// The project directory to search.
	/// </param>
	/// <param name="projectReferences">
	/// The resolved paths of project references whose directories are excluded.
	/// </param>
	/// <returns>
	/// The ordered absolute source file paths.
	/// </returns>
	private static IEnumerable<string> EnumerateProjectSources(string projectDirectory, IReadOnlyList<string> projectReferences)
	{
		var referenceDirectories = projectReferences
			.Select(Path.GetDirectoryName)
			.Where(referenceDirectory => !string.IsNullOrWhiteSpace(referenceDirectory))
			.Select(referenceDirectory => Path.GetFullPath(referenceDirectory!))
			.ToArray();

		return Directory.EnumerateFiles(projectDirectory, "*.*", SearchOption.AllDirectories)
			.Where(IsProjectSourceFile)
			.Where(path => !IsGeneratedPath(projectDirectory, path))
			.Where(path => !IsUnderProjectReference(path, referenceDirectories))
			.Select(Path.GetFullPath)
			.OrderBy(path => Normalize(Path.GetRelativePath(projectDirectory, path)), StringComparer.Ordinal);
	}

	/// <summary>
	/// Checks whether a file path has a Cvolo source file extension.
	/// </summary>
	/// <param name="path">
	/// The file path to inspect.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the extension is .cvl or .cv; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsProjectSourceFile(string path)
	{
		var extension = Path.GetExtension(path);
		if (string.Equals(extension, ".cvl", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		return string.Equals(extension, ".cv", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Checks whether a source path lies under one of the referenced project directories.
	/// </summary>
	/// <param name="path">
	/// The source file path to classify.
	/// </param>
	/// <param name="referenceDirectories">
	/// The absolute directories of referenced projects.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the path belongs to a referenced project; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsUnderProjectReference(string path, IReadOnlyList<string> referenceDirectories)
	{
		var fullPath = Path.GetFullPath(path);

		foreach (var referenceDirectory in referenceDirectories)
		{
			var relative = Path.GetRelativePath(referenceDirectory, fullPath);
			if (relative.Length > 0 && relative[0] != '.' && !Path.IsPathRooted(relative))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Checks whether a source path lies in a generated output directory.
	/// </summary>
	/// <param name="projectDirectory">
	/// The project directory used to form the relative path.
	/// </param>
	/// <param name="path">
	/// The source file path to classify.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the path is under bin, obj, or .cvolo; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsGeneratedPath(string projectDirectory, string path)
	{
		var relative = Normalize(Path.GetRelativePath(projectDirectory, path));
		if (relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		if (relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		return relative.StartsWith(".cvolo/", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Normalizes path separators to forward slashes for ordering.
	/// </summary>
	/// <param name="path">
	/// The path to normalize.
	/// </param>
	/// <returns>
	/// The path with backslashes replaced by forward slashes.
	/// </returns>
	private static string Normalize(string path)
	{
		return path.Replace('\\', '/');
	}
}

/// <summary>
/// A project node in a dependency-first ProjectReference graph.
/// </summary>
/// <param name="ProjectPath">
/// The absolute path of the project file.
/// </param>
/// <param name="SourceFiles">
/// The source files discovered for the project.
/// </param>
/// <param name="ProjectReferences">
/// The resolved paths of referenced projects.
/// </param>
public sealed record ProjectGraphNode(
	string ProjectPath,
	IReadOnlyList<string> SourceFiles,
	IReadOnlyList<string> ProjectReferences)
{
	/// <summary>
	/// The directory containing the project file.
	/// </summary>
	public string ProjectDirectory
	{
		get => Path.GetDirectoryName(ProjectPath)!;
	}
}
