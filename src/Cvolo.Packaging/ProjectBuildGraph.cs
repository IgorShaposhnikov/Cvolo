using System.Security.Cryptography;
using System.Text;

namespace Cvolo.Packaging;

/// <summary>
/// Incremental-build fingerprints layered on top of the canonical ProjectReference graph.
/// Each node exposes both its own input fingerprint and a transitive fingerprint that folds
/// in referenced projects. The split lets the build planner distinguish a project that changed
/// directly from a project that only became dirty because one of its dependencies changed.
/// </summary>
public sealed class ProjectBuildGraph
{
	/// <summary>
	/// Creates a build graph from dependency-first nodes and the root transitive fingerprint.
	/// </summary>
	/// <param name="rootProjectPath">
	/// The absolute path of the root project file.
	/// </param>
	/// <param name="nodes">
	/// The dependency-first ordered project build nodes.
	/// </param>
	/// <param name="fingerprint">
	/// The transitive fingerprint of the root project.
	/// </param>
	private ProjectBuildGraph(string rootProjectPath, IReadOnlyList<ProjectBuildNode> nodes, string fingerprint)
	{
		RootProjectPath = rootProjectPath;
		ProjectDirectory = Path.GetDirectoryName(rootProjectPath)!;
		Nodes = nodes;
		Fingerprint = fingerprint;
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
	/// The project build nodes in dependency-first order, with the root last.
	/// </summary>
	public IReadOnlyList<ProjectBuildNode> Nodes { get; }

	/// <summary>
	/// The root project node, which is the last node in dependency-first order.
	/// </summary>
	public ProjectBuildNode Root { get; }

	/// <summary>
	/// The transitive fingerprint of the root project.
	/// </summary>
	public string Fingerprint { get; }

	/// <summary>
	/// Attempts to locate and build the project graph for the given path or directory.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory starting point.
	/// </param>
	/// <param name="graph">
	/// The loaded build graph when a project is located; otherwise <see langword="null"/>.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a project was found and loaded; otherwise <see langword="false"/>.
	/// </returns>
	public static bool TryLoad(string pathOrDirectory, out ProjectBuildGraph? graph)
	{
		graph = null;

		if (!ProjectGraph.TryLoad(pathOrDirectory, out var projectGraph))
		{
			return false;
		}

		if (projectGraph is null)
		{
			return false;
		}

		graph = FromProjectGraph(projectGraph);

		return true;
	}

	/// <summary>
	/// Locates and builds the project graph for the given path or directory.
	/// </summary>
	/// <param name="pathOrDirectory">
	/// The project file or directory starting point.
	/// </param>
	/// <returns>
	/// The loaded build graph.
	/// </returns>
	public static ProjectBuildGraph Load(string pathOrDirectory)
	{
		return FromProjectGraph(ProjectGraph.Load(pathOrDirectory));
	}

	/// <summary>
	/// Computes local and transitive fingerprints for every node in the project graph.
	/// </summary>
	/// <param name="projectGraph">
	/// The dependency-first project graph to fingerprint.
	/// </param>
	/// <returns>
	/// The fingerprinted build graph.
	/// </returns>
	private static ProjectBuildGraph FromProjectGraph(ProjectGraph projectGraph)
	{
		var rootDirectory = projectGraph.ProjectDirectory;
		var completed = new Dictionary<string, ProjectBuildNode>(StringComparer.OrdinalIgnoreCase);
		var ordered = new List<ProjectBuildNode>(projectGraph.Nodes.Count);

		foreach (var graphNode in projectGraph.Nodes)
		{
			var dependencies = graphNode.ProjectReferences
				.Select(reference => completed[reference])
				.ToArray();
			var localFingerprint = ComputeLocalFingerprint(rootDirectory, graphNode.ProjectPath, graphNode.SourceFiles);
			var fingerprint = ComputeTransitiveFingerprint(rootDirectory, graphNode.ProjectPath, localFingerprint, dependencies);
			var node = new ProjectBuildNode(
				graphNode.ProjectPath,
				graphNode.SourceFiles,
				graphNode.ProjectReferences,
				localFingerprint,
				fingerprint);
			completed.Add(graphNode.ProjectPath, node);
			ordered.Add(node);
		}

		var root = completed[projectGraph.RootProjectPath];

		return new ProjectBuildGraph(projectGraph.RootProjectPath, ordered, root.Fingerprint);
	}

	/// <summary>
	/// Computes the fingerprint of a project's own inputs, including its lock file.
	/// </summary>
	/// <param name="rootDirectory">
	/// The root project directory used to relativize input paths.
	/// </param>
	/// <param name="projectPath">
	/// The absolute path of the project file.
	/// </param>
	/// <param name="sourceFiles">
	/// The source files included in the project.
	/// </param>
	/// <returns>
	/// The SHA-256 local fingerprint.
	/// </returns>
	private static string ComputeLocalFingerprint(
		string rootDirectory,
		string projectPath,
		IReadOnlyList<string> sourceFiles)
	{
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		AppendText(hash, "cvolo-project-build-inputs-v2\n");
		AppendFile(hash, rootDirectory, projectPath);

		var lockPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "cvolo.lock.json");
		if (File.Exists(lockPath))
		{
			AppendFile(hash, rootDirectory, lockPath);
		}
		else
		{
			AppendText(hash, "lock:<none>\n");
		}

		foreach (var sourceFile in sourceFiles)
		{
			AppendFile(hash, rootDirectory, sourceFile);
		}

		return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
	}

