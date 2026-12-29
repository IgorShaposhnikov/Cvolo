using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Cleanup authority is an unforgeable transaction-local capability. It grants
/// access only to the selected action and exact owner, never to ordinary code,
/// caller stack frames or unrelated callbacks.
/// </summary>
internal sealed record MirCleanupAuthority(
	string AuthorityId,
	MirGraphRevision Revision,
	MirBlockId TransactionBlock,
	int BeginOrdinal,
	OwnerObligationId SelectedOwner,
	CleanupActionKind PermittedAction)
{
	/// <summary>
	/// Checks that the authority belongs to the exact revision and existing
	/// transaction block of the supplied body.
	/// </summary>
	internal bool IsFor(MirBody body)
	{
		if (!ReferenceEquals(Revision, body.Revision))
		{
			return false;
		}

		if (TransactionBlock.Revision != body.Revision)
		{
			return false;
		}

		if (TransactionBlock.Ordinal < 0 || TransactionBlock.Ordinal >= body.Blocks.Length)
		{
			return false;
		}

		if (BeginOrdinal < 0)
		{
			return false;
		}

		return !string.IsNullOrWhiteSpace(AuthorityId);
	}

	/// <summary>
	/// Checks whether the capability permits the requested action on the
	/// selected owner outside callback execution.
	/// </summary>
	internal bool Permits(OwnerObligationId owner, CleanupActionKind action, bool isCallback)
	{
		if (isCallback)
		{
			return false;
		}

		if (SelectedOwner != owner)
		{
			return false;
		}

		return PermittedAction == action;
	}

	/// <summary>
	/// Checks whether the authority is still attached to an active
	/// transaction that has not reached a terminal phase.
	/// </summary>
	internal bool IsActiveFor(MirOwnerTransaction transaction)
	{
		if (!ReferenceEquals(transaction.Authority, this))
		{
			return false;
		}

		return transaction.Phase is not (MirOwnerTransactionPhase.Completed
			or MirOwnerTransactionPhase.Failed);
	}
}

/// <summary>
/// Lifecycle phase of a destructive or replacement transaction over one
/// destination owner.
/// </summary>
internal enum MirOwnerTransactionPhase
{
	/// <summary>
	/// The transaction has been prepared but cleanup has not started.
	/// </summary>
	Prepared,

	/// <summary>
	/// Old-owner cleanup actions are pending execution.
	/// </summary>
	PendingCleanup,

	/// <summary>
	/// The old owner destructor is running.
	/// </summary>
	Destroying,

	/// <summary>
	/// Old cleanup completed and the destination awaits its new owner.
	/// </summary>
	Replacing,

	/// <summary>
	/// The transaction finished successfully and no pending old owner remains.
	/// </summary>
	Completed,

	/// <summary>
	/// The transaction ended in failure or a non-returning path.
	/// </summary>
	Failed
}

/// <summary>
/// Classified outcome of an owner transaction path.
/// </summary>
internal enum MirTransactionOutcome
{
	/// <summary>
	/// The path continues through the normal transaction flow.
	/// </summary>
	Normal,

	/// <summary>
	/// The path exits through an approved recoverable failure.
	/// </summary>
	ApprovedFailure,

	/// <summary>
	/// The path does not return to the transaction continuation.
	/// </summary>
	NonReturn,

	/// <summary>
	/// The path aborts the transaction before completion.
	/// </summary>
	Aborted
}

