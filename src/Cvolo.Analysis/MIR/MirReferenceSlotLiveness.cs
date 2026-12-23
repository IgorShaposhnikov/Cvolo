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
	internal const string PolicyRevision = "mir.reference-slot-liveness.v1";

	private readonly ImmutableDictionary<MirFlowPosition, ImmutableHashSet<HirLocalId>> _outgoing;
	private readonly Dictionary<MirBlockId, ImmutableArray<(HirLocalId? Read, HirLocalId? Kill)>> _operations;
	private readonly AnalysisResult<MirFlowPosition, ImmutableHashSet<HirLocalId>> _facts;

	private MirReferenceSlotLiveness(ImmutableDictionary<MirFlowPosition, ImmutableHashSet<HirLocalId>> outgoing,
		Dictionary<MirBlockId, ImmutableArray<(HirLocalId? Read, HirLocalId? Kill)>> operations,
		AnalysisResult<MirFlowPosition, ImmutableHashSet<HirLocalId>> facts)
	{
		_outgoing = outgoing;
		_operations = operations;
		_facts = facts;
	}

	/// <summary>
	/// Immutable revision-stamped result published after convergence.
	/// </summary>
	internal AnalysisResult<MirFlowPosition, ImmutableHashSet<HirLocalId>> Facts => _facts;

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
	internal static MirReferenceSlotLiveness Analyze(MirBody body, IReadOnlyDictionary<MirFlowPosition, List<MirFlowTransition>> transitions,
		CancellationToken cancellationToken = default, FlowTerminationPolicy? limits = null)
	{
		return TryAnalyze(body, transitions, out var liveness, out var failure, cancellationToken, limits)
			? liveness!
			: throw new FlowAnalysisFailedException(failure!);
	}

	/// <summary>
	/// Solves backward slot liveness and reports cancellation or budget
	/// exhaustion explicitly without publishing partial facts.
	/// </summary>
	internal static bool TryAnalyze(MirBody body, IReadOnlyDictionary<MirFlowPosition, List<MirFlowTransition>> transitions,
		out MirReferenceSlotLiveness? liveness, out FlowSolveFailure? failure,
		CancellationToken cancellationToken = default, FlowTerminationPolicy? limits = null)
	{
		liveness = null;
		failure = null;
		var slots = body.Locals.Where(local => body.StorageShapes.GetValueOrDefault(local.Type) is HirReferenceShape)
			.Select(local => local.Id).ToImmutableHashSet();
		var operations = transitions.Keys.Select(position => position.Block).Distinct().ToDictionary(id => id,
			id => body.Blocks[id.Ordinal].Instructions.Select(Classify).ToImmutableArray());
		var declarations = body.Blocks.SelectMany(block => block.Instructions.OfType<MirStorageBegin>()
			.Where(begin => slots.Contains(begin.Local)).Select(begin => (block.Scope, begin.Local))).ToLookup(item => item.Scope, item => item.Local);
		var edges = new List<(MirFlowPosition Source, MirFlowPosition Target)>();
		var ended = new Dictionary<(MirFlowPosition Source, MirFlowPosition Target), ImmutableHashSet<HirLocalId>>();
		var seeds = new Dictionary<MirFlowPosition, ImmutableHashSet<HirLocalId>>();
		var universe = slots;
		foreach (var (position, outgoing) in transitions)
		{
			seeds[position] = ImmutableHashSet<HirLocalId>.Empty;
			foreach (var transition in outgoing)
			{
				edges.Add((position, transition.Target));
				var endedSlots = transition.Edge.ExitedScopes.SelectMany(scope => declarations[scope]).ToImmutableHashSet();
				ended[(position, transition.Target)] = endedSlots;
			}
		}

		var domain = FlowDomain<ImmutableHashSet<HirLocalId>>.MayUnion(
			"mir.reference-slot-liveness", FlowDirection.Backward, ImmutableHashSet<HirLocalId>.Empty, universe, limits);
		var graph = FlowGraph<MirFlowPosition>.Create(transitions.Keys, edges);
		var solve = FlowSolver.Solve(
			domain,
			graph,
			seeds,
			(position, state) =>
			{
				var live = state;
				var blockOperations = operations[position.Block];
				for (var index = blockOperations.Length - 1; index >= 0; index--)
				{
					live = Reverse(live, blockOperations[index]);
				}

				return live;
			},
			(neighbor, source, state) =>
			{
				var forwardKey = (source, neighbor);
				return ended.TryGetValue(forwardKey, out var endedSlots) ? state.Except(endedSlots) : state;
			},
			cancellationToken,
			limits);

		if (!solve.Success)
		{
			failure = solve.Failure;
			return false;
		}

		var raw = solve.Result!;
		var dependencies = DependencyGraph.Empty
			.With("mir.graph", body.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture));
		var facts = AnalysisResult<MirFlowPosition, ImmutableHashSet<HirLocalId>>.Publish(
			body.Revision,
			body.BodyInstanceId,
			PolicyRevision,
			raw.Reachability,
			raw.InStates,
			raw.OutStates,
			raw.EdgeStates,
			raw.ProgramPointFacts,
			[],
			dependencies.Versions);
		liveness = new MirReferenceSlotLiveness(raw.InStates, operations, facts);
		return true;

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
