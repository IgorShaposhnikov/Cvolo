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

/// <summary>
/// Identifies one executable cleanup-graph position by block and active
/// invocation chain.
/// </summary>
internal readonly record struct MirFlowPosition(MirBlockId Block, MirCleanupInvocation? ActiveInvocation);

/// <summary>
/// Pairs a target flow position with the edge that reaches it.
/// </summary>
internal readonly record struct MirFlowTransition(MirFlowPosition Target, MirEdge Edge);

/// <summary>
/// Backward may-liveness of actual evaluated values. The graph is the
/// reachable, invocation-sensitive transition set discovered by forward
/// activation analysis. Every reachable position is seeded, including
/// nonreturning SCCs. Missing positions are unreachable, not empty facts.
/// </summary>
internal sealed class MirValueLiveness
{
	internal const string PolicyRevision = "mir.value-liveness.v1";

	private readonly MirBody _body;
	private readonly ImmutableDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> _incoming;
	private readonly ImmutableDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> _outgoing;
	private readonly Dictionary<MirBlockId, ImmutableArray<ImmutableArray<MirValueId>>> _uses;
	private readonly Dictionary<MirBlockId, ImmutableArray<MirValueId>> _terminatorUses;
	private readonly AnalysisResult<MirFlowPosition, ImmutableHashSet<MirValueId>> _facts;

	/// <summary>
	/// Stores the immutable solved liveness facts together with the cached
	/// operand-use sets that produced them.
	/// </summary>
	private MirValueLiveness(MirBody body, ImmutableDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> incoming,
		ImmutableDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> outgoing,
		Dictionary<MirBlockId, ImmutableArray<ImmutableArray<MirValueId>>> uses,
		Dictionary<MirBlockId, ImmutableArray<MirValueId>> terminatorUses,
		AnalysisResult<MirFlowPosition, ImmutableHashSet<MirValueId>> facts)
	{
		_body = body;
		_incoming = incoming;
		_outgoing = outgoing;
		_uses = uses;
		_terminatorUses = terminatorUses;
		_facts = facts;
	}

	/// <summary>
	/// Gets the graph revision whose values these facts describe.
	/// </summary>
	internal MirGraphRevision Revision
	{
		get => _body.Revision;
	}

	/// <summary>
	/// Gets the converged incoming value facts for each reachable position.
	/// </summary>
	internal IReadOnlyDictionary<MirFlowPosition, ImmutableHashSet<MirValueId>> Incoming
	{
		get => _incoming;
	}

	/// <summary>
	/// Immutable revision-stamped result published after convergence.
	/// </summary>
	internal AnalysisResult<MirFlowPosition, ImmutableHashSet<MirValueId>> Facts
	{
		get => _facts;
	}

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

	/// <summary>
	/// Solves backward liveness and throws when cancellation or budget
	/// exhaustion prevents publishing complete facts.
	/// </summary>
	internal static MirValueLiveness Analyze(MirBody body, IReadOnlyDictionary<MirFlowPosition, List<MirFlowTransition>> transitions,
		CancellationToken cancellationToken = default, FlowTerminationPolicy? limits = null)
	{
		return TryAnalyze(body, transitions, out var liveness, out var failure, cancellationToken, limits)
			? liveness!
			: throw new FlowAnalysisFailedException(failure!);
	}

	/// <summary>
	/// Solves backward liveness and reports cancellation or budget exhaustion
	/// explicitly without publishing partial facts.
	/// </summary>
	internal static bool TryAnalyze(MirBody body, IReadOnlyDictionary<MirFlowPosition, List<MirFlowTransition>> transitions,
		out MirValueLiveness? liveness, out FlowSolveFailure? failure,
		CancellationToken cancellationToken = default, FlowTerminationPolicy? limits = null)
	{
		liveness = null;
		failure = null;
		var blocks = transitions.Keys
			.Select(position => position.Block)
			.Distinct()
			.Select(id => body.Blocks[id.Ordinal])
			.ToArray();
		var uses = blocks.ToDictionary(
			block => block.Id,
			block => CollectInstructionUses(body, block));
		var terminatorUses = blocks.ToDictionary(
			block => block.Id,
			block => MirOperandUses.Values(body, block.Terminator)
				.Distinct()
				.ToImmutableArray());
		var edges = new List<(MirFlowPosition Source, MirFlowPosition Target)>();
		var seeds = new Dictionary<MirFlowPosition, ImmutableHashSet<MirValueId>>();
		var universe = ImmutableHashSet.CreateBuilder<MirValueId>();

		foreach (var block in blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				if (block.Instructions[ordinal] is MirValueInstruction)
				{
					universe.Add(new MirValueId(block.Id, ordinal));
				}
			}

			foreach (var use in uses[block.Id].SelectMany(item => item))
			{
				universe.Add(use);
			}

			foreach (var use in terminatorUses[block.Id])
			{
				universe.Add(use);
			}
		}

