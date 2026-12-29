using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Compares final graph release/transfer operations with the independent
/// activation solver's reservation receipts. No source declaration or
/// atomic-publication assumption is needed at this boundary.
/// </summary>
internal static class MirBackingReceipts
{
	/// <summary>
	/// Checks that the graph's release and transfer operations match the
	/// independent activation receipts for every executable exit.
	/// </summary>
	internal static bool Matches(MirBody graph, IReadOnlyDictionary<MirExitSite, ImmutableArray<MirBackingDisposition>> dispositions)
	{
		if (graph.PrivateBackingRelease)
			return MatchesPrivate(graph, graph.ExitCleanup, dispositions);

		var visited = new HashSet<MirExitSite>();

		foreach (var block in graph.Blocks)
		{
			if (block.Terminator is MirReturn returned)
			{
				var returnSite = new MirExitSite(block.Id, null);
				var matchedReturn = MatchExit(returnSite, returned.CleanupOperations, returned.TransferredBackings);
				if (!matchedReturn)
				{
					return false;
				}
			}

			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				var edgeSite = new MirExitSite(block.Id, edge.Target);
				var matchedEdge = MatchExit(edgeSite, edge.CleanupOperations, []);
				if (!matchedEdge)
				{
					return false;
				}
			}
		}

		if (visited.Count != dispositions.Count)
		{
			return false;
		}

		foreach (var pair in graph.ExitCleanup)
		{
			var hasReleasingOwner = pair.Value.Any(owner => owner.ReleasesBacking);
			if (hasReleasingOwner && !visited.Contains(pair.Key))
			{
				return false;
			}
		}

		return true;

