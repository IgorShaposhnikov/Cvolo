using System.Collections.Immutable;

namespace Cvolo.Analysis.Dataflow;

/// <summary>
/// Declares the traversal direction of one finite dataflow problem.
/// </summary>
internal enum FlowDirection
{
	/// <summary>
	/// Propagates facts forward along graph edges from entry boundaries.
	/// </summary>
	Forward,
	/// <summary>
	/// Propagates facts backward against graph edges toward exit boundaries.
	/// </summary>
	Backward
}

/// <summary>
/// Distinguishes domains whose approximation grows by union from domains
/// whose facts are guaranteed and therefore meet by intersection.
/// </summary>
internal enum FlowLatticeKind
{
	/// <summary>
	/// Facts grow by union as additional paths are discovered.
	/// </summary>
	May,
	/// <summary>
	/// Facts remain must-hold guarantees and meet by intersection.
	/// </summary>
	Must
}

/// <summary>
/// Explains why a solver stopped without publishing a fixed point.
/// Resource exhaustion and cancellation are failures, never proof facts.
/// </summary>
internal enum FlowSolveStatus
{
	/// <summary>
	/// The solver reached a fixed point and may publish facts.
	/// </summary>
	Converged,
	/// <summary>
	/// The caller cancelled the solve before convergence.
	/// </summary>
	Cancelled,
	/// <summary>
	/// The solve exhausted its configured propagation or iteration budget.
	/// </summary>
	BudgetExceeded,
	/// <summary>
	/// The domain rejected a join between states at a boundary.
	/// </summary>
	JoinRejected
}

/// <summary>
/// Immutable description of one failed analysis attempt.
/// </summary>
internal sealed record FlowSolveFailure(FlowSolveStatus Status, string Message);

/// <summary>
/// Optional resource limits for a solve. A missing limit relies on the
/// finite carrier declared by the domain rather than capping iterations.
/// </summary>
internal sealed record FlowTerminationPolicy(int? MaxSteps = null, int? MaxIterations = null)
{
	/// <summary>
	/// The default policy permits any finite monotone convergence.
	/// </summary>
	public static FlowTerminationPolicy Finite { get; } = new();
}

/// <summary>
/// One named external fact revision consumed by an analysis.
/// </summary>
internal sealed record FlowDependency(string Name, string Revision);

/// <summary>
/// Immutable dependency versions that must match before cached facts may be
/// reused or combined with facts from another analysis.
/// </summary>
internal sealed class DependencyGraph
{
	// Stores the exact named revisions used to validate cached facts.
	private readonly ImmutableDictionary<string, string> _versions;

	/// <summary>
	/// Creates a dependency graph backed by immutable version mappings.
	/// </summary>
	private DependencyGraph(ImmutableDictionary<string, string> versions)
	{
		_versions = versions;
	}

	/// <summary>
	/// An empty dependency set.
	/// </summary>
	internal static DependencyGraph Empty { get; } = new(ImmutableDictionary<string, string>.Empty);

	/// <summary>
	/// Exact named dependency revisions.
	/// </summary>
	internal ImmutableDictionary<string, string> Versions
	{
		get => _versions;
	}

	/// <summary>
	/// Adds or replaces one dependency revision.
	/// </summary>
	internal DependencyGraph With(string name, string revision)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		return new DependencyGraph(_versions.SetItem(name, revision));
	}

	/// <summary>
	/// Returns whether both graphs describe the same exact dependency set.
	/// </summary>
	internal bool Matches(DependencyGraph other)
	{
		if (_versions.Count != other._versions.Count)
			return false;

		foreach (var pair in _versions)
		{
			if (!other._versions.TryGetValue(pair.Key, out var revision))
				return false;

			if (!string.Equals(revision, pair.Value, StringComparison.Ordinal))
				return false;
		}

		return true;
	}
}

