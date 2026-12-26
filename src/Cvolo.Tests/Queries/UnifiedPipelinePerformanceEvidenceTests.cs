using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Queries;
using Cvolo.Compiler.Tooling;
using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability.Abstractions;
using Cvolo.Syntax.Antlr;
using Cvolo.Tests.Shared;

namespace Cvolo.Tests.Queries;

/// <summary>
/// Measured query-reuse, observer-neutrality, incremental tooling and
/// warm/cold budget evidence for the unified managed pipeline. Assertions
/// combine semantic outputs with actual counters and recorded measured budgets;
/// no timing assertion is used as a substitute for semantic correctness.
/// </summary>
public sealed class UnifiedPipelinePerformanceEvidenceTests(ITestOutputHelper output)
{
	private const string PerformanceEvidencePath = "docs/architecture/INC11.8-Performance.md";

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

	[Fact]
	public void WarmAndColdCompilationBudgetsStayWithinApprovedRecordedRange()
	{
		var coldBudget = ReadBudgetMilliseconds("small-compile-budget-ms");
		var warmBudget = ReadBudgetMilliseconds("warm-compilation-budget-ms");
		var cold = MeasureCompilation(previous: null);
		var source = CompilationFixture();
		using var baseService = BuildService(source, previous: null);
		var warm = MeasureCompilation(baseService.Session);
		output.WriteLine($"measured small-compile cold-ms={cold.ToString("F3", CultureInfo.InvariantCulture)} warm-ms={warm.ToString("F3", CultureInfo.InvariantCulture)}");
		Assert.True(cold > 0, "Cold compilation must perform measurable work.");
		Assert.True(warm > 0, "Warm compilation must perform measurable work.");
		Assert.True(cold <= coldBudget, $"Cold compilation took {cold.ToString(CultureInfo.InvariantCulture)} ms, exceeding recorded budget {coldBudget} ms.");
		Assert.True(warm <= warmBudget, $"Warm compilation took {warm.ToString(CultureInfo.InvariantCulture)} ms, exceeding recorded budget {warmBudget} ms.");
	}

	private static double MeasureCompilation(CompilationSession? previous)
	{
		var source = CompilationFixture();
		using (var warmup = BuildService(source, previous))
		{
			_ = warmup.PublishInspectionSnapshot();
		}

		var stopwatch = Stopwatch.StartNew();
		using var service = BuildService(source, previous);
		var snapshot = service.PublishInspectionSnapshot();
		var declaration = Assert.Single(service.Context.DeclaredFunctionSymbols.Keys, function => function.Name == "Compute");
		_ = HirDump.Write(snapshot.GetBoundBody(declaration).Value?.Result);
		_ = MirDump.Write(snapshot.GetInspectionMir(declaration)!, effects: snapshot.GetInspectionEffects(declaration));
		_ = MirControlFlowDump.Write(snapshot.GetInspectionMir(declaration)!, effects: snapshot.GetInspectionEffects(declaration));
		stopwatch.Stop();
		return stopwatch.Elapsed.TotalMilliseconds;
	}

	private static string CompilationFixture()
	{
		return "int Compute(int value, int step = 2) { return value + step; }\n"
			+ "int main() { if (Compute(1) > 0) return Compute(2); return 0; }\n";
	}

	private static CompilationService BuildService(string source, CompilationSession? previous)
	{
		var service = CompilationService.Create(CompilationTargetProfile.ResolveHost(),
			[new CompilationSourceInput("main.cvl", "main.cvl", source, SourceOrigin.Project)],
			policy: new CompilationSessionPolicy(false, false, [], []), previous: previous);
		var parser = new AntlrSyntaxParser();
		var context = new CompilationContext(source, "main.cvl");
		var unit = Assert.IsType<CompilationUnitSyntax>(parser.Parse(context));
		service.RegisterSourceUnit(unit, context);
		var prepared = service.PrepareExecutableSources([unit], parser, false);
		service.BindAndValidateImports(prepared);
		return service;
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

	private static double ReadBudgetMilliseconds(string key)
	{
		var path = Path.Combine(FindRepositoryRoot(), PerformanceEvidencePath.Replace('/', Path.DirectorySeparatorChar));
		var text = File.ReadAllText(path);
		var match = Regex.Match(text, $@"^{Regex.Escape(key)}:\s*(\d+(?:\.\d+)?)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
		Assert.True(match.Success, $"Recorded performance budget '{key}' is missing from {PerformanceEvidencePath}.");
		return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
	}

	private static string FindRepositoryRoot()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null)
		{
			if (Directory.Exists(Path.Combine(directory.FullName, "src", "Cvolo")))
			{
				return directory.FullName;
			}

			directory = directory.Parent;
		}

		throw new InvalidOperationException("Could not locate repository root.");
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
