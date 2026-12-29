using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Ownership.Liveness;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Acceptance coverage for borrow liveness, storage validity, and
/// availability independence.
/// </summary>
public sealed class BorrowRetentionAcceptanceTests
{
	/// <summary>
	/// Reusing storage after a borrow expires creates a fresh resource lineage
	/// and never revives the previous borrow liveness or cleanup responsibility.
	/// </summary>
	[Fact]
	public void StorageReuseDoesNotReviveBorrow()
	{
		var handle = RetentionNode.Borrow(0);
		var program = new BorrowLivenessProgram(
		[
			new BorrowLivenessBlock(0, [BorrowLivenessOperation.Use(handle)], []),
			new BorrowLivenessBlock(1, [], [])
		], [(0, 1)], 0);
		var liveness = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);
		Assert.True(liveness.CanExpire(handle, 0));
		Assert.False(liveness.IsLiveBefore(1, handle));

		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var moved = OwnershipDomainFixture.Live(local).MarkMoved(local);
		var oldResource = moved.CommonCells()[local].Owner.Resource;
		var reused = moved.Reinitialize(local);

		Assert.NotEqual(oldResource, reused.CommonCells()[local].Owner.Resource);
		Assert.Equal(oldResource!.Value.NextLineage(), reused.CommonCells()[local].Owner.Resource);
		Assert.True(reused.IsDefinitelyLive(local));
	}

	/// <summary>
	/// Storage validity describes the backing slot lifetime and does not by
	/// itself imply logical availability of a moved owner.
	/// </summary>
	[Fact]
	public void AvailabilityIndependentOfStorageValidity()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var live = OwnershipDomainFixture.Live(local);
		var storage = StorageState.Valid(local.StorageId);

		Assert.True(storage.IsValid);
		Assert.True(live.IsDefinitelyLive(local));
		var moved = live.MarkMoved(local);
		Assert.True(StorageState.Valid(local.StorageId).IsValid);
		Assert.True(moved.IsDefinitelyUnavailable(local));
		Assert.False(moved.IsDefinitelyLive(local));
		Assert.False(moved.MayRequireCleanup(local));
	}

	/// <summary>
	/// A receiver use keeps the borrow demanded before the final call.
	/// </summary>
	[Fact]
	public void BorrowLastUseReceiver()
	{
		var handle = RetentionNode.Borrow(0);
		var program = new BorrowLivenessProgram(
		[
			new BorrowLivenessBlock(0, [BorrowLivenessOperation.Use(handle, receiver: true)], [])
		], [], 0);

		var result = BorrowLiveness.Analyze(program, RetentionGraph.Empty, cancellationToken: TestContext.Current.CancellationToken);

		Assert.True(result.IsLiveBefore(0, handle));
		Assert.False(result.IsLiveAfter(0, handle));
		Assert.True(result.CanExpire(handle, 0));
	}
}
