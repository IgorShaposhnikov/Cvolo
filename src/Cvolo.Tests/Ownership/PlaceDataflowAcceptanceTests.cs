using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Acceptance coverage for may-join ownership dataflow, unreachable
/// predecessors, partial initialization, and tagged alternatives.
/// </summary>
public sealed class PlaceDataflowAcceptanceTests
{
	/// <summary>
	/// Joining a path where a local moved with one where it stayed live keeps
	/// both alternatives instead of fabricating definite liveness.
	/// </summary>
	[Fact]
	public void ConditionalMoveJoin()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var live = OwnershipDomainFixture.Live(local);
		var moved = live.MarkMoved(local);

		var joined = live.Join(moved);

		Assert.Equal(2, joined.AlternativeCount);
		Assert.False(joined.IsDefinitelyLive(local));
		Assert.True(joined.MayBeLive(local));
		Assert.True(joined.MayRequireCleanup(local));
		Assert.True(joined.Equivalent(moved.Join(live)));
		Assert.False(joined.TryGetMustCell(local, out _));
	}

	/// <summary>
	/// An unreachable predecessor contributes no constraints to a join.
	/// </summary>
	[Fact]
	public void UnreachablePredecessor()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var live = OwnershipDomainFixture.Live(local);

		var joined = OwnershipDomainState.Bottom.Join(live);

		Assert.Equal(live, joined);
		Assert.True(joined.IsDefinitelyLive(local));
	}

	/// <summary>
	/// Option.None is a live initialized value, while unavailable storage is
	/// moved or destroyed and remains a separate fact.
	/// </summary>
	[Fact]
	public void OptionNoneVersusUnavailable()
	{
		var fixtures = new OwnershipDomainFixture();
		var noneRoot = fixtures.Root();
		var nonePayload = fixtures.VariantPayload(noneRoot, 1);
		var none = OwnershipDomainState.Empty.Initialize(noneRoot, variant: new VariantId(TypeSymbol.Int.Identity, 1))
			.Initialize(nonePayload, variant: new VariantId(TypeSymbol.Int.Identity, 1));
		var unavailableRoot = fixtures.Root();
		var unavailable = OwnershipDomainFixture.Live(unavailableRoot).Destroy(unavailableRoot);

		Assert.True(none.IsDefinitelyLive(noneRoot));
		Assert.False(none.IsDefinitelyUnavailable(noneRoot));
		Assert.Equal(OwnershipReadVerdict.ProvenLive, none.EvaluateRead(noneRoot));
		Assert.False(unavailable.IsDefinitelyLive(unavailableRoot));
		Assert.True(unavailable.IsDefinitelyUnavailable(unavailableRoot));
		Assert.Equal(OwnershipReadVerdict.ProvenUnavailable, unavailable.EvaluateRead(unavailableRoot));
	}

	/// <summary>
	/// A partially initialized aggregate does not become complete at exit and
	/// cleanup selects only its actually initialized live child.
	/// </summary>
	[Fact]
	public void PartialInitializationExit()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var first = fixtures.Field(root, 0);
		var second = fixtures.Field(root, 1);
		var state = OwnershipDomainFixture.Live(first);
		var partial = PartialStateAnalysis.Derive(state, root, [first, second]);

		Assert.False(partial.IsComplete);
		Assert.False(partial.CanUseWholeValue);
		Assert.False(partial.CanTransferWholeOwner(approvedPartialOwnerTransfer: false));
		Assert.True(PartialStateAnalysis.RequiresWholeValueCompleteness(partial));
		Assert.Equal(new[] { first }, PartialStateAnalysis.SelectCleanupObligations(partial));
	}

	/// <summary>
	/// Changing an active union variant removes the old inactive payload and
	/// publishes the new variant and live payload coherently.
	/// </summary>
	[Fact]
	public void ActiveVariantReplacement()
	{
		var fixtures = new OwnershipDomainFixture();
		var owner = fixtures.Root();
		var firstVariant = new VariantId(TypeSymbol.Int.Identity, 0);
		var secondVariant = new VariantId(TypeSymbol.Int.Identity, 1);
		var oldPayload = fixtures.VariantPayload(owner, 0);
		var newPayload = fixtures.VariantPayload(owner, 1);
		var state = OwnershipDomainState.Empty.Initialize(oldPayload);

		var replaced = state.SetActiveVariant(owner, secondVariant).Initialize(newPayload, variant: secondVariant);

		Assert.Equal(secondVariant, replaced.KnownActiveVariant(owner));
		Assert.False(replaced.IsDefinitelyLive(oldPayload));
		Assert.False(replaced.MayRequireCleanup(oldPayload));
		Assert.True(replaced.IsDefinitelyLive(newPayload));
	}
}
