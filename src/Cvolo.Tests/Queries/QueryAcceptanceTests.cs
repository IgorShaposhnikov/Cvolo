using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;
using Cvolo.Observability;
using Cvolo.Observability.Abstractions;

namespace Cvolo.Tests.Queries;

/// <summary>
/// Acceptance evidence for the query runtime contracts used by semantic caches:
/// exact dependency edges, dynamic branch replacement, snapshot universe isolation,
/// and transitive provider and trust invalidation.
/// </summary>
public sealed class QueryAcceptanceTests
{
	/// <summary>
	/// A diamond publishes exactly one edge per direct dependency, computes each
	/// family once per revision change, and reports reuse plus computation events.
	/// </summary>
	[Fact]
	public void DiamondDependenciesPublishExactEdgesAndOneComputationPerRevision()
	{
		var observer = new FamilyEventObserver();
		var input = new QueryInput<int>("diamond.input");
		var leaf = new QueryDefinition<int, int>("diamond.leaf", (query, _) => query.Read(input), revisionIndependent: true);
		var left = new QueryDefinition<int, int>("diamond.left", (query, key) => query.Require(leaf, key) + 1, revisionIndependent: true);
		var right = new QueryDefinition<int, int>("diamond.right", (query, key) => query.Require(leaf, key) + 2, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("diamond.root", (query, key) => query.Require(left, key) + query.Require(right, key), revisionIndependent: true);
		var inputs = new QueryInputs().With(input, 5);
		var first = new QuerySnapshot(inputs, observer: observer);
		Assert.Equal(13, first.Get(root, 0, TestContext.Current.CancellationToken));

		AssertExactDependencies(first, root, left.Request(0), right.Request(0));
		AssertExactDependencies(first, left, leaf.Request(0));
		AssertExactDependencies(first, right, leaf.Request(0));
		AssertExactDependencies(first, leaf, input);
		foreach (var family in new[] { "diamond.root", "diamond.left", "diamond.right", "diamond.leaf" })
		{
			Assert.Equal(1, first.GetFamilyStatistics(family).Computations);
			Assert.Equal(1, observer.Count(family, "computed"));
		}

		var sameRevision = first.ApplyChanges(inputs);
		Assert.Equal(13, sameRevision.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.True(observer.Count("diamond.leaf", "reuse") > 0);
		Assert.True(observer.Count("diamond.root", "reuse") > 0);
		Assert.Equal(0, sameRevision.Statistics.Computations);
		AssertExactDependencies(sameRevision, root, left.Request(0), right.Request(0));

		var changed = sameRevision.ApplyChanges(inputs.With(input, 9));
		Assert.Equal(21, changed.Get(root, 0, TestContext.Current.CancellationToken));
		foreach (var family in new[] { "diamond.root", "diamond.left", "diamond.right", "diamond.leaf" })
		{
			Assert.Equal(1, changed.GetFamilyStatistics(family).Computations);
		}

		Assert.Equal(2, observer.Count("diamond.leaf", "computed"));
		Assert.Equal(13, first.Get(root, 0, TestContext.Current.CancellationToken));
		AssertExactDependencies(first, root, left.Request(0), right.Request(0));
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Replacing the selected conditional branch drops reverse edges to the old
	/// dependency, keeps it reusable while the new branch is selected, and never
	/// mutates the previous snapshot.
	/// </summary>
	[Fact]
	public void DynamicDependencyReplacementDropsOldInvalidationThroughConsumer()
	{
		var observer = new FamilyEventObserver();
		var select = new QueryInput<bool>("dynamic.select");
		var extra = new QueryInput<int>("dynamic.extra");
		var oldValue = new QueryInput<int>("dynamic.old");
		var newValue = new QueryInput<int>("dynamic.new");
		var oldBranch = new QueryDefinition<int, int>("dynamic.old-branch", (query, _) => query.Read(oldValue), revisionIndependent: true);
		var newBranch = new QueryDefinition<int, int>("dynamic.new-branch", (query, _) => query.Read(newValue), revisionIndependent: true);
		var consumer = new QueryDefinition<int, int>("dynamic.consumer", (query, key) =>
		{
			if (query.Read(select))
			{
				return query.Require(oldBranch, key);
			}

			return query.Require(newBranch, key) + query.Read(extra);
		}, revisionIndependent: true);
		var inputs = new QueryInputs().With(select, true).With(extra, 0).With(oldValue, 2).With(newValue, 3);
		var first = new QuerySnapshot(inputs, observer: observer);
		Assert.Equal(2, first.Get(consumer, 0, TestContext.Current.CancellationToken));
		Assert.Contains(oldBranch.Request(0), first.InspectDependencies(consumer, 0).Select(dependency => dependency.Key));
		Assert.DoesNotContain(newBranch.Request(0), first.InspectDependencies(consumer, 0).Select(dependency => dependency.Key));
		AssertExactDependencies(first, oldBranch, oldValue);

		var second = first.ApplyChanges(inputs.With(select, false));
		Assert.Equal(3, second.Get(consumer, 0, TestContext.Current.CancellationToken));
		Assert.Contains(newBranch.Request(0), second.InspectDependencies(consumer, 0).Select(dependency => dependency.Key));
		Assert.DoesNotContain(oldBranch.Request(0), second.InspectDependencies(consumer, 0).Select(dependency => dependency.Key));
		AssertExactDependencies(second, newBranch, newValue);

		var oldLeafComputations = second.GetFamilyStatistics("dynamic.old-branch").Computations;
		var branchReusesBefore = observer.Count("dynamic.new-branch", "reuse");
		var third = second.ApplyChanges(second.Inputs);
		third.SetBindingInput(extra, 1);
		third.SetBindingInput(oldValue, 7);
		Assert.Equal(4, third.Get(consumer, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, third.GetFamilyStatistics("dynamic.consumer").Computations);
		Assert.Equal(oldLeafComputations, third.GetFamilyStatistics("dynamic.old-branch").Computations);
		Assert.Equal(0, third.GetFamilyStatistics("dynamic.new-branch").Computations);
		Assert.True(observer.Count("dynamic.new-branch", "reuse") > branchReusesBefore);
		Assert.Contains(newBranch.Request(0), third.InspectDependencies(consumer, 0).Select(dependency => dependency.Key));
		Assert.DoesNotContain(oldBranch.Request(0), third.InspectDependencies(consumer, 0).Select(dependency => dependency.Key));

		var fourth = third.ApplyChanges(third.Inputs);
		fourth.SetBindingInput(newValue, 9);
		Assert.Equal(10, fourth.Get(consumer, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, fourth.GetFamilyStatistics("dynamic.new-branch").Computations);
		Assert.True(observer.Count("dynamic.new-branch", "computed") >= 2);
		Assert.Equal(2, first.Get(consumer, 0, TestContext.Current.CancellationToken));
		GC.KeepAlive(first);
	}

	/// <summary>
	/// Two snapshots with identical family names and numeric keys resolve only
	/// their own inputs and never reuse each other's entries.
	/// </summary>
	[Fact]
	public void SameNamedKeysAcrossSnapshotsRemainIsolated()
	{
		var leftObserver = new FamilyEventObserver();
		var rightObserver = new FamilyEventObserver();
		var sharedInput = new QueryInput<int>("shared.input");
		var definition = new QueryDefinition<int, int>("shared.name", (query, key) => query.Read(sharedInput) + key, revisionIndependent: true);
		var leftSnapshot = new QuerySnapshot(new QueryInputs().With(sharedInput, 10), observer: leftObserver);
		var rightSnapshot = new QuerySnapshot(new QueryInputs().With(sharedInput, 20), observer: rightObserver);
		Assert.Equal(11, leftSnapshot.Get(definition, 1, TestContext.Current.CancellationToken));
		Assert.Equal(21, rightSnapshot.Get(definition, 1, TestContext.Current.CancellationToken));
		Assert.Equal(0, rightObserver.Count("shared.name", "reuse"));
		Assert.Equal(1, rightSnapshot.GetFamilyStatistics("shared.name").Computations);
		var leftNext = leftSnapshot.ApplyChanges(new QueryInputs().With(sharedInput, 30));
		Assert.Equal(31, leftNext.Get(definition, 1, TestContext.Current.CancellationToken));
		Assert.Equal(21, rightSnapshot.Get(definition, 1, TestContext.Current.CancellationToken));
		GC.KeepAlive(leftSnapshot);
		GC.KeepAlive(rightSnapshot);
	}

	/// <summary>
	/// A transitive implementation, selected callback, provider revision or trust
	/// policy change invalidates the full dependency closure; an unrelated input
	/// still reuses the closure while the consumer recomputes.
	/// </summary>
	[Fact]
	public void TransitiveProviderCallbackAndTrustChangesInvalidateClosure()
	{
		var observer = new FamilyEventObserver();
		var unrelated = new QueryInput<int>("closure.unrelated");
		var providerRevision = new QueryInput<int>("closure.provider-revision");
		var callback = new QueryInput<string>("closure.callback");
		var trust = new QueryInput<string>("closure.trust");
		var leaf = new QueryDefinition<int, int>("closure.c", (query, _) =>
			query.Read(providerRevision) + query.Read(callback).Length + query.Read(trust).Length, revisionIndependent: true);
		var middle = new QueryDefinition<int, int>("closure.b", (query, key) => query.Require(leaf, key) * 2, revisionIndependent: true);
		var root = new QueryDefinition<int, int>("closure.a", (query, key) => query.Read(unrelated) + query.Require(middle, key), revisionIndependent: true);
		var inputs = new QueryInputs().With(unrelated, 1).With(providerRevision, 2).With(callback, "one").With(trust, "trusted");
		var first = new QuerySnapshot(inputs, observer: observer);
		Assert.Equal(25, first.Get(root, 0, TestContext.Current.CancellationToken));
		AssertExactDependencies(first, middle, leaf.Request(0));

		var irrelevant = first.ApplyChanges(inputs.With(unrelated, 5));
		Assert.Equal(29, irrelevant.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, irrelevant.GetFamilyStatistics("closure.a").Computations);
		Assert.Equal(0, irrelevant.GetFamilyStatistics("closure.b").Computations);
		Assert.Equal(0, irrelevant.GetFamilyStatistics("closure.c").Computations);
		Assert.True(observer.Count("closure.b", "reuse") > 0);
		Assert.True(observer.Count("closure.c", "reuse") > 0);

		var provider = irrelevant.ApplyChanges(inputs.With(unrelated, 5).With(providerRevision, 4));
		Assert.Equal(33, provider.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, provider.GetFamilyStatistics("closure.a").Computations);
		Assert.Equal(1, provider.GetFamilyStatistics("closure.b").Computations);
		Assert.Equal(1, provider.GetFamilyStatistics("closure.c").Computations);

		var replacement = provider.ApplyChanges(inputs.With(unrelated, 5).With(providerRevision, 4).With(callback, "three"));
		Assert.Equal(37, replacement.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.True(replacement.GetFamilyStatistics("closure.c").Computations > 0);
		Assert.True(observer.Count("closure.b", "computed") >= 3);

		var policy = replacement.ApplyChanges(inputs.With(unrelated, 5).With(providerRevision, 4).With(callback, "three").With(trust, "untrusted"));
		Assert.Equal(41, policy.Get(root, 0, TestContext.Current.CancellationToken));
		Assert.True(policy.GetFamilyStatistics("closure.c").Computations > 0);
		Assert.True(observer.Count("closure.c", "computed") >= 4);
		Assert.Equal(25, first.Get(root, 0, TestContext.Current.CancellationToken));
		GC.KeepAlive(first);
	}

	private static void AssertExactDependencies<TKey>(QuerySnapshot snapshot, QueryDefinition<TKey, int> definition, params object[] expected)
	{
		var actual = snapshot.InspectDependencies(definition, default!).Select(dependency => dependency.Key).ToArray();
		Assert.Equal(expected.Length, actual.Length);
		Assert.Equal(expected.Length, actual.Distinct().Count());
		Assert.All(expected, key => Assert.Contains(key, actual));
	}

	private sealed class FamilyEventObserver : ICompilerObserver
	{
		private readonly List<(string Family, string Outcome)> _completed = [];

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
			if (value.Event != "semantic.query.completed")
				return;

			var family = value.Attributes?.FirstOrDefault(pair => pair.Key == "family").Value;
			if (family is null)
				return;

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
				return _completed.Count(item => item.Family == family && item.Outcome == outcome);
			}
		}
	}
}
