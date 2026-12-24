using System.Numerics;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Acceptance coverage for dynamic indexed ownership proofs, evaluated index
/// identity, and replacement generation changes.
/// </summary>
public sealed class OwnershipIndexedAcceptanceTests
{
	/// <summary>
	/// A runtime-selected slot captures the evaluated index value and dependency
	/// version once rather than re-reading a mutable index expression.
	/// </summary>
	[Fact]
	public void DynamicIndexEvaluatedOnce()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var revision = new MirGraphRevision();
		var evaluated = new MirValueId(new MirBlockId(revision, 0), 0);
		var slot = IndexedSlotIdentity.Dynamic(array, evaluated, "index-0", 0, 4);
		var changedVersion = IndexedSlotIdentity.Dynamic(array, evaluated, "index-0", 1, 4);

		Assert.Equal(evaluated, Assert.Single(slot.Slot.Projections).EvaluatedIndex);
		Assert.True(slot.Matches(slot));
		Assert.False(slot.Matches(changedVersion));
		Assert.False(IndexedAccessProofRules.IsProofStale(
			new IsLiveProofFact(IsLiveIntrinsicContract.Identity, array, slot, true), slot));
	}

	/// <summary>
	/// Moving the same logical slot twice leaves it unavailable and never keeps
	/// an extra cleanup obligation.
	/// </summary>
	[Fact]
	public void DynamicSlotMoveTwice()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slot = fixtures.ArrayIndex(array, 0);
		var once = OwnershipDomainFixture.Live(slot).MarkMoved(slot);
		var twice = once.MarkMoved(slot);

		Assert.True(twice.IsDefinitelyUnavailable(slot));
		Assert.False(twice.MayRequireCleanup(slot));
		Assert.Equal(OwnershipReadVerdict.MovedPrimary, twice.EvaluateRead(slot));
	}

	/// <summary>
	/// Replacing a live dynamic slot creates a fresh logical generation and only
	/// replaces the selected slot.
	/// </summary>
	[Fact]
	public void DynamicSlotReplacement()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var selected = fixtures.ArrayIndex(array, 1);
		var sibling = fixtures.ArrayIndex(array, 0);
		var state = OwnershipDomainState.Empty.Initialize(selected).Initialize(sibling);
		var oldResource = state.CommonCells()[selected].Owner.Resource;

		var replaced = state.BeginReplacement(selected).CompleteReplacement(selected);

		Assert.True(replaced.IsDefinitelyLive(selected));
		Assert.True(replaced.IsDefinitelyLive(sibling));
		Assert.NotEqual(oldResource, replaced.CommonCells()[selected].Owner.Resource);
		Assert.Equal(oldResource!.Value.NextLineage(), replaced.CommonCells()[selected].Owner.Resource);
	}

	/// <summary>
	/// Negative and oversized indices evaluate false without touching payload
	/// storage or weakening proof freshness.
	/// </summary>
	[Fact]
	public void DynamicSlotFalseOutOfRange()
	{
		Assert.Equal(IndexedBoundsResult.Negative, IndexedAccessProofRules.ClassifyIndex(new BigInteger(-1), 2));
		Assert.Equal(IndexedBoundsResult.OutOfRange,
			IndexedAccessProofRules.ClassifyIndex(new BigInteger(4294967296UL), 2));
		Assert.Equal(IndexedBoundsResult.InBounds, IndexedAccessProofRules.ClassifyIndex(BigInteger.Zero, 2));
		Assert.False(IndexedAccessProofRules.EvaluateRuntimeQueryValue(-1, 2, true));
		Assert.False(IndexedAccessProofRules.EvaluateRuntimeQueryValue(new BigInteger(4294967296UL), 2, true));
		Assert.True(IndexedAccessProofRules.EvaluateRuntimeQueryValue(BigInteger.One, 2, true));
		Assert.False(IndexedAccessProofRules.CanAccessPayload(IndexedBoundsResult.OutOfRange));
	}

	/// <summary>
	/// A statically uniform array needs no per-slot runtime flag storage.
	/// </summary>
	[Fact]
	public void StaticArrayNoFlag()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var first = fixtures.ArrayIndex(array, 0);
		var second = fixtures.ArrayIndex(array, 1);
		var state = OwnershipDomainState.Empty.Initialize(first).Initialize(second);

		var transport = IndexedAccessProofRules.BuildTransport(array, [first, second], state);

		Assert.True(transport.HasUniformStaticState);
		Assert.False(transport.HasRuntimeFlags);
	}
}
