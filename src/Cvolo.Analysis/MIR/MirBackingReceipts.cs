using System.Collections.Immutable;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Compares final graph release/transfer operations with the independent
/// activation solver's reservation receipts. No source declaration or
/// atomic-publication assumption is needed at this boundary.
/// </summary>
internal static class MirBackingReceipts
{
	internal static bool Matches(MirBody graph, IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		var visited = new HashSet<MirExitSite>();
		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is MirReturn returned
				&& !MatchExit(new MirExitSite(block.Id, null), returned.CleanupOperations, returned.TransferredBackings))
				return false;

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				if (!MatchExit(new MirExitSite(block.Id, edge.Target), edge.CleanupOperations, []))
					return false;
			}
		}

		return visited.Count == dispositions.Count
			&& graph.ExitCleanup.All(pair => !pair.Value.Any(owner => owner.ReleasesBacking) || visited.Contains(pair.Key));

		bool MatchExit(MirExitSite site, ImmutableArray<MirBoundCleanupStep> operations, ImmutableArray<MirPlaceId> transfers)
		{
			var obligations = graph.ExitCleanup.GetValueOrDefault(site, []).Where(owner => owner.ReleasesBacking).ToArray();
			var operationsWithBacking = operations.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking).ToArray();
			if (!dispositions.TryGetValue(site, out var owners))
				return site.Target is not null && obligations.Length == 0 && operationsWithBacking.Length == 0 && transfers.IsEmpty;

			visited.Add(site);
			if (owners.IsDefault || owners.Select(owner => owner.Local).Distinct().Count() != owners.Length
				|| owners.Any(owner => owner.Kind == MirBackingDispositionKind.Unresolved || !MatchesReservation(graph, owner)))
				return false;

			var releases = owners.Where(owner => owner.Kind == MirBackingDispositionKind.Release).ToArray();
			var transferred = owners.Where(owner => owner.Kind == MirBackingDispositionKind.Transfer).ToArray();
			if (releases.Length != obligations.Length || releases.Length != operationsWithBacking.Length
				|| transferred.Length != transfers.Length || !transferred.Select(owner => owner.Reservation).ToHashSet().SetEquals(transfers))
				return false;

			for (var index = 0; index < releases.Length; index++)
			{
				var owner = releases[index];
				var obligation = obligations[index];
				if (owner.Local != obligation.Local || owner.ConditionalBacking != obligation.ConditionalBacking
					|| owner.ConditionalValue != obligation.ConditionalValue || owner.MayBeUnpublished != obligation.MayBeUnpublished
					|| owner.Reservation != operationsWithBacking[index].Reservation)
					return false;
			}

			return true;
		}
	}

	/// <summary>
	/// A release-only query has no final executable cleanup graph and
	/// cannot contain a transfer. Check its independent activation
	/// receipts against the ordered symbolic release program and actual
	/// exiting scopes before projecting either half to source syntax.
	/// An unresolved reservation is not a release or a transfer.
	/// </summary>
	internal static bool MatchesPrivate(MirBody graph,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> obligations,
		IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		if (obligations.Count != dispositions.Count)
			return false;

		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var exitScopes = new Dictionary<MirExitSite, ImmutableArray<HirRegionId>>();
		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is MirReturn returned)
			{
				if (!returned.TransferredBackings.IsEmpty)
					return false;

				exitScopes.Add(new MirExitSite(block.Id, null), returned.ExitedScopes);
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				var site = new MirExitSite(block.Id, edge.Target);
				if (exitScopes.TryGetValue(site, out var previous))
				{
					if (!previous.SequenceEqual(edge.ExitedScopes))
						return false;
				}
				else
				{
					exitScopes.Add(site, edge.ExitedScopes);
				}
			}
		}

		foreach (var (site, owners) in dispositions)
		{
			if (!exitScopes.TryGetValue(site, out var exited) || !obligations.TryGetValue(site, out var cleanup)
				|| owners.IsDefault || cleanup.IsDefault
				|| owners.Select(owner => owner.Local).Distinct().Count() != owners.Length
				|| cleanup.Select(owner => owner.Local).Distinct().Count() != cleanup.Length
				|| owners.Any(owner => owner.Kind is not (MirBackingDispositionKind.Release or MirBackingDispositionKind.Unresolved)
					|| !MatchesReservation(graph, owner)))
				return false;

			// Only obligations from exited storage can be selected.
			// Preserve the actual lexical order, including unresolved
			// reservations interleaved with selected release receipts.
			var ordered = exited.SelectMany(scope => scopes[scope].OwnedCleanup).ToArray();
			var position = -1;
			foreach (var owner in owners)
			{
				var next = Array.IndexOf(ordered, owner.Local);
				if (next <= position)
					return false;

				position = next;
			}

			var releases = owners.Where(owner => owner.Kind == MirBackingDispositionKind.Release).ToArray();
			var selected = cleanup.Where(owner => owner.ReleasesBacking).ToArray();
			if (releases.Length != selected.Length)
				return false;

			for (var index = 0; index < releases.Length; index++)
			{
				var receipt = releases[index];
				var obligation = selected[index];
				if (receipt.Local != obligation.Local || !obligation.DestroysValue
					|| receipt.ConditionalBacking != obligation.ConditionalBacking
					|| receipt.ConditionalValue != obligation.ConditionalValue
					|| receipt.MayBeUnpublished != obligation.MayBeUnpublished
					|| receipt.MayBeUnpublished || receipt.ConditionalBacking != receipt.ConditionalValue)
					return false;
			}
		}

		// Unexecuted detached cleanup bodies need no receipt. Every
		// represented normal terminal must still have its own record.
		return graph.Blocks.Where(block => block.Terminator is MirReturn)
			.All(block => dispositions.ContainsKey(new MirExitSite(block.Id, null)));
	}

	/// <summary>
	/// Reservation identity is graph-local and names the same heap
	/// storage activation in the checked source publication.
	/// </summary>
	private static bool MatchesReservation(MirBody graph, MirBackingDisposition owner)
	{
		if (owner.Kind is not (MirBackingDispositionKind.Release or MirBackingDispositionKind.Transfer or MirBackingDispositionKind.Unresolved)
			|| owner.Kind == MirBackingDispositionKind.Transfer && (owner.ConditionalBacking || owner.ConditionalValue || owner.MayBeUnpublished)
			|| !ReferenceEquals(owner.Local.Revision, graph.SourceRevision)
			|| owner.Local.Ordinal < 0 || owner.Local.Ordinal >= graph.Locals.Length
			|| graph.Locals[owner.Local.Ordinal] is not { IsHeapAllocated: true } local || local.Id != owner.Local)
			return false;

		var reservation = owner.Reservation;
		if (!ReferenceEquals(reservation.Block.Revision, graph.Revision)
			|| reservation.Block.Ordinal < 0 || reservation.Block.Ordinal >= graph.Blocks.Length)
			return false;

		var block = graph.Blocks[reservation.Block.Ordinal];
		return block.Id == reservation.Block && reservation.Ordinal >= 0 && reservation.Ordinal < block.Instructions.Length
			&& block.Instructions[reservation.Ordinal] is MirHeapReserve reserve && reserve.Local == owner.Local
			&& reserve.Type.Equals(local.Type);
	}
}
