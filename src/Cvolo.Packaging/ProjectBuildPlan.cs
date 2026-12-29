using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cvolo.Packaging;

/// <summary>
/// Computes per-project invalidation for a dependency-first ProjectBuildGraph.
/// A node is dirty when its own inputs changed, the compiler build key changed,
/// or any referenced project is dirty. Successful root builds record every node
/// so future scheduling can identify the smallest dirty subgraph.
/// </summary>
public sealed partial class ProjectBuildPlan
{
	/// <summary>
	/// The schema version of the persisted per-project build state.
	/// </summary>
	private const int CurrentVersion = 2;

	/// <summary>
	/// Creates a build plan from the graph and its computed node decisions.
	/// </summary>
	/// <param name="graph">
	/// The dependency-first project build graph.
	/// </param>
	/// <param name="nodes">
	/// The planning decisions in dependency-first order.
	/// </param>
	private ProjectBuildPlan(ProjectBuildGraph graph, IReadOnlyList<ProjectBuildPlanNode> nodes)
	{
		Graph = graph;
		Nodes = nodes;
		Root = nodes[^1];
	}

	/// <summary>
	/// The project build graph this plan describes.
	/// </summary>
	public ProjectBuildGraph Graph { get; }

	/// <summary>
	/// The planning decisions for each graph node in dependency-first order.
	/// </summary>
	public IReadOnlyList<ProjectBuildPlanNode> Nodes { get; }

	/// <summary>
	/// The planning decision for the root project node.
	/// </summary>
	public ProjectBuildPlanNode Root { get; }

	/// <summary>
	/// The nodes whose inputs or dependencies require rebuilding.
	/// </summary>
	public IReadOnlyList<ProjectBuildPlanNode> DirtyNodes
	{
		get => Nodes
			.Where(node => node.RequiresBuild)
			.ToArray();
	}

	/// <summary>
	/// Creates a build plan by reading each project's persisted state.
	/// </summary>
	/// <param name="graph">
	/// The dependency-first project build graph.
	/// </param>
	/// <param name="buildKey">
	/// The current compiler build key.
	/// </param>
	/// <param name="configuration">
	/// The build configuration used to locate persisted state.
	/// </param>
	/// <returns>
	/// The computed build plan.
	/// </returns>
	public static ProjectBuildPlan Create(
		ProjectBuildGraph graph,
		string buildKey,
		string configuration = BuildOutputLayout.DefaultConfiguration)
	{
		ArgumentNullException.ThrowIfNull(graph);
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);

		var completed = new Dictionary<string, ProjectBuildPlanNode>(StringComparer.OrdinalIgnoreCase);
		var nodes = new List<ProjectBuildPlanNode>(graph.Nodes.Count);

		foreach (var node in graph.Nodes)
		{
			var state = ReadState(node, configuration);
			var inputChanged = IsInputChanged(state, node, buildKey);
			var dependencyChanged = IsDependencyChanged(node, completed, inputChanged, state);
			var planNode = new ProjectBuildPlanNode(node, inputChanged, dependencyChanged);
			completed.Add(node.ProjectPath, planNode);
			nodes.Add(planNode);
		}