	/// <summary>
	/// Computes the transitive fingerprint of a project from its inputs and ordered dependencies.
	/// </summary>
	/// <param name="rootDirectory">
	/// The root project directory used to relativize input paths.
	/// </param>
	/// <param name="projectPath">
	/// The absolute path of the project file.
	/// </param>
	/// <param name="localFingerprint">
	/// The local fingerprint of the project.
	/// </param>
	/// <param name="dependencies">
	/// The fingerprinted build nodes of referenced projects.
	/// </param>
	/// <returns>
	/// The SHA-256 transitive fingerprint.
	/// </returns>
	private static string ComputeTransitiveFingerprint(
		string rootDirectory,
		string projectPath,
		string localFingerprint,
		IReadOnlyList<ProjectBuildNode> dependencies)
	{
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		AppendText(hash, "cvolo-project-build-node-v2\n");
		AppendText(hash, "project:");
		AppendText(hash, Normalize(Path.GetRelativePath(rootDirectory, projectPath)));
		AppendText(hash, "\ninputs:");
		AppendText(hash, localFingerprint);
		AppendText(hash, "\n");

		var orderedDependencies = dependencies
			.OrderBy(
				dependency => Normalize(Path.GetRelativePath(rootDirectory, dependency.ProjectPath)),
				StringComparer.Ordinal);

		foreach (var dependency in orderedDependencies)
		{
			AppendText(hash, "dependency:");
			AppendText(hash, Normalize(Path.GetRelativePath(rootDirectory, dependency.ProjectPath)));
			AppendText(hash, "\n");
			AppendText(hash, dependency.Fingerprint);
			AppendText(hash, "\n");
		}

		return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
	}

	/// <summary>
	/// Appends a length-prefixed file path and its contents to the incremental hash.
	/// </summary>
	/// <param name="hash">
	/// The incremental hash being updated.
	/// </param>
	/// <param name="rootDirectory">
	/// The root project directory used to relativize the file path.
	/// </param>
	/// <param name="path">
	/// The absolute file path to hash.
	/// </param>
	private static void AppendFile(IncrementalHash hash, string rootDirectory, string path)
	{
		AppendText(hash, "file:");
		AppendText(hash, Normalize(Path.GetRelativePath(rootDirectory, path)));
		AppendText(hash, "\n");
		var bytes = File.ReadAllBytes(path);
		hash.AppendData(bytes);
		AppendText(hash, "\n");
	}

	/// <summary>
	/// Appends UTF-8 encoded text to the incremental hash.
	/// </summary>
	/// <param name="hash">
	/// The incremental hash being updated.
	/// </param>
	/// <param name="value">
	/// The text to encode and append.
	/// </param>
	private static void AppendText(IncrementalHash hash, string value)
	{
		hash.AppendData(Encoding.UTF8.GetBytes(value));
	}

	/// <summary>
	/// Normalizes path separators to forward slashes for stable fingerprints.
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
/// A project node with local and transitive incremental-build fingerprints.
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
/// <param name="LocalFingerprint">
/// The fingerprint of the project's own inputs.
/// </param>
/// <param name="Fingerprint">
/// The transitive fingerprint including referenced projects.
/// </param>
public sealed record ProjectBuildNode(
	string ProjectPath,
	IReadOnlyList<string> SourceFiles,
	IReadOnlyList<string> ProjectReferences,
	string LocalFingerprint,
	string Fingerprint);