/// <summary>
/// Declarative summary of a finite domain's carrier, order, boundary
/// elements, transfer, invalidation, proof consumer, and revision stamp.
/// </summary>
internal sealed record FlowDomainContract(
	string Name,
	string Carrier,
	string Order,
	string Bottom,
	string Top,
	string Join,
	string Transfer,
	string Invalidation,
	string ProofConsumer,
	string Revision);

/// <summary>
/// Explicit finite dataflow domain contract. The solver owns reachability;
/// <see cref="Bottom"/> and <see cref="Top"/> are lattice elements and are
/// never used to represent an unreachable position.
/// </summary>
internal sealed class FlowDomain<TState>
	where TState : class
{
	// Joins two carrier states and rejects incompatible refinements with null.
	private readonly Func<TState, TState, TState?> _join;

	// Checks whether two states represent equivalent facts.
	private readonly Func<TState, TState, bool> _equivalent;

	// Applies the domain-declared operation and edge transfers.
	private readonly Func<object?, TState, TState> _transferOperation;
	private readonly Func<object?, TState, TState> _transferEdge;

	/// <summary>
	/// Creates a complete domain declaration with explicit carrier bounds,
	/// join, equivalence, transfer, invalidation, and dependency contract.
	/// </summary>
	internal FlowDomain(
		string name,
		FlowDirection direction,
		FlowLatticeKind lattice,
		TState bottom,
		TState top,
		TState boundaryState,
		Func<TState, TState, TState?> join,
		Func<TState, TState, bool> equivalent,
		Func<object?, TState, TState> transferOperation,
		Func<object?, TState, TState> transferEdge,
		Func<TState, TState>? invalidate,
		ImmutableArray<string> requiredDependencies,
		FlowTerminationPolicy terminationPolicy,
		string proofConsumer)
	{
		Name = name;
		Direction = direction;
		Lattice = lattice;
		Bottom = bottom;
		Top = top;
		BoundaryState = boundaryState;
		_join = join;
		_equivalent = equivalent;
		_transferOperation = transferOperation;
		_transferEdge = transferEdge;
		Invalidate = invalidate ?? (_ => top);
		RequiredDependencies = requiredDependencies.IsDefault ? [] : requiredDependencies;
		TerminationPolicy = terminationPolicy;
		ProofConsumer = proofConsumer;
	}

	/// <summary>
	/// Stable domain family name.
	/// </summary>
	internal string Name { get; }

	/// <summary>
	/// Solver traversal direction.
	/// </summary>
	internal FlowDirection Direction { get; }

	/// <summary>
	/// Whether the carrier approximates may or must facts.
	/// </summary>
	internal FlowLatticeKind Lattice { get; }

	/// <summary>
	/// Least informative lattice element.
	/// </summary>
	internal TState Bottom { get; }

	/// <summary>
	/// Most conservative lattice element representing unknown facts.
	/// </summary>
	internal TState Top { get; }

	/// <summary>
	/// Initial fact state for the entry or exit boundary.
	/// </summary>
	internal TState BoundaryState { get; }

	/// <summary>
	/// Names of external facts whose revisions must match for publication.
	/// </summary>
	internal ImmutableArray<string> RequiredDependencies { get; }

	/// <summary>
	/// Default termination policy for this domain.
	/// </summary>
	internal FlowTerminationPolicy TerminationPolicy { get; }

	/// <summary>
	/// Name of the proof consumer authorized to interpret this domain.
	/// </summary>
	internal string ProofConsumer { get; }

	/// <summary>
	/// Invalidates a fact state after a policy or dependency change.
	/// </summary>
	internal Func<TState, TState> Invalidate { get; }

	/// <summary>
	/// Applies the declared operation transfer.
	/// </summary>
	internal TState TransferOperation(object? operation, TState state)
	{
		return _transferOperation(operation, state);
	}

	/// <summary>
	/// Applies the declared edge refinement transfer.
	/// </summary>
	internal TState TransferEdge(object? edge, TState state)
	{
		return _transferEdge(edge, state);
	}

	/// <summary>
	/// Joins two states, returning null when the domain rejects the merge.
	/// </summary>
	internal TState? TryJoin(TState left, TState right)
	{
		var joined = _join(left, right);
		if (joined is null)
			return null;

		return _equivalent(left, joined) ? left : joined;
	}

	/// <summary>
	/// Joins two states and throws if the domain rejects the merge.
	/// </summary>
	internal TState Join(TState left, TState right)
	{
		return TryJoin(left, right)
			?? throw new InvalidOperationException($"Domain '{Name}' rejected the join.");
	}

	/// <summary>
	/// Returns whether two states carry equivalent facts.
	/// </summary>
	internal bool Equivalent(TState left, TState right)
	{
		return _equivalent(left, right);
	}

	/// <summary>
	/// Creates a finite may-union set domain.
	/// </summary>
	internal static FlowDomain<ImmutableHashSet<TValue>> MayUnion<TValue>(
		string name,
		FlowDirection direction,
		ImmutableHashSet<TValue> boundary,
		ImmutableHashSet<TValue> universe,
		FlowTerminationPolicy? terminationPolicy = null)
		where TValue : notnull
	{
		return new FlowDomain<ImmutableHashSet<TValue>>(
			name,
			direction,
			FlowLatticeKind.May,
			ImmutableHashSet<TValue>.Empty,
			universe,
			boundary,
			JoinWithUnion,
			(left, right) => left.SetEquals(right),
			(_, state) => state,
			(_, state) => state,
			_ => universe,
			[],
			terminationPolicy ?? FlowTerminationPolicy.Finite,
			name);
	}

	/// <summary>
	/// Creates a finite must-intersection set domain with an explicit universe.
	/// </summary>
	internal static FlowDomain<ImmutableHashSet<TValue>> MustIntersection<TValue>(
		string name,
		FlowDirection direction,
		ImmutableHashSet<TValue> boundary,
		ImmutableHashSet<TValue> universe,
		FlowTerminationPolicy? terminationPolicy = null)
		where TValue : notnull
	{
		return new FlowDomain<ImmutableHashSet<TValue>>(
			name,
			direction,
			FlowLatticeKind.Must,
			ImmutableHashSet<TValue>.Empty,
			universe,
			boundary,
			JoinWithIntersection,
			(left, right) => left.SetEquals(right),
			(_, state) => state,
			(_, state) => state,
			_ => universe,
			[],
			terminationPolicy ?? FlowTerminationPolicy.Finite,
			name);
	}

	/// <summary>
	/// Joins two may-set states by union and reuses the left state when the
	/// facts are unchanged.
	/// </summary>
	private static ImmutableHashSet<TValue> JoinWithUnion<TValue>(
		ImmutableHashSet<TValue> left,
		ImmutableHashSet<TValue> right)
		where TValue : notnull
	{
		var joined = left.Union(right);

		return left.SetEquals(joined) ? left : joined;
	}

	/// <summary>
	/// Joins two must-set states by intersection and reuses the left state
	/// when the facts are unchanged.
	/// </summary>
	private static ImmutableHashSet<TValue> JoinWithIntersection<TValue>(
		ImmutableHashSet<TValue> left,
		ImmutableHashSet<TValue> right)
		where TValue : notnull
	{
		var joined = left.Intersect(right);

		return left.SetEquals(joined) ? left : joined;
	}
}

