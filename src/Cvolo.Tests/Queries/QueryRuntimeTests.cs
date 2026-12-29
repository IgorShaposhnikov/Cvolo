using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Tests.Queries;

public sealed class QueryRuntimeTests
{
	/// <summary>
	/// Reused children must publish dependencies in the new revision and invalidate their parents later.
	/// </summary>
	[Fact]
	public void ReusedChildRetainsDependencyEdges()
	{
		var input = new QueryInput<int>("value");
		var leaf = new QueryDefinition<int, int>("leaf", (context, _) => context.Read(input), revisionIndependent: true);
		var parent = new QueryDefinition<int, int>("parent", (context, key) => context.Require(leaf, key) + 1, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 5);
		var first = new QuerySnapshot(inputs);
		Assert.Equal(5, first.Get(leaf, 0, TestContext.Current.CancellationToken));

		var second = first.ApplyChanges(inputs);
		Assert.Equal(6, second.Get(parent, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, second.Statistics.Reuses);
		Assert.Equal(input, Assert.Single(second.InspectDependencies(leaf, 0)).Key);
		Assert.Equal(leaf.Request(0), Assert.Single(second.InspectDependencies(parent, 0)).Key);

		var third = second.ApplyChanges(inputs.With(input, 9));
		Assert.Equal(10, third.Get(parent, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, third.Statistics.Computations);
		Assert.Equal(6, second.Get(parent, 0, TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// A historical dependency cycle must not reject an acyclic current revision.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ValidationCycleDoesNotBecomeSemanticCycle(bool demandFirst)
	{
		var changed = new QueryInput<bool>("changed");
		QueryDefinition<int, int> first = null!;
		var second = new QueryDefinition<int, int>("second", (context, key) =>
		{
			return context.Read(changed) ? context.Require(first, key) + 1 : 1;
		}, revisionIndependent: true);

		first = new QueryDefinition<int, int>("first", (context, key) =>
		{
			return context.Read(changed) ? 2 : context.Require(second, key) + 1;
		}, revisionIndependent: true);

		var inputs = new QueryInputs().With(changed, false);
		var old = new QuerySnapshot(inputs);
		Assert.Equal(2, old.Get(first, 0, TestContext.Current.CancellationToken));
		var current = old.ApplyChanges(inputs.With(changed, true));

		if (demandFirst)
		{
			Assert.Equal(2, current.Get(first, 0, TestContext.Current.CancellationToken));
			Assert.Equal(3, current.Get(second, 0, TestContext.Current.CancellationToken));
		}
		else
		{
			Assert.Equal(3, current.Get(second, 0, TestContext.Current.CancellationToken));
			Assert.Equal(2, current.Get(first, 0, TestContext.Current.CancellationToken));
		}

		Assert.Single(current.InspectDependencies(first, 0));
	}

	/// <summary>
	/// Cancellation and faults must leave the requested entry available for a clean retry.
	/// </summary>
	[Fact]
	public void CancelledAndFaultedQueriesCanRetry()
	{
		using var cancellation = new CancellationTokenSource();
		var attempts = 0;
		var query = new QueryDefinition<int, int>("retry", (_, _) =>
		{
			attempts++;
			if (attempts == 1)
				throw new InvalidOperationException("fault");

			if (attempts == 2)
				cancellation.Cancel();

			return 42;
		});

		var snapshot = new QuerySnapshot(new QueryInputs());
		Assert.Throws<InvalidOperationException>(() => snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Throws<OperationCanceledException>(() => snapshot.Get(query, 0, cancellation.Token));
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.Equal(42, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(42, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(3, attempts);
	}

	/// <summary>
	/// Different typed families never alias, even if their names and keys are equal.
	/// </summary>
	[Fact]
	public void FamiliesHaveDistinctIdentity()
	{
		var snapshot = new QuerySnapshot(new QueryInputs());
		var first = new QueryDefinition<int, int>("same", (_, _) => 1);
		var second = new QueryDefinition<int, int>("same", (_, _) => 2);
		Assert.Equal(1, snapshot.Get(first, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, snapshot.Get(second, 0, TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// An unresolved recursive demand does not publish a fabricated result.
	/// </summary>
	[Fact]
	public void ActualCycleDoesNotPublish()
	{
		QueryDefinition<int, int> recursive = null!;
		recursive = new QueryDefinition<int, int>("recursive", (context, key) => context.Require(recursive, key));
		var snapshot = new QuerySnapshot(new QueryInputs());

		Assert.Throws<QueryCycleException>(() => snapshot.Get(recursive, 0, TestContext.Current.CancellationToken));
		Assert.Equal(0, snapshot.Statistics.Entries);
	}

	/// <summary>
	/// Binding input changes invalidate a diamond once and replace its reverse edges.
	/// Identical current captures may validate the previous revision without inheriting stale inputs.
	/// </summary>
	[Fact]
	public void BindingInputChangesInvalidateOnlyAffectedQueries()
	{
		var input = new QueryInput<int>("binding");
		var leaf = new QueryDefinition<int, int>("leaf", (query, _) => query.Read(input), revisionIndependent: true);
		var left = new QueryDefinition<int, int>("left", (query, key) => query.Require(leaf, key) + 1, revisionIndependent: true);
		var right = new QueryDefinition<int, int>("right", (query, key) => query.Require(leaf, key) + 2, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("root", (query, key) => query.Require(left, key) + query.Require(right, key), revisionIndependent: true);
		var unrelated = new QueryDefinition<int, int>("unrelated", (_, _) => 7, revisionIndependent: true);
		var old = new QuerySnapshot(new QueryInputs());
		old.SetBindingInput(input, 5);
		Assert.Equal(13, old.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(7, old.Get(unrelated, 0, TestContext.Current.CancellationToken));

		var current = old.ApplyChanges(new QueryInputs());
		current.SetBindingInput(input, 5);
		Assert.Equal(13, current.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(4, current.Statistics.Reuses);
		Assert.Equal(7, current.Get(unrelated, 0, TestContext.Current.CancellationToken));

		current.SetBindingInput(input, 10);
		Assert.Equal(1, current.Statistics.Entries);
		Assert.Equal(23, current.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(4, current.Statistics.Computations);
		Assert.Equal(7, current.Get(unrelated, 0, TestContext.Current.CancellationToken));
		Assert.Equal(13, old.Get(root, 0, TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Expanding dependency chains exhaust a request budget without fabricating a result.
	/// A smaller independent demand remains usable after the failed request.
	/// </summary>
	[Theory]
	[InlineData(4, 100)]
	[InlineData(100, 4)]
	public void BudgetExhaustionDoesNotPoisonSnapshot(int depth, int work)
	{
		QueryDefinition<int, int> expanding = null!;
		expanding = new QueryDefinition<int, int>("expanding", (query, key) =>
			key == 0 ? 0 : query.Require(expanding, key - 1) + 1);
		var snapshot = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(depth, work));
		Assert.Throws<QueryBudgetExceededException>(() => snapshot.Get(expanding, 20, TestContext.Current.CancellationToken));
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.Equal(2, snapshot.Get(expanding, 2, TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Concurrent duplicate demands publish only one result in a revision.
	/// </summary>
	[Fact]
	public async Task ConcurrentDemandPublishesOnce()
	{
		var computations = 0;
		var definition = new QueryDefinition<int, int>("concurrent", (_, key) =>
		{
			Interlocked.Increment(ref computations);
			return key + 1;
		});
		var snapshot = new QuerySnapshot(new QueryInputs());
		var cancellation = TestContext.Current.CancellationToken;
		var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() => snapshot.Get(definition, 4, cancellation), cancellation));
		Assert.All(await Task.WhenAll(tasks), result => Assert.Equal(5, result));
		Assert.Equal(1, computations);
		Assert.Equal(1, snapshot.Statistics.Entries);
	}

	/// <summary>
	/// An evaluator cannot mutate input versions while collecting dependencies.
	/// </summary>
	[Fact]
	public void InputMutationDuringEvaluationIsRejected()
	{
		var input = new QueryInput<int>("input");
		var snapshot = new QuerySnapshot(new QueryInputs().With(input, 1));
		var invalid = new QueryDefinition<int, int>("invalid", (query, _) =>
		{
			var value = query.Read(input);
			snapshot.SetBindingInput(input, 2);
			return value;
		});
		Assert.Throws<InvalidOperationException>(() => snapshot.Get(invalid, 0, TestContext.Current.CancellationToken));
		Assert.Equal(0, snapshot.Statistics.Entries);
		var valid = new QueryDefinition<int, int>("valid", (query, _) => query.Read(input));
		Assert.Equal(1, snapshot.Get(valid, 0, TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Bounded eviction removes the oldest unreferenced dependency graphs until the retention
	/// budget is met, without changing their meaning or input versions. Surviving entries never
	/// refer to an evicted dependency stamp, and a later demand recomputes transparently.
	/// </summary>
	[Fact]
	public void RetentionLimitEvictsCompletedGraphsWithoutChangingResults()
	{
		var input = new QueryInput<int>("retained");
		var child = new QueryDefinition<int, int>("retention.child", (query, key) => query.Read(input) + key, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("retention.root", (query, key) => query.Require(child, key) + 1, revisionIndependent: true);
		var snapshot = new QuerySnapshot(new QueryInputs().With(input, 10), limits: new QueryLimits(MaxRetainedEntries: 2));
		var cancellation = TestContext.Current.CancellationToken;
		Assert.Equal(11, snapshot.Get(root, 0, cancellation));
		Assert.Equal(11, snapshot.Get(root, 0, cancellation));
		Assert.Equal(12, snapshot.Get(root, 1, cancellation));
		Assert.Equal(2, snapshot.Statistics.Entries);
		Assert.Equal(2, snapshot.Statistics.Evictions);
		Assert.Equal(11, snapshot.Get(root, 0, cancellation));
		Assert.Equal(2, snapshot.Statistics.Entries);
		Assert.Equal(4, snapshot.Statistics.Evictions);
		Assert.Equal(3, snapshot.GetFamilyStatistics("retention.root").Computations);
		Assert.Equal(1, snapshot.GetFamilyStatistics("retention.root").Hits);

		snapshot.SetBindingInput(input, 20);
		Assert.Equal(21, snapshot.Get(root, 0, cancellation));
	}

	/// <summary>
	/// A live consumer can evict unpinned results, recompute the same facts on a later revision,
	/// and dispose the old owner without any retained entry or validation reaching the disposed
	/// parent snapshot.
	/// </summary>
	[Fact]
	public void CacheEvictionAndRecompute()
	{
		var input = new QueryInput<int>("evict.input");
		var leaf = new QueryDefinition<int, int>("evict.leaf", (query, key) => query.Read(input) + key, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("evict.root", (query, key) => query.Require(leaf, key) + 1, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 4);
		var previous = new QuerySnapshot(inputs, limits: new QueryLimits(MaxRetainedEntries: 2));
		var cancellation = TestContext.Current.CancellationToken;
		Assert.Equal(5, previous.Get(root, 0, cancellation));

		var current = previous.ApplyChanges(inputs);
		Assert.Equal(5, current.Get(root, 0, cancellation));
		Assert.Equal(1, current.GetFamilyStatistics("evict.root").Reuses);
		Assert.Equal(6, current.Get(root, 1, cancellation));
		Assert.Equal(2, current.Statistics.Entries);
		Assert.Equal(2, current.Statistics.Evictions);

		previous.Dispose();
		Assert.True(previous.IsDisposed);
		Assert.Equal(0, previous.Statistics.Entries);
		Assert.Equal(2, current.Statistics.Entries);
		var computationsBeforeRecompute = current.GetFamilyStatistics("evict.root").Computations;
		var evictionsBeforeRecompute = current.Statistics.Evictions;
		Assert.Equal(5, current.Get(root, 0, cancellation));
		Assert.Equal(computationsBeforeRecompute + 1, current.GetFamilyStatistics("evict.root").Computations);
		Assert.Equal(2, current.Statistics.Entries);
		Assert.Equal(evictionsBeforeRecompute + 2, current.Statistics.Evictions);
		Assert.Equal(5, current.Get(root, 0, cancellation));
		Assert.Equal(1, current.GetFamilyStatistics("evict.root").Hits);
	}

	/// <summary>
	/// All cache policies execute the same dependency graph. An uncached root still
	/// shares its diamond dependencies within the transaction, never between roots.
	/// </summary>
	[Theory]
	[InlineData(0, 0L, 2L, 1L)]
	[InlineData(1, 2L, 0L, 1L)]
	[InlineData(2, 4L, 0L, 0L)]
	public void CacheModesPreserveQueryMeaning(int cacheMode, long computations, long reuses, long rootHits)
	{
		var mode = (QueryCacheMode)cacheMode;
		var input = new QueryInput<int>("mode.value");
		var child = new QueryDefinition<int, int>("mode.child", (query, _) => query.Read(input), revisionIndependent: true);
		var root = new QueryDefinition<int, int>("mode.root", (query, key) =>
			query.Require(child, key) + query.Require(child, key), revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 7);
		var first = new QuerySnapshot(inputs);
		Assert.Equal(14, first.Get(root, 0, TestContext.Current.CancellationToken));

		var next = first.ApplyChanges(inputs, mode);
		Assert.Equal(14, next.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(14, next.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(computations, next.Statistics.Computations);
		Assert.Equal(reuses, next.Statistics.Reuses);
		Assert.Equal(rootHits, next.GetFamilyStatistics("mode.root").Hits);
		if (mode == QueryCacheMode.Uncached)
			Assert.Equal(0, next.Statistics.Entries);

		Assert.Equal(14, first.Get(root, 0, TestContext.Current.CancellationToken));
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Cancellation during nested demand abandons the parent and the unfinished
	/// child without retaining either result. A subsequent demand can retry.
	/// </summary>
	[Fact]
	public void CancellationDuringNestedDemandDoesNotPublishIncompleteResults()
	{
		using var cancellation = new CancellationTokenSource();
		var child = new QueryDefinition<int, int>("cancel.child", (_, key) =>
		{
			cancellation.Cancel();
			return key;
		});
		var root = new QueryDefinition<int, int>("cancel.root", (query, key) => query.Require(child, key) + 1);
		var snapshot = new QuerySnapshot(new QueryInputs());
		Assert.Throws<OperationCanceledException>(() => snapshot.Get(root, 4, cancellation.Token));
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.Equal(5, snapshot.Get(root, 4, TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// Once the conditional branch changes, its former dependency must no longer
	/// invalidate the published result. The previous snapshot retains its answer.
	/// </summary>
	[Fact]
	public void DynamicDependencyReplacementRemovesOldReverseEdges()
	{
		var select = new QueryInput<bool>("select");
		var left = new QueryInput<int>("left");
		var right = new QueryInput<int>("right");
		var root = new QueryDefinition<int, int>("conditional", (query, _) =>
			query.Read(select) ? query.Read(left) : query.Read(right), revisionIndependent: true);
		var inputs = new QueryInputs().With(select, true).With(left, 2).With(right, 3);
		var first = new QuerySnapshot(inputs);
		Assert.Equal(2, first.Get(root, 0, TestContext.Current.CancellationToken));
		var next = first.ApplyChanges(inputs.With(select, false));
		Assert.Equal(3, next.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.DoesNotContain(next.InspectDependencies(root, 0), dependency => Equals(left, dependency.Key));
		var before = next.Statistics.Computations;
		next.SetBindingInput(left, 7);
		Assert.Equal(3, next.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(before, next.Statistics.Computations);
		next.SetBindingInput(right, 9);
		Assert.Equal(9, next.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, first.Get(root, 0, TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// A completed semantic error has a cacheable result and deduplicated local
	/// diagnostics. Faults and cancellation do not publish a diagnostic collector.
	/// </summary>
	[Fact]
	public void SemanticErrorsAndDiagnosticTransactions()
	{
		var valid = new QueryInput<bool>("diagnostic.valid");
		var diagnostic = new QueryDiagnostic("Test.cvl", new TextSpan(1, 2), "CVL1200", "Missing type.", DiagnosticSeverity.Error);
		var definition = new QueryDefinition<int, bool>("diagnostic.lookup", (query, _) =>
		{
			if (query.Read(valid))
				return true;

			query.Report(diagnostic);
			query.Report(diagnostic);
			query.SetStatus(QueryResultStatus.SemanticError);
			return false;
		}, revisionIndependent: true);
		var inputs = new QueryInputs().With(valid, false);
		var first = new QuerySnapshot(inputs);
		var failure = first.GetResult(definition, 0, TestContext.Current.CancellationToken);
		Assert.False(failure.Value);
		Assert.Equal(QueryResultStatus.SemanticError, failure.Status);
		Assert.Equal(diagnostic, Assert.Single(failure.Diagnostics));
		Assert.Same(failure.Diagnostics, first.GetResult(definition, 0, TestContext.Current.CancellationToken).Diagnostics);

		// The old diagnostic's source range must not be blindly reused in another revision.
		var unchanged = first.ApplyChanges(inputs);
		Assert.Equal(QueryResultStatus.SemanticError, unchanged.GetResult(definition, 0, TestContext.Current.CancellationToken).Status);
		Assert.Equal(0L, unchanged.Statistics.Reuses);

		var corrected = first.ApplyChanges(inputs.With(valid, true));
		var success = corrected.GetResult(definition, 0, TestContext.Current.CancellationToken);
		Assert.True(success.Value);
		Assert.Equal(QueryResultStatus.Success, success.Status);
		Assert.Empty(success.Diagnostics);
		Assert.Single(first.GetResult(definition, 0, TestContext.Current.CancellationToken).Diagnostics);

		var attempts = 0;
		var faulty = new QueryDefinition<int, int>("diagnostic.fault", (query, key) =>
		{
			if (++attempts == 1)
			{
				query.Report(diagnostic);
				throw new InvalidOperationException("fault");
			}

			return key;
		});
		Assert.Throws<InvalidOperationException>(() => corrected.GetResult(faulty, 1, TestContext.Current.CancellationToken));
		Assert.Empty(corrected.GetResult(faulty, 1, TestContext.Current.CancellationToken).Diagnostics);
		Assert.Single(first.GetResult(definition, 0, TestContext.Current.CancellationToken).Diagnostics);
		GC.KeepAlive(first);
	}

	/// <summary>
	/// A complete deterministic error can be reused when its diagnostic origins
	/// are immutable. The diagnostic-bearing entry remains dependency-validated.
	/// </summary>
	[Fact]
	public void CompleteErrorReusesWhenDiagnosticOriginsAreStable()
	{
		const string family = "stable.error";
		var observer = new ReuseRecordingObserver(family);
		var valid = new QueryInput<bool>("stable.error.valid");
		var diagnostic = new QueryDiagnostic("Stable.cvl", new TextSpan(2, 3), "CVL1200", "Stable error.", DiagnosticSeverity.Error);
		var definition = new QueryDefinition<int, bool>(family, (query, _) =>
		{
			if (query.Read(valid))
				return true;

			query.Report(diagnostic);
			query.SetStatus(QueryResultStatus.SemanticError);
			return false;
		}, revisionIndependent: true, diagnosticsRevisionIndependent: true,
			reuseContract: new QueryReuseContract(RemapDiagnostic: (_, _, diagnostic) => diagnostic));

		var inputs = new QueryInputs().With(valid, false);
		var first = new QuerySnapshot(inputs, observer: observer);
		var failure = first.GetResult(definition, 0, TestContext.Current.CancellationToken);
		Assert.False(failure.Value);
		Assert.Equal(QueryResultStatus.SemanticError, failure.Status);
		Assert.Equal(diagnostic, Assert.Single(failure.Diagnostics));
		Assert.Equal(valid, Assert.Single(first.InspectDependencies(definition, 0)).Key);

		var current = first.ApplyChanges(inputs);
		var reused = current.GetResult(definition, 0, TestContext.Current.CancellationToken);
		Assert.False(reused.Value);
		Assert.Equal(QueryResultStatus.SemanticError, reused.Status);
		Assert.Equal(failure.Diagnostics, reused.Diagnostics);
		Assert.Equal(1L, current.Statistics.Reuses);
		Assert.Equal(0L, current.Statistics.Computations);
		Assert.Equal(1, observer.ReuseCount);
		Assert.Equal(valid, Assert.Single(current.InspectDependencies(definition, 0)).Key);

		var corrected = first.ApplyChanges(inputs.With(valid, true));
		var success = corrected.GetResult(definition, 0, TestContext.Current.CancellationToken);
		Assert.True(success.Value);
		Assert.Equal(QueryResultStatus.Success, success.Status);
		Assert.Empty(success.Diagnostics);
		Assert.Equal(1L, corrected.Statistics.Computations);
		Assert.Equal(0L, corrected.Statistics.Reuses);
		GC.KeepAlive(first);
	}

	private sealed class ReuseRecordingObserver(string family) : ICompilerObserver
	{
		public int ReuseCount { get; private set; }

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			return true;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			return NoopCompilerObserver.Instance.BeginOperation(start);
		}

		public void Emit(in CompilerEvent value)
		{
			if (value.Outcome == "reuse" && value.Attributes?.Any(pair => pair.Key == "family" && pair.Value == family) == true)
				ReuseCount++;
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}
	}

	/// <summary>
	/// A parent consumes a rejected probe's outcome without publishing that
	/// probe's local diagnostics as its own. A chosen diagnostic can be forwarded.
	/// </summary>
	[Fact]
	public void RejectedProbeDiagnosticsRemainLocal()
	{
		var diagnostic = new QueryDiagnostic("Test.cvl", new TextSpan(0, 1), "CVL1200", "Rejected probe.", DiagnosticSeverity.Error);
		var probe = new QueryDefinition<int, bool>("diagnostic.probe", (query, _) =>
		{
			query.SetStatus(QueryResultStatus.SemanticError);
			query.Report(diagnostic);
			return false;
		});
		var parent = new QueryDefinition<bool, bool>("diagnostic.selection", (query, forward) =>
		{
			var rejected = query.RequireResult(probe, 0);
			if (forward)
			{
				foreach (var item in rejected.Diagnostics)
					query.Report(item);

				query.SetStatus(rejected.Status);
			}

			return !forward;
		});
		var snapshot = new QuerySnapshot(new QueryInputs());
		var accepted = snapshot.GetResult(parent, false, TestContext.Current.CancellationToken);
		Assert.True(accepted.Value);
		Assert.Empty(accepted.Diagnostics);
		Assert.Equal(diagnostic, Assert.Single(snapshot.GetResult(parent, true, TestContext.Current.CancellationToken).Diagnostics));
		Assert.Equal(1L, snapshot.GetFamilyStatistics("diagnostic.probe").Computations);
	}

	/// <summary>
	/// Revalidating a stable parent must not execute its old arena-local child.
	/// The current evaluator supplies the replacement key from current inputs.
	/// </summary>
	[Fact]
	public void AncestorValidationDoesNotExecuteSnapshotLocalDependency()
	{
		var currentKey = new QueryInput<object>("current.local.key");
		var oldKey = new object();
		var newKey = new object();
		var allowed = oldKey;
		var local = new QueryDefinition<object, int>("local", (_, key) =>
		{
			Assert.Same(allowed, key);
			return ReferenceEquals(key, oldKey) ? 1 : 2;
		});
		var parent = new QueryDefinition<int, int>("stable", (query, _) =>
		{
			var key = query.Read(currentKey);
			return query.Require(local, key);
		}, revisionIndependent: true);
		var inputs = new QueryInputs().With(currentKey, oldKey);
		var first = new QuerySnapshot(inputs);
		Assert.Equal(1, first.Get(parent, 0, TestContext.Current.CancellationToken));

		// Directly exercise the dangerous ordering: the local dependency can be
		// encountered before the input that selects a different local key.
		var dependent = new QueryDefinition<int, int>("dependent", (query, _) =>
			query.Require(local, allowed), revisionIndependent: true);
		Assert.Equal(1, first.Get(dependent, 0, TestContext.Current.CancellationToken));
		allowed = newKey;

		var next = first.ApplyChanges(inputs.With(currentKey, newKey));
		Assert.Equal(2, next.Get(dependent, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, next.Get(parent, 0, TestContext.Current.CancellationToken));
		Assert.Equal(0L, next.Statistics.Reuses);
		Assert.Equal(1L, next.GetFamilyStatistics("local").Computations);
		Assert.Equal(1, first.Get(dependent, 0, TestContext.Current.CancellationToken));
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Validation may encounter an old child before the input selecting a new
	/// branch. An absent historical input is a reuse miss, not a compiler fault.
	/// A genuinely missing input on the fresh path still fails.
	/// </summary>
	[Fact]
	public void HistoricalChildWithMissingInputDoesNotPoisonFreshEvaluation()
	{
		var oldInput = new QueryInput<int>("historical");
		var currentInput = new QueryInput<int>("current");
		var child = new QueryDefinition<int, int>("historical.child", (query, _) => query.Read(oldInput), revisionIndependent: true);
		var captureHistorical = true;
		var parent = new QueryDefinition<int, int>("historical.parent", (query, _) =>
		{
			// Test-only adapter selecting the captured current branch. Its old
			// child is deliberately the first historical dependency.
			return captureHistorical ? query.Require(child, 0) : query.Read(currentInput);
		}, revisionIndependent: true);
		var first = new QuerySnapshot(new QueryInputs().With(oldInput, 5));
		Assert.Equal(5, first.Get(parent, 0, TestContext.Current.CancellationToken));

		captureHistorical = false;
		var next = first.ApplyChanges(new QueryInputs().With(currentInput, 9));
		Assert.Equal(9, next.Get(parent, 0, TestContext.Current.CancellationToken));
		Assert.Equal(currentInput, Assert.Single(next.InspectDependencies(parent, 0)).Key);
		Assert.Throws<MissingQueryInputException>(() => next.Get(child, 0, TestContext.Current.CancellationToken));
		Assert.Equal(5, first.Get(parent, 0, TestContext.Current.CancellationToken));
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Actual read observation works even after graph eviction and includes
	/// dependencies reached through hits and ancestor reuse. Nested observations
	/// do not replace their parent's read set.
	/// </summary>
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void BodyReadCaptureIncludesTransitiveDependencies(int mode)
	{
		var input = new QueryInput<int>("body.input");
		var leaf = new QueryDefinition<int, int>("body.leaf", (query, _) => query.Read(input), revisionIndependent: true);
		var root = new QueryDefinition<int, int>("body.root", (query, key) => query.Require(leaf, key) + 1, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 2);
		var original = new QuerySnapshot(inputs);
		Assert.Equal(3, original.Get(root, 0, TestContext.Current.CancellationToken));
		var next = original.ApplyChanges(inputs, (QueryCacheMode)mode);

		using var outer = next.BeginReadCapture();
		Assert.Equal(3, next.Get(root, 0, TestContext.Current.CancellationToken));
		using (var nested = next.BeginReadCapture())
		{
			Assert.Equal(3, next.Get(root, 0, TestContext.Current.CancellationToken));
			var observations = nested.Complete();
			Assert.Contains(observations, read => Equals(input, read.Key));
			Assert.Contains(observations, read => Equals(leaf.Request(0), read.Key));
		}

		next.SetBindingInput(input, 8);
		Assert.Equal(9, next.Get(root, 0, TestContext.Current.CancellationToken));
		var reads = outer.Complete();
		Assert.Equal(2, reads.Count(read => Equals(input, read.Key)));
		Assert.Equal(2, reads.Where(read => Equals(input, read.Key)).Select(read => read.Stamp).Distinct().Count());
		Assert.Contains(reads, read => Equals(root.Request(0), read.Key));
		Assert.Equal(3, original.Get(root, 0, TestContext.Current.CancellationToken));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Direct builder reads participate in nested capture and input invalidation
	/// without fabricating a query or depending on graph retention.
	/// </summary>
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void BindingInputObservationRecordsActualVersions(int mode)
	{
		var key = new QueryInput<int>("body.variable");
		var definition = new QueryDefinition<int, int>("body.variable.consumer", (query, _) => query.Read(key), revisionIndependent: true);
		var snapshot = new QuerySnapshot(new QueryInputs(), mode: (QueryCacheMode)mode);
		using var outer = snapshot.BeginReadCapture();
		Assert.Equal(1, snapshot.ObserveBindingInput(key, 1));
		Assert.Equal(1, snapshot.Get(definition, 0, TestContext.Current.CancellationToken));

		using (var nested = snapshot.BeginReadCapture())
		{
			Assert.Equal(1, snapshot.ObserveBindingInput(key, 1));
			Assert.Equal(2, snapshot.ObserveBindingInput(key, 2));
			var reads = nested.Complete();
			Assert.Equal(2, reads.Count);
			Assert.All(reads, read => Assert.Equal(key, read.Key));
		}

		Assert.Equal(2, snapshot.Get(definition, 0, TestContext.Current.CancellationToken));
		var observations = outer.Complete();
		Assert.Equal(2, observations.Count(read => Equals(key, read.Key)));
		Assert.Equal(2, observations.Where(read => Equals(key, read.Key)).Select(read => read.Stamp).Distinct().Count());
	}

	/// <summary>
	/// A staged computation can reuse only a fully validated result. Missing
	/// producer data is not a semantic result and is never cached.
	/// </summary>
	[Fact]
	public void PreparedQueriesUseTheSamePublicationAndInvalidationLifecycle()
	{
		var input = new QueryInput<int>("prepared.input");
		var definition = new QueryDefinition<string, int>("prepared.body", (query, key) =>
		{
			_ = query.Read(input);
			return query.ReadPrepared<int>();
		}, revisionIndependent: true);
		var original = new QuerySnapshot(new QueryInputs().With(input, 1));

		Assert.False(original.TryGetPreparedResult(definition, "body", out _));
		Assert.Equal(0, original.Statistics.Entries);
		IReadOnlyList<QueryDependency> reads;
		using (var capture = original.BeginReadCapture())
		{
			original.ObserveBindingInput(input, 1);
			reads = capture.Complete();
		}

		var first = original.GetPreparedResult(definition, "body", 10, QueryResultStatus.Success, reads, TestContext.Current.CancellationToken);
		Assert.Equal(10, first.Value);
		Assert.Equal(QueryResultStatus.Success, first.Status);

		var unchanged = original.ApplyChanges(original.Inputs);
		Assert.True(unchanged.TryGetPreparedResult(definition, "body", out var reused));
		Assert.Equal(first.Value, reused.Value);
		Assert.Equal(first.Status, reused.Status);
		Assert.Equal(1, unchanged.GetFamilyStatistics("prepared.body").Reuses);

		var edited = original.ApplyChanges(original.Inputs.With(input, 2));
		Assert.False(edited.TryGetPreparedResult(definition, "body", out _));
		Assert.Equal(0, edited.Statistics.Entries);
		using (var capture = edited.BeginReadCapture())
		{
			edited.ObserveBindingInput(input, 2);
			reads = capture.Complete();
		}

		var changed = edited.GetPreparedResult(definition, "body", 20, QueryResultStatus.Success, reads, TestContext.Current.CancellationToken);
		Assert.Equal(20, changed.Value);
		Assert.Equal(10, original.Get(definition, "body", cancellation: TestContext.Current.CancellationToken));
		GC.KeepAlive(original);
	}

	/// <summary>
	/// Inconsistent staged observations do not become cached Unsupported
	/// results. The ordinary producer can retry with a complete current
	/// read set, even when query retention is disabled.
	/// </summary>
	[Theory]
	[InlineData((int)QueryCacheMode.Warm, false)]
	[InlineData((int)QueryCacheMode.Cold, false)]
	[InlineData((int)QueryCacheMode.Uncached, false)]
	[InlineData((int)QueryCacheMode.Warm, true)]
	[InlineData((int)QueryCacheMode.Cold, true)]
	[InlineData((int)QueryCacheMode.Uncached, true)]
	public void StalePreparedReadsDoNotPublish(int cacheMode, bool observeBothVersions)
	{
		var mode = (QueryCacheMode)cacheMode;
		var input = new QueryInput<int>("prepared.version");
		var definition = new QueryDefinition<string, int>("prepared.stale", (query, _) => query.ReadPrepared<int>(), revisionIndependent: true);
		var snapshot = new QuerySnapshot(new QueryInputs().With(input, 1), mode: mode);
		IReadOnlyList<QueryDependency> stale;
		using (var capture = snapshot.BeginReadCapture())
		{
			snapshot.ObserveBindingInput(input, 1);
			snapshot.SetBindingInput(input, 2);
			if (observeBothVersions)
			{
				snapshot.ObserveBindingInput(input, 2);
			}

			stale = capture.Complete();
		}

		var rejected = snapshot.GetPreparedResult(definition, "body", 10, QueryResultStatus.Success, stale, TestContext.Current.CancellationToken);
		Assert.Equal(QueryResultStatus.Unsupported, rejected.Status);
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.Equal(0, snapshot.GetFamilyStatistics("prepared.stale").Computations);
		Assert.False(snapshot.TryGetPreparedResult(definition, "body", out _));

		IReadOnlyList<QueryDependency> current;
		using (var capture = snapshot.BeginReadCapture())
		{
			snapshot.ObserveBindingInput(input, 2);
			current = capture.Complete();
		}

		var completed = snapshot.GetPreparedResult(definition, "body", 20, QueryResultStatus.Success, current, TestContext.Current.CancellationToken);
		Assert.Equal(QueryResultStatus.Success, completed.Status);
		Assert.Equal(20, completed.Value);
		Assert.Equal(1, snapshot.GetFamilyStatistics("prepared.stale").Computations);
	}

	/// <summary>
	/// An explicit Unsupported result with a complete dependency set remains
	/// a legitimate publication and is invalidated when its input changes.
	/// </summary>
	[Fact]
	public void CompleteUnsupportedPreparedResultRetainsDependencies()
	{
		var input = new QueryInput<int>("prepared.domain");
		var definition = new QueryDefinition<string, string?>("prepared.domain", (query, _) => query.ReadPrepared<string?>(), revisionIndependent: true);
		var snapshot = new QuerySnapshot(new QueryInputs().With(input, 1));
		IReadOnlyList<QueryDependency> reads;
		using (var capture = snapshot.BeginReadCapture())
		{
			snapshot.ObserveBindingInput(input, 1);
			reads = capture.Complete();
		}

		Assert.Equal(QueryResultStatus.Unsupported, snapshot.GetPreparedResult(definition, "body", null, QueryResultStatus.Unsupported, reads, TestContext.Current.CancellationToken).Status);
		Assert.True(snapshot.TryGetPreparedResult(definition, "body", out var existing));
		Assert.Equal(QueryResultStatus.Unsupported, existing.Status);
		Assert.Equal(input, Assert.Single(snapshot.InspectDependencies(definition, "body")).Key);
		snapshot.SetBindingInput(input, 2);
		Assert.False(snapshot.TryGetPreparedResult(definition, "body", out _));
	}

	/// <summary>
	/// In uncached mode repeated logical queries have different transient
	/// publication stamps. Identical input observations still authorize a
	/// completed, non-retained staged result.
	/// </summary>
	[Fact]
	public void UncachedPreparedResultAcceptsRepeatedTransientQueryStamps()
	{
		var input = new QueryInput<int>("prepared.transient-input");
		var leaf = new QueryDefinition<int, int>("prepared.transient-leaf", (query, _) => query.Read(input), revisionIndependent: true);
		var body = new QueryDefinition<int, int>("prepared.transient-body", (query, _) => query.ReadPrepared<int>(), revisionIndependent: true);
		var snapshot = new QuerySnapshot(new QueryInputs().With(input, 5), mode: QueryCacheMode.Uncached);
		IReadOnlyList<QueryDependency> reads;
		using (var capture = snapshot.BeginReadCapture())
		{
			Assert.Equal(5, snapshot.Get(leaf, 0, TestContext.Current.CancellationToken));
			Assert.Equal(5, snapshot.Get(leaf, 0, TestContext.Current.CancellationToken));
			reads = capture.Complete();
		}

		Assert.Equal(2, reads.Count(read => Equals(read.Key, leaf.Request(0))));
		var result = snapshot.GetPreparedResult(body, 0, 10, QueryResultStatus.Success, reads, TestContext.Current.CancellationToken);
		Assert.Equal(QueryResultStatus.Success, result.Status);
		Assert.Equal(10, result.Value);
		Assert.Equal(1, snapshot.GetFamilyStatistics("prepared.transient-body").Computations);
		Assert.Equal(0, snapshot.Statistics.Entries);
	}


	/// <summary>
	/// An older revision may be evaluating an expensive independent request.
	/// The current revision must capture inputs and evaluate without waiting
	/// for that request, even if the older store contains a reusable result.
	/// </summary>
	[Fact]
	public async Task BusyAncestorDoesNotBlockCurrentRevision()
	{
		var cancellation = TestContext.Current.CancellationToken;
		var input = new QueryInput<int>("ancestor.input");
		var value = new QueryDefinition<int, int>("ancestor.value", (query, _) => query.Read(input), revisionIndependent: true);
		using var release = new ManualResetEventSlim();
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var blocked = new QueryDefinition<int, int>("ancestor.blocked", (_, key) =>
		{
			entered.SetResult();
			release.Wait(cancellation);
			return key;
		});
		var ancestor = new QuerySnapshot(new QueryInputs());
		ancestor.SetBindingInput(input, 5);
		Assert.Equal(5, ancestor.Get(value, 0, cancellation));
		var child = ancestor.ApplyChanges(new QueryInputs());
		var oldDemand = Task.Run(() => ancestor.Get(blocked, 9, cancellation), cancellation);

		try
		{
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
			var currentDemand = Task.Run(() =>
			{
				child.SetBindingInput(input, 5);
				return child.Get(value, 0, cancellation);
			}, cancellation);

			Assert.Equal(5, await currentDemand.WaitAsync(TimeSpan.FromSeconds(10), cancellation));
			Assert.Equal(1, child.GetFamilyStatistics("ancestor.value").Computations);
			Assert.Equal(0, child.GetFamilyStatistics("ancestor.value").Reuses);
			Assert.False(oldDemand.IsCompleted);
		}
		finally
		{
			release.Set();
			await oldDemand;
		}

		Assert.Equal(5, ancestor.Get(value, 0, cancellation));
		Assert.Equal(5, child.Get(value, 0, cancellation));
	}

	/// <summary>
	/// Validated reusable results must not pin their previous publication
	/// store or local-only payloads once the previous revision is released.
	/// </summary>
	[Fact]
	public void ReusedResultsDoNotRetainObsoleteSnapshot()
	{
		var input = new QueryInput<int>("lifetime.input");
		var value = new QueryDefinition<int, int>("lifetime.value", (query, _) => query.Read(input), revisionIndependent: true);
		var (current, previous, localPayload) = CreateRevisionWithLocalPayload(input, value);

		for (var attempt = 0; attempt < 3 && (previous.IsAlive || localPayload.IsAlive); attempt++)
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
			GC.Collect();
		}

		Assert.False(previous.IsAlive);
		Assert.False(localPayload.IsAlive);
		Assert.Equal(5, current.Get(value, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, current.GetFamilyStatistics("lifetime.value").Reuses);
		GC.KeepAlive(current);
	}

	/// <summary>
	/// Keep the previous revision and its local payload outside the caller's
	/// JIT lifetime so the collection test measures retained references.
	/// </summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private static (QuerySnapshot Current, WeakReference Previous, WeakReference LocalPayload) CreateRevisionWithLocalPayload(
		QueryInput<int> input, QueryDefinition<int, int> value)
	{
		var previous = new QuerySnapshot(new QueryInputs());
		previous.SetBindingInput(input, 5);
		var payload = new object();
		var local = new QueryDefinition<int, object>("lifetime.local", (_, _) => payload);
		Assert.Same(payload, previous.Get(local, 0));
		Assert.Equal(5, previous.Get(value, 0));

		var current = previous.ApplyChanges(new QueryInputs());
		current.SetBindingInput(input, 5);
		Assert.Equal(5, current.Get(value, 0));
		Assert.Equal(1, current.GetFamilyStatistics("lifetime.value").Reuses);
		return (current, new WeakReference(previous), new WeakReference(payload));
	}


	/// <summary>
	/// A failed ancestor validation may publish its valid children, but their
	/// historical edges must not contaminate the new parent's collector.
	/// </summary>
	[Fact]
	public void FailedReuseDiscardsValidatedHistoricalEdges()
	{
		var left = new QueryInput<int>("abandoned.left");
		var right = new QueryInput<int>("abandoned.right");
		var select = new QueryInput<bool>("abandoned.select");
		var replacement = new QueryInput<int>("abandoned.replacement");
		var firstChild = new QueryDefinition<int, int>("abandoned.first", (query, _) => query.Read(left), revisionIndependent: true);
		var secondChild = new QueryDefinition<int, int>("abandoned.second", (query, _) => query.Read(right), revisionIndependent: true);
		// Exercise both legal demand schedules for the same expression. The
		// old schedule speculates on both children; the new one short-circuits
		// that speculation after reading the changed selector.
		var speculate = true;
		var root = new QueryDefinition<int, int>("abandoned.root", (query, _) =>
		{
			if (speculate)
			{
				var sum = query.Require(firstChild, 0) + query.Require(secondChild, 0);
				return query.Read(select) ? sum : query.Read(replacement);
			}

			return query.Read(select)
				? query.Require(firstChild, 0) + query.Require(secondChild, 0)
				: query.Read(replacement);
		}, revisionIndependent: true);
		var inputs = new QueryInputs().With(left, 1).With(right, 2).With(select, true).With(replacement, 9);
		var previous = new QuerySnapshot(inputs);
		Assert.Equal(3, previous.Get(root, 0, TestContext.Current.CancellationToken));

		speculate = false;
		var current = previous.ApplyChanges(inputs.With(select, false));
		Assert.Equal(9, current.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, current.GetFamilyStatistics("abandoned.first").Reuses);
		Assert.Equal(1, current.GetFamilyStatistics("abandoned.second").Reuses);
		Assert.Equal(1, current.GetFamilyStatistics("abandoned.root").Computations);
		var reads = current.InspectDependencies(root, 0);
		Assert.Equal([select, replacement], reads.Select(read => read.Key).ToArray());
		current.SetBindingInput(left, 20);
		current.SetBindingInput(right, 30);
		Assert.Equal(9, current.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, current.GetFamilyStatistics("abandoned.root").Computations);
		Assert.Equal(3, previous.Get(root, 0, TestContext.Current.CancellationToken));
		GC.KeepAlive(previous);
	}

	/// <summary>
	/// Full logical equality, not the hash code, determines query identity.
	/// Reordering independent demands preserves results and reuse.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void CollidingKeysRemainDistinctAcrossDemandOrders(bool reverse)
	{
		var definition = new QueryDefinition<CollidingKey, int>("collision", (_, key) => key.Value * 10, revisionIndependent: true);
		var previous = new QuerySnapshot(new QueryInputs());
		Assert.Equal(10, previous.Get(definition, new CollidingKey(1), TestContext.Current.CancellationToken));
		Assert.Equal(20, previous.Get(definition, new CollidingKey(2), TestContext.Current.CancellationToken));
		var current = previous.ApplyChanges(new QueryInputs());
		var keys = reverse ? [2, 1] : new[] { 1, 2 };
		foreach (var key in keys)
		{
			Assert.Equal(key * 10, current.Get(definition, new CollidingKey(key), TestContext.Current.CancellationToken));
		}

		Assert.Equal(2, current.Statistics.Entries);
		Assert.Equal(2, current.GetFamilyStatistics("collision").Reuses);
		Assert.Equal(0, current.GetFamilyStatistics("collision").Computations);
		GC.KeepAlive(previous);
	}

	private sealed record CollidingKey(int Value)
	{
		public override int GetHashCode()
		{
			return 0;
		}
	}

	/// <summary>
	/// Actual runtime observation failures cannot change results, read edges
	/// or publication, whether the gate or event sink throws.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void QueryObserverFailureIsNeutral(bool failGate)
	{
		var observer = new FailingQueryObserver(failGate);
		var input = new QueryInput<int>("observer.input");
		var leaf = new QueryDefinition<int, int>("observer.leaf", (query, _) => query.Read(input), revisionIndependent: true);
		var root = new QueryDefinition<int, int>("observer.root", (query, _) => query.Require(leaf, 0) + 1, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 4);
		var previous = new QuerySnapshot(inputs, observer: observer);
		var reference = new QuerySnapshot(inputs);
		Assert.Equal(reference.Get(root, 0, TestContext.Current.CancellationToken), previous.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(reference.Statistics, previous.Statistics);
		Assert.Equal(leaf.Request(0), Assert.Single(previous.InspectDependencies(root, 0)).Key);
		Assert.Equal(input, Assert.Single(previous.InspectDependencies(leaf, 0)).Key);

		var current = previous.ApplyChanges(inputs);
		Assert.Equal(5, current.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, current.Statistics.Reuses);
		Assert.Equal(0, current.Statistics.Computations);
		Assert.True(observer.Attempts > 0);
		GC.KeepAlive(previous);
	}

	/// <summary>
	/// Disabled and throwing observers produce the same results, dependency edges, family
	/// counters and bounded-retention statistics as the no-op observer through a consumer that
	/// exercises hits, reuse, eviction, invalidation and cancellation.
	/// </summary>
	[Fact]
	public void ObserverNeutralityThroughConsumer()
	{
		var reference = RunConsumer(null);
		var disabledObserver = new DisabledQueryObserver();
		var disabled = RunConsumer(disabledObserver);
		var failingGate = new FailingQueryObserver(failGate: true);
		var gate = RunConsumer(failingGate);
		var failingSink = new FailingQueryObserver(failGate: false);
		var sink = RunConsumer(failingSink);

		Assert.Equal(reference, disabled);
		Assert.Equal(reference, gate);
		Assert.Equal(reference, sink);
		Assert.Equal(0, disabledObserver.EmitCount);
		Assert.True(disabledObserver.GateChecks > 0);
		Assert.True(failingGate.Attempts > 0);
		Assert.True(failingSink.Attempts > 0);
	}

	private static ConsumerOutcome RunConsumer(ICompilerObserver? observer)
	{
		var input = new QueryInput<int>("observer.consumer.input");
		var leaf = new QueryDefinition<int, int>("observer.consumer.leaf", (query, key) => query.Read(input) + key, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("observer.consumer.root", (query, key) => query.Require(leaf, key) + 1, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 4);
		var cancellation = TestContext.Current.CancellationToken;
		var previous = new QuerySnapshot(inputs, observer: observer, limits: new QueryLimits(MaxRetainedEntries: 3));
		Assert.Equal(5, previous.Get(root, 0, cancellation));
		Assert.Equal(5, previous.Get(root, 0, cancellation));
		Assert.Equal(6, previous.Get(root, 1, cancellation));

		var current = previous.ApplyChanges(inputs);
		var results = new List<int>
		{
			current.Get(root, 0, cancellation),
			current.Get(root, 0, cancellation),
			current.Get(root, 1, cancellation),
		};
		current.SetBindingInput(input, 9);
		results.Add(current.Get(root, 0, cancellation));
		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();
		try
		{
			_ = current.Get(root, 2, cancelled.Token);
			results.Add(0);
		}
		catch (OperationCanceledException)
		{
			results.Add(-1);
		}

		var outcome = new ConsumerOutcome(
			string.Join(",", results),
			current.Statistics,
			current.GetFamilyStatistics("observer.consumer.root"),
			current.GetFamilyStatistics("observer.consumer.leaf"),
			string.Join("|", current.InspectDependencies(leaf, 0).Select(dependency => dependency.Key is QueryRequest request ? request.ToString() : dependency.Key.ToString())),
			string.Join("|", current.InspectDependencies(root, 0).Select(dependency => dependency.Key is QueryRequest request ? request.ToString() : dependency.Key.ToString())));
		GC.KeepAlive(previous);
		return outcome;
	}

	private sealed record ConsumerOutcome(
		string Results,
		QueryStatistics Statistics,
		QueryFamilyStatistics RootFamily,
		QueryFamilyStatistics LeafFamily,
		string LeafDependencies,
		string RootDependencies);

	/// <summary>
	/// Opt-in semantic query events cover hits, reuse, recomputation, invalidation, cycle,
	/// cancellation and validation rejection with per-family counters, result category,
	/// dependency counts, retained bytes and durations. Every emitted event satisfies the kernel
	/// event catalog schema.
	/// </summary>
	[Fact]
	public void SemanticQueryObservabilityReportsFamilyWorkAndCatalogFields()
	{
		var observer = new RecordingQueryObserver();
		var catalog = EventCatalog.CreateKernelCatalog();
		var input = new QueryInput<int>("observed.input");
		var leaf = new QueryDefinition<int, int>("observed.leaf", (query, key) => query.Read(input) + key, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("observed.root", (query, key) => query.Require(leaf, key) + 1, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 4);
		var previous = new QuerySnapshot(inputs, observer: observer);
		var cancellation = TestContext.Current.CancellationToken;
		Assert.Equal(5, previous.Get(root, 0, cancellation));
		Assert.Equal(5, previous.Get(root, 0, cancellation));

		var current = previous.ApplyChanges(inputs);
		Assert.Equal(5, current.Get(root, 0, cancellation));
		current.SetBindingInput(input, 9);
		Assert.Equal(10, current.Get(root, 0, cancellation));

		var rejected = new QueryDefinition<int, int>("observed.rejected", (query, _) => query.Read(input),
			revisionIndependent: true, reuseContract: new QueryReuseContract(Validate: (_, _) => false));
		var rejectedPrevious = new QuerySnapshot(inputs, observer: observer);
		Assert.Equal(4, rejectedPrevious.Get(rejected, 0, cancellation));
		var rejectedCurrent = rejectedPrevious.ApplyChanges(inputs);
		Assert.Equal(4, rejectedCurrent.Get(rejected, 0, cancellation));
		Assert.True(rejectedCurrent.GetFamilyStatistics("observed.rejected").ValidationMisses >= 1);

		QueryDefinition<int, int> cycle = null!;
		cycle = new QueryDefinition<int, int>("observed.cycle", (query, key) => query.Require(cycle, key), revisionIndependent: true);
		Assert.Throws<QueryCycleException>(() => current.Get(cycle, 0, cancellation));

		using var cancelSource = new CancellationTokenSource();
		var cancelled = new QueryDefinition<int, int>("observed.cancel", (query, _) =>
		{
			cancelSource.Cancel();
			query.CheckCancellation();
			return 1;
		});
		Assert.Throws<OperationCanceledException>(() => current.Get(cancelled, 0, cancelSource.Token));

		var events = observer.Snapshot();
		foreach (var value in events)
		{
			Assert.Empty(catalog.Validate(value));
		}

		Assert.Contains(events, value => value.Event == "semantic.query.completed" && value.Outcome == "hit"
			&& HasPositiveAttribute(value, "familyHits"));
		Assert.Contains(events, value => value.Event == "semantic.query.completed" && value.Outcome == "reuse"
			&& HasPositiveAttribute(value, "familyReuses"));
		Assert.Contains(events, value => value.Event == "semantic.query.completed" && value.Outcome == "computed"
			&& HasPositiveAttribute(value, "familyMisses") && HasPositiveAttribute(value, "familyRecomputes"));
		Assert.Contains(events, value => value.Event == "semantic.query.invalidated"
			&& HasPositiveAttribute(value, "count") && HasPositiveAttribute(value, "familyInvalidations"));
		Assert.Contains(events, value => value.Event == "semantic.query.validation-miss"
			&& HasPositiveAttribute(value, "familyValidationMisses"));
		Assert.Contains(events, value => value.Event == "semantic.query.cycle"
			&& HasPositiveAttribute(value, "familyCycles"));
		Assert.Contains(events, value => value.Event == "semantic.query.cancelled"
			&& HasPositiveAttribute(value, "familyCancellations"));

		foreach (var completed in events.Where(value => value.Event == "semantic.query.completed"))
		{
			Assert.NotNull(completed.ElapsedUs);
			Assert.NotNull(Attribute(completed, "family"));
			Assert.NotNull(Attribute(completed, "resultCategory"));
			Assert.NotNull(Attribute(completed, "dependencyCount"));
			Assert.NotNull(Attribute(completed, "entries"));
			Assert.NotNull(Attribute(completed, "retainedBytes"));
		}
	}

	private static string? Attribute(CompilerEvent value, string name)
	{
		return value.Attributes?.FirstOrDefault(pair => pair.Key == name).Value;
	}

	private static bool HasPositiveAttribute(CompilerEvent value, string name)
	{
		var text = Attribute(value, name);
		return long.TryParse(text, out var number) && number > 0;
	}

	private sealed class RecordingQueryObserver : ICompilerObserver
	{
		private readonly List<CompilerEvent> _events = [];

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			return true;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			return NoopCompilerObserver.Instance.BeginOperation(start);
		}

		public void Emit(in CompilerEvent value)
		{
			if (value.Event == "semantic.query.completed"
				|| value.Event == "semantic.query.invalidated"
				|| value.Event == "semantic.query.cancelled"
				|| value.Event == "semantic.query.validation-miss"
				|| value.Event == "semantic.query.cycle")
			{
				lock (_events)
				{
					_events.Add(value);
				}
			}
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}

		public List<CompilerEvent> Snapshot()
		{
			lock (_events)
			{
				return [.. _events];
			}
		}
	}

	private sealed class DisabledQueryObserver : ICompilerObserver
	{
		public int GateChecks { get; private set; }
		public int EmitCount { get; private set; }

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			GateChecks++;
			return false;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			throw new InvalidOperationException("disabled observer operation");
		}

		public void Emit(in CompilerEvent value)
		{
			EmitCount++;
			throw new InvalidOperationException("disabled observer sink");
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
			EmitCount++;
			throw new InvalidOperationException("disabled observer lifecycle");
		}
	}

	private sealed class FailingQueryObserver(bool failGate) : ICompilerObserver
	{
		public int Attempts { get; private set; }

		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			Attempts++;
			if (failGate)
				throw new InvalidOperationException("observer gate");

			return true;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			throw new InvalidOperationException("observer operation");
		}

		public void Emit(in CompilerEvent value)
		{
			throw new InvalidOperationException("observer sink");
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
			throw new InvalidOperationException("observer lifecycle");
		}
	}


	/// <summary>
	/// Cancellation during ancestor validation leaves a validated child
	/// available, but never publishes the incomplete parent. Cancellation
	/// immediately after root publication retains the complete immutable
	/// result without reporting success to the cancelled caller.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void CancellationDuringReuseOrAfterPublicationDoesNotReportSuccess(bool cancelRoot)
	{
		using var cancellation = new CancellationTokenSource();
		var observer = new CancelOnReuseObserver(cancellation, cancelRoot ? "cancel.reuse.root" : "cancel.reuse.leaf");
		var input = new QueryInput<int>("cancel.reuse.input");
		var leaf = new QueryDefinition<int, int>("cancel.reuse.leaf", (query, _) => query.Read(input), revisionIndependent: true);
		var root = new QueryDefinition<int, int>("cancel.reuse.root", (query, _) => query.Require(leaf, 0) + 1, revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 4);
		var previous = new QuerySnapshot(inputs, observer: observer);
		Assert.Equal(5, previous.Get(root, 0, TestContext.Current.CancellationToken));

		var current = previous.ApplyChanges(inputs);
		Assert.Throws<OperationCanceledException>(() => current.Get(root, 0, cancellation.Token));
		Assert.Equal(1, current.GetFamilyStatistics("cancel.reuse.leaf").Reuses);
		Assert.Equal(cancelRoot ? 1L : 0L, current.GetFamilyStatistics("cancel.reuse.root").Reuses);
		Assert.Equal(cancelRoot ? 2 : 1, current.Statistics.Entries);

		var cold = new QuerySnapshot(inputs, mode: QueryCacheMode.Cold);
		Assert.Equal(cold.Get(root, 0, TestContext.Current.CancellationToken), current.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(leaf.Request(0), Assert.Single(current.InspectDependencies(root, 0)).Key);
		Assert.Equal(input, Assert.Single(current.InspectDependencies(leaf, 0)).Key);
		Assert.Equal(5, previous.Get(root, 0, TestContext.Current.CancellationToken));
		GC.KeepAlive(previous);
	}

	[Fact]
	public void WithdrawnPreparedTransferRemainsUnsupportedAndNeverPublishesSuccess()
	{
		var input = new QueryInput<int>("withdrawn.input");
		var definition = new QueryDefinition<string, int>(
			"withdrawn.body",
			(query, key) =>
			{
				_ = query.Read(input);
				return query.ReadPrepared<int>();
			},
			revisionIndependent: true);
		using var snapshot = new QuerySnapshot(new QueryInputs().With(input, 1));
		IReadOnlyList<QueryDependency> reads;
		using (var capture = snapshot.BeginReadCapture())
		{
			snapshot.ObserveBindingInput(input, 1);
			reads = capture.Complete();
		}

		Assert.False(snapshot.TryGetPreparedResult(definition, "body", out _));
		var published = snapshot.GetPreparedResult(
			definition,
			"body",
			10,
			QueryResultStatus.Unsupported,
			reads,
			TestContext.Current.CancellationToken);
		Assert.Equal(QueryResultStatus.Unsupported, published.Status);
		Assert.True(snapshot.TryGetPreparedResult(definition, "body", out var cached));
		Assert.Equal(QueryResultStatus.Unsupported, cached.Status);
		var changed = snapshot.ApplyChanges(snapshot.Inputs.With(input, 2));
		Assert.False(changed.TryGetPreparedResult(definition, "body", out _));
	}

	private sealed class CancelOnReuseObserver(CancellationTokenSource cancellation, string family) : ICompilerObserver
	{
		public bool IsEnabled(CompilerEventKind kind, DiagnosticDetail detail)
		{
			return true;
		}

		public IOperationScope BeginOperation(in OperationStart start)
		{
			return NoopCompilerObserver.Instance.BeginOperation(start);
		}

		public void Emit(in CompilerEvent value)
		{
			if (value.Outcome == "reuse" && value.Attributes?.Any(pair => pair.Key == "family" && pair.Value == family) == true)
				cancellation.Cancel();
		}

		public void EmitLifecycle(in CompilerEvent value)
		{
		}
	}
}
