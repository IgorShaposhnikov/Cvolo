using System.Diagnostics;
using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;
using Cvolo.Observability.Abstractions;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Queries;

/// <summary>
/// Measured query-reuse, observer-neutrality and incremental tooling evidence
/// for the unified managed pipeline. Assertions combine semantic outputs with
/// actual counters; no timing assertion is used as a substitute for semantic
/// correctness.
/// </summary>
public sealed class UnifiedPipelinePerformanceEvidenceTests
{
	[Fact]
	public void QueryCountsAndReusesAreRecordedWithoutChangingSemantics()
	{
		var input = new QueryInput<int>("performance.input");
		var leaf = new QueryDefinition<int, int>("performance.leaf", (query, _) => query.Read(input) + 1, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("performance.root", (query, _) => query.Require(leaf, 0) + 2, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 4);
		using var first = new QuerySnapshot(inputs);
		Assert.Equal(7, first.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, first.GetFamilyStatistics("performance.root").Computations);
		Assert.Equal(1, first.GetFamilyStatistics("performance.leaf").Computations);

		using var unchanged = first.ApplyChanges(inputs);
		Assert.Equal(7, unchanged.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, unchanged.GetFamilyStatistics("performance.root").Reuses);
		Assert.Equal(1, unchanged.GetFamilyStatistics("performance.leaf").Reuses);
		Assert.Equal(0, unchanged.GetFamilyStatistics("performance.root").Computations);
		Assert.Equal(7, first.Get(root, 0, TestContext.Current.CancellationToken));

		using var changed = first.ApplyChanges(inputs.With(input, 9));
		Assert.Equal(12, changed.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, changed.GetFamilyStatistics("performance.root").Computations);
		Assert.Equal(1, changed.GetFamilyStatistics("performance.leaf").Computations);
		Assert.Equal(0, changed.GetFamilyStatistics("performance.root").Reuses);
		Assert.Equal(7, first.Get(root, 0, TestContext.Current.CancellationToken));
	}

	[Fact]
	public void ObserverEnabledAndDisabledProduceSameSemanticCounts()
	{
		var reference = RunObservedConsumer(null);
		var disabled = RunObservedConsumer(new DisabledPerformanceObserver());
		var enabled = RunObservedConsumer(new RecordingPerformanceObserver());
		Assert.Equal(reference, disabled);
		Assert.Equal(reference, enabled);
	}

	[Fact]
	public void ShuffledDemandDoesNotChangeReuseOrInvalidationCounts()
	{
		var forward = RunDemandOrder(reverse: false);
		var reverse = RunDemandOrder(reverse: true);
		Assert.Equal(forward.Results, reverse.Results);
		Assert.Equal(forward.Alpha, reverse.Alpha);
		Assert.Equal(forward.Beta, reverse.Beta);
		Assert.Equal(forward.AlphaChanged, reverse.AlphaChanged);
		Assert.Equal(forward.BetaChanged, reverse.BetaChanged);
	}

	[Fact]
	public void IncrementalToolingSnapshotReusesUnchangedLayoutAndInvalidatesChangedOverloads()
	{
		const string source =
			"struct Box { int Value; }\n" +
			"int Pick(int value) { return value; }\n" +
			"int Pick(long value) { return 0; }\n" +
			"int main() { Box box; return Pick(1); }\n";
		using var project = TestProject.FromSources([("Main.cvl", source)], tempCategory: "cvolo-performance-evidence");
		var observer = new RecordingPerformanceObserver();
		var workspace = CvoloWorkspace.Create(observer);
		var opened = workspace.OpenProject(project.ProjectFilePath);
		var snapshot = opened.InitialSnapshot;
		Assert.True(opened.TryGetDocumentId("Main.cvl", out var documentId));
		var layoutPosition = source.IndexOf("Box", StringComparison.Ordinal);
		var initialLayout = snapshot.GetTypeLayoutAtPosition(documentId, layoutPosition);
		Assert.NotNull(initialLayout);
		var initialReuses = observer.Count("layout", "reuse");
		var initialComputations = observer.Count("layout", "computed");

		var editedSource = source.Insert(source.IndexOf("int main()", StringComparison.Ordinal),
			"int Pick(short value) { return value + 1; }\n");
		var edited = snapshot.WithDocument(documentId, SourceText.From(editedSource));
		var editedLayout = edited.GetTypeLayoutAtPosition(documentId, layoutPosition);
		Assert.NotNull(editedLayout);
		Assert.Equal(initialLayout!.Size, editedLayout!.Size);
		Assert.True(observer.Count("layout", "reuse") > initialReuses,
			$"Expected unchanged layout reuse after overload edit; computed={observer.Count("layout", "computed")}, initial={initialComputations}, reuses={observer.Count("layout", "reuse")}.");
		var callPosition = editedSource.IndexOf("Pick(1)", StringComparison.Ordinal) + 1;
		var callSymbol = edited.GetDocument(documentId).GetSymbolAtPosition(callPosition);
		Assert.NotNull(callSymbol);
		var references = edited.GetReferences(callSymbol!.SymbolId);
		Assert.NotEmpty(references);
		var editedCompletions = edited.GetDocument(documentId).GetCompletions(editedSource.IndexOf("Pick(1)", StringComparison.Ordinal) + 4);
		Assert.NotNull(editedCompletions);
		Assert.NotNull(snapshot.GetTypeLayoutAtPosition(documentId, layoutPosition));
		Assert.Equal(initialLayout.Size, snapshot.GetTypeLayoutAtPosition(documentId, layoutPosition)!.Size);
	}

	private static Outcome RunObservedConsumer(ICompilerObserver? observer)
	{
		var input = new QueryInput<int>("observed.performance.input");
		var leaf = new QueryDefinition<int, int>("observed.performance.leaf", (query, _) => query.Read(input) + 1, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("observed.performance.root", (query, _) => query.Require(leaf, 0) + 2, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 4);
		using var first = new QuerySnapshot(inputs, observer: observer);
		var firstResult = first.Get(root, 0, TestContext.Current.CancellationToken);
		using var second = first.ApplyChanges(inputs);
		var secondResult = second.Get(root, 0, TestContext.Current.CancellationToken);
		return new Outcome(firstResult, secondResult, second.Statistics,
			second.GetFamilyStatistics("observed.performance.root"), second.GetFamilyStatistics("observed.performance.leaf"));
	}

	private static DemandOutcome RunDemandOrder(bool reverse)
	{
		var input = new QueryInput<int>("demand.order.input");
		var alpha = new QueryDefinition<int, int>("demand.order.alpha", (query, _) => query.Read(input) + 1, revisionIndependent: true);
		var beta = new QueryDefinition<int, int>("demand.order.beta", (query, _) => query.Read(input) + 2, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 4);
		using var first = new QuerySnapshot(inputs);
		var calls = reverse ? new[] { beta, alpha } : new[] { alpha, beta };
		var results = new List<int>();
		foreach (var query in calls)
		{
			results.Add(first.Get(query, 0, TestContext.Current.CancellationToken));
			results.Add(first.Get(query, 0, TestContext.Current.CancellationToken));
		}

		using var changed = first.ApplyChanges(inputs.With(input, 7));
		foreach (var query in calls.Reverse())
		{
			results.Add(changed.Get(query, 0, TestContext.Current.CancellationToken));
		}

		return new DemandOutcome(
			string.Join(",", results.OrderBy(value => value)),
			first.GetFamilyStatistics("demand.order.alpha"),
			first.GetFamilyStatistics("demand.order.beta"),
			changed.GetFamilyStatistics("demand.order.alpha"),
			changed.GetFamilyStatistics("demand.order.beta"));
	}

	private sealed record Outcome(int FirstResult, int SecondResult, QueryStatistics Statistics,
		QueryFamilyStatistics RootFamily, QueryFamilyStatistics LeafFamily);

	private sealed record DemandOutcome(string Results, QueryFamilyStatistics Alpha, QueryFamilyStatistics Beta,
		QueryFamilyStatistics AlphaChanged, QueryFamilyStatistics BetaChanged);

	private sealed class DisabledPerformanceObserver : ICompilerObserver
	{
		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail) => false;

		public IOperationScope BeginOperation(in OperationStart start) => throw new InvalidOperationException("disabled observer gate");

		public void Emit(in CompilerEvent value) => throw new InvalidOperationException("disabled observer sink");

		public void EmitLifecycle(in CompilerEvent value) => throw new InvalidOperationException("disabled observer lifecycle");
	}

	private sealed class RecordingPerformanceObserver : ICompilerObserver
	{
		private readonly List<(string Family, string Outcome)> _completed = [];

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail) => true;

		public IOperationScope BeginOperation(in OperationStart start) => NoopCompilerObserver.Instance.BeginOperation(start);

		public void Emit(in CompilerEvent value)
		{
			if (value.Event != "semantic.query.completed")
			{
				return;
			}

			var family = value.Attributes?.FirstOrDefault(pair => pair.Key == "family").Value;
			if (family is null)
			{
				return;
			}

			lock (_completed)
			{
				_completed.Add((family, value.Outcome ?? string.Empty));
			}
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}

		public int Count(string family, string outcome)
		{
			lock (_completed)
			{
				return _completed.Count(item => string.Equals(item.Family, family, StringComparison.Ordinal)
					&& string.Equals(item.Outcome, outcome, StringComparison.Ordinal));
			}
		}
	}
}
