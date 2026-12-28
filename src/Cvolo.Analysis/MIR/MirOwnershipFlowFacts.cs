using System.Collections.Immutable;
using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Ownership and flow facts projected from one authoritative verified MIR
/// graph. Later ownership/effect revision receipts may supply a richer
/// implementation without changing the consumers.
/// </summary>
internal interface IMirOwnershipFlowFacts
{
	/// <summary>
	/// Exact graph revision that supplied these facts.
	/// </summary>
	MirGraphRevision Revision { get; }

	/// <summary>
	/// Exact body instance that supplied these facts.
	/// </summary>
	MirBodyInstanceId Instance { get; }

	/// <summary>
	/// Policy revision that produced these facts.
	/// </summary>
	string PolicyRevision { get; }

	/// <summary>
	/// Returns whether the graph observed a move of the local.
	/// </summary>
	bool IsMoved(HirLocalId local);

	/// <summary>
	/// Returns whether a source span identifies a moved local origin.
	/// </summary>
	bool IsMovedAt(TextSpan span);

	/// <summary>
	/// Returns the exact exit cleanup obligations for a site.
	/// </summary>
	ImmutableArray<MirLocalCleanup> ExitCleanup(MirExitSite site);
}

/// <summary>
/// Fact view captured only from a verified, cleanup-elaborated MIR graph.
/// A provisional graph, stale cleanup receipt, or cancelled solve yields no
/// fact view.
/// </summary>
internal sealed class MirOwnershipFlowFacts : IMirOwnershipFlowFacts
{
	/// <summary>
	/// Semantic policy revision for ownership flow facts.
	/// </summary>
	internal const string SemanticPolicyRevision = "mir.ownership-flow.v1";

	private readonly ImmutableHashSet<HirLocalId> _moved;
	private readonly ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> _exitCleanup;
	private readonly ImmutableArray<HirLocal> _locals;
	private readonly MirBodyInstanceId _instance;
	private readonly ImmutableDictionary<string, string> _dependencies;
	private readonly AnalysisResult<MirBlockId, ImmutableHashSet<HirLocalId>> _flow;

	/// <summary>
	/// Stores one captured fact view bound to its graph, cleanup receipt
	/// and converged forward move-flow result.
	/// </summary>
	private MirOwnershipFlowFacts(MirBody graph, MirBodyInstanceId instance, ImmutableHashSet<HirLocalId> moved,
		ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> exitCleanup,
		AnalysisResult<MirBlockId, ImmutableHashSet<HirLocalId>> flow)
	{
		_instance = instance;
		_moved = moved;
		_exitCleanup = exitCleanup;
		_locals = graph.Locals;
		_dependencies = flow.DependencyVersions;
		_flow = flow;
		Revision = graph.Revision;
	}

	/// <summary>
	/// Gets the exact graph revision whose facts were captured.
	/// </summary>
	public MirGraphRevision Revision { get; }

	/// <summary>
	/// Gets the exact body instance whose facts were captured.
	/// </summary>
	public MirBodyInstanceId Instance
	{
		get => _instance;
	}

	/// <summary>
	/// Gets the policy revision stamped onto these captured facts.
	/// </summary>
	public string PolicyRevision { get; } = MirOwnershipFlowFacts.SemanticPolicyRevision;

	/// <summary>
	/// Exact external dependency revisions captured with these facts.
	/// </summary>
	internal ImmutableDictionary<string, string> DependencyVersions
	{
		get => _dependencies;
	}

	/// <summary>
	/// Canonical forward move-domain result published for this graph.
	/// </summary>
	internal AnalysisResult<MirBlockId, ImmutableHashSet<HirLocalId>> FlowFacts
	{
		get => _flow;
	}

	/// <summary>
	/// Checks whether the graph observed a move of the local.
	/// </summary>
	public bool IsMoved(HirLocalId local)
	{
		return _moved.Contains(local);
	}

	/// <summary>
	/// Returns the exact exit cleanup obligations recorded for one exit
	/// site, or an empty set when the site has no obligations.
	/// </summary>
	public ImmutableArray<MirLocalCleanup> ExitCleanup(MirExitSite site)
	{
		return _exitCleanup.GetValueOrDefault(site, []);
	}

	/// <summary>
	/// Returns whether these facts still match the exact graph, body
	/// instance, cleanup receipt, and policy revision.
	/// </summary>
	internal bool Matches(MirBody graph, string policyRevision)
	{
		if (!string.Equals(PolicyRevision, policyRevision, StringComparison.Ordinal))
		{
			return false;
		}

		if (!ReferenceEquals(graph.Revision, Revision))
		{
			return false;
		}

		if (!ReferenceEquals(graph.Revision, _flow.GraphRevision))
		{
			return false;
		}

		if (graph.BodyInstanceId != Instance)
		{
			return false;
		}

		if (!Equals(graph.BodyInstanceId, _flow.BodyInstance))
		{
			return false;
		}

		if (!string.Equals(_flow.PolicyRevision, PolicyRevision, StringComparison.Ordinal))
		{
			return false;
		}

		if (graph.CleanupReceipt is not { } cleanup)
		{
			return false;
		}

		if (!ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision))
		{
			return false;
		}

