using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Backward demand for the current version of each direct reference
/// slot. Merely keeping a lexical binding in scope does not keep its
/// loan live. This finite domain deliberately excludes aggregate slots,
/// indirect descriptor writes and hidden deferred capture storage.
/// </summary>
internal sealed class MirReferenceSlotLiveness
{
	private readonly ImmutableDictionary<MirFlowPosition, ImmutableHashSet<HirLocalId>> _outgoing;
	private readonly Dictionary<MirBlockId, ImmutableArray<(HirLocalId? Read, HirLocalId? Kill)>> _operations;

	private MirReferenceSlotLiveness(ImmutableDictionary<MirFlowPosition, ImmutableHashSet<HirLocalId>> outgoing,
		Dictionary<MirBlockId, ImmutableArray<(HirLocalId? Read, HirLocalId? Kill)>> operations)
	{
		_outgoing = outgoing;
		_operations = operations;
	}

	internal ImmutableHashSet<HirLocalId> Before(MirFlowPosition position, int ordinal)
	{
		var operations = _operations[position.Block];
		if (ordinal < 0 || ordinal > operations.Length)
			throw new ArgumentOutOfRangeException(nameof(ordinal));

		var live = _outgoing[position];
		for (var index = operations.Length - 1; index >= ordinal; index--)
		{
			live = Reverse(live, operations[index]);
		}

		return live;
	}

	/// <summary>
	/// Uses the same invocation-sensitive reachable edges as evaluated
	/// value liveness. All positions, including nonreturning loops, are
	/// seeded. Storage end kills the slot's previous activation on an edge.
	/// </summary>
	internal static MirReferenceSlotLiveness Analyze(MirBody body, IReadOnlyDictionary<MirFlowPosition, List<MirFlowTransition>> transitions)
	{
		var slots = body.Locals.Where(local => body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape)
			.Select(local => local.Id).ToImmutableHashSet();
		var operations = transitions.Keys.Select(position => position.Block).Distinct().ToDictionary(id => id,
			id => body.Blocks[id.Ordinal].Instructions.Select(Classify).ToImmutableArray());
		var declarations = body.Blocks.SelectMany(block => block.Instructions.OfType<MirStorageBegin>()
			.Where(begin => slots.Contains(begin.Local)).Select(begin => (block.Scope, begin.Local))).ToLookup(item => item.Scope, item => item.Local);
		var predecessors = transitions.Keys.ToDictionary(position => position, _ => new List<(MirFlowPosition Source, ImmutableHashSet<HirLocalId> Ended)>());
		var worklist = new FlowWorklist<MirFlowPosition, ImmutableHashSet<HirLocalId>>((previous, next) =>
		{
			var joined = previous.Union(next);
			return previous.SetEquals(joined) ? previous : joined;
		});
		var incoming = new Dictionary<MirFlowPosition, ImmutableHashSet<HirLocalId>>();

		foreach (var (position, edges) in transitions)
		{
			worklist.TryPropagate(position, ImmutableHashSet<HirLocalId>.Empty);
			foreach (var transition in edges)
			{
				var ended = transition.Edge.ExitedScopes.SelectMany(scope => declarations[scope]).ToImmutableHashSet();
				predecessors[transition.Target].Add((position, ended));
			}
		}

		while (worklist.TryDequeue(out var position))
		{
			var live = worklist.States[position];
			var blockOperations = operations[position.Block];
			for (var index = blockOperations.Length - 1; index >= 0; index--)
			{
				live = Reverse(live, blockOperations[index]);
			}

			if (incoming.TryGetValue(position, out var previous) && previous.SetEquals(live))
				continue;

			incoming[position] = live;
			foreach (var (source, ended) in predecessors[position])
			{
				worklist.TryPropagate(source, live.Except(ended));
			}
		}

		return new MirReferenceSlotLiveness(worklist.States.ToImmutableDictionary(), operations);

		(HirLocalId? Read, HirLocalId? Kill) Classify(MirInstruction instruction)
		{
			return instruction switch
			{
				MirRead read => (Slot(read.Place), null),
				MirRebindReference rebind => (null, Slot(rebind.Slot)),
				MirInitialize initialize when slots.Contains(initialize.Local) => (null, initialize.Local),
				MirStorageBegin begin when slots.Contains(begin.Local) => (null, begin.Local),
				_ => (null, null)
			};
		}

		HirLocalId? Slot(MirPlaceId place)
		{
			return body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal] is MirLocalAddress local && slots.Contains(local.Local)
				? local.Local : null;
		}
	}

	private static ImmutableHashSet<HirLocalId> Reverse(ImmutableHashSet<HirLocalId> live, (HirLocalId? Read, HirLocalId? Kill) operation)
	{
		if (operation.Kill is { } killed)
			live = live.Remove(killed);

		if (operation.Read is { } read)
			live = live.Add(read);

		return live;
	}
}
