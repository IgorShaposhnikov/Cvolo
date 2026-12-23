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
	internal bool IsFor(MirBody body)
	{
		return ReferenceEquals(Revision, body.Revision) && TransactionBlock.Revision == body.Revision
			&& TransactionBlock.Ordinal >= 0 && TransactionBlock.Ordinal < body.Blocks.Length
			&& BeginOrdinal >= 0 && !string.IsNullOrWhiteSpace(AuthorityId);
	}

	internal bool Permits(OwnerObligationId owner, CleanupActionKind action, bool isCallback)
	{
		return !isCallback && SelectedOwner == owner && PermittedAction == action;
	}

	internal bool IsActiveFor(MirOwnerTransaction transaction)
	{
		return ReferenceEquals(transaction.Authority, this) && transaction.Phase is not (MirOwnerTransactionPhase.Completed
			or MirOwnerTransactionPhase.Failed);
	}
}

internal enum MirOwnerTransactionPhase
{
	Prepared,
	PendingCleanup,
	Destroying,
	Replacing,
	Completed,
	Failed
}

internal enum MirTransactionOutcome
{
	Normal,
	ApprovedFailure,
	NonReturn,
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
	internal bool HasPendingOld => Phase is MirOwnerTransactionPhase.PendingCleanup or MirOwnerTransactionPhase.Destroying
		or MirOwnerTransactionPhase.Replacing;

	internal bool CanObserveOrdinary(MirPlaceId place)
	{
		return Phase is MirOwnerTransactionPhase.Completed && place != Destination
			|| !HasPendingOld && Phase != MirOwnerTransactionPhase.Failed;
	}

	internal bool CanAccessPlace(MirPlaceId place, OwnerObligationId? owner, bool isCallback, OwnerObligationId? actionOwner,
		CleanupActionKind action)
	{
		if (place == Destination && HasPendingOld)
			return false;

		if (Phase == MirOwnerTransactionPhase.Failed)
			return false;

		if (isCallback)
		{
			return Authority.IsActiveFor(this) && Authority.Permits(actionOwner ?? new OwnerObligationId("unbound"), action, true)
				&& owner == OldOwner && Phase is MirOwnerTransactionPhase.Destroying or MirOwnerTransactionPhase.Replacing;
		}

		if (owner != OldOwner && place != Destination)
			return true;

		return Phase == MirOwnerTransactionPhase.Completed;
	}

	internal static MirOwnerTransaction? Prepare(MirBody body, string identity, MirBlockId block, int beginOrdinal,
		HirOrigin origin, OwnerObligationId oldOwner, AllocationObligationId? oldAllocation, MirPlaceId destination,
		MirPlaceId? stagedPlace, bool oldMayBeAbsent)
	{
		if (string.IsNullOrWhiteSpace(identity) || !ReferenceEquals(body.Revision, destination.Block.Revision)
			|| block.Revision != body.Revision || block.Ordinal < 0 || block.Ordinal >= body.Blocks.Length
			|| beginOrdinal < 0 || beginOrdinal >= body.Blocks[block.Ordinal].Instructions.Length)
			return null;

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

	internal MirOwnerTransaction? BeginCleanup(MirOwnerTransactionPhase target)
	{
		if (Phase != MirOwnerTransactionPhase.Prepared || target is not (MirOwnerTransactionPhase.PendingCleanup
			or MirOwnerTransactionPhase.Destroying or MirOwnerTransactionPhase.Replacing))
			return null;

		var next = target == MirOwnerTransactionPhase.PendingCleanup && ConditionalAbsence == NoActionReason.NotActivated
			? MirOwnerTransactionPhase.Completed : target;
		return this with { Phase = next };
	}

	internal MirOwnerTransaction? ExecuteChildAction(string actionId)
	{
		if (Phase is not (MirOwnerTransactionPhase.PendingCleanup or MirOwnerTransactionPhase.Destroying
			or MirOwnerTransactionPhase.Replacing) || string.IsNullOrWhiteSpace(actionId)
			|| CompletedActionIds.Contains(actionId, StringComparer.Ordinal))
			return null;

		var action = CleanupPlan.OrderedActions.FirstOrDefault(candidate => candidate.ActionId == actionId);
		if (action is null || action.Owner != OldOwner)
			return null;

		return this with { CompletedActionIds = CompletedActionIds.Add(actionId) };
	}

	internal MirOwnerTransaction? InvokeDestructor(MirTransactionOutcome outcome)
	{
		if (Phase is not (MirOwnerTransactionPhase.PendingCleanup or MirOwnerTransactionPhase.Destroying
			or MirOwnerTransactionPhase.Replacing) || outcome == MirTransactionOutcome.Normal)
			return null;

		return this with
		{
			Phase = outcome == MirTransactionOutcome.NonReturn ? MirOwnerTransactionPhase.Failed : MirOwnerTransactionPhase.PendingCleanup,
			Outcome = outcome
		};
	}

	internal MirOwnerTransaction? CompleteOld()
	{
		if (Phase is not (MirOwnerTransactionPhase.PendingCleanup or MirOwnerTransactionPhase.Destroying
			or MirOwnerTransactionPhase.Replacing))
			return null;

		var required = CleanupPlan.OrderedActions.Where(action => action.Owner == OldOwner
			&& action.Kind is CleanupActionKind.DropExactOwner or CleanupActionKind.FreeExactBacking
			or CleanupActionKind.ExecuteRegisteredDefer or CleanupActionKind.ExecuteFinally).Select(action => action.ActionId);
		if (required.Any(action => !CompletedActionIds.Contains(action, StringComparer.Ordinal)))
			return null;

		return this with { Phase = MirOwnerTransactionPhase.Replacing };
	}

	internal MirOwnerTransaction? InstallNew(MirPlaceId destination, MirValueId? staged)
	{
		if (destination != Destination || Phase != MirOwnerTransactionPhase.Replacing || Outcome == MirTransactionOutcome.NonReturn)
			return null;

		return this with
		{
			Phase = MirOwnerTransactionPhase.Replacing,
			StagedOwner = StagedOwner ?? new OwnerObligationId($"staged:{staged?.Block.Ordinal}:{staged?.Ordinal}"),
			StagedPlace = destination
		};
	}

	internal MirOwnerTransaction? End(MirTransactionOutcome outcome)
	{
		if (Phase is MirOwnerTransactionPhase.Completed or MirOwnerTransactionPhase.Failed)
			return null;

		var completed = Phase == MirOwnerTransactionPhase.Replacing && outcome == MirTransactionOutcome.Normal
			|| outcome != MirTransactionOutcome.Normal && outcome != MirTransactionOutcome.NonReturn;
		return this with
		{
			Phase = completed ? MirOwnerTransactionPhase.Completed : MirOwnerTransactionPhase.Failed,
			Outcome = outcome
		};
	}
}

internal sealed record MirRegionFact(MirPlaceId Place, HirRegionId Scope, bool BecomesUnavailable);
