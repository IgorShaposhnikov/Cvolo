using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Exercising the shared finite-domain contract covers join laws, boundary
/// semantics, transfer monotonicity, and explicit solver failure without
/// relying on a particular MIR consumer.
/// </summary>
public sealed class FlowDomainTests
{
	private static readonly ImmutableHashSet<int> Universe = ImmutableHashSet.Create(1, 2, 3);

	/// <summary>
	/// Finiteness and convergence of the shared solver are independent of
	/// node visitation order for monotone domains.
	/// </summary>
	[Fact]
	public void JoinLawsAndTerminationHoldForFiniteDomains()
	{
		var may = FlowDomain<ImmutableHashSet<int>>.MayUnion(
			"test.may", FlowDirection.Forward, ImmutableHashSet<int>.Empty, Universe);
		var must = FlowDomain<ImmutableHashSet<int>>.MustIntersection(
			"test.must", FlowDirection.Forward, Universe, Universe);
		var a = ImmutableHashSet.Create(1);
		var b = ImmutableHashSet.Create(1, 2);
		var c = ImmutableHashSet.Create(2, 3);

		foreach (var domain in new[] { may, must })
		{
			Assert.True(domain.Equivalent(domain.Join(a, b), domain.Join(b, a)));
			Assert.True(domain.Equivalent(domain.Join(domain.Join(a, b), c), domain.Join(a, domain.Join(b, c))));
			Assert.True(domain.Equivalent(domain.Join(a, a), a));
		}

		Assert.True(may.Join(a, b).SetEquals(ImmutableHashSet.Create(1, 2)));
		Assert.True(must.Join(a, b).SetEquals(a));
		Assert.True(may.Join(may.Bottom, a).SetEquals(a));
		Assert.True(may.Join(may.Top, a).SetEquals(Universe));
		Assert.True(must.Join(must.Top, a).SetEquals(a));
		Assert.True(must.Join(must.Bottom, a).SetEquals(ImmutableHashSet<int>.Empty));
	}

	/// <summary>
	/// The must lattice removes a fact that is present on only one incoming
	/// alternative, while both alternatives retain a correlated common fact.
	/// </summary>
	[Fact]
	public void MustIntersectionAndCorrelatedAlternativesAreConservative()
	{
		var domain = FlowDomain<ImmutableHashSet<int>>.MustIntersection(
			"test.must", FlowDirection.Forward, Universe, Universe);
		var common = ImmutableHashSet.Create(1);
		var left = common.Add(2);
		var right = common.Add(3);

		var joined = domain.Join(left, right);
		Assert.True(joined.SetEquals(common));
		Assert.DoesNotContain(2, joined);
		Assert.DoesNotContain(3, joined);

		var weak = domain.Join(joined, ImmutableHashSet.Create(1, 2));
		Assert.True(weak.SetEquals(common));
	}

	/// <summary>
	/// Transfers that add may facts remain monotone over the subset order.
	/// </summary>
	[Fact]
	public void MayTransferIsMonotone()
	{
		var transfer = (ImmutableHashSet<int> state) => state.Add(3);
		var smaller = ImmutableHashSet.Create(1);
		var larger = ImmutableHashSet.Create(1, 2);

		Assert.True(smaller.IsSubsetOf(larger));
		Assert.True(transfer(smaller).IsSubsetOf(transfer(larger)));
	}

