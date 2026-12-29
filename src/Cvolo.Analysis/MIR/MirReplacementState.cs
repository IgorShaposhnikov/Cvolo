using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Advancement phase of one local replacement transaction.
/// </summary>
internal enum MirReplacementPhase
{
	/// <summary>
	/// The replacement has been prepared but has not started replacing.
	/// </summary>
	Prepared,

	/// <summary>
	/// The old value is being removed and ordinary access is prohibited.
	/// </summary>
	Replacing,

	/// <summary>
	/// The old value has been discharged and installation may proceed.
	/// </summary>
	OldDischarged,

	/// <summary>
	/// The new value has been installed and publication may close the interval.
	/// </summary>
	Installed,

	/// <summary>
	/// The replacement has been published and ordinary access is allowed.
	/// </summary>
	Closed
}

/// <summary>
/// Classifies whether another value disposition was approved or rejected
/// during a replacement transaction.
/// </summary>
internal enum MirReplacementOtherDisposition
{
	/// <summary>
	/// No other disposition decision has been made.
	/// </summary>
	None,

	/// <summary>
	/// Another value disposition was explicitly approved.
	/// </summary>
	ApproveOther,

	/// <summary>
	/// Another value disposition was explicitly rejected.
	/// </summary>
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

	/// <summary>
	/// Approves another disposition for an active replacement, advancing a
	/// prepared replacement into its replacing phase.
	/// </summary>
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
