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

		var variant = new Dictionary<QueryCacheMode, WorkEvidence>();
		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var result = Measure(baseline, mainId, libId, main, library, mode);
			output.WriteLine($"{mode}: revisions={Revisions}, live_revisions={Revisions}, elapsed_ms={result.ElapsedMilliseconds:F3}, allocated_bytes={result.AllocatedBytes}, retained_heap_delta_bytes={result.RetainedBytes}, query_retained_bytes={result.QueryRetainedBytes}, computations={result.Computations}, reuses={result.Reuses}, hits={result.Hits}, entries={result.Entries}, evictions={result.Evictions}, layout_computations={result.LayoutComputations}, layout_reuses={result.LayoutReuses}");
			if (mode == QueryCacheMode.Warm)
				Assert.True(result.LayoutReuses > 0);
			else
				Assert.Equal(0L, result.Reuses);

			if (mode == QueryCacheMode.Uncached)
				Assert.Equal(0, result.Entries);

			Assert.True(result.QueryRetainedBytes > 0);
			variant[mode] = result.Evidence;
		}

		// Disabled observation must leave the measured work and reuse profile unchanged.
		var disabledObserver = new DisabledMeasurementObserver();
		var disabledProject = CvoloWorkspace.Create(disabledObserver).OpenProject(fixture.ProjectFilePath);
		var disabledBaseline = disabledProject.InitialSnapshot;
		var disabledMainId = disabledProject.GetDocumentId("Main.cvl");
		var disabledLibId = disabledProject.GetDocumentId("Lib.cvl");
		Assert.Equal(4L, disabledBaseline.GetTypeLayoutBySubject(disabledMainId, "QueryMeasureHeader")!.Size);
		Assert.Empty(disabledBaseline.GetDocument(disabledMainId).GetDiagnostics());
		foreach (var mode in new[] { QueryCacheMode.Warm, QueryCacheMode.Cold, QueryCacheMode.Uncached })
		{
			var neutral = Measure(disabledBaseline, disabledMainId, disabledLibId, main, library, mode);
			output.WriteLine($"disabled-observer/{mode}: revisions={Revisions}, live_revisions={Revisions}, elapsed_ms={neutral.ElapsedMilliseconds:F3}, allocated_bytes={neutral.AllocatedBytes}, retained_heap_delta_bytes={neutral.RetainedBytes}, query_retained_bytes={neutral.QueryRetainedBytes}, computations={neutral.Computations}, reuses={neutral.Reuses}, hits={neutral.Hits}, entries={neutral.Entries}, evictions={neutral.Evictions}, layout_computations={neutral.LayoutComputations}, layout_reuses={neutral.LayoutReuses}");
			Assert.Equal(variant[mode], neutral.Evidence);
		}

		Assert.Equal(0, disabledObserver.EmitCount);
		Assert.True(disabledObserver.GateChecks > 0);
		disabledProject.Dispose();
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
			statistics.Sum(value => value.RetainedBytes),
			statistics.Sum(value => value.Computations), statistics.Sum(value => value.Reuses),
			statistics.Sum(value => value.Hits), statistics.Sum(value => value.Entries), statistics.Sum(value => value.Evictions),
			layouts.Sum(value => value.Computations), layouts.Sum(value => value.Reuses),
			new WorkEvidence(statistics.Sum(value => value.Computations), statistics.Sum(value => value.Reuses),
				statistics.Sum(value => value.Hits), statistics.Sum(value => value.Entries), statistics.Sum(value => value.Evictions),
				layouts.Sum(value => value.Computations), layouts.Sum(value => value.Reuses)));
		foreach (var snapshot in retained)
			snapshot.Dispose();
		GC.KeepAlive(retained);
		return result;
	}

	private sealed record WorkEvidence(long Computations, long Reuses, long Hits, int Entries, long Evictions,
		long LayoutComputations, long LayoutReuses);

	private sealed record Measurement(double ElapsedMilliseconds, long AllocatedBytes, long RetainedBytes, long QueryRetainedBytes,
		long Computations, long Reuses, long Hits, int Entries, long Evictions, long LayoutComputations, long LayoutReuses,
		WorkEvidence Evidence);

	private sealed class DisabledMeasurementObserver : Cvolo.Observability.Abstractions.ICompilerObserver
	{
		public int GateChecks { get; private set; }
		public int EmitCount { get; private set; }

		public bool IsEnabled(Cvolo.Observability.Abstractions.CompilerEventKind kind, Cvolo.Observability.Abstractions.DiagnosticDetail detail)
		{
			GateChecks++;
			return false;
		}

		public Cvolo.Observability.Abstractions.IOperationScope BeginOperation(in Cvolo.Observability.Abstractions.OperationStart start)
		{
			return Cvolo.Observability.Abstractions.NoopCompilerObserver.Instance.BeginOperation(start);
		}

		public void Emit(in Cvolo.Observability.Abstractions.CompilerEvent value)
		{
			EmitCount++;
			throw new InvalidOperationException("disabled observer sink");
		}

		public void EmitLifecycle(in Cvolo.Observability.Abstractions.CompilerEvent value)
		{
			EmitCount++;
			throw new InvalidOperationException("disabled observer lifecycle");
		}
	}
}
