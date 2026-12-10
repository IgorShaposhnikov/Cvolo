namespace Cvolo.Analysis.MIR;

/// <summary>
/// Reachability, predecessors and dominance for one immutable graph.
/// Operand verification uses this same CFG rather than block storage order.
/// </summary>
internal sealed class MirControlFlow
{
	private readonly List<MirBlockId>[] _predecessors;
	private readonly HashSet<MirBlockId>[] _dominators;

	private MirControlFlow(List<MirBlockId>[] predecessors, HashSet<MirBlockId>[] dominators)
	{
		_predecessors = predecessors;
		_dominators = dominators;
	}

	internal IReadOnlyList<MirBlockId> Predecessors(MirBlockId block)
	{
		return _predecessors[block.Ordinal];
	}

	internal bool Dominates(MirBlockId definition, MirBlockId use)
	{
		return _dominators[use.Ordinal].Contains(definition);
	}

	internal static MirControlFlow? Create(MirBody body)
	{
		var predecessors = body.Blocks.Select(_ => new List<MirBlockId>()).ToArray();
		foreach (var block in body.Blocks)
		{
			foreach (var edge in Successors(block.Terminator))
			{
				if (edge is null || !ReferenceEquals(edge.Target.Revision, body.Revision)
					|| edge.Target.Ordinal < 0 || edge.Target.Ordinal >= body.Blocks.Length)
					return null;

				predecessors[edge.Target.Ordinal].Add(block.Id);
			}
		}

		if (predecessors[body.Entry.Ordinal].Count != 0)
			return null;

		var reachable = new HashSet<MirBlockId>();
		var pending = new Stack<MirBlockId>();
		pending.Push(body.Entry);
		while (pending.TryPop(out var current))
		{
			if (!reachable.Add(current))
				continue;

			foreach (var edge in Successors(body.Blocks[current.Ordinal].Terminator))
			{
				pending.Push(edge.Target);
			}
		}

		if (reachable.Count != body.Blocks.Length)
			return null;

		var dominators = body.Blocks.Select(block => block.Id == body.Entry
			? new HashSet<MirBlockId> { body.Entry } : new HashSet<MirBlockId>(reachable)).ToArray();
		bool changed;
		do
		{
			changed = false;
			foreach (var block in body.Blocks)
			{
				if (block.Id == body.Entry)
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

		return new MirControlFlow(predecessors, dominators);
	}

	internal static IEnumerable<MirEdge> Successors(MirTerminator terminator)
	{
		return terminator switch
		{
			MirGoto jump => [jump.Edge],
			MirDeferPending pending => [pending.Pending, pending.Empty],
			MirDeferDispatch dispatch when !dispatch.Arms.IsDefault => dispatch.Arms.Select(arm => arm is null ? null! : arm.Edge).Append(dispatch.Empty),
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
			MirSwitch dispatch when !dispatch.Cases.IsDefault => dispatch.Cases.Select(arm => arm is null ? null! : arm.Edge).Append(dispatch.Otherwise),
			MirEnterCleanup cleanup => [cleanup.Entry],
			MirResumeCleanup resume when !resume.Routes.IsDefault => resume.Routes.Select(route => route is null ? null! : route.Continuation),
			_ => []
		};
	}
}