/// <summary>
/// Immutable directed graph view consumed by the finite solver. Direction
/// selection belongs to the domain; this graph always retains forward edges.
/// </summary>
internal sealed class FlowGraph<TNode>
	where TNode : notnull
{
	// Immutable successor and predecessor adjacency tables for every carrier node.
	private readonly Dictionary<TNode, ImmutableArray<TNode>> _successors;
	private readonly Dictionary<TNode, ImmutableArray<TNode>> _predecessors;

	/// <summary>
	/// Builds immutable adjacency tables and validates every edge endpoint.
	/// </summary>
	private FlowGraph(
		IEnumerable<TNode> nodes,
		IEnumerable<(TNode Source, TNode Target)> edges,
		TNode? entry)
	{
		var nodeList = nodes
			.Distinct()
			.ToList();
		var successors = nodeList.ToDictionary(
			node => node,
			_ => ImmutableArray.CreateBuilder<TNode>());
		var predecessors = nodeList.ToDictionary(
			node => node,
			_ => ImmutableArray.CreateBuilder<TNode>());

		foreach (var (source, target) in edges)
		{
			if (!successors.ContainsKey(source) || !predecessors.ContainsKey(target))
				throw new ArgumentException("Flow edge references a node outside the declared carrier.");

			successors[source].Add(target);
			predecessors[target].Add(source);
		}

		Nodes = nodeList.ToImmutableArray();
		_successors = successors.ToDictionary(
			pair => pair.Key,
			pair => pair.Value.ToImmutable());
		_predecessors = predecessors.ToDictionary(
			pair => pair.Key,
			pair => pair.Value.ToImmutable());
		Entry = entry;
	}

	/// <summary>
	/// All candidate nodes in deterministic input order.
	/// </summary>
	internal ImmutableArray<TNode> Nodes { get; }

	/// <summary>
	/// Optional forward entry used for reachable filtering.
	/// </summary>
	internal TNode? Entry { get; }

	/// <summary>
	/// Forward successors for one node.
	/// </summary>
	internal ImmutableArray<TNode> Successors(TNode node)
	{
		return _successors[node];
	}

	/// <summary>
	/// Forward predecessors for one node.
	/// </summary>
	internal ImmutableArray<TNode> Predecessors(TNode node)
	{
		return _predecessors[node];
	}

	/// <summary>
	/// Returns exact forward-reachable nodes from the declared entry.
	/// </summary>
	internal ImmutableHashSet<TNode> Reachable()
	{
		if (Entry is null)
			return Nodes.ToImmutableHashSet();

		var reached = ImmutableHashSet.CreateBuilder<TNode>();
		var pending = new Queue<TNode>();
		pending.Enqueue(Entry);

		while (pending.TryDequeue(out var current))
		{
			if (!reached.Add(current))
				continue;

			foreach (var successor in _successors[current])
			{
				pending.Enqueue(successor);
			}
		}

		return reached.ToImmutable();
	}

	/// <summary>
	/// Computes strongly connected components in deterministic node order.
	/// </summary>
	internal ImmutableArray<ImmutableArray<TNode>> StronglyConnectedComponents()
	{
		var index = 0;
		var indexes = new Dictionary<TNode, int>();
		var lowLinks = new Dictionary<TNode, int>();
		var stack = new Stack<TNode>();
		var onStack = new HashSet<TNode>();
		var components = ImmutableArray.CreateBuilder<ImmutableArray<TNode>>();

		foreach (var node in Nodes)
		{
			if (!indexes.ContainsKey(node))
			{
				Visit(node);
			}
		}

		return components.ToImmutable();

		// <summary>
		// Performs Tarjan's depth-first visit for one node and emits a strongly
		// connected component whenever the node is a component root.
		// </summary>
		void Visit(TNode node)
		{
			indexes[node] = index;
			lowLinks[node] = index;
			index++;
			stack.Push(node);
			onStack.Add(node);

			foreach (var successor in _successors[node])
			{
				if (!indexes.ContainsKey(successor))
				{
					Visit(successor);
					lowLinks[node] = Math.Min(lowLinks[node], lowLinks[successor]);
				}
				else if (onStack.Contains(successor))
				{
					lowLinks[node] = Math.Min(lowLinks[node], indexes[successor]);
				}
			}

			if (lowLinks[node] != indexes[node])
				return;

			var component = ImmutableArray.CreateBuilder<TNode>();

			while (stack.TryPop(out var member))
			{
				onStack.Remove(member);
				component.Add(member);

				if (EqualityComparer<TNode>.Default.Equals(member, node))
					break;
			}

			components.Add(component.ToImmutable());
		}
	}

	/// <summary>
	/// Builds a sealed graph with optional entry for exact reachability.
	/// </summary>
	internal static FlowGraph<TNode> Create(
		IEnumerable<TNode> nodes,
		IEnumerable<(TNode Source, TNode Target)> edges,
		TNode? entry = default)
	{
		return new FlowGraph<TNode>(nodes, edges, entry);
	}
}