		foreach (var (position, outgoing) in transitions)
		{
			var edgeUses = outgoing
				.SelectMany(transition => transition.Edge.Arguments)
				.ToImmutableHashSet();
			universe.UnionWith(edgeUses);
			seeds[position] = edgeUses;

			foreach (var transition in outgoing)
			{
				edges.Add((position, transition.Target));
			}
		}

		var domain = FlowDomain<ImmutableHashSet<MirValueId>>.MayUnion(
			"mir.value-liveness", FlowDirection.Backward, ImmutableHashSet<MirValueId>.Empty, universe.ToImmutable(), limits);
		var graph = FlowGraph<MirFlowPosition>.Create(transitions.Keys, edges);
		var solve = FlowSolver.Solve(
			domain,
			graph,
			seeds,
			(position, state) => ApplyBlockTransfer(body, uses, terminatorUses, position, state),
			cancellationToken: cancellationToken,
			limits: limits);

		if (!solve.Success)
		{
			failure = solve.Failure;

			return false;
		}

		var raw = solve.Result!;
		var dependencies = DependencyGraph.Empty
			.With("mir.graph", body.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture));
		var diagnostics = ImmutableArray.CreateBuilder<FlowDiagnostic>();

		foreach (var position in raw.Reachability.OrderBy(item => item.Block.Ordinal))
		{
			if (!raw.OutStates.ContainsKey(position))
			{
				var missingFactsMessage = "A reachable liveness position has no converged facts.";
				failure = new FlowSolveFailure(FlowSolveStatus.JoinRejected, missingFactsMessage);

				return false;
			}
		}

		var facts = AnalysisResult<MirFlowPosition, ImmutableHashSet<MirValueId>>.Publish(
			body.Revision,
			body.BodyInstanceId,
			PolicyRevision,
			raw.Reachability,
			raw.InStates,
			raw.OutStates,
			raw.EdgeStates,
			raw.ProgramPointFacts,
			diagnostics.ToImmutable(),
			dependencies.Versions);
		liveness = new MirValueLiveness(body, raw.OutStates, raw.InStates, uses, terminatorUses, facts);

		return true;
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
				if (!liveness._incoming.TryGetValue(transition.Target, out var successor))
					continue;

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

	/// <summary>
	/// Collects the ordered distinct operand-use sets for every instruction
	/// in one block.
	/// </summary>
	private static ImmutableArray<ImmutableArray<MirValueId>> CollectInstructionUses(MirBody body, MirBlock block)
	{
		return block.Instructions
			.Select(instruction => MirOperandUses.Values(body, instruction)
				.Distinct()
				.ToImmutableArray())
			.ToImmutableArray();
	}

	/// <summary>
	/// Applies the backward transfer function of one block to an outgoing
	/// live set, removing definitions and adding instruction uses in reverse.
	/// </summary>
	private static ImmutableHashSet<MirValueId> ApplyBlockTransfer(MirBody body,
		IReadOnlyDictionary<MirBlockId, ImmutableArray<ImmutableArray<MirValueId>>> uses,
		IReadOnlyDictionary<MirBlockId, ImmutableArray<MirValueId>> terminatorUses,
		MirFlowPosition position, ImmutableHashSet<MirValueId> state)
	{
		var block = body.Blocks[position.Block.Ordinal];
		var live = state.Union(terminatorUses[block.Id]);

		for (var ordinal = block.Instructions.Length - 1; ordinal >= 0; ordinal--)
		{
			live = Reverse(block, ordinal, live, uses[block.Id][ordinal]);
		}

		return live;
	}

	/// <summary>
	/// Applies one backward instruction step, killing a defined value before
	/// adding the operand uses that are live before the instruction.
	/// </summary>
	private static ImmutableHashSet<MirValueId> Reverse(MirBlock block, int ordinal, ImmutableHashSet<MirValueId> live,
		ImmutableArray<MirValueId> uses)
	{
		if (block.Instructions[ordinal] is MirValueInstruction)
		{
			live = live.Remove(new MirValueId(block.Id, ordinal));
		}

		return live.Union(uses);
	}
}
