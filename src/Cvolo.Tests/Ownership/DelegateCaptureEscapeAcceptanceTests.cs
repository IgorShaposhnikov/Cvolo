using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Acceptance coverage for frozen safe delegate capture, retention, and
/// escape legality.
/// </summary>
public sealed class DelegateCaptureEscapeAcceptanceTests
{
	private static TypeIdentity Nominal => TypeSymbol.Int.Identity;

	/// <summary>
	/// Default capture copies a snapshot and leaves the source owner live.
	/// </summary>
	[Fact]
	public void DelegateSnapshotCopy()
	{
		var effect = DelegateRetentionRules.CaptureEffect(DelegateCaptureMode.Default, false, true);
		Assert.True(effect.CopiesSnapshot);
		Assert.True(effect.CopiesSource);
		Assert.False(effect.MovesOwner);
		Assert.False(effect.OwnsCapture);
		Assert.False(effect.BorrowsReadonly);
	}

	/// <summary>
	/// Move capture transfers owning resource responsibility to the environment
	/// once and consumes the source owner.
	/// </summary>
	[Fact]
	public void DelegateMoveCapture()
	{
		var effect = DelegateRetentionRules.CaptureEffect(DelegateCaptureMode.Move, true, false);
		Assert.True(effect.MovesOwner);
		Assert.True(effect.OwnsCapture);
		Assert.True(effect.TransfersResource);
		Assert.False(effect.CopiesSnapshot);
	}

	/// <summary>
	/// Reference capture borrows readonly and never destroys its referent.
	/// </summary>
	[Fact]
	public void DelegateRefCapture()
	{
		var effect = DelegateRetentionRules.CaptureEffect(DelegateCaptureMode.Ref, true, false);
		Assert.True(effect.BorrowsReadonly);
		Assert.False(effect.OwnsCapture);
		Assert.False(effect.DestroysReferent);
		Assert.Equal(DelegateCaptureVerdict.Allowed,
			DelegateRetentionRules.InspectCapture(DelegateCaptureMode.Ref, false, false, true));
	}

	/// <summary>
	/// A delegate expires only when no live alias or dependency remains.
	/// </summary>
	[Fact]
	public void DelegateFinalAliasExpiry()
	{
		var handle = RetentionNode.Value(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(handle)
			.Bind(handle, ProvenanceFact.Static);
		Assert.True(graph.Validate(handle));
		Assert.False(graph.Invalidate([handle]).Validate(handle));
	}

	/// <summary>
	/// A receiver borrow preserves receiver context and cannot escape as static.
	/// </summary>
	[Fact]
	public void DelegateReceiverBorrow()
	{
		var fact = DelegateValueFact.ReceiverBorrow(Nominal, RetentionNode.Receiver(0));
		Assert.Equal(DelegateContextKind.ReceiverBorrow, fact.Context);
		Assert.Equal(DelegateEscapeVerdict.RejectedReceiver, DelegateRetentionRules.ValidateEscape(fact));
		Assert.Equal(DelegateCaptureVerdict.Allowed,
			DelegateRetentionRules.InspectReceiver(false, false));
	}
}