/// <summary>
/// Result of a solve: either immutable converged facts or an explicit
/// failure that publishes no facts.
/// </summary>
internal sealed class FlowSolveResult<TNode, TState>
	where TNode : notnull
	where TState : class
{
	/// <summary>
	/// Creates a solve result containing either published facts or an explicit
	/// failure.
	/// </summary>
	private FlowSolveResult(
		AnalysisResult<TNode, TState>? result,
		FlowSolveFailure? failure)
	{
		Result = result;
		Failure = failure;
	}

	/// <summary>
	/// Published immutable facts when converged.
	/// </summary>
	internal AnalysisResult<TNode, TState>? Result { get; }

	/// <summary>
	/// Failure reason when no fixed point was published.
	/// </summary>
	internal FlowSolveFailure? Failure { get; }

	/// <summary>
	/// Whether the solver converged and published facts.
	/// </summary>
	internal bool Success => Result is not null;

	/// <summary>
	/// Creates a successful result.
	/// </summary>
	internal static FlowSolveResult<TNode, TState> Converged(AnalysisResult<TNode, TState> result)
	{
		return new FlowSolveResult<TNode, TState>(result, null);
	}

	/// <summary>
	/// Creates an explicit failure without facts.
	/// </summary>
	internal static FlowSolveResult<TNode, TState> Failed(FlowSolveFailure failure)
	{
		return new FlowSolveResult<TNode, TState>(null, failure);
	}
}