		if (!Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId))
		{
			return false;
		}

		if (!_dependencies.TryGetValue("mir.graph", out var graphDependency))
		{
			return false;
		}

		var graphIdentity = graph.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture);
		if (!string.Equals(graphDependency, graphIdentity, StringComparison.Ordinal))
		{
			return false;
		}

		if (!_dependencies.TryGetValue("mir.cleanup", out var cleanupDependency))
		{
			return false;
		}

		var cleanupIdentity = cleanup.ElaboratedRevision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture);

		return string.Equals(cleanupDependency, cleanupIdentity, StringComparison.Ordinal);
	}

	/// <summary>
	/// Checks whether a source span matches a moved local origin.
	/// </summary>
	public bool IsMovedAt(TextSpan span)
	{
		foreach (var local in _locals)
		{
			if (_moved.Contains(local.Id) && local.Origin.Span.Equals(span))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Captures facts only for an exact verified graph with a matching
	/// cleanup receipt and accepted semantic verification. The move set is
	/// obtained from one converged forward flow-domain solve.
	/// </summary>
	internal static MirOwnershipFlowFacts? Capture(MirBody graph, MirCallEffects? effects = null,
		CancellationToken cancellationToken = default, FlowTerminationPolicy? limits = null)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return null;
		}

		if (graph.GraphState != MirGraphState.Verified)
		{
			return null;
		}

		if (graph.BodyInstanceId is not { } instance)
		{
			return null;
		}

		if (graph.CleanupReceipt is not { } cleanup)
		{
			return null;
		}

		if (!ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision))
		{
			return null;
		}

		if (!Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId))
		{
			return null;
		}

		if (!MirStructuralVerifier.IsStructurallyValid(graph))
		{
			return null;
		}

		if (!MirSemanticVerifier.IsValid(graph, effects))
		{
			return null;
		}

		if (!new MirCleanupElaboration(graph, effects).IsValid())
		{
			return null;
		}

		var universe = graph.Locals
			.Select(local => local.Id)
			.ToImmutableHashSet();
		var domain = FlowDomain<ImmutableHashSet<HirLocalId>>.MayUnion(
			"mir.ownership-flow", FlowDirection.Forward, ImmutableHashSet<HirLocalId>.Empty, universe, limits);
		var edges = new List<(MirBlockId Source, MirBlockId Target)>();

		foreach (var block in graph.Blocks)
		{
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				edges.Add((block.Id, edge.Target));
			}
		}

		var flowGraph = FlowGraph<MirBlockId>.Create(graph.Blocks.Select(block => block.Id), edges, graph.Entry);
		var solve = FlowSolver.Solve(
			domain,
			flowGraph,
			new Dictionary<MirBlockId, ImmutableHashSet<HirLocalId>>
			{
				[graph.Entry] = ImmutableHashSet<HirLocalId>.Empty
			},
			(blockId, state) => ApplyBlockTransfer(graph, blockId, state),
			cancellationToken: cancellationToken,
			limits: limits);
		if (!solve.Success)
		{
			return null;
		}

		var raw = solve.Result!;
		var dependencies = DependencyGraph.Empty
			.With("mir.graph", graph.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture))
			.With("mir.cleanup", cleanup.ElaboratedRevision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture));
		var movedSet = raw.OutStates.Values
			.SelectMany(set => set)
			.ToImmutableHashSet();
		var flow = AnalysisResult<MirBlockId, ImmutableHashSet<HirLocalId>>.Publish(
			graph.Revision,
			graph.BodyInstanceId,
			SemanticPolicyRevision,
			raw.Reachability,
			raw.InStates,
			raw.OutStates,
			raw.EdgeStates,
			raw.ProgramPointFacts,
			[],
			dependencies.Versions);

		return new MirOwnershipFlowFacts(graph, instance, movedSet, graph.ExitCleanup, flow);
	}

	/// <summary>
	/// Transfers the forward move set through one block by adding locals
	/// whose addresses are staged by move instructions in that block.
	/// </summary>
	private static ImmutableHashSet<HirLocalId> ApplyBlockTransfer(MirBody graph, MirBlockId blockId,
		ImmutableHashSet<HirLocalId> state)
	{
		var moved = state.ToBuilder();
		var block = graph.Blocks[blockId.Ordinal];

		foreach (var instruction in block.Instructions)
		{
			if (instruction is not MirStageMove move)
			{
				continue;
			}

			var source = graph.Blocks[move.Source.Block.Ordinal].Instructions[move.Source.Ordinal];
			if (source is MirLocalAddress address)
			{
				moved.Add(address.Local);
			}
		}

		return moved.ToImmutable();
	}
}
