using System.Text.RegularExpressions;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;

namespace Cvolo.Benchmarks;

/// <summary>
/// BenchmarkDotNet compares Cvolo against Rust across optimization levels and
/// TBAA on/off. BenchmarkDotNet automatically determines the number of warm-up
/// and measurement iterations (typically dozens to a few hundred attempts) to
/// reach statistically stable timings, so no hand-rolled loop count is needed.
/// </summary>
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[MemoryDiagnoser]
[Config(typeof(Config))]
public class BenchmarkSuite
{
	/// <summary>
	/// BenchmarkDotNet configuration that exports GitHub-flavored Markdown results.
	/// </summary>
	private class Config : ManualConfig
	{
		/// <summary>
		/// Registers the Markdown exporter and artifact directory.
		/// </summary>
		public Config()
		{
			AddExporter(MarkdownExporter.GitHub);
			WithArtifactsPath(Path.Combine(AppContext.BaseDirectory, "BenchmarkDotNet.Artifacts"));
		}
	}

	/// <summary>
	/// Benchmark root directory containing the scenario sources.
	/// </summary>
	private static readonly string _baseDir = Toolchains.Root;

	/// <summary>
	/// Runs the scalar-loop Cvolo benchmark at O0 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("ScalarLoop")]
	public string ScalarLoop_Cvolo_O0_Tbaa()
	{
		return RunCvolo(Scenario("ScalarLoop"), "O0", false);
	}

	/// <summary>
	/// Runs the scalar-loop Cvolo benchmark at O0 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("ScalarLoop")]
	public string ScalarLoop_Cvolo_O0_NoTbaa()
	{
		return RunCvolo(Scenario("ScalarLoop"), "O0", true);
	}

	/// <summary>
	/// Runs the scalar-loop Cvolo benchmark at O2 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("ScalarLoop")]
	public string ScalarLoop_Cvolo_O2_Tbaa()
	{
		return RunCvolo(Scenario("ScalarLoop"), "O2", false);
	}

	/// <summary>
	/// Runs the scalar-loop Cvolo benchmark at O2 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("ScalarLoop")]
	public string ScalarLoop_Cvolo_O2_NoTbaa()
	{
		return RunCvolo(Scenario("ScalarLoop"), "O2", true);
	}

	/// <summary>
	/// Runs the scalar-loop Cvolo benchmark at O3 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("ScalarLoop")]
	public string ScalarLoop_Cvolo_O3_Tbaa()
	{
		return RunCvolo(Scenario("ScalarLoop"), "O3", false);
	}

	/// <summary>
	/// Runs the scalar-loop Cvolo benchmark at O3 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("ScalarLoop")]
	public string ScalarLoop_Cvolo_O3_NoTbaa()
	{
		return RunCvolo(Scenario("ScalarLoop"), "O3", true);
	}

	/// <summary>
	/// Runs the scalar-loop Rust benchmark at O3.
	/// </summary>
	[Benchmark, BenchmarkCategory("ScalarLoop")]
	public string ScalarLoop_Rust_O3()
	{
		return RunRust(Scenario("ScalarLoop"));
	}

	/// <summary>
	/// Runs the matrix-sum Cvolo benchmark at O0.
	/// </summary>
	[Benchmark, BenchmarkCategory("MatrixSum")]
	public string MatrixSum_Cvolo_O0()
	{
		return RunCvolo(Scenario("MatrixSum"), "O0", false);
	}

	/// <summary>
	/// Runs the matrix-sum Cvolo benchmark at O2 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("MatrixSum")]
	public string MatrixSum_Cvolo_O2_Tbaa()
	{
		return RunCvolo(Scenario("MatrixSum"), "O2", false);
	}

	/// <summary>
	/// Runs the matrix-sum Cvolo benchmark at O2 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("MatrixSum")]
	public string MatrixSum_Cvolo_O2_NoTbaa()
	{
		return RunCvolo(Scenario("MatrixSum"), "O2", true);
	}

