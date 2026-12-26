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
		if (graph.PrivateBackingRelease)
			return MatchesPrivate(graph, graph.ExitCleanup, dispositions);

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
				var release = operationsWithBacking[index];
				if (owner.Local != obligation.Local || owner.ConditionalBacking != obligation.ConditionalBacking
					|| owner.ConditionalValue != obligation.ConditionalValue || owner.MayBeUnpublished != obligation.MayBeUnpublished
					|| owner.Reservation != release.Reservation || release.Local != owner.Local
					|| release.Step.Type != graph.Locals[owner.Local.Ordinal].Type
					|| !MatchesPhysicalBackingTriple(graph, operations, release, owner))
					return false;
			}

			return true;
		}
	}

	/// <summary>
	/// The receipt does not authorize a physical release merely because
	/// the release step names the selected reservation. Require the
	/// complete enclosing guard and discharge to identify that same
	/// owner and reservation on one lexical source exit.
	/// </summary>
	private static bool MatchesPhysicalBackingTriple(MirBody graph, ImmutableArray<MirBoundCleanupStep> operations,
		MirBoundCleanupStep release, MirBackingDisposition owner)
	{
		var guardIndex = release.Step.Parent;
		if (guardIndex < 0 || guardIndex + 2 >= operations.Length
			|| operations[guardIndex + 1] != release
			|| release.Step.Kind != MirDropStepKind.ReleaseBacking
			|| release.Step.Slot is not null || release.Step.Callable is not null
			|| release.Place is not null || release.Value is not null || release.Receiver is not null)
			return false;

		var guard = operations[guardIndex];
		var discharge = operations[guardIndex + 2];
		if (guard.Step.Kind != MirDropStepKind.GuardBacking || guard.Step.Parent != -1
			|| discharge.Step.Kind != MirDropStepKind.DischargeBacking || discharge.Step.Parent != guardIndex)
			return false;

		foreach (var step in new[] { guard, release, discharge })
		{
			if (step.Local != owner.Local || step.Reservation != owner.Reservation
				|| step.Step.Type != release.Step.Type || step.Scope != release.Scope || step.Origin != release.Origin
				|| step.Step.Slot is not null || step.Step.Callable is not null
				|| step.Place is not null || step.Value is not null || step.Receiver is not null)
				return false;

			if (!Equals(step.Allocation, release.Allocation)
				|| !string.Equals(step.AllocatorIdentity, release.AllocatorIdentity, StringComparison.Ordinal)
				|| !string.Equals(step.AllocatorInstanceIdentity, release.AllocatorInstanceIdentity, StringComparison.Ordinal)
				|| !string.Equals(step.PlanIdentity, release.PlanIdentity, StringComparison.Ordinal)
				|| step.ByteLength != release.ByteLength
				|| step.AllocationProvider != release.AllocationProvider
				|| step.InitializedExtent != release.InitializedExtent)
				return false;
		}

		var hasRealPlan = !graph.AllocationPlans.IsDefault
			&& graph.AllocationPlans.Any(plan => plan is not null && plan.Mode != MirAllocationMode.Synthetic);
		if (!hasRealPlan)
			return release.Allocation is null;

		if (owner.Local.Ordinal < 0 || owner.Local.Ordinal >= graph.Locals.Length)
			return false;

		var local = graph.Locals[owner.Local.Ordinal];
		var allocation = MirCleanupPlanner.ResolveAllocation(graph, local, owner.Reservation,
			OwnerObligationId.ForLocal(owner.Local));
		if (!allocation.IsValid() || release.Allocation != allocation.Id
			|| !string.Equals(release.AllocatorIdentity, allocation.AllocatorIdentity, StringComparison.Ordinal)
			|| !string.Equals(release.AllocatorInstanceIdentity, allocation.AllocatorInstanceIdentity, StringComparison.Ordinal)
			|| !string.Equals(release.PlanIdentity, allocation.PlanIdentity, StringComparison.Ordinal)
			|| release.ByteLength != allocation.ByteLength
			|| release.AllocationProvider != allocation.Provider
			|| release.InitializedExtent != allocation.InitializedExtent)
			return false;

		return allocation.Provider == MirAllocationProvider.Hosted
			? allocation.RequiresProviderCall
			: !allocation.RequiresProviderCall;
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
			if (exited.Any(scope => !scopes.ContainsKey(scope)))
				return false;

			var ordered = exited.SelectMany(scope => scopes[scope].OwnedCleanup).ToArray();
			if (!MatchesPrivateCleanup(graph, cleanup, ordered))
				return false;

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
	/// The release-only program also carries ordinary value destruction at
	/// lexical exits. Check the entire ordered program, not just the heap
	/// subsequence: an unresolved heap owner must never be disguised
	/// as a value-only obligation, and no hidden owner may move past another
	/// lexical owner.
	/// </summary>
	private static bool MatchesPrivateCleanup(MirBody graph, ImmutableArray<MirLocalCleanup> cleanup,
		HirLocalId[] ordered)
	{
		var position = -1;
		foreach (var obligation in cleanup)
		{
			var localId = obligation.Local;
			if (!ReferenceEquals(localId.Revision, graph.SourceRevision)
				|| localId.Ordinal < 0 || localId.Ordinal >= graph.Locals.Length
				|| !obligation.DestroysValue)
				return false;

			var local = graph.Locals[localId.Ordinal];
			if (local.Id != localId || local.IsHeapAllocated != obligation.ReleasesBacking)
				return false;

			var next = Array.IndexOf(ordered, localId);
			if (next <= position)
				return false;

			position = next;
			if (obligation.ReleasesBacking)
				continue;

			if (obligation.ConditionalBacking || obligation.ConditionalValue || obligation.MayBeUnpublished)
				return false;
		}

		return true;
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
