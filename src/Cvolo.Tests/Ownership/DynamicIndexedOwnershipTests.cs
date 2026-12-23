using System.Collections.Immutable;
using System.Numerics;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Ownership;

public sealed class DynamicIndexedOwnershipTests : CompilerTestBase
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
	/// Only a trusted intrinsic true edge establishes a proof over the exact
	/// canonical slot, backing origin and dependency version.
	/// </summary>
	[Fact]
	public void DynamicSlotLiveProof()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slot = new IndexedSlotIdentity(array, fixtures.ArrayIndex(array, 0), "i", 0, 2);
		var query = Query(array, slot, IsLiveIntrinsicContract.Identity);
		var domain = OwnershipDomainFixture.Live(slot.Slot);

		Assert.True(IndexedAccessProofRules.TryAcceptTrueEdge(query, slot, out var proof));
		Assert.NotNull(proof);
		Assert.True(proof!.IsTrustedIntrinsic);
		Assert.True(proof.IsValidFor(slot));
		Assert.Equal(IndexedAccessDisposition.KnownLive, IndexedAccessProofRules.EvaluateSlot(domain, slot, false).Disposition);
	}

	/// <summary>
	/// A proof established for one evaluated index identity does not carry over
	/// when the index value changes.
	/// </summary>
	[Fact]
	public void DynamicSlotIndexChange()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var original = new IndexedSlotIdentity(array, fixtures.ArrayIndex(array, 0), "i", 0, 2);
		var changed = original with { IndexKey = "i-next", DependencyVersion = 1 };
		var proof = new IsLiveProofFact(IsLiveIntrinsicContract.Identity, array, original, true);

		Assert.False(proof.IsValidFor(changed));
		Assert.True(IndexedAccessProofRules.IsProofStale(proof, changed));
		Assert.False(IndexedAccessProofRules.TryAcceptTrueEdge(Query(array, original, IsLiveIntrinsicContract.Identity),
			changed, out _));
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
	/// Bounded indexed conflict policy distinguishes equal fixed slots from
	/// proven-disjoint slots and rejects unknown aliases instead of relaxing
	/// exclusivity.
	/// </summary>
	[Fact]
	public void DynamicSlotBorrowConflict()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var other = fixtures.Root();
		var first = fixtures.ArrayIndex(array, 0);
		var second = fixtures.ArrayIndex(array, 1);
		var unknown = new PlaceOverlapContext(UnknownAlias: true);

		Assert.Equal(PlaceOverlapConfidence.ProvenConflict,
			IndexedAccessProofRules.ClassifyBoundedConflict(first, first));
		Assert.Equal(PlaceOverlapConfidence.ProvenDisjoint,
			IndexedAccessProofRules.ClassifyBoundedConflict(array, other));
		Assert.Equal(PlaceOverlapConfidence.Unknown,
			IndexedAccessProofRules.ClassifyBoundedConflict(first, second, unknown));
		Assert.True(IndexedAccessProofRules.RequiresRuntimeConflictPanic(PlaceOverlapConfidence.ExplicitMay));
		Assert.False(IndexedAccessProofRules.RequiresRuntimeConflictPanic(PlaceOverlapConfidence.Unknown));
	}

	/// <summary>
	/// Negative and oversized indices evaluate false without truncating or
	/// touching payload storage.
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
	/// A user-defined extension spelling cannot forge the compiler intrinsic
	/// proof identity.
	/// </summary>
	[Fact]
	public void FakeIsLiveExtension()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slot = new IndexedSlotIdentity(array, fixtures.ArrayIndex(array, 0), "i", 0, 2);
		var fake = Query(array, slot, "user.extension.IsLive");

		Assert.False(IndexedAccessProofRules.TryAcceptTrueEdge(fake, slot, out var proof));
		Assert.Null(proof);
		Assert.False(fake.IntrinsicIdentity == IsLiveIntrinsicContract.Identity);

		var (_, context) = AnalyzeProject("OwnershipMovePaths/IsLive_UserDefinedMethod_Accept.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
	}

	/// <summary>
	/// Per-slot runtime metadata is compiler-private and is emitted only for
	/// nonuniform logical slots; it is never part of value payload or ABI.
	/// </summary>
	[Fact]
	public void DynamicArrayMetadataAbi()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var first = fixtures.ArrayIndex(array, 0);
		var second = fixtures.ArrayIndex(array, 1);
		var state = OwnershipDomainFixture.Live(first).MarkMoved(second);

		var transport = IndexedAccessProofRules.BuildTransport(array, [first, second], state);

		Assert.True(transport.HasRuntimeFlags);
		Assert.False(transport.HasUniformStaticState);
		Assert.Equal(2, transport.LogicalSlotCount);
		Assert.Equal(Availability.Live, transport.Slots[0]);
		Assert.Equal(Availability.Moved, transport.Slots[1]);
		Assert.Equal(1, transport.SchemaVersion);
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

	/// <summary>
	/// Loop backedges preserve only cleanup obligations that remain live across
	/// all alternatives and select them in reverse logical array order.
	/// </summary>
	[Fact]
	public void DynamicArrayLoopCleanup()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var first = fixtures.ArrayIndex(array, 0);
		var second = fixtures.ArrayIndex(array, 1);
		var entry = OwnershipDomainState.Empty.Initialize(first).Initialize(second);
		var body = entry.MarkMoved(first).Join(entry);
		var loopExit = entry.Join(body).Join(body);

		var partial = PartialStateAnalysis.Derive(loopExit, array, [first, second]);

		Assert.True(partial.IsConditional);
		Assert.True(loopExit.MayRequireCleanup(first));
		Assert.Equal(new[] { second }, PartialStateAnalysis.SelectCleanupObligations(partial));
	}

	/// <summary>
	/// An unavailable foreach element is never silently skipped when its finite
	/// candidate set requires a runtime check.
	/// </summary>
	[Fact]
	public void ForeachUnavailableElement()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slots = new[]
		{
			IndexedSlotIdentity.Fixed(array, 0, 2),
			IndexedSlotIdentity.Fixed(array, 1, 2)
		};
		var liveBoth = OwnershipDomainState.Empty.Initialize(slots[0].Slot).Initialize(slots[1].Slot);
		var onlyFirst = OwnershipDomainState.Empty.Initialize(slots[0].Slot);
		var conditional = liveBoth.Join(onlyFirst);
		Assert.Equal(IndexedAccessDisposition.RuntimeCheck,
			IndexedAccessProofRules.EvaluateCandidates(conditional, [.. slots], supportsRuntimeCheck: true).Disposition);
		Assert.Equal(IndexedAccessDisposition.Unsupported,
			IndexedAccessProofRules.EvaluateCandidates(conditional, [.. slots], supportsRuntimeCheck: false).Disposition);
		Assert.Equal(IndexedAccessDisposition.KnownLive,
			IndexedAccessProofRules.EvaluateCandidates(liveBoth, [.. slots], supportsRuntimeCheck: false).Disposition);
		Assert.Equal(IndexedAccessDisposition.Unsupported,
			IndexedAccessProofRules.EvaluateCandidates(onlyFirst, [.. slots], supportsRuntimeCheck: false).Disposition);
	}

	/// <summary>
	/// Strong updates require a proven singleton storage place; a static
	/// allocation family or an alternative-bearing state falls back to weak
	/// update while preserving all may-targets.
	/// </summary>
	[Fact]
	public void DynamicSlotStrongWeakUpdate()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var allocation = PlaceKey.Allocated(
			MirProgramPoint.Operation(new MirBlockId(new MirGraphRevision(), 0), 0), TypeSymbol.Int.Identity);
		var family = OwnershipDomainState.Empty.Initialize(allocation);
		var localState = OwnershipDomainFixture.Live(local);

		Assert.True(localState.CanProveSingletonTarget(local));
		Assert.False(family.CanProveSingletonTarget(allocation));
		Assert.True(localState.StrongUpdate(local, _ => OwnershipCell.Live(local, local.ResourceId)).IsDefinitelyLive(local));
		var weak = family.StrongUpdate(allocation, existing => existing?.WithAvailability(Availability.Moved));
		Assert.False(weak.IsDefinitelyLive(allocation));
		Assert.True(weak.MayRequireCleanup(allocation) || weak.Worlds.Length > 1);
	}

	/// <summary>
	/// A move clears the selected slot's live obligation immediately while
	/// preserving the consumed value at its destination.
	/// </summary>
	[Fact]
	public void DynamicSlotMoveClearsImmediately()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slot = fixtures.ArrayIndex(array, 1);
		var destination = fixtures.Root();
		var moved = OwnershipDomainFixture.Live(slot).MarkMoved(slot, destination);

		Assert.True(moved.IsDefinitelyUnavailable(slot));
		Assert.False(moved.MayRequireCleanup(slot));
		Assert.True(moved.IsDefinitelyLive(destination));
	}

	/// <summary>
	/// Zero-sized logical slots retain independent canonical identities and
	/// schema metadata even though they emit no runtime flags.
	/// </summary>
	[Fact]
	public void ZeroSizedLogicalSlotsTrackedIndependently()
	{
		var fixtures = new OwnershipDomainFixture();
		var zeroType = TypeSymbol.Void.Identity;
		var root = fixtures.Root();
		var first = root.Append(PlaceProjection.Field(0, zeroType, zeroType));
		var second = root.Append(PlaceProjection.Field(1, zeroType, zeroType));
		var transport = new LogicalArrayTransportState(root, 0, ImmutableDictionary<int, Availability>.Empty, false);

		Assert.NotEqual(first, second);
		Assert.True(OverlapAnalysis.Relate(first, second).ProvenDisjoint);
		Assert.Equal(1, transport.SchemaVersion);
		Assert.False(transport.HasRuntimeFlags);
	}

	/// <summary>
	/// Whole-array transport carries each logical slot's state and rejects
	/// schemas that differ in slot count or logical state.
	/// </summary>
	[Fact]
	public void PartialWholeArrayTransportPreservesLogicalState()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var first = fixtures.ArrayIndex(array, 0);
		var second = fixtures.ArrayIndex(array, 1);
		var state = OwnershipDomainFixture.Live(first).MarkMoved(second);
		var transport = IndexedAccessProofRules.BuildTransport(array, [first, second], state);
		var same = transport with { Array = fixtures.Root() };
		var altered = transport with
		{
			Slots = transport.Slots.SetItem(1, Availability.Live),
			HasRuntimeFlags = false
		};
		var wrongCount = transport with { LogicalSlotCount = 1 };

		Assert.True(transport.PreservesLogicalState(same));
		Assert.False(transport.PreservesLogicalState(altered));
		Assert.False(transport.PreservesLogicalState(wrongCount));
	}

	/// <summary>
	/// Unknown retention or raw-pointer origin rejects ownership transfer
	/// rather than treating the unknown place as live or disjoint.
	/// </summary>
	[Fact]
	public void UnknownRetentionRejects()
	{
		var fixtures = new OwnershipDomainFixture();
		var revision = new MirGraphRevision();
		var point = MirProgramPoint.Operation(new MirBlockId(revision, 0), 0);
		var raw = PlaceKey.RawUnknown(PlaceDependency.At(PlaceDependencyKind.Authority, point),
			TypeSymbol.Int.Identity);
		var destination = fixtures.Root();
		var state = OwnershipDomainFixture.Live(raw);

		var legality = OwnershipMoveRules.ClassifyMove(state, raw, destination,
			context: new PlaceOverlapContext(UnknownAlias: true));

		Assert.NotEqual(OwnershipMoveLegality.Legal, legality);
		Assert.Equal(OwnershipMoveLegality.UnknownAliasOverlap, legality);
	}

	private static IsLiveQuery Query(PlaceKey array, IndexedSlotIdentity slot, string identity)
	{
		return new IsLiveQuery("values", new Cvolo.Core.AST.Expressions.IdentifierExpressionSyntax(default, "i"), default)
		{
			IntrinsicIdentity = identity,
			IndexKey = slot.IndexKey,
			DependencyVersion = slot.DependencyVersion,
			ReceiverPlace = array,
			SlotIdentity = slot
		};
	}
}
