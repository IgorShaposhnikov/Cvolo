using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// A cleanup body has one executable position per active invocation
/// chain. Distinct resumptions of the same physical block must not
/// contaminate one another's liveness facts.
/// </summary>
internal sealed record MirCleanupInvocation(MirBlockId Block, HirRegionId Action, MirCleanupInvocation? Parent);

internal readonly record struct MirFlowPosition(MirBlockId Block, MirCleanupInvocation? ActiveInvocation);
internal readonly record struct MirFlowTransition(MirFlowPosition Target, MirEdge Edge);

/// <summary>
/// Backward may-liveness of actual evaluated values. The graph is the
/// reachable, invocation-sensitive transition set discovered by forward
/// activation analysis. Every reachable position is seeded, including
/// nonreturning SCCs. Missing positions are unreachable, not empty facts.
/// </summary>
internal sealed class MirValueLiveness
{
	private readonly MirBody _body;
	private readonly ImmutableDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> _incoming;
	private readonly ImmutableDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> _outgoing;
	private readonly Dictionary<MirBlockId, ImmutableArray<ImmutableArray<MirValueId>>> _uses;
	private readonly Dictionary<MirBlockId, ImmutableArray<MirValueId>> _terminatorUses;

	private MirValueLiveness(MirBody body, ImmutableDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> incoming,
		ImmutableDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> outgoing,
		Dictionary<MirBlockId, ImmutableArray<ImmutableArray<MirValueId>>> uses,
		Dictionary<MirBlockId, ImmutableArray<MirValueId>> terminatorUses)
	{
		_body = body;
		_incoming = incoming;
		_outgoing = outgoing;
		_uses = uses;
		_terminatorUses = terminatorUses;
	}

	internal MirGraphRevision Revision => _body.Revision;

	internal IReadOnlyDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> Incoming => _incoming;

	/// <summary>
	/// Facts immediately before an operation, or before the terminator
	/// when ordinal equals the instruction count.
	/// </summary>
	internal ImmutableHashSet<MirValueId> Before(MirFlowPosition position, int ordinal)
	{
		var block = _body.Blocks[position.Block.Ordinal];
		if (ordinal < 0 || ordinal > block.Instructions.Length)
			throw new ArgumentOutOfRangeException(nameof(ordinal));

		var live = _outgoing[position].Union(_terminatorUses[block.Id]);
		for (var index = block.Instructions.Length - 1; index >= ordinal; index--)
		{
			live = Reverse(block, index, live, _uses[block.Id][index]);
		}

		return live;
	}

	internal static MirValueLiveness Analyze(MirBody body, IReadOnlyDictionary<MirFlowPosition, List<MirFlowTransition>> transitions)
	{
		var predecessors = transitions.Keys.ToDictionary(position => position, _ => new List<MirFlowPosition>());
		var blocks = transitions.Keys.Select(position => position.Block).Distinct().Select(id => body.Blocks[id.Ordinal]).ToArray();
		var uses = blocks.ToDictionary(block => block.Id, block => block.Instructions
			.Select(instruction => MirOperandUses.Values(body, instruction).Distinct().ToImmutableArray()).ToImmutableArray());
		var terminatorUses = blocks.ToDictionary(block => block.Id, block => MirOperandUses.Values(body, block.Terminator).Distinct().ToImmutableArray());
		var incoming = new Dictionary<MirFlowPosition, ImmutableHashSet<MirValueId>>();
		var worklist = new FlowWorklist<MirFlowPosition, ImmutableHashSet<MirValueId>>((previous, next) =>
		{
			var joined = previous.Union(next);
			return previous.SetEquals(joined) ? previous : joined;
		});

		foreach (var (position, edges) in transitions)
		{
			var edgeUses = edges.SelectMany(transition => transition.Edge.Arguments).ToImmutableHashSet();
			worklist.TryPropagate(position, edgeUses);
			foreach (var transition in edges)
			{
				predecessors[transition.Target].Add(position);
			}
		}

		while (worklist.TryDequeue(out var position))
		{
			var block = body.Blocks[position.Block.Ordinal];
			var live = worklist.States[position].Union(terminatorUses[block.Id]);
			for (var ordinal = block.Instructions.Length - 1; ordinal >= 0; ordinal--)
			{
				live = Reverse(block, ordinal, live, uses[block.Id][ordinal]);
			}

			if (incoming.TryGetValue(position, out var previous) && previous.SetEquals(live))
				continue;

			incoming[position] = live;
			foreach (var predecessor in predecessors[position])
			{
				worklist.TryPropagate(predecessor, live);
			}
		}

		return new MirValueLiveness(body, incoming.ToImmutableDictionary(), worklist.States.ToImmutableDictionary(), uses, terminatorUses);
	}

	/// <summary>
	/// A consumed owner cannot have an ordinary future use. Passing a
	/// block argument or suspending a cleanup result changes the value
	/// identity; the newly defined parameter/continuation value is not a
	/// use of the consumed operand. A loop definition kills its prior
	/// iteration's identity before that definition's inputs are added.
	/// </summary>
	internal static bool VerifyTransfers(MirBody body, IReadOnlyDictionary<MirFlowPosition, List<MirFlowTransition>> transitions,
		Func<MirValueId, bool> isOwned, MirValueLiveness? analyzed = null)
	{
		var liveness = analyzed ?? Analyze(body, transitions);
		foreach (var (position, edges) in transitions)
		{
			var block = body.Blocks[position.Block.Ordinal];
			foreach (var transition in edges)
			{
				var successor = liveness._incoming[transition.Target];
				if (transition.Edge.Arguments.Any(value => isOwned(value) && successor.Contains(value)))
					return false;

				if (block.Terminator is MirEnterCleanup { Staged: { } staged } && isOwned(staged) && successor.Contains(staged))
					return false;
			}

			var live = liveness._outgoing[position].Union(liveness._terminatorUses[block.Id]);
			for (var ordinal = block.Instructions.Length - 1; ordinal >= 0; ordinal--)
			{
				if (MirOperandUses.Consumed(block.Instructions[ordinal]).Any(value => isOwned(value) && live.Contains(value)))
					return false;

				live = Reverse(block, ordinal, live, liveness._uses[block.Id][ordinal]);
			}
		}

		return true;
	}

	private static ImmutableHashSet<MirValueId> Reverse(MirBlock block, int ordinal, ImmutableHashSet<MirValueId> live,
		ImmutableArray<MirValueId> uses)
	{
		if (block.Instructions[ordinal] is MirValueInstruction)
			live = live.Remove(new MirValueId(block.Id, ordinal));

		return live.Union(uses);
	}
}
