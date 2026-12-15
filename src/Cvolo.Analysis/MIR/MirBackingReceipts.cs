using System.Collections.Immutable;
using Cvolo.Analysis.Ownership;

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
				|| owners.Any(owner => !MatchesReservation(owner)))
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

		bool MatchesReservation(MirBackingDisposition owner)
		{
			if (owner.Kind is not (MirBackingDispositionKind.Release or MirBackingDispositionKind.Transfer)
				|| owner.Kind == MirBackingDispositionKind.Transfer && (owner.ConditionalBacking || owner.ConditionalValue || owner.MayBeUnpublished))
				return false;

			var reservation = owner.Reservation;
			if (!ReferenceEquals(reservation.Block.Revision, graph.Revision)
				|| reservation.Block.Ordinal < 0 || reservation.Block.Ordinal >= graph.Blocks.Length)
				return false;

			var block = graph.Blocks[reservation.Block.Ordinal];
			return block.Id == reservation.Block && reservation.Ordinal >= 0 && reservation.Ordinal < block.Instructions.Length
				&& block.Instructions[reservation.Ordinal] is MirHeapReserve reserve && reserve.Local == owner.Local;
		}
	}
}