		// <summary>
		// Compares one exit receipt with its ordered cleanup operations and
		// records the visited exit when a receipt exists.
		// </summary>
		bool MatchExit(MirExitSite site, ImmutableArray<MirBoundCleanupStep> operations, ImmutableArray<MirPlaceId> transfers)
		{
			var obligations = graph.ExitCleanup
				.GetValueOrDefault(site, [])
				.Where(owner => owner.ReleasesBacking)
				.ToArray();
			var operationsWithBacking = operations
				.Where(step => step.Step.Kind == MirDropStepKind.ReleaseBacking)
				.ToArray();

			if (!dispositions.TryGetValue(site, out var owners))
			{
				if (site.Target is null)
				{
					return false;
				}

				if (obligations.Length != 0 || operationsWithBacking.Length != 0)
				{
					return false;
				}

				return transfers.IsEmpty;
			}

			visited.Add(site);

			if (owners.IsDefault)
			{
				return false;
			}

			var distinctLocals = owners
				.Select(owner => owner.Local)
				.Distinct()
				.Count();
			if (distinctLocals != owners.Length)
			{
				return false;
			}

			if (owners.Any(owner => IsInvalidReceiptOwner(graph, owner)))
			{
				return false;
			}

			var releases = owners
				.Where(owner => owner.Kind == MirBackingDispositionKind.Release)
				.ToArray();
			var transferred = owners
				.Where(owner => owner.Kind == MirBackingDispositionKind.Transfer)
				.ToArray();

			if (releases.Length != obligations.Length)
			{
				return false;
			}

			if (releases.Length != operationsWithBacking.Length)
			{
				return false;
			}

			if (transferred.Length != transfers.Length)
			{
				return false;
			}

			var transferredReservations = transferred
				.Select(owner => owner.Reservation)
				.ToHashSet();
			if (!transferredReservations.SetEquals(transfers))
			{
				return false;
			}

			for (var index = 0; index < releases.Length; index++)
			{
				var owner = releases[index];
				var obligation = obligations[index];
				var release = operationsWithBacking[index];

				if (owner.Local != obligation.Local)
				{
					return false;
				}

				if (owner.ConditionalBacking != obligation.ConditionalBacking)
				{
					return false;
				}

				if (owner.ConditionalValue != obligation.ConditionalValue)
				{
					return false;
				}

				if (owner.MayBeUnpublished != obligation.MayBeUnpublished)
				{
					return false;
				}

				if (owner.Reservation != release.Reservation || release.Local != owner.Local)
				{
					return false;
				}

				if (release.Step.Type != graph.Locals[owner.Local.Ordinal].Type)
				{
					return false;
				}

				if (!MatchesPhysicalBackingTriple(graph, operations, release, owner))
				{
					return false;
				}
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
		if (guardIndex < 0 || guardIndex + 2 >= operations.Length)
		{
			return false;
		}

		if (operations[guardIndex + 1] != release)
		{
			return false;
		}

		if (release.Step.Kind != MirDropStepKind.ReleaseBacking)
		{
			return false;
		}

		if (release.Step.Slot is not null || release.Step.Callable is not null)
		{
			return false;
		}

		if (release.Place is not null || release.Value is not null || release.Receiver is not null)
		{
			return false;
		}

		var guard = operations[guardIndex];
		var discharge = operations[guardIndex + 2];

		if (guard.Step.Kind != MirDropStepKind.GuardBacking || guard.Step.Parent != -1)
		{
			return false;
		}

		if (discharge.Step.Kind != MirDropStepKind.DischargeBacking || discharge.Step.Parent != guardIndex)
		{
			return false;
		}

		var backingSteps = new[] { guard, release, discharge };

		foreach (var step in backingSteps)
		{
			if (step.Local != owner.Local || step.Reservation != owner.Reservation)
			{
				return false;
			}

			if (step.Step.Type != release.Step.Type || step.Scope != release.Scope || step.Origin != release.Origin)
			{
				return false;
			}

			if (step.Step.Slot is not null || step.Step.Callable is not null)
			{
				return false;
			}

			if (step.Place is not null || step.Value is not null || step.Receiver is not null)
			{
				return false;
			}

			if (!Equals(step.Allocation, release.Allocation))
			{
				return false;
			}

			if (!string.Equals(step.AllocatorIdentity, release.AllocatorIdentity, StringComparison.Ordinal))
			{
				return false;
			}

			if (!string.Equals(step.AllocatorInstanceIdentity, release.AllocatorInstanceIdentity, StringComparison.Ordinal))
			{
				return false;
			}

			if (!string.Equals(step.PlanIdentity, release.PlanIdentity, StringComparison.Ordinal))
			{
				return false;
			}

			if (step.ByteLength != release.ByteLength)
			{
				return false;
			}

			if (step.AllocationProvider != release.AllocationProvider)
			{
				return false;
			}

			if (step.InitializedExtent != release.InitializedExtent)
			{
				return false;
			}
		}

		var hasRealPlan = HasRealAllocationPlan(graph);
		if (!hasRealPlan)
			return release.Allocation is null;

		if (owner.Local.Ordinal < 0 || owner.Local.Ordinal >= graph.Locals.Length)
			return false;

		var local = graph.Locals[owner.Local.Ordinal];
		var allocation = MirCleanupPlanner.ResolveAllocation(graph, local, owner.Reservation,
			OwnerObligationId.ForLocal(owner.Local));
		if (!allocation.IsValid())
		{
			return false;
		}

		if (release.Allocation != allocation.Id)
		{
			return false;
		}

		if (!string.Equals(release.AllocatorIdentity, allocation.AllocatorIdentity, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(release.AllocatorInstanceIdentity, allocation.AllocatorInstanceIdentity, StringComparison.Ordinal))
		{
			return false;
		}

		if (!string.Equals(release.PlanIdentity, allocation.PlanIdentity, StringComparison.Ordinal))
		{
			return false;
		}

		if (release.ByteLength != allocation.ByteLength)
		{
			return false;
		}

		if (release.AllocationProvider != allocation.Provider)
		{
			return false;
		}

		if (release.InitializedExtent != allocation.InitializedExtent)
		{
			return false;
		}

		if (allocation.Provider == MirAllocationProvider.Hosted)
		{
			return allocation.RequiresProviderCall;
		}

		return !allocation.RequiresProviderCall;
	}

	/// <summary>
	/// Checks whether the graph carries at least one non-synthetic
	/// allocation plan that requires physical allocation evidence.
	/// </summary>
	private static bool HasRealAllocationPlan(MirBody graph)
	{
		if (graph.AllocationPlans.IsDefault)
		{
			return false;
		}

		return graph.AllocationPlans.Any(plan => IsRealAllocationPlan(plan));
	}

	/// <summary>
	/// Checks whether one allocation plan is present and requires real
	/// allocation rather than synthetic extension evidence.
	/// </summary>
	private static bool IsRealAllocationPlan(MirAllocationPlan? plan)
	{
		if (plan is null)
		{
			return false;
		}

		return plan.Mode != MirAllocationMode.Synthetic;
	}

	/// <summary>
	/// Checks whether an owner receipt is unresolved or fails its
	/// reservation binding on the supplied graph.
	/// </summary>
	private static bool IsInvalidReceiptOwner(MirBody graph, MirBackingDisposition owner)
	{
		if (owner.Kind == MirBackingDispositionKind.Unresolved)
		{
			return true;
		}

		return !MatchesReservation(graph, owner);
	}

	/// <summary>
	/// Checks whether a private-release receipt owner is outside the allowed
	/// release/unresolved kinds or fails its reservation binding.
	/// </summary>
	private static bool IsInvalidPrivateReceiptOwner(MirBody graph, MirBackingDisposition owner)
	{
		if (owner.Kind is not (MirBackingDispositionKind.Release or MirBackingDispositionKind.Unresolved))
		{
			return true;
		}

		return !MatchesReservation(graph, owner);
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
			if (!exitScopes.TryGetValue(site, out var exited))
			{
				return false;
			}

			if (!obligations.TryGetValue(site, out var cleanup))
			{
				return false;
			}

			if (owners.IsDefault || cleanup.IsDefault)
			{
				return false;
			}

			var ownerLocalCount = owners
				.Select(owner => owner.Local)
				.Distinct()
				.Count();
			if (ownerLocalCount != owners.Length)
			{
				return false;
			}

			var cleanupLocalCount = cleanup
				.Select(owner => owner.Local)
				.Distinct()
				.Count();
			if (cleanupLocalCount != cleanup.Length)
			{
				return false;
			}

			if (owners.Any(owner => IsInvalidPrivateReceiptOwner(graph, owner)))
			{
				return false;
			}

			// Only obligations from exited storage can be selected.
			// Preserve the actual lexical order, including unresolved
			// reservations interleaved with selected release receipts.
			if (exited.Any(scope => !scopes.ContainsKey(scope)))
				return false;

			var ordered = exited
				.SelectMany(scope => scopes[scope].OwnedCleanup)
				.ToArray();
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

			var releases = owners
				.Where(owner => owner.Kind == MirBackingDispositionKind.Release)
				.ToArray();
			var selected = cleanup
				.Where(owner => owner.ReleasesBacking)
				.ToArray();
			if (releases.Length != selected.Length)
				return false;

			for (var index = 0; index < releases.Length; index++)
			{
				var receipt = releases[index];
				var obligation = selected[index];
				if (receipt.Local != obligation.Local)
				{
					return false;
				}

				if (!obligation.DestroysValue)
				{
					return false;
				}

				if (receipt.ConditionalBacking != obligation.ConditionalBacking)
				{
					return false;
				}

				if (receipt.ConditionalValue != obligation.ConditionalValue)
				{
					return false;
				}

				if (receipt.MayBeUnpublished != obligation.MayBeUnpublished)
				{
					return false;
				}

				if (receipt.MayBeUnpublished || receipt.ConditionalBacking != receipt.ConditionalValue)
				{
					return false;
				}
			}
		}

		// Unexecuted detached cleanup bodies need no receipt. Every
		// represented normal terminal must still have its own record.
		return graph.Blocks
			.Where(block => block.Terminator is MirReturn)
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
			if (!ReferenceEquals(localId.Revision, graph.SourceRevision))
			{
				return false;
			}

			if (localId.Ordinal < 0 || localId.Ordinal >= graph.Locals.Length)
			{
				return false;
			}

			if (!obligation.DestroysValue)
			{
				return false;
			}

			var local = graph.Locals[localId.Ordinal];
			if (local.Id != localId)
			{
				return false;
			}

			if (local.IsHeapAllocated != obligation.ReleasesBacking)
			{
				return false;
			}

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
		if (owner.Kind is not (MirBackingDispositionKind.Release or MirBackingDispositionKind.Transfer or MirBackingDispositionKind.Unresolved))
		{
			return false;
		}

		if (owner.Kind == MirBackingDispositionKind.Transfer)
		{
			if (owner.ConditionalBacking || owner.ConditionalValue || owner.MayBeUnpublished)
			{
				return false;
			}
		}

		if (!ReferenceEquals(owner.Local.Revision, graph.SourceRevision))
		{
			return false;
		}

		if (owner.Local.Ordinal < 0 || owner.Local.Ordinal >= graph.Locals.Length)
		{
			return false;
		}

		if (graph.Locals[owner.Local.Ordinal] is not { IsHeapAllocated: true } local)
		{
			return false;
		}

		if (local.Id != owner.Local)
		{
			return false;
		}

		var reservation = owner.Reservation;
		if (!ReferenceEquals(reservation.Block.Revision, graph.Revision))
		{
			return false;
		}

		if (reservation.Block.Ordinal < 0 || reservation.Block.Ordinal >= graph.Blocks.Length)
		{
			return false;
		}

		var block = graph.Blocks[reservation.Block.Ordinal];
		if (block.Id != reservation.Block)
		{
			return false;
		}

		if (reservation.Ordinal < 0 || reservation.Ordinal >= block.Instructions.Length)
		{
			return false;
		}

		if (block.Instructions[reservation.Ordinal] is not MirHeapReserve reserve)
		{
			return false;
		}

		if (reserve.Local != owner.Local)
		{
			return false;
		}

		return reserve.Type.Equals(local.Type);
	}
}