	/// <summary>
	/// Runs the matrix-sum Cvolo benchmark at O3 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("MatrixSum")]
	public string MatrixSum_Cvolo_O3_Tbaa()
	{
		return RunCvolo(Scenario("MatrixSum"), "O3", false);
	}

	/// <summary>
	/// Runs the matrix-sum Cvolo benchmark at O3 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("MatrixSum")]
	public string MatrixSum_Cvolo_O3_NoTbaa()
	{
		return RunCvolo(Scenario("MatrixSum"), "O3", true);
	}

	/// <summary>
	/// Runs the matrix-sum Rust benchmark at O3.
	/// </summary>
	[Benchmark, BenchmarkCategory("MatrixSum")]
	public string MatrixSum_Rust_O3()
	{
		return RunRust(Scenario("MatrixSum"));
	}

	/// <summary>
	/// Runs the linked-list Cvolo benchmark at O0.
	/// </summary>
	[Benchmark, BenchmarkCategory("LinkedList")]
	public string LinkedList_Cvolo_O0()
	{
		return RunCvolo(Scenario("LinkedList"), "O0", false);
	}

	/// <summary>
	/// Runs the linked-list Cvolo benchmark at O2 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("LinkedList")]
	public string LinkedList_Cvolo_O2_Tbaa()
	{
		return RunCvolo(Scenario("LinkedList"), "O2", false);
	}

	/// <summary>
	/// Runs the linked-list Cvolo benchmark at O2 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("LinkedList")]
	public string LinkedList_Cvolo_O2_NoTbaa()
	{
		return RunCvolo(Scenario("LinkedList"), "O2", true);
	}

	/// <summary>
	/// Runs the linked-list Cvolo benchmark at O3 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("LinkedList")]
	public string LinkedList_Cvolo_O3_Tbaa()
	{
		return RunCvolo(Scenario("LinkedList"), "O3", false);
	}

	/// <summary>
	/// Runs the linked-list Cvolo benchmark at O3 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("LinkedList")]
	public string LinkedList_Cvolo_O3_NoTbaa()
	{
		return RunCvolo(Scenario("LinkedList"), "O3", true);
	}

	/// <summary>
	/// Runs the linked-list Rust benchmark at O3.
	/// </summary>
	[Benchmark, BenchmarkCategory("LinkedList")]
	public string LinkedList_Rust_O3()
	{
		return RunRust(Scenario("LinkedList"));
	}

	/// <summary>
	/// Runs the ring-buffer Cvolo benchmark at O2 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("RingBuffer")]
	public string RingBuffer_Cvolo_O2_Tbaa()
	{
		return RunCvolo(Scenario("RingBuffer"), "O2", false);
	}

	/// <summary>
	/// Runs the ring-buffer Cvolo benchmark at O2 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("RingBuffer")]
	public string RingBuffer_Cvolo_O2_NoTbaa()
	{
		return RunCvolo(Scenario("RingBuffer"), "O2", true);
	}

	/// <summary>
	/// Runs the ring-buffer Cvolo benchmark at O3 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("RingBuffer")]
	public string RingBuffer_Cvolo_O3_Tbaa()
	{
		return RunCvolo(Scenario("RingBuffer"), "O3", false);
	}

	/// <summary>
	/// Runs the ring-buffer Cvolo benchmark at O3 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("RingBuffer")]
	public string RingBuffer_Cvolo_O3_NoTbaa()
	{
		return RunCvolo(Scenario("RingBuffer"), "O3", true);
	}

	/// <summary>
	/// Runs the ring-buffer Rust benchmark at O3.
	/// </summary>
	[Benchmark, BenchmarkCategory("RingBuffer")]
	public string RingBuffer_Rust_O3()
	{
		return RunRust(Scenario("RingBuffer"));
	}

