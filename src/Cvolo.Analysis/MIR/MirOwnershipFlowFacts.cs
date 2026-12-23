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

	public MirGraphRevision Revision { get; }

	public MirBodyInstanceId Instance => _instance;

	public string PolicyRevision { get; } = MirOwnershipFlowFacts.SemanticPolicyRevision;

	/// <summary>
	/// Exact external dependency revisions captured with these facts.
	/// </summary>
	internal ImmutableDictionary<string, string> DependencyVersions => _dependencies;

	/// <summary>
	/// Canonical forward move-domain result published for this graph.
	/// </summary>
	internal AnalysisResult<MirBlockId, ImmutableHashSet<HirLocalId>> FlowFacts => _flow;

	public bool IsMoved(HirLocalId local)
	{
		return _moved.Contains(local);
	}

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

		if (!ReferenceEquals(graph.Revision, Revision) || !ReferenceEquals(graph.Revision, _flow.GraphRevision)
			|| graph.BodyInstanceId != Instance || !Equals(graph.BodyInstanceId, _flow.BodyInstance)
			|| !string.Equals(_flow.PolicyRevision, PolicyRevision, StringComparison.Ordinal))
		{
			return false;
		}

		if (graph.CleanupReceipt is not { } cleanup || !ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			|| !Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId))
		{
			return false;
		}

		return _dependencies.TryGetValue("mir.graph", out var graphDependency)
			&& string.Equals(graphDependency, graph.Revision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
			&& _dependencies.TryGetValue("mir.cleanup", out var cleanupDependency)
			&& string.Equals(cleanupDependency, cleanup.ElaboratedRevision.Identity.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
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

		if (graph.GraphState != MirGraphState.Verified || graph.BodyInstanceId is not { } instance
			|| graph.CleanupReceipt is not { } cleanup
			|| !ReferenceEquals(cleanup.ElaboratedRevision, graph.Revision)
			|| !Equals(cleanup.ElaboratedInstance, graph.BodyInstanceId)
			|| !MirStructuralVerifier.IsStructurallyValid(graph)
			|| !MirSemanticVerifier.IsValid(graph, effects)
			|| !new MirCleanupElaboration(graph, effects).IsValid())
		{
			return null;
		}

		var universe = graph.Locals.Select(local => local.Id).ToImmutableHashSet();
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
			(blockId, state) =>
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
			},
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
		var movedSet = raw.OutStates.Values.SelectMany(set => set).ToImmutableHashSet();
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
}
