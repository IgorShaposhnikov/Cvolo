using System.Threading;
using Cvolo.Analysis.Queries;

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
		Assert.Equal(5, first.Get(leaf, 0));

		var second = first.ApplyChanges(inputs);
		Assert.Equal(6, second.Get(parent, 0));
		Assert.Equal(1, second.Statistics.Reuses);
		Assert.Equal(input, Assert.Single(second.InspectDependencies(leaf, 0)).Key);
		Assert.Equal(leaf.Request(0), Assert.Single(second.InspectDependencies(parent, 0)).Key);

		var third = second.ApplyChanges(inputs.With(input, 9));
		Assert.Equal(10, third.Get(parent, 0));
		Assert.Equal(2, third.Statistics.Computations);
		Assert.Equal(6, second.Get(parent, 0));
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
		Assert.Equal(2, old.Get(first, 0));
		var current = old.ApplyChanges(inputs.With(changed, true));

		if (demandFirst)
		{
			Assert.Equal(2, current.Get(first, 0));
			Assert.Equal(3, current.Get(second, 0));
		}
		else
		{
			Assert.Equal(3, current.Get(second, 0));
			Assert.Equal(2, current.Get(first, 0));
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
		Assert.Throws<InvalidOperationException>(() => snapshot.Get(query, 0));
		Assert.Throws<OperationCanceledException>(() => snapshot.Get(query, 0, cancellation.Token));
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.Equal(42, snapshot.Get(query, 0));
		Assert.Equal(42, snapshot.Get(query, 0));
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
		Assert.Equal(1, snapshot.Get(first, 0));
		Assert.Equal(2, snapshot.Get(second, 0));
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

		Assert.Throws<QueryCycleException>(() => snapshot.Get(recursive, 0));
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
		Assert.Equal(13, old.Get(root, 0));
		Assert.Equal(7, old.Get(unrelated, 0));

		var current = old.ApplyChanges(new QueryInputs());
		current.SetBindingInput(input, 5);
		Assert.Equal(13, current.Get(root, 0));
		Assert.Equal(4, current.Statistics.Reuses);
		Assert.Equal(7, current.Get(unrelated, 0));

		current.SetBindingInput(input, 10);
		Assert.Equal(1, current.Statistics.Entries);
		Assert.Equal(23, current.Get(root, 0));
		Assert.Equal(4, current.Statistics.Computations);
		Assert.Equal(7, current.Get(unrelated, 0));
		Assert.Equal(13, old.Get(root, 0));
	}
}