	/// <summary>
	/// Runs the n-body Cvolo benchmark at O0.
	/// </summary>
	[Benchmark, BenchmarkCategory("Nbody")]
	public string NBody_Cvolo_O0()
	{
		return RunCvolo(Scenario("Nbody"), "O0", false);
	}

	/// <summary>
	/// Runs the n-body Cvolo benchmark at O3.
	/// </summary>
	[Benchmark, BenchmarkCategory("Nbody")]
	public string NBody_Cvolo_O3()
	{
		return RunCvolo(Scenario("Nbody"), "O3", false);
	}

	/// <summary>
	/// Runs the n-body Rust benchmark at O3.
	/// </summary>
	[Benchmark, BenchmarkCategory("Nbody")]
	public string NBody_Rust_O3()
	{
		return RunRust(Scenario("Nbody"));
	}

	/// <summary>
	/// Runs the pointer-mix Cvolo benchmark at O3 with TBAA enabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("PtrMix")]
	public string PtrMix_Cvolo_O3_Tbaa()
	{
		return RunCvolo(Scenario("PtrMix"), "O3", false);
	}

	/// <summary>
	/// Runs the pointer-mix Cvolo benchmark at O3 with TBAA disabled.
	/// </summary>
	[Benchmark, BenchmarkCategory("PtrMix")]
	public string PtrMix_Cvolo_O3_NoTbaa()
	{
		return RunCvolo(Scenario("PtrMix"), "O3", true);
	}

	/// <summary>
	/// Runs the pointer-mix Rust benchmark at O3.
	/// </summary>
	[Benchmark, BenchmarkCategory("PtrMix")]
	public string PtrMix_Rust_O3()
	{
		return RunRust(Scenario("PtrMix"));
	}

	/// <summary>
	/// Looks up a scenario by its catalog name.
	/// </summary>
	/// <param name="name">Scenario name to find.</param>
	/// <returns>
	/// The matching scenario.
	/// </returns>
	private static Scenario Scenario(string name)
	{
		return ScenarioCatalog.All.First(scenario => scenario.Name == name);
	}

	/// <summary>
	/// Builds and runs a Cvolo scenario, then validates its output.
	/// </summary>
	/// <param name="scenario">Scenario to execute.</param>
	/// <param name="optimization">Optimization level passed to the compiler.</param>
	/// <param name="noTbaa">Whether TBAA metadata is disabled.</param>
	/// <returns>
	/// Standard output from the scenario executable.
	/// </returns>
	private static string RunCvolo(Scenario scenario, string optimization, bool noTbaa)
	{
		var executable = Toolchains.BuildCvolo(_baseDir, scenario, optimization, noTbaa);
		var standardOutput = Toolchains.RunExe(_baseDir, scenario, executable);
		AssertAnswer(scenario, standardOutput);

		return standardOutput;
	}

	/// <summary>
	/// Builds and runs a Rust scenario, then validates its output.
	/// </summary>
	/// <param name="scenario">Scenario to execute.</param>
	/// <returns>
	/// Standard output from the scenario executable.
	/// </returns>
	private static string RunRust(Scenario scenario)
	{
		var executable = Toolchains.BuildRust(_baseDir, scenario);
		var standardOutput = Toolchains.RunExe(_baseDir, scenario, executable);
		AssertAnswer(scenario, standardOutput);

		return standardOutput;
	}

	/// <summary>
	/// Checks that scenario output contains the expected answer checksum.
	/// </summary>
	/// <param name="scenario">Scenario whose expected answer is validated.</param>
	/// <param name="standardOutput">Standard output produced by the scenario executable.</param>
	private static void AssertAnswer(Scenario scenario, string standardOutput)
	{
		var match = Regex.Match(standardOutput, @"Answer:\s*(-?\d+)");
		if (!match.Success || match.Groups[1].Value != scenario.Expected)
		{
			var failureMessage = $"{scenario.Name}: expected 'Answer: {scenario.Expected}', got '{standardOutput}'";

			throw new InvalidOperationException(failureMessage);
		}
	}
}
