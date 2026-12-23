using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

public sealed class OwnershipJoinTests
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
	/// A loop body that replaces an initialized slot with a fresh live slot
	/// preserves definite liveness across the backedge fixed point.
	/// </summary>
	[Fact]
	public void LoopReinitialization()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var entry = OwnershipDomainFixture.Live(local);
		var body = entry.MarkMoved(local).Reinitialize(local);

		var joined = entry.Join(body);
		var converged = joined.Join(body);

		Assert.True(converged.IsDefinitelyLive(local));
		Assert.True(converged.Equivalent(joined));
	}

	/// <summary>
	/// A loop body that may move an element makes the backedge exit only
	/// conditionally live and keeps the cleanup obligation visible.
	/// </summary>
	[Fact]
	public void LoopMovedBackedge()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var entry = OwnershipDomainFixture.Live(local);
		var backed = entry.MarkMoved(local).Join(entry);

		Assert.False(backed.IsDefinitelyLive(local));
		Assert.True(backed.MayRequireCleanup(local));
		Assert.Equal(OwnershipReadVerdict.RequiresRuntimeCheck, backed.EvaluateRead(local));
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

	/// <summary>
	/// Option.None is a live initialized value, while unavailable storage is
	/// moved/destroyed and remains a separate fact.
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
	/// A Result payload owner transfers resource lineage from the source owner
	/// into the destination owner without duplicating cleanup responsibility.
	/// </summary>
	[Fact]
	public void ResultPayloadTransfer()
	{
		var fixtures = new OwnershipDomainFixture();
		var sourceOwner = fixtures.Root();
		var sourcePayload = fixtures.VariantPayload(sourceOwner, 0);
		var destinationOwner = fixtures.Root();
		var destinationPayload = fixtures.VariantPayload(destinationOwner, 0);
		var state = OwnershipDomainState.Empty.Initialize(sourceOwner).Initialize(sourcePayload, variant: new VariantId(TypeSymbol.Int.Identity, 0));

		var transferred = state.MarkMoved(sourcePayload, destinationPayload);

		Assert.Equal(OwnershipReadVerdict.MovedPrimary, transferred.EvaluateRead(sourcePayload));
		Assert.True(transferred.IsDefinitelyLive(destinationPayload));
		Assert.Equal(OwnerDisposition.Transferred, transferred.CommonCells()[sourcePayload].Owner.Disposition);
		Assert.Equal(OwnerDisposition.Held, transferred.CommonCells()[destinationPayload].Owner.Disposition);
	}

	/// <summary>
	/// Conditional owner cleanup keeps only actually live children and uses
	/// declaration-forward fields with reverse logical array indices.
	/// </summary>
	[Fact]
	public void ConditionalOwnerCleanup()
	{
		var fixtures = new OwnershipDomainFixture();
		var owner = fixtures.Root();
		var first = fixtures.Field(owner, 0);
		var second = fixtures.Field(owner, 1);
		var live = OwnershipDomainState.Empty.Initialize(first).Initialize(second);
		var partial = live.MarkMoved(second);
		var joined = live.Join(partial);
		var state = PartialStateAnalysis.Derive(joined, owner, [first, second]);

		var cleanup = PartialStateAnalysis.SelectCleanupObligations(state);

		Assert.Equal(new[] { first }, cleanup);
		var array = fixtures.Root();
		var elements = new[] { fixtures.ArrayIndex(array, 0), fixtures.ArrayIndex(array, 1), fixtures.ArrayIndex(array, 2) };
		var arrayState = OwnershipDomainState.Empty;
		foreach (var element in elements)
		{
			arrayState = arrayState.Initialize(element);
		}

		var arrayPartial = PartialStateAnalysis.Derive(arrayState, array, elements);
		Assert.Equal(new[] { elements[2], elements[1], elements[0] },
			PartialStateAnalysis.SelectCleanupObligations(arrayPartial));
	}

	/// <summary>
	/// Conditional partial replacement is a weak update and never discards the
	/// live alternative or its pending cleanup obligation.
	/// </summary>
	[Fact]
	public void ConditionalPartialReplacement()
	{
		var fixtures = new OwnershipDomainFixture();
		var owner = fixtures.Root();
		var first = fixtures.Field(owner, 0);
		var second = fixtures.Field(owner, 1);
		var live = OwnershipDomainState.Empty.Initialize(first).Initialize(second);
		var partial = live.MarkMoved(first);

		var replaced = live.Join(partial).WeakUpdate(first, existing =>
			(existing ?? OwnershipCell.Initial(first)).WithAvailability(Availability.Replacing));

		Assert.True(replaced.MayRequireCleanup(first));
		Assert.True(replaced.MayBeLive(second));
		var obligations = PartialStateAnalysis.Derive(replaced, owner, [first, second]);
		Assert.True(obligations.NeedsCleanup);
	}
}