/// <summary>
/// Direction-aware monotone solver over one sealed finite graph. It seeds
/// every supplied boundary state, joins only reachable incoming states, and
/// publishes facts only after convergence.
/// </summary>
internal static class FlowSolver
{
	/// <summary>
	/// Solves one forward or backward finite dataflow problem.
	/// </summary>
	internal static FlowSolveResult<TNode, TState> Solve<TNode, TState>(
		FlowDomain<TState> domain,
		FlowGraph<TNode> graph,
		IReadOnlyDictionary<TNode, TState> seeds,
		Func<TNode, TState, TState> nodeTransfer,
		Func<TNode, TNode, TState, TState>? edgeTransfer = null,
		CancellationToken cancellationToken = default,
		FlowTerminationPolicy? limits = null,
		ImmutableArray<FlowDiagnostic> diagnostics = default)
		where TNode : notnull
		where TState : class
	{
		if (seeds.Count == 0)
		{
			return FlowSolveResult<TNode, TState>.Failed(
				new FlowSolveFailure(
					FlowSolveStatus.JoinRejected,
					"At least one reachable boundary seed is required."));
		}

		var policy = limits ?? domain.TerminationPolicy;
		var states = new Dictionary<TNode, TState>();
		var outgoing = new Dictionary<TNode, TState>();
		var edgeStates = new Dictionary<FlowEdgeKey<TNode>, TState>();
		var schedule = new Queue<TNode>();
		var scheduled = new HashSet<TNode>();
		var steps = 0;

		foreach (var pair in seeds)
		{
			if (!DomainContains(graph, pair.Key))
			{
				return FlowSolveResult<TNode, TState>.Failed(
					new FlowSolveFailure(
						FlowSolveStatus.JoinRejected,
						"Boundary seed references a node outside the sealed graph."));
			}

			var propagated = Propagate(pair.Key, pair.Value, out var failure);
			if (!propagated)
				return FlowSolveResult<TNode, TState>.Failed(failure!);
		}

		while (schedule.Count != 0)
		{
			if (cancellationToken.IsCancellationRequested)
			{
				return FlowSolveResult<TNode, TState>.Failed(
					new FlowSolveFailure(
						FlowSolveStatus.Cancelled,
						$"Domain '{domain.Name}' was cancelled before convergence."));
			}

			if (policy.MaxIterations is { } iterationLimit && steps >= iterationLimit)
				return BudgetFailure();

			var node = schedule.Dequeue();
			scheduled.Remove(node);
			steps++;
			var transferred = nodeTransfer(node, states[node]);
			outgoing[node] = transferred;
			var neighbors = domain.Direction == FlowDirection.Forward
				? graph.Successors(node)
				: graph.Predecessors(node);

			for (var ordinal = 0; ordinal < neighbors.Length; ordinal++)
			{
				var neighbor = neighbors[ordinal];
				var refined = edgeTransfer is null
					? transferred
					: edgeTransfer(node, neighbor, transferred);
				var key = domain.Direction == FlowDirection.Forward
					? new FlowEdgeKey<TNode>(node, neighbor, ordinal)
					: new FlowEdgeKey<TNode>(neighbor, node, ordinal);
				edgeStates[key] = refined;
				var propagated = Propagate(neighbor, refined, out var failure);
				if (!propagated)
					return FlowSolveResult<TNode, TState>.Failed(failure!);
			}
		}

		var reachable = states.Keys.ToImmutableHashSet();
		var revision = new object();
		var result = AnalysisResult<TNode, TState>.Publish(
			revision,
			null,
			$"{domain.Name}.v1",
			reachable,
			states.ToImmutableDictionary(),
			outgoing.ToImmutableDictionary(),
			edgeStates.ToImmutableDictionary(),
			ImmutableDictionary<FlowProgramPoint<TNode>, TState>.Empty,
			diagnostics.IsDefault ? [] : diagnostics,
			DependencyGraph.Empty.Versions);

		return FlowSolveResult<TNode, TState>.Converged(result);

		// <summary>
		// Attempts to join one incoming state into the worklist and reports whether
		// propagation succeeded without a policy or join failure.
		// </summary>
		bool Propagate(TNode node, TState incoming, out FlowSolveFailure? failure)
		{
			failure = null;

			if (cancellationToken.IsCancellationRequested)
			{
				failure = new FlowSolveFailure(
					FlowSolveStatus.Cancelled,
					$"Domain '{domain.Name}' was cancelled before convergence.");

				return false;
			}

			if (policy.MaxSteps is { } stepLimit && steps >= stepLimit)
			{
				failure = new FlowSolveFailure(
					FlowSolveStatus.BudgetExceeded,
					$"Domain '{domain.Name}' exceeded its propagation budget of {stepLimit} steps.");

				return false;
			}

			if (states.TryGetValue(node, out var previous))
			{
				var joined = domain.TryJoin(previous, incoming);
				if (joined is null)
				{
					failure = new FlowSolveFailure(
						FlowSolveStatus.JoinRejected,
						$"Domain '{domain.Name}' rejected a join at an outgoing boundary.");

					return false;
				}

				if (domain.Equivalent(previous, joined))
					return true;

				states[node] = joined;
			}
			else
			{
				states[node] = incoming;
			}

			if (scheduled.Add(node))
			{
				schedule.Enqueue(node);
			}

			return true;
		}

		// <summary>
		// Creates an explicit budget-exceeded failure for the configured iteration limit.
		// </summary>
		FlowSolveResult<TNode, TState> BudgetFailure()
		{
			return FlowSolveResult<TNode, TState>.Failed(
				new FlowSolveFailure(
					FlowSolveStatus.BudgetExceeded,
					$"Domain '{domain.Name}' exceeded its iteration budget of {policy.MaxIterations}."));
		}
	}

	/// <summary>
	/// Returns whether the sealed graph contains the supplied carrier node.
	/// </summary>
	private static bool DomainContains<TNode>(FlowGraph<TNode> graph, TNode node)
		where TNode : notnull
	{
		return graph.Nodes.Contains(node);
	}
}