		return new ProjectBuildPlan(graph, nodes);
	}

	/// <summary>
	/// Records a successful build for every project node in the graph.
	/// </summary>
	/// <param name="graph">
	/// The dependency-first project build graph.
	/// </param>
	/// <param name="buildKey">
	/// The compiler build key that produced the outputs.
	/// </param>
	/// <param name="configuration">
	/// The build configuration used for the successful build.
	/// </param>
	public static void RecordSuccessful(
		ProjectBuildGraph graph,
		string buildKey,
		string configuration = BuildOutputLayout.DefaultConfiguration)
	{
		ArgumentNullException.ThrowIfNull(graph);
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);

		foreach (var node in graph.Nodes)
		{
			WriteState(node, buildKey, configuration);
		}
	}

	/// <summary>
	/// Records a successful build for one project node.
	/// </summary>
	/// <param name="node">
	/// The project node built successfully.
	/// </param>
	/// <param name="buildKey">
	/// The compiler build key that produced the output.
	/// </param>
	/// <param name="configuration">
	/// The build configuration used for the successful build.
	/// </param>
	public static void RecordSuccessful(
		ProjectBuildNode node,
		string buildKey,
		string configuration = BuildOutputLayout.DefaultConfiguration)
	{
		ArgumentNullException.ThrowIfNull(node);
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);
		WriteState(node, buildKey, configuration);
	}

	/// <summary>
	/// Computes the persisted build-state path for a project directory and configuration.
	/// </summary>
	/// <param name="projectDirectory">
	/// The project directory containing the obj folder.
	/// </param>
	/// <param name="configuration">
	/// The build configuration that selects the state file folder.
	/// </param>
	/// <returns>
	/// The absolute path of the project state JSON file.
	/// </returns>
	public static string GetStatePath(
		string projectDirectory,
		string configuration = BuildOutputLayout.DefaultConfiguration)
	{
		configuration = BuildOutputLayout.NormalizeConfiguration(configuration);

		return Path.Combine(projectDirectory, "obj", configuration, "cvolo.project-state.json");
	}

	/// <summary>
	/// Checks whether persisted state indicates changed inputs or compiler build key.
	/// </summary>
	/// <param name="state">
	/// The persisted project state, or <see langword="null"/> when absent or unreadable.
	/// </param>
	/// <param name="node">
	/// The project node whose current fingerprints are compared.
	/// </param>
	/// <param name="buildKey">
	/// The current compiler build key.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when the project's own inputs changed; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsInputChanged(ProjectState? state, ProjectBuildNode node, string buildKey)
	{
		if (state is null)
		{
			return true;
		}

		if (state.Version != CurrentVersion)
		{
			return true;
		}

		if (!string.Equals(state.LocalFingerprint, node.LocalFingerprint, StringComparison.Ordinal))
		{
			return true;
		}

		return !string.Equals(state.BuildKey, buildKey, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether any referenced project is dirty or a transitive fingerprint changed.
	/// </summary>
	/// <param name="node">
	/// The project node whose references and fingerprint are checked.
	/// </param>
	/// <param name="completed">
	/// The planning decisions already computed for referenced projects.
	/// </param>
	/// <param name="inputChanged">
	/// Whether the node's own inputs changed.
	/// </param>
	/// <param name="state">
	/// The persisted project state, or <see langword="null"/> when absent or unreadable.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when a dependency forces a rebuild; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsDependencyChanged(
		ProjectBuildNode node,
		IReadOnlyDictionary<string, ProjectBuildPlanNode> completed,
		bool inputChanged,
		ProjectState? state)
	{
		if (node.ProjectReferences.Any(reference => completed[reference].RequiresBuild))
		{
			return true;
		}

		if (inputChanged)
		{
			return false;
		}

		return !string.Equals(state!.Fingerprint, node.Fingerprint, StringComparison.Ordinal);
	}

	/// <summary>
	/// Reads and deserializes the persisted build state for a project node.
	/// </summary>
	/// <param name="node">
	/// The project node whose state is read.
	/// </param>
	/// <param name="configuration">
	/// The build configuration selecting the state file folder.
	/// </param>
	/// <returns>
	/// The persisted state, or <see langword="null"/> when absent or unreadable.
	/// </returns>
	private static ProjectState? ReadState(ProjectBuildNode node, string configuration)
	{
		var statePath = GetStatePath(Path.GetDirectoryName(node.ProjectPath)!, configuration);
		if (!File.Exists(statePath))
			return null;

		try
		{
			return JsonSerializer.Deserialize(File.ReadAllText(statePath), ProjectPlanJsonContext.Default.ProjectState);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			return null;
		}
	}

	/// <summary>
	/// Writes the project build state atomically through a temporary file.
	/// </summary>
	/// <param name="node">
	/// The project node whose state is written.
	/// </param>
	/// <param name="buildKey">
	/// The compiler build key that produced the output.
	/// </param>
	/// <param name="configuration">
	/// The build configuration selecting the state file folder.
	/// </param>
	private static void WriteState(ProjectBuildNode node, string buildKey, string configuration)
	{
		var projectDirectory = Path.GetDirectoryName(node.ProjectPath)!;
		var statePath = GetStatePath(projectDirectory, configuration);
		Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
		var state = new ProjectState(CurrentVersion, node.LocalFingerprint, node.Fingerprint, buildKey);
		var json = JsonSerializer.Serialize(state, ProjectPlanJsonContext.Default.ProjectState);
		var temporaryPath = statePath + ".tmp_" + Guid.NewGuid().ToString("N");

		try
		{
			File.WriteAllText(temporaryPath, json);
			File.Move(temporaryPath, statePath, overwrite: true);
		}
		finally
		{
			if (File.Exists(temporaryPath))
			{
				File.Delete(temporaryPath);
			}
		}
	}

	/// <summary>
	/// The persisted JSON state for one project build node.
	/// </summary>
	/// <param name="Version">
	/// The schema version of the persisted build state.
	/// </param>
	/// <param name="LocalFingerprint">
	/// The fingerprint of the project's own inputs.
	/// </param>
	/// <param name="Fingerprint">
	/// The transitive fingerprint including referenced projects.
	/// </param>
	/// <param name="BuildKey">
	/// The compiler build key used when the state was recorded.
	/// </param>
	private sealed record ProjectState(
		[property: JsonPropertyName("version")] int Version,
		[property: JsonPropertyName("localFingerprint")] string LocalFingerprint,
		[property: JsonPropertyName("fingerprint")] string Fingerprint,
		[property: JsonPropertyName("buildKey")] string BuildKey);

	/// <summary>
	/// Preserves the build-state JSON contract without runtime reflection in NativeAOT.
	/// </summary>
	[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
	[JsonSerializable(typeof(ProjectState))]
	private partial class ProjectPlanJsonContext : JsonSerializerContext
	{
	}
}

/// <summary>
/// The planning decision for a single project node.
/// </summary>
/// <param name="Project">
/// The project node being planned.
/// </param>
/// <param name="InputsChanged">
/// Whether the project's own inputs or build key changed.
/// </param>
/// <param name="DependencyChanged">
/// Whether any referenced project requires rebuilding.
/// </param>
public sealed record ProjectBuildPlanNode(
	ProjectBuildNode Project,
	bool InputsChanged,
	bool DependencyChanged)
{
	/// <summary>
	/// Whether the node must be rebuilt because its own inputs or a dependency changed.
	/// </summary>
	public bool RequiresBuild => InputsChanged || DependencyChanged;
}
