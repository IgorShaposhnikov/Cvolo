using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;

namespace Cvolo.Tests.Dataflow;

/// <summary>
/// Generated finite graphs compare the shared monotone solver against
/// concrete reference oracles for acyclic and cyclic flow problems.
/// </summary>
public sealed class FlowDomainPropertyTests
{
	private static readonly ImmutableHashSet<int> Universe = ImmutableHashSet.Create(0, 1, 2, 3, 4, 5, 6, 7);

	/// <summary>
	/// May-union joins are associative, commutative, and idempotent across
	/// generated fact sets.
	/// </summary>
	[Fact]
	public void GeneratedJoinLawsHold()
	{
		var domain = FlowDomain<ImmutableHashSet<int>>.MayUnion(
			"property.may", FlowDirection.Forward, ImmutableHashSet<int>.Empty, Universe);
		var generated = GenerateSets(48).ToArray();
		foreach (var left in generated)
		{
			foreach (var right in generated)
			{
				Assert.True(domain.Equivalent(domain.Join(left, right), domain.Join(right, left)));
				Assert.True(domain.Equivalent(domain.Join(left, left), left));
				foreach (var third in generated.Take(8))
				{
					var leftFirst = domain.Join(domain.Join(left, right), third);
					var rightFirst = domain.Join(left, domain.Join(right, third));
					Assert.True(domain.Equivalent(leftFirst, rightFirst));
				}
			}
		}
	}

	/// <summary>
	/// On a generated acyclic graph the solver matches exhaustive concrete
	/// path enumeration using the same transfer and join definition.
	/// </summary>
	[Fact]
	public void AcyclicSolverMatchesConcretePathEnumeration()
	{
		for (var seed = 0; seed < 12; seed++)
		{
			var random = new Random(seed);
			var nodeCount = 5;
			var edges = new List<(int Source, int Target)>();
			for (var target = 1; target < nodeCount; target++)
			{
				for (var source = 0; source < target; source++)
				{
					if (random.Next(3) == 0)
					{
						edges.Add((source, target));
					}
				}
			}

			if (edges.Count == 0)
			{
				edges.Add((0, 1));
			}

			var domain = FlowDomain<ImmutableHashSet<int>>.MayUnion(
				"property.acyclic", FlowDirection.Forward, ImmutableHashSet<int>.Empty, Universe);
			var graph = FlowGraph<int>.Create(Enumerable.Range(0, nodeCount), edges, 0);
			var solve = FlowSolver.Solve(
				domain,
				graph,
				new Dictionary<int, ImmutableHashSet<int>> { [0] = ImmutableHashSet.Create(0) },
				(node, state) => state.Add(node), cancellationToken: TestContext.Current.CancellationToken);
			Assert.True(solve.Success);

			var expected = new Dictionary<int, ImmutableHashSet<int>>();
			Explore(0, ImmutableHashSet.Create(0));
			foreach (var node in Enumerable.Range(0, nodeCount))
			{
				if (expected.TryGetValue(node, out var incoming))
				{
					Assert.True(solve.Result!.InStates[node].SetEquals(incoming), $"Seed {seed}, node {node}");
				}
				else
				{
					Assert.False(solve.Result!.Reachability.Contains(node), $"Seed {seed}, node {node}");
				}
			}

			void Explore(int node, ImmutableHashSet<int> incoming)
			{
				if (expected.TryGetValue(node, out var existing))
				{
					var joined = existing.Union(incoming);
					if (joined.SetEquals(existing))
					{
						return;
					}

					expected[node] = joined;
				}
				else
				{
					expected[node] = incoming;
				}

				var outgoing = incoming.Add(node);
				foreach (var edge in edges)
				{
					if (edge.Source == node)
					{
						Explore(edge.Target, outgoing);
					}
				}
			}
		}
	}

	/// <summary>
	/// A cyclic graph converges to the same least fixed point as an
	/// independent finite worklist oracle that enumerates the universe.
	/// </summary>
	[Fact]
	public void CyclicSolverMatchesIndependentFixedPointOracle()
	{
		var edges = new[] { (0, 1), (1, 2), (2, 1), (1, 3) };
		var domain = FlowDomain<ImmutableHashSet<int>>.MayUnion(
			"property.cyclic", FlowDirection.Forward, ImmutableHashSet<int>.Empty, Universe);
		var graph = FlowGraph<int>.Create([0, 1, 2, 3], edges, 0);
		var solve = FlowSolver.Solve(
			domain,
			graph,
			new Dictionary<int, ImmutableHashSet<int>> { [0] = ImmutableHashSet.Create(0) },
			(node, state) => state.Add(node), cancellationToken: TestContext.Current.CancellationToken);
		Assert.True(solve.Success);

		var oracle = Enumerable.Range(0, 4).ToDictionary(node => node, _ => ImmutableHashSet<int>.Empty);
		oracle[0] = ImmutableHashSet.Create(0);
		var changed = true;
		while (changed)
		{
			changed = false;
			foreach (var (source, target) in edges)
			{
				var transferred = oracle[source].Add(source);
				var joined = oracle[target].Union(transferred);
				if (!joined.SetEquals(oracle[target]))
				{
					oracle[target] = joined;
					changed = true;
				}
			}
		}

		foreach (var node in new[] { 0, 1, 2, 3 })
		{
			Assert.True(solve.Result!.InStates[node].SetEquals(oracle[node]), $"Node {node}");
		}
	}

	private static IEnumerable<ImmutableHashSet<int>> GenerateSets(int count)
	{
		var random = new Random(101);
		for (var index = 0; index < count; index++)
		{
			var builder = ImmutableHashSet.CreateBuilder<int>();
			foreach (var value in Universe)
			{
				if (random.Next(2) == 0)
				{
					builder.Add(value);
				}
			}

			yield return builder.ToImmutable();
		}
	}
}
