namespace Cvolo.Analysis.MIR;

/// <summary>
/// Reachability, predecessors and dominance for one immutable graph.
/// Operand verification uses this same CFG rather than block storage order.
/// </summary>
internal sealed class MirControlFlow
{
	private readonly List<MirBlockId>[] _predecessors;
	private readonly HashSet<MirBlockId>[] _dominators;
	private readonly HashSet<MirBlockId> _reachable;

	/// <summary>
	/// Retains the precomputed predecessor, dominator, and reachability sets
	/// for one immutable graph revision.
	/// </summary>
	private MirControlFlow(List<MirBlockId>[] predecessors, HashSet<MirBlockId>[] dominators, HashSet<MirBlockId> reachable)
	{
		_predecessors = predecessors;
		_dominators = dominators;
		_reachable = reachable;
	}

	/// <summary>
	/// Only paths from the callable entry participate in execution facts.
	/// Detached cleanup roots are checked structurally, never executed here.
	/// </summary>
	internal bool IsReachable(MirBlockId block)
	{
		return _reachable.Contains(block);
	}

	/// <summary>
	/// Returns the blocks that can branch directly to the supplied block.
	/// </summary>
	internal IReadOnlyList<MirBlockId> Predecessors(MirBlockId block)
	{
		return _predecessors[block.Ordinal];
	}

	/// <summary>
	/// Checks whether the definition block dominates the use block.
	/// </summary>
	internal bool Dominates(MirBlockId definition, MirBlockId use)
	{
		return _dominators[use.Ordinal].Contains(definition);
	}

	/// <summary>
	/// Builds reachability, predecessor, and dominator sets for one immutable
	/// graph, or returns no flow when structural validation fails.
	/// </summary>
	internal static MirControlFlow? Create(MirBody body)
	{
		var predecessors = body.Blocks
			.Select(_ => new List<MirBlockId>())
			.ToArray();

		foreach (var block in body.Blocks)
		{
			foreach (var edge in Successors(block.Terminator))
			{
				if (edge is null || !IsValidTarget(edge.Target, body))
					return null;

				predecessors[edge.Target.Ordinal].Add(block.Id);
			}
		}

		if (predecessors[body.Entry.Ordinal].Count != 0)
			return null;

		var reachable = Reach([body.Entry]);
		var roots = new HashSet<MirBlockId> { body.Entry };

		if (body.CleanupActions.IsDefault)
			return null;

		foreach (var action in body.CleanupActions)
		{
			if (action is null || !IsValidTarget(action.Entry, body))
				return null;

			if (predecessors[action.Entry.Ordinal].Count == 0)
			{
				roots.Add(action.Entry);
			}
		}

		// An uninvoked cleanup is a separate structural root. Reject any
		// detached path feeding the executable graph or arbitrary orphan
		// blocks not rooted in a registered cleanup.
		var detached = Reach(roots.Where(root => root != body.Entry));
		if (detached.Overlaps(reachable) || detached.Count + reachable.Count != body.Blocks.Length)
			return null;

		var all = body.Blocks
			.Select(block => block.Id)
			.ToHashSet();
		var dominators = body.Blocks
			.Select(block => roots.Contains(block.Id)
				? new HashSet<MirBlockId> { block.Id }
				: new HashSet<MirBlockId>(all))
			.ToArray();
		bool changed;

		do
		{
			changed = false;

			foreach (var block in body.Blocks)
			{
				if (roots.Contains(block.Id))
					continue;

				var incoming = predecessors[block.Id.Ordinal];
				var next = new HashSet<MirBlockId>(dominators[incoming[0].Ordinal]);

				foreach (var predecessor in incoming.Skip(1))
				{
					next.IntersectWith(dominators[predecessor.Ordinal]);
				}

				next.Add(block.Id);

				if (!next.SetEquals(dominators[block.Id.Ordinal]))
				{
					dominators[block.Id.Ordinal] = next;
					changed = true;
				}
			}
		}
		while (changed);

		return new MirControlFlow(predecessors, dominators, reachable);

		// <summary>
		// Traverses successor edges from the supplied entries to collect all
		// reachable blocks in one pending work stack.
		// </summary>
		HashSet<MirBlockId> Reach(IEnumerable<MirBlockId> entries)
		{
			var visited = new HashSet<MirBlockId>();
			var pending = new Stack<MirBlockId>(entries);

			while (pending.TryPop(out var current))
			{
				var isFirstVisit = visited.Add(current);
				if (!isFirstVisit)
					continue;

				foreach (var edge in Successors(body.Blocks[current.Ordinal].Terminator))
				{
					pending.Push(edge.Target);
				}
			}

			return visited;
		}
	}

	/// <summary>
	/// Enumerates the outgoing edges of one terminator in deterministic order.
	/// </summary>
	internal static IEnumerable<MirEdge> Successors(MirTerminator terminator)
	{
		return terminator switch
		{
			MirGoto jump => [jump.Edge],
			MirDeferPending pending => [pending.Pending, pending.Empty],
			MirDeferDispatch dispatch when !dispatch.Arms.IsDefault => dispatch.Arms
				.Select(arm => arm is null ? null! : arm.Edge)
				.Append(dispatch.Empty),
			MirBranch branch => [branch.WhenTrue, branch.WhenFalse],
			MirResultBranch result => [result.Ok, result.Err],
			MirBoundsBranch bounds => [bounds.Valid, bounds.Invalid],
			MirLiveBranch live => [live.Live, live.Unavailable],
			MirIndexConflictBranch conflict => [conflict.Disjoint, conflict.Conflict],
			MirIntegerBranch integer => [integer.Valid, integer.Invalid],
			MirFloatCastBranch cast => [cast.Valid, cast.Invalid],
			MirOptionBranch optional => [optional.Some, optional.None],
			MirArrayIterationBranch iteration => [iteration.InRange, iteration.Exhausted],
			MirSliceBoundsBranch bounds => [bounds.Valid, bounds.Invalid],
			MirSliceIterationBranch iteration => [iteration.InRange, iteration.Exhausted],
			MirSwitch dispatch when !dispatch.Cases.IsDefault => dispatch.Cases
				.Select(arm => arm is null ? null! : arm.Edge)
				.Append(dispatch.Otherwise),
			MirEnterCleanup cleanup => [cleanup.Entry],
			MirResumeCleanup resume when !resume.Routes.IsDefault => resume.Routes
				.Select(route => route is null ? null! : route.Continuation),
			_ => []
		};
	}

	/// <summary>
	/// Checks that a block identity belongs to the supplied graph revision and
	/// has an in-range ordinal.
	/// </summary>
	private static bool IsValidTarget(MirBlockId target, MirBody body)
	{
		if (!ReferenceEquals(target.Revision, body.Revision))
			return false;

		if (target.Ordinal < 0)
			return false;

		return target.Ordinal < body.Blocks.Length;
	}
}
