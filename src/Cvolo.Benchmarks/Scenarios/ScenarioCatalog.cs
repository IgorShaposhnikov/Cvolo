namespace Cvolo.Benchmarks;

/// <summary>
/// One paired benchmark program: Cvolo source, structurally equivalent Rust source, and expected checksum.
/// </summary>
/// <param name="Name">Scenario name used for source files and build folders.</param>
/// <param name="Expected">Expected process output checksum for correctness checks.</param>
/// <param name="SkipO0">Whether the scenario has no O0 variant to benchmark.</param>
internal sealed record Scenario(string Name, string Expected, bool SkipO0 = false)
{
	/// <summary>
	/// Cvolo source file name for this scenario.
	/// </summary>
	public string CvlFileName => $"{Name}.cvl";

	/// <summary>
	/// Rust source file name for this scenario.
	/// </summary>
	public string RustFileName => "src.rs";
}

/// <summary>
/// The scenario catalog.
/// </summary>
internal static class ScenarioCatalog
{
	/// <summary>
	/// All available benchmark scenarios.
	/// </summary>
	public static readonly Scenario[] All =
	{
		new("ScalarLoop", "805032704"),
		new("MatrixSum", "1044480000"),
		new("LinkedList", "49995000"),
		new("RingBuffer", "1499850000", SkipO0: true),
		new("Nbody", "19999"),
		new("PtrMix", "805032704"),
	};
}

/// <summary>
/// On-disk layout of the scenario inputs (mirrored to the build output by the csproj).
/// </summary>
internal static class ScenarioPaths
{
	/// <summary>
	/// Returns the scenario directory under the benchmark root.
	/// </summary>
	/// <param name="baseDir">Benchmark root directory.</param>
	/// <param name="scenario">Scenario whose directory is resolved.</param>
	/// <returns>
	/// Full path to the scenario directory.
	/// </returns>
	public static string Directory(string baseDir, Scenario scenario)
	{
		return Path.Combine(baseDir, "Scenarios", scenario.Name);
	}

	/// <summary>
	/// Returns the Cvolo source path for a scenario.
	/// </summary>
	/// <param name="baseDir">Benchmark root directory.</param>
	/// <param name="scenario">Scenario whose source path is resolved.</param>
	/// <returns>
	/// Full path to the Cvolo source file.
	/// </returns>
	public static string Cvl(string baseDir, Scenario scenario)
	{
		return Path.Combine(Directory(baseDir, scenario), scenario.CvlFileName);
	}

	/// <summary>
	/// Returns the Rust source path for a scenario.
	/// </summary>
	/// <param name="baseDir">Benchmark root directory.</param>
	/// <param name="scenario">Scenario whose source path is resolved.</param>
	/// <returns>
	/// Full path to the Rust source file.
	/// </returns>
	public static string Rust(string baseDir, Scenario scenario)
	{
		return Path.Combine(Directory(baseDir, scenario), scenario.RustFileName);
	}
}