/// <summary>
/// Complete destruction/replacement transaction. Phase transitions update
/// old/new availability exactly once and preserve pending old obligations until
/// the authorized destructor and child actions actually complete.
/// </summary>
internal sealed record MirOwnerTransaction(
	string TransactionIdentity,
	MirGraphRevision Revision,
	MirBlockId Block,
	int BeginOrdinal,
	HirOrigin Origin,
	OwnerObligationId OldOwner,
	AllocationObligationId? OldAllocation,
	MirPlaceId Destination,
	HirRegionId DestinationScope,
	ImmutableArray<MirRegionFact> AffectedRegions,
	ExitActionPlan CleanupPlan,
	MirCleanupAuthority Authority,
	OwnerObligationId? StagedOwner,
	MirPlaceId? StagedPlace,
	MirOwnerTransactionPhase Phase,
	ImmutableArray<string> CompletedActionIds,
	MirTransactionOutcome Outcome,
	ImmutableArray<string> ValidityDependencies,
	NoActionReason ConditionalAbsence)
{
	/// <summary>
	/// Gets whether an old owner remains pending in the transaction phase.
	/// </summary>
	internal bool HasPendingOld => Phase is MirOwnerTransactionPhase.PendingCleanup or MirOwnerTransactionPhase.Destroying
		or MirOwnerTransactionPhase.Replacing;

	/// <summary>
	/// Checks whether ordinary code may observe the place without an active
	/// transaction hiding its pending old owner.
	/// </summary>
	internal bool CanObserveOrdinary(MirPlaceId place)
	{
		if (Phase is MirOwnerTransactionPhase.Completed && place != Destination)
		{
			return true;
		}

		if (HasPendingOld)
		{
			return false;
		}

		return Phase != MirOwnerTransactionPhase.Failed;
	}

	/// <summary>
	/// Checks whether the place is accessible for the given owner, action
	/// and callback context under the current transaction phase.
	/// </summary>
	internal bool CanAccessPlace(MirPlaceId place, OwnerObligationId? owner, bool isCallback, OwnerObligationId? actionOwner,
		CleanupActionKind action)
	{
		if (place == Destination && HasPendingOld)
		{
			return false;
		}

		if (Phase == MirOwnerTransactionPhase.Failed)
		{
			return false;
		}

		if (isCallback)
		{
			return CanAccessPlaceFromCallback(owner, actionOwner, action);
		}

		if (owner != OldOwner && place != Destination)
		{
			return true;
		}

		return Phase == MirOwnerTransactionPhase.Completed;
	}

	/// <summary>
	/// Creates a prepared transaction for one destination place after
	/// validating its graph location and initial cleanup plan.
	/// </summary>
	internal static MirOwnerTransaction? Prepare(MirBody body, string identity, MirBlockId block, int beginOrdinal,
		HirOrigin origin, OwnerObligationId oldOwner, AllocationObligationId? oldAllocation, MirPlaceId destination,
		MirPlaceId? stagedPlace, bool oldMayBeAbsent)
	{
		if (string.IsNullOrWhiteSpace(identity))
		{
			return null;
		}

		if (!ReferenceEquals(body.Revision, destination.Block.Revision))
		{
			return null;
		}

		if (block.Revision != body.Revision)
		{
			return null;
		}

		if (block.Ordinal < 0 || block.Ordinal >= body.Blocks.Length)
		{
			return null;
		}

		if (beginOrdinal < 0 || beginOrdinal >= body.Blocks[block.Ordinal].Instructions.Length)
		{
			return null;
		}

		var scope = body.Blocks[destination.Block.Ordinal].Scope;
		var plan = body.CleanupFacts?.Plans.Values.FirstOrDefault(candidate =>
			candidate.ProofRevision == body.Revision && candidate.Edge.Source == destination.Block)
			?? new ExitActionPlan(new MirExitSite(destination.Block, null), [], null, body.Revision);
		var authority = new MirCleanupAuthority($"{identity}:authority", body.Revision, block, beginOrdinal, oldOwner,
			CleanupActionKind.DropExactOwner);

		return new MirOwnerTransaction(identity, body.Revision, block, beginOrdinal, origin, oldOwner, oldAllocation,
			destination, scope, [new MirRegionFact(destination, scope, true)], plan, authority, null, stagedPlace,
			MirOwnerTransactionPhase.Prepared, [], MirTransactionOutcome.Normal, ["mir.cleanup", "mir.graph"],
			oldMayBeAbsent ? NoActionReason.NotActivated : NoActionReason.None);
	}

	/// <summary>
	/// Transitions a prepared transaction into the requested cleanup phase,
	/// completing immediately when an absent old owner needs no pending work.
	/// </summary>
	internal MirOwnerTransaction? BeginCleanup(MirOwnerTransactionPhase target)
	{
		if (Phase != MirOwnerTransactionPhase.Prepared)
		{
			return null;
		}

		if (target is not (MirOwnerTransactionPhase.PendingCleanup
			or MirOwnerTransactionPhase.Destroying or MirOwnerTransactionPhase.Replacing))
		{
			return null;
		}

		if (target == MirOwnerTransactionPhase.PendingCleanup)
		{
			if (ConditionalAbsence == NoActionReason.NotActivated)
			{
				return this with { Phase = MirOwnerTransactionPhase.Completed };
			}
		}

		return this with { Phase = target };
	}

	/// <summary>
	/// Records one completed child cleanup action when the phase is active
	/// and the action belongs to the old owner.
	/// </summary>
	internal MirOwnerTransaction? ExecuteChildAction(string actionId)
	{
		if (Phase is not (MirOwnerTransactionPhase.PendingCleanup or MirOwnerTransactionPhase.Destroying
			or MirOwnerTransactionPhase.Replacing))
		{
			return null;
		}

		if (string.IsNullOrWhiteSpace(actionId))
		{
			return null;
		}

		if (CompletedActionIds.Contains(actionId, StringComparer.Ordinal))
		{
			return null;
		}

		var action = CleanupPlan.OrderedActions.FirstOrDefault(candidate => candidate.ActionId == actionId);
		if (action is null || action.Owner != OldOwner)
			return null;

		return this with { CompletedActionIds = CompletedActionIds.Add(actionId) };
	}

	/// <summary>
	/// Records a destructor outcome, failing the transaction on non-return
	/// and keeping cleanup pending for other approved exits.
	/// </summary>
	internal MirOwnerTransaction? InvokeDestructor(MirTransactionOutcome outcome)
	{
		if (Phase is not (MirOwnerTransactionPhase.PendingCleanup or MirOwnerTransactionPhase.Destroying
			or MirOwnerTransactionPhase.Replacing))
		{
			return null;
		}

		if (outcome == MirTransactionOutcome.Normal)
		{
			return null;
		}

		return this with
		{
			Phase = outcome == MirTransactionOutcome.NonReturn
				? MirOwnerTransactionPhase.Failed
				: MirOwnerTransactionPhase.PendingCleanup,
			Outcome = outcome
		};
	}

	/// <summary>
	/// Advances to new-owner installation once all required old-owner
	/// cleanup actions have been recorded as completed.
	/// </summary>
	internal MirOwnerTransaction? CompleteOld()
	{
		if (Phase is not (MirOwnerTransactionPhase.PendingCleanup or MirOwnerTransactionPhase.Destroying
			or MirOwnerTransactionPhase.Replacing))
		{
			return null;
		}

		var required = CleanupPlan.OrderedActions
			.Where(action => IsRequiredOldOwnerAction(OldOwner, action))
			.Select(action => action.ActionId);
		if (required.Any(action => !CompletedActionIds.Contains(action, StringComparer.Ordinal)))
			return null;

		return this with { Phase = MirOwnerTransactionPhase.Replacing };
	}

	/// <summary>
	/// Installs the staged new owner into the expected destination while
	/// the transaction is replacing and still returns normally.
	/// </summary>
	internal MirOwnerTransaction? InstallNew(MirPlaceId destination, MirValueId? staged)
	{
		if (destination != Destination)
		{
			return null;
		}

		if (Phase != MirOwnerTransactionPhase.Replacing)
		{
			return null;
		}

		if (Outcome == MirTransactionOutcome.NonReturn)
		{
			return null;
		}

		return this with
		{
			Phase = MirOwnerTransactionPhase.Replacing,
			StagedOwner = StagedOwner ?? new OwnerObligationId($"staged:{staged?.Block.Ordinal}:{staged?.Ordinal}"),
			StagedPlace = destination
		};
	}

	/// <summary>
	/// Completes or fails the transaction according to the phase and final
	/// outcome classification.
	/// </summary>
	internal MirOwnerTransaction? End(MirTransactionOutcome outcome)
	{
		if (Phase is MirOwnerTransactionPhase.Completed or MirOwnerTransactionPhase.Failed)
			return null;

		var completed = false;

		if (outcome == MirTransactionOutcome.Normal)
		{
			completed = Phase == MirOwnerTransactionPhase.Replacing;
		}
		else if (outcome != MirTransactionOutcome.NonReturn)
		{
			completed = true;
		}

		return this with
		{
			Phase = completed ? MirOwnerTransactionPhase.Completed : MirOwnerTransactionPhase.Failed,
			Outcome = outcome
		};
	}

	/// <summary>
	/// Isolates callback access checks so the main place-access flow keeps
	/// the capability and phase guards readable.
	/// </summary>
	private bool CanAccessPlaceFromCallback(OwnerObligationId? owner, OwnerObligationId? actionOwner, CleanupActionKind action)
	{
		if (!Authority.IsActiveFor(this))
		{
			return false;
		}

		var resolvedActionOwner = actionOwner ?? new OwnerObligationId("unbound");
		if (!Authority.Permits(resolvedActionOwner, action, true))
		{
			return false;
		}

		if (owner != OldOwner)
		{
			return false;
		}

		return Phase is MirOwnerTransactionPhase.Destroying or MirOwnerTransactionPhase.Replacing;
	}

	/// <summary>
	/// Identifies cleanup actions whose completion is required before the
	/// old owner can be replaced.
	/// </summary>
	private static bool IsRequiredOldOwnerAction(OwnerObligationId oldOwner, CleanupAction action)
	{
		if (action.Owner != oldOwner)
		{
			return false;
		}

		return action.Kind is CleanupActionKind.DropExactOwner or CleanupActionKind.FreeExactBacking
			or CleanupActionKind.ExecuteRegisteredDefer or CleanupActionKind.ExecuteFinally;
	}
}

/// <summary>
/// Records how one region availability fact changes after a transaction
/// operation.
/// </summary>
internal sealed record MirRegionFact(MirPlaceId Place, HirRegionId Scope, bool BecomesUnavailable);
