using System.Diagnostics;
using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;

namespace Cvolo.Tests.Tooling;

/// <summary>
/// Reports managed workspace work and retained heap estimates for a fixed
/// sequence of real document edits. Measurements are descriptive, not
/// timing assertions or performance budgets.
/// </summary>
[CollectionDefinition("Semantic query measurements", DisableParallelization = true)]
public sealed class SemanticQueryMeasurementCollection
{
}

/// <summary>
/// Compares equivalent warm, cold and uncached consumers, holding multiple
/// live snapshots and demanding their actual layout and diagnostic results.
/// </summary>
[Collection("Semantic query measurements")]
public sealed class SemanticQueryMeasurementTests(ITestOutputHelper output)
{
	private const int Revisions = 6;
	private const int FunctionCount = 16;

	[Fact]
	public void MeasureWorkspaceRevisionWorkAndRetention()
	{
		var library = string.Join("\n", Enumerable.Range(0, FunctionCount)
			.Select(index => $"int Read{index}() {{ val int value = {index}; return value; }}"));
		const string main = "public struct QueryMeasureHeader { public int Value; } int main() { return Read0(); }";
		using var fixture = TempProject.Create(("Main.cvl", main), ("Lib.cvl", library));
		var project = CvoloWorkspace.Create().OpenProject(fixture.ProjectFilePath);
		var mainId = project.GetDocumentId("Main.cvl");
		var libId = project.GetDocumentId("Lib.cvl");

		// Warm up the managed compiler paths before collecting descriptive measurements.
		var baseline = project.InitialSnapshot;
		Assert.Equal(4L, baseline.GetTypeLayoutBySubject(mainId, "QueryMeasureHeader")!.Size);
		Assert.Empty(baseline.GetDocument(mainId).GetDiagnostics());

		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var result = Measure(baseline, mainId, libId, main, library, mode);
			output.WriteLine($"{mode}: revisions={Revisions}, elapsed_ms={result.ElapsedMilliseconds:F3}, allocated_bytes={result.AllocatedBytes}, retained_heap_delta_bytes={result.RetainedBytes}, computations={result.Computations}, reuses={result.Reuses}, hits={result.Hits}, entries={result.Entries}, evictions={result.Evictions}, layout_computations={result.LayoutComputations}, layout_reuses={result.LayoutReuses}");
			if (mode == QueryCacheMode.Warm)
				Assert.True(result.LayoutReuses > 0);
			else
				Assert.Equal(0L, result.Reuses);

			if (mode == QueryCacheMode.Uncached)
				Assert.Equal(0, result.Entries);
		}

		Assert.Equal(4L, baseline.GetTypeLayoutBySubject(mainId, "QueryMeasureHeader")!.Size);
		GC.KeepAlive(baseline);
	}

	/// <summary>
	/// Keeps the same number of live revisions in each mode. Heap deltas
	/// include the whole managed process, so they are estimates rather than
	/// exact retained bytes attributed to a query store.
	/// </summary>
	private static Measurement Measure(ProjectSnapshot baseline, DocumentId mainId, DocumentId libId, string main, string library, QueryCacheMode mode)
	{
		var retained = new List<ProjectSnapshot>(Revisions);
		var beforeHeap = GC.GetTotalMemory(forceFullCollection: true);
		var beforeAllocated = GC.GetAllocatedBytesForCurrentThread();
		var timer = Stopwatch.StartNew();
		var previous = baseline;
		for (var index = 0; index < Revisions; index++)
		{
			var current = index == Revisions - 1
				? previous.WithDocument(mainId, SourceText.From(main.Replace("int Value;", "long Value;", StringComparison.Ordinal)), mode)
				: previous.WithDocument(libId, SourceText.From(library.Replace("value = 0;", $"value = {index + 1};", StringComparison.Ordinal)), mode);
			var expectedSize = index == Revisions - 1 ? 8L : 4L;
			Assert.Equal(expectedSize, current.GetTypeLayoutBySubject(mainId, "QueryMeasureHeader")!.Size);
			Assert.Empty(current.GetDocument(mainId).GetDiagnostics());
			Assert.Empty(current.GetDocument(libId).GetDiagnostics());
			retained.Add(current);
			previous = current;
		}

		timer.Stop();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - beforeAllocated;
		var afterHeap = GC.GetTotalMemory(forceFullCollection: true);
		var statistics = retained.Select(snapshot => snapshot.SemanticQueries.Statistics).ToArray();
		var layouts = retained.Select(snapshot => snapshot.SemanticQueries.GetFamilyStatistics("layout")).ToArray();
		var result = new Measurement(timer.Elapsed.TotalMilliseconds, allocated, afterHeap - beforeHeap,
			statistics.Sum(value => value.Computations), statistics.Sum(value => value.Reuses),
			statistics.Sum(value => value.Hits), statistics.Sum(value => value.Entries), statistics.Sum(value => value.Evictions),
			layouts.Sum(value => value.Computations), layouts.Sum(value => value.Reuses));
		GC.KeepAlive(retained);
		return result;
	}

	private sealed record Measurement(double ElapsedMilliseconds, long AllocatedBytes, long RetainedBytes,
		long Computations, long Reuses, long Hits, int Entries, long Evictions, long LayoutComputations, long LayoutReuses);
}