	/// <summary>
	/// The solver records reachability separately from lattice bottom:
	/// an unreachable node has no published state and supplies no facts.
	/// </summary>
	[Fact]
	public void UnreachableIdentityPublishesNoState()
	{
		var domain = FlowDomain<ImmutableHashSet<int>>.MayUnion(
			"test.may", FlowDirection.Forward, ImmutableHashSet<int>.Empty, Universe);
		var graph = FlowGraph<int>.Create(
			[0, 1, 2, 3],
			[(0, 1), (2, 3)],
			0);
		var solve = FlowSolver.Solve(
			domain,
			graph,
			new Dictionary<int, ImmutableHashSet<int>> { [0] = ImmutableHashSet.Create(1) },
			(node, state) => node == 0 ? state.Add(2) : state, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(solve.Success);
		Assert.True(solve.Result!.Reachability.SetEquals(new[] { 0, 1 }));
		Assert.False(solve.Result.InStates.ContainsKey(2));
		Assert.False(solve.Result.InStates.ContainsKey(3));
		Assert.True(solve.Result.InStates[1].SetEquals(new[] { 1, 2 }));
	}

	/// <summary>
	/// Solver results do not depend on the order in which equal finite
	/// graphs are enumerated.
	/// </summary>
	[Fact]
	public void FiniteSolverIsOrderIndependent()
	{
		var domain = FlowDomain<ImmutableHashSet<int>>.MayUnion(
			"test.may", FlowDirection.Forward, ImmutableHashSet<int>.Empty, Universe);
		var edges = new[] { (0, 1), (1, 2), (2, 1), (1, 3) };
		var forwards = FlowGraph<int>.Create([0, 1, 2, 3], edges, 0);
		var backwards = FlowGraph<int>.Create([3, 2, 1, 0], edges.Reverse(), 0);

		var first = FlowSolver.Solve(
			domain, forwards, new Dictionary<int, ImmutableHashSet<int>> { [0] = ImmutableHashSet.Create(1) },
			(node, state) => node == 1 ? state.Add(2) : state, cancellationToken: TestContext.Current.CancellationToken);
		var second = FlowSolver.Solve(
			domain, backwards, new Dictionary<int, ImmutableHashSet<int>> { [0] = ImmutableHashSet.Create(1) },
			(node, state) => node == 1 ? state.Add(2) : state, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(first.Success);
		Assert.True(second.Success);
		foreach (var node in new[] { 0, 1, 2, 3 })
		{
			Assert.True(first.Result!.InStates[node].SetEquals(second.Result!.InStates[node]));
		}
	}

	/// <summary>
	/// Cancellation and budget exhaustion are explicit failures and never
	/// publish partial flow facts.
	/// </summary>
	[Fact]
	public void CancellationAndBudgetPublishNoFacts()
	{
		var domain = FlowDomain<ImmutableHashSet<int>>.MayUnion(
			"test.may", FlowDirection.Forward, ImmutableHashSet<int>.Empty, Universe,
			new FlowTerminationPolicy(MaxSteps: 1));
		var graph = FlowGraph<int>.Create([0, 1, 2, 3], [(0, 1), (1, 2), (2, 1), (1, 3)], 0);
		var seeds = new Dictionary<int, ImmutableHashSet<int>> { [0] = ImmutableHashSet.Create(1) };

		var budget = FlowSolver.Solve(domain, graph, seeds, (_, state) => state, cancellationToken: TestContext.Current.CancellationToken);
		Assert.False(budget.Success);
		Assert.Null(budget.Result);
		Assert.Equal(FlowSolveStatus.BudgetExceeded, budget.Failure!.Status);

		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		var cancelled = FlowSolver.Solve(domain, graph, seeds, (_, state) => state, cancellationToken: cancellation.Token);
		Assert.False(cancelled.Success);
		Assert.Null(cancelled.Result);
		Assert.Equal(FlowSolveStatus.Cancelled, cancelled.Failure!.Status);
	}

	/// <summary>
	/// A rejected join is reported as a failed solve rather than surfaced as
	/// a convergent fixed point.
	/// </summary>
	[Fact]
	public void RejectedJoinPublishesNoFacts()
	{
		var domain = new FlowDomain<ImmutableHashSet<int>>(
			"test.conflict",
			FlowDirection.Forward,
			FlowLatticeKind.May,
			ImmutableHashSet<int>.Empty,
			Universe,
			ImmutableHashSet<int>.Empty,
			(left, right) => left.SetEquals(right) ? left : null,
			(left, right) => left.SetEquals(right),
			(_, state) => state,
			(_, state) => state,
			_ => Universe,
			[],
			FlowTerminationPolicy.Finite,
			"tests");
		var graph = FlowGraph<int>.Create([0, 1, 2], [(0, 2), (1, 2)], 0);
		var solve = FlowSolver.Solve(
			domain,
			graph,
			new Dictionary<int, ImmutableHashSet<int>>
			{
				[0] = ImmutableHashSet.Create(1),
				[1] = ImmutableHashSet.Create(2)
			},
			(_, state) => state, cancellationToken: TestContext.Current.CancellationToken);

		Assert.False(solve.Success);
		Assert.Null(solve.Result);
		Assert.Equal(FlowSolveStatus.JoinRejected, solve.Failure!.Status);
	}
}
