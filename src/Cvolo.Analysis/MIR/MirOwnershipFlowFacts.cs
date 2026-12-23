using System.Collections.Immutable;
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
/// A provisional graph or a stale cleanup receipt yields no fact view.
/// </summary>
internal sealed class MirOwnershipFlowFacts : IMirOwnershipFlowFacts
{
	private readonly ImmutableHashSet<HirLocalId> _moved;
	private readonly ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> _exitCleanup;
	private readonly ImmutableArray<HirLocal> _locals;
	private readonly MirBodyInstanceId _instance;

	private MirOwnershipFlowFacts(MirBody graph, MirBodyInstanceId instance, ImmutableHashSet<HirLocalId> moved,
		ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> exitCleanup)
	{
		_instance = instance;
		_moved = moved;
		_exitCleanup = exitCleanup;
		_locals = graph.Locals;
		Revision = graph.Revision;
	}

	public MirGraphRevision Revision { get; }

	public MirBodyInstanceId Instance => _instance;

	public bool IsMoved(HirLocalId local)
	{
		return _moved.Contains(local);
	}

	public ImmutableArray<MirLocalCleanup> ExitCleanup(MirExitSite site)
	{
		return _exitCleanup.GetValueOrDefault(site, []);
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
	/// cleanup receipt and accepted semantic verification.
	/// </summary>
	internal static MirOwnershipFlowFacts? Capture(MirBody graph, MirCallEffects? effects = null)
	{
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

		var moved = ImmutableHashSet.CreateBuilder<HirLocalId>();
		foreach (var block in graph.Blocks)
		{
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
		}

		return new MirOwnershipFlowFacts(graph, instance, moved.ToImmutable(), graph.ExitCleanup);
	}
}
