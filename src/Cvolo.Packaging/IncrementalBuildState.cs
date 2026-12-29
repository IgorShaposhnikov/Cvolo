using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cvolo.Packaging;

/// <summary>
/// Persists the last successful project build fingerprint under obj/<configuration>.
/// The state is intentionally single-variant: changing compiler options invalidates
/// the previous state rather than risking reuse of an output produced by another variant.
/// </summary>
public static partial class IncrementalBuildState
{
	/// <summary>
	/// The current build-state JSON schema version written by <see cref="Record"/>.
	/// </summary>
	private const int CurrentVersion = 1;

	/// <summary>
	/// Checks whether the recorded build state still matches the project graph, build key, and output path.
	/// </summary>
	/// <param name="graph">The current project build graph whose fingerprint must match the recorded state.</param>
	/// <param name="buildKey">The compiler-option key that must match the recorded state.</param>
	/// <param name="outputPath">The expected output path that must match the recorded state.</param>
	/// <param name="configuration">The build configuration whose state file is inspected.</param>
	/// <returns>
	/// <see langword="true"/> when the output exists and the recorded state matches; otherwise <see langword="false"/>.
	/// </returns>
	public static bool IsUpToDate(ProjectBuildGraph graph, string buildKey, string outputPath, string configuration = BuildOutputLayout.DefaultConfiguration)
	{
		ArgumentNullException.ThrowIfNull(graph);

		if (!File.Exists(outputPath))
			return false;

		var statePath = GetStatePath(graph.ProjectDirectory, configuration);
		if (!File.Exists(statePath))
			return false;

		try
		{
			var state = JsonSerializer.Deserialize(File.ReadAllText(statePath), IncrementalStateJsonContext.Default.BuildState);
			if (state is null)
				return false;

			if (state.Version != CurrentVersion)
				return false;

			if (!string.Equals(state.Fingerprint, graph.Fingerprint, StringComparison.Ordinal))
				return false;

			if (!string.Equals(state.BuildKey, buildKey, StringComparison.Ordinal))
				return false;

			return string.Equals(
				state.OutputPath,
				NormalizeOutputPath(graph.ProjectDirectory, outputPath),
				StringComparison.OrdinalIgnoreCase);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
		{
			return false;
		}
	}

	/// <summary>
	/// Atomically records the current project build fingerprint for a successful build.
	/// </summary>
	/// <param name="graph">The current project build graph whose fingerprint is recorded.</param>
	/// <param name="buildKey">The compiler-option key associated with the build.</param>
	/// <param name="outputPath">The output path associated with the build.</param>
	/// <param name="configuration">The build configuration whose state file is written.</param>
	public static void Record(ProjectBuildGraph graph, string buildKey, string outputPath, string configuration = BuildOutputLayout.DefaultConfiguration)
	{
		ArgumentNullException.ThrowIfNull(graph);
		var statePath = GetStatePath(graph.ProjectDirectory, configuration);
		Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
		var state = new BuildState(
			CurrentVersion,
			graph.Fingerprint,
			buildKey,
			NormalizeOutputPath(graph.ProjectDirectory, outputPath));

		var json = JsonSerializer.Serialize(state, IncrementalStateJsonContext.Default.BuildState);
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
	/// Resolves the build-state file path for the project and configuration.
	/// </summary>
	/// <param name="projectDirectory">The project directory whose obj folder stores the state.</param>
	/// <param name="configuration">The build configuration whose state file path is resolved.</param>
	/// <returns>
	/// The absolute cvolo.build-state.json path for the configuration.
	/// </returns>
	public static string GetStatePath(string projectDirectory, string configuration = BuildOutputLayout.DefaultConfiguration)
	{
		return BuildOutputLayout.GetBuildStatePath(projectDirectory, configuration);
	}

	/// <summary>
	/// Normalizes an output path to a forward-slash path relative to the project directory.
	/// </summary>
	/// <param name="projectDirectory">The project directory used as the relative-path base.</param>
	/// <param name="outputPath">The output path to normalize.</param>
	/// <returns>
	/// The normalized relative path used in the build-state fingerprint.
	/// </returns>
	private static string NormalizeOutputPath(string projectDirectory, string outputPath)
	{
		var fullOutput = Path.GetFullPath(outputPath);
		var relative = Path.GetRelativePath(projectDirectory, fullOutput).Replace('\\', '/');

		return relative;
	}

	/// <summary>
	/// Stores the persisted build fingerprint and associated build identity.
	/// </summary>
	/// <param name="Version">The build-state schema version.</param>
	/// <param name="Fingerprint">The project graph fingerprint from the last successful build.</param>
	/// <param name="BuildKey">The compiler-option key from the last successful build.</param>
	/// <param name="OutputPath">The normalized output path from the last successful build.</param>
	private sealed record BuildState(
		[property: JsonPropertyName("version")] int Version,
		[property: JsonPropertyName("fingerprint")] string Fingerprint,
		[property: JsonPropertyName("buildKey")] string BuildKey,
		[property: JsonPropertyName("outputPath")] string OutputPath);

	/// <summary>
	/// Preserves the build-state JSON contract without runtime reflection in NativeAOT.
	/// </summary>
	[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
	[JsonSerializable(typeof(BuildState))]
	private partial class IncrementalStateJsonContext : JsonSerializerContext
	{
	}
}
