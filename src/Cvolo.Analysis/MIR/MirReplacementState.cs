using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.MIR;

internal enum MirReplacementPhase
{
	Prepared,
	Replacing,
	OldDischarged,
	Installed,
	Closed
}

internal enum MirReplacementOtherDisposition
{
	None,
	ApproveOther,
	RejectOther
}

/// <summary>
/// Immutable view of one replacement transaction. While Replacing, ordinary
/// reads, writes and callbacks are prohibited; only old disposal, install,
/// and publication may advance the phase to Closed.
/// </summary>
internal sealed record MirReplacementState(MirBlockId Block, int BeginOrdinal, MirPlaceId Destination,
	HirOrigin Origin, MirValueId? Staged, HirCallSelection? Constructor, ImmutableArray<MirValueId> Arguments,
	DestinationCleanupPlan Cleanup, MirReplacementPhase Phase, MirReplacementOtherDisposition OtherDisposition)
{
	internal bool CanObserveOrdinary => Phase is MirReplacementPhase.Prepared or MirReplacementPhase.Closed;

	internal bool AllowsOrdinaryAccess => Phase == MirReplacementPhase.Closed;

	internal MirReplacementState ApproveOther()
	{
		if (Phase is not (MirReplacementPhase.Prepared or MirReplacementPhase.Replacing))
			throw new InvalidOperationException("Only an active replacement can approve another disposition.");

		return this with
		{
			Phase = Phase == MirReplacementPhase.Prepared ? MirReplacementPhase.Replacing : Phase,
			OtherDisposition = MirReplacementOtherDisposition.ApproveOther
		};
	}
}
