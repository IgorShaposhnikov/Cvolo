using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirReferenceOriginsTests : CompilerTestBase
{
	/// <summary>
	/// Rebinding a reference changes its slot but not the earlier
	/// evaluated loan. A subsequent indirect aggregate store resolves
	/// to the newly selected local, not the reference descriptor itself.
	/// </summary>
	[Fact]
	public void RebindRetainsEvaluatedOriginsAndTargetsStore()
	{
		var body = Lower();
		var block = Assert.Single(body.Blocks);
		var borrows = block.Instructions.OfType<MirBorrow>().ToArray();
		Assert.Equal(2, borrows.Length);
		var first = Assert.IsType<MirLocalAddress>(body.Blocks[borrows[0].Place.Block.Ordinal].Instructions[borrows[0].Place.Ordinal]).Local;
		var second = Assert.IsType<MirLocalAddress>(body.Blocks[borrows[1].Place.Block.Ordinal].Instructions[borrows[1].Place.Ordinal]).Local;
		var firstValue = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[0]));
		var secondValue = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[1]));
		var rebind = Assert.Single(block.Instructions.OfType<MirRebindReference>());
		var slot = Assert.IsType<MirLocalAddress>(body.Blocks[rebind.Slot.Block.Ordinal].Instructions[rebind.Slot.Ordinal]).Local;
		var store = Assert.Single(block.Instructions.OfType<MirStore>());
		var flow = new MirArrayStateFlow(body, body.Scopes.ToDictionary(scope => scope.Id));
		var state = flow.Entry();
		var storeIndex = block.Instructions.IndexOf(store);
		for (var ordinal = 0; ordinal < storeIndex; ordinal++)
		{
			Assert.True(flow.Apply(block, ordinal, [], ref state, true));
		}

		Assert.Equal(first, Assert.Single(state.Origins.Values[firstValue].Roots));
		Assert.Equal(second, Assert.Single(state.Origins.Values[secondValue].Roots));
		Assert.Equal(second, Assert.Single(state.Origins.Locals[slot].Roots));
		Assert.Equal(second, Assert.Single(state.Origins.Resolve(body, store.Place)!));

		// Isolate the effect domain using two previously exposed live
		// facts. The source fixture supplies the real indirect store.
		state = state with
		{
			Locals = state.Locals.SetItem(first, MirArrayStateFlow.Mask.Live).SetItem(second, MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(first, second)
		};
		var unknown = state with { Origins = MirReferenceOrigins.Empty };
		Assert.True(flow.Apply(block, storeIndex, [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Live, state.Locals[first].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[second].At(0));

		Assert.True(flow.Apply(block, storeIndex, [], ref unknown, true));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, unknown.Locals[first].At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, unknown.Locals[second].At(0));
	}

	/// <summary>
	/// A join retains every known target or loses the exhaustive set
	/// when a predecessor is unknown. Ending one possible origin must
	/// not turn the other origin into a proved singleton.
	/// </summary>
	[Fact]
	public void MayOriginsJoinAndEndStorageConservatively()
	{
		var body = Lower();
		var block = Assert.Single(body.Blocks);
		var borrows = block.Instructions.OfType<MirBorrow>().ToArray();
		var first = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[0].Place.Ordinal]).Local;
		var second = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[1].Place.Ordinal]).Local;
		var value = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[0]));
		var empty = MirReferenceOrigins.Empty;
		var left = empty with { Values = empty.Values.Add(value, new MirOriginFact(ImmutableHashSet.Create(first))) };
		var right = empty with { Values = empty.Values.Add(value, new MirOriginFact(ImmutableHashSet.Create(second))) };

		var joined = left.Join(right);
		Assert.True(joined.Values[value].Roots.SetEquals(new[] { first, second }));
		Assert.True(joined.Equivalent(right.Join(left)));
		Assert.True(joined.Equivalent(joined.Join(joined)));
		var partial = joined.Join(empty);
		Assert.False(partial.Values[value].IsComplete);
		Assert.True(partial.Values[value].Roots.SetEquals(new[] { first, second }));

		var ended = ImmutableHashSet.Create(first);
		var expired = partial.EndStorage(ended, ended);
		Assert.True(expired.Values[value].MayBeExpired);
		Assert.False(expired.Values[value].IsComplete);
		Assert.False(expired.CanReturn(value, ImmutableHashSet<HirLocalId>.Empty));
		Assert.True(expired.Join(empty).HasExpiredUse(new[] { value }));
		Assert.True(expired.EndStorage(ended, ended).Equivalent(expired));
		Assert.True(joined.EndStorage(ImmutableHashSet<HirLocalId>.Empty, ImmutableHashSet<HirLocalId>.Empty).Equivalent(joined));

		var suspended = joined.Suspend(block.Id, value);
		Assert.False(suspended.Values.ContainsKey(value));
		Assert.True(suspended.Suspended[block.Id].Roots.SetEquals(new[] { first, second }));
		var secondEnded = ImmutableHashSet.Create(second);
		Assert.True(suspended.EndStorage(secondEnded, secondEnded).Suspended[block.Id].MayBeExpired);
		var unknownHeap = suspended.EndStorage(secondEnded, ImmutableHashSet<HirLocalId>.Empty);
		Assert.False(unknownHeap.Suspended[block.Id].MayBeExpired);
		Assert.False(unknownHeap.Suspended[block.Id].IsComplete);
	}

	/// <summary>
	/// An evaluated reference to a local survives the syntactic scope
	/// exit only as an expired fact, including a staged cleanup result.
	/// Caller-owned input remains unknown rather than being invented as
	/// an owned local. Reacquisition cannot revive the expired value.
	/// </summary>
	[Fact]
	public void StagedReferenceCannotOutliveItsStackGeneration()
	{
		var body = Lower();
		var block = Assert.Single(body.Blocks);
		var borrow = block.Instructions.OfType<MirBorrow>().First();
		var root = Assert.IsType<MirLocalAddress>(block.Instructions[borrow.Place.Ordinal]).Local;
		var value = new MirValueId(block.Id, block.Instructions.IndexOf(borrow));
		var origins = MirReferenceOrigins.Empty.Apply(body, block, value.Ordinal);
		var exited = ImmutableHashSet.Create(root);
		Assert.False(origins.CanReturn(value, exited));
		Assert.True(MirReferenceOrigins.Empty.CanReturn(value, exited));

		var suspended = origins.Suspend(block.Id, value).EndStorage(exited, exited);
		var resume = new MirCleanupValue(borrow.Origin, borrow.Type, block.Id);
		var resumedBlock = block with { Instructions = block.Instructions.SetItem(value.Ordinal, resume) };
		var resumed = suspended.Apply(body, resumedBlock, value.Ordinal);
		Assert.True(resumed.HasExpiredUse(new[] { value }));
		Assert.False(resumed.CanReturn(value, ImmutableHashSet<HirLocalId>.Empty));
		Assert.Empty(resumed.Suspended);

		var begin = Assert.Single(block.Instructions.OfType<MirStorageBegin>(), storage => storage.Local == root);
		resumed = resumed.Apply(body, block, block.Instructions.IndexOf(begin));
		Assert.True(resumed.HasExpiredUse(new[] { value }));
		var newLoan = resumed.Apply(body, block, value.Ordinal);
		Assert.False(newLoan.HasExpiredUse(new[] { value }));
		Assert.False(newLoan.CanReturn(value, exited));
	}

	/// <summary>
	/// External backing evidence cannot narrow alias effects or complete
	/// an opaque alternative, but survives composite value transport.
	/// </summary>
	[Fact]
	public void ExternalBackingEvidenceIsIndependentOfAliasCompleteness()
	{
		var body = Lower();
		var root = body.Locals[0].Id;
		var local = new MirOriginFact(ImmutableHashSet.Create(root));
		var external = MirOriginFact.External;
		Assert.False(external.IsComplete);
		Assert.True(external.HasCompleteBackingOrigins);
		Assert.True(external.IsExternalBacking);
		Assert.False(MirOriginFact.Unknown.IsExternalBacking);
		Assert.False(local.IsExternalBacking);
		Assert.False((external with { MayBeExpired = true }).IsExternalBacking);
		Assert.False(external.Join(MirOriginFact.Unknown).IsExternalBacking);
		Assert.False(external.Equivalent(MirOriginFact.Unknown));
		Assert.True(external.Join(external).Equivalent(external));
		Assert.False(external.Join(MirOriginFact.Unknown).HasCompleteBackingOrigins);

		var alternatives = external.Join(local);
		Assert.True(alternatives.HasCompleteBackingOrigins);
		Assert.False(alternatives.IsComplete);
		Assert.Equal(root, Assert.Single(alternatives.Roots));
		Assert.Empty(alternatives.RequiredRoots);
		Assert.False(alternatives.IsExternalBacking);

		var composite = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, external).Add(1, local));
		Assert.True(composite.HasCompleteBackingOrigins);
		Assert.False(composite.IsComplete);
		Assert.Equal(root, Assert.Single(composite.RequiredRoots));
		Assert.True(composite.Select(0).Equivalent(external));
		Assert.True(composite.Join(composite).Equivalent(composite));
		Assert.False(composite.Join(MirOriginFact.Unknown).HasCompleteBackingOrigins);

		var ended = ImmutableHashSet.Create(root);
		var expired = composite.EndStorage(ended, ended);
		Assert.False(expired.HasCompleteBackingOrigins);
		Assert.True(expired.MayBeExpired);
		Assert.True(expired.Select(0).Equivalent(external));
	}

	/// <summary>
	/// Selecting a component cannot inherit a sibling dependency.
	/// Replacement removes only the overwritten component, and expiry
	/// continues to be visible in the remaining part of the composite.
	/// </summary>
	[Fact]
	public void CompositeOriginsRetainIndependentLogicalComponents()
	{
		var body = Lower();
		var block = Assert.Single(body.Blocks);
		var borrows = block.Instructions.OfType<MirBorrow>().ToArray();
		var first = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[0].Place.Ordinal]);
		var second = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[1].Place.Ordinal]);
		var left = new MirOriginFact(ImmutableHashSet.Create(first.Local));
		var right = new MirOriginFact(ImmutableHashSet.Create(second.Local));
		var composite = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, left).Add(1, right));
		Assert.True(composite.Roots.SetEquals(new[] { first.Local, second.Local }));
		Assert.True(composite.Select(0).Equivalent(left));
		Assert.True(composite.Select(1).Equivalent(right));
		var ended = ImmutableHashSet.Create(first.Local);
		var expired = composite.EndStorage(ended, ended);
		Assert.True(expired.MayBeExpired);
		Assert.True(expired.Select(0).MayBeExpired);
		Assert.False(expired.Select(1).MayBeExpired);

		var updated = expired.Replace([new MirLogicalProjection(MirProjectionKind.Field, 0, first.Type)], 0, MirOriginFact.Independent);
		Assert.False(updated.MayBeExpired);
		Assert.Equal(second.Local, Assert.Single(updated.Roots));
		var joined = composite.Join(MirOriginFact.Unknown);
		Assert.False(joined.IsComplete);
		Assert.False(joined.Select(0).IsComplete);
		Assert.Equal(first.Local, Assert.Single(joined.Select(0).Roots));
		Assert.True(joined.Equivalent(joined.Join(joined)));
	}

	/// <summary>
	/// Joining a structured value with an unattributed dependency must
	/// retain both whole-value roots and the possibility of expiry.
	/// Projection may retain additional possible roots but cannot
	/// manufacture a complete target set from unattributed evidence.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void CompositeJoinPreservesUnattributedDependencies(bool expired)
	{
		var body = Lower();
		var first = body.Locals[0].Id;
		var second = body.Locals[1].Id;
		var left = new MirOriginFact(ImmutableHashSet.Create(first));
		var right = new MirOriginFact(ImmutableHashSet.Create(second), false, expired);
		var composite = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, left).Add(1, MirOriginFact.Independent));
		var joined = composite.Join(right);
		Assert.False(joined.IsComplete);
		Assert.Equal(expired, joined.MayBeExpired);
		Assert.True(joined.Roots.SetEquals(new[] { first, second }));
		Assert.True(joined.Select(0).Roots.SetEquals(new[] { first, second }));
		Assert.Equal(second, Assert.Single(joined.Select(1).Roots));
		Assert.False(joined.Select(0).IsComplete);
		Assert.False(joined.Select(1).IsComplete);
		Assert.True(joined.Equivalent(right.Join(composite)));
		Assert.True(joined.Equivalent(joined.Join(joined)));
		Assert.True(joined.Join(MirOriginFact.Unknown).Equivalent(composite.Join(right.Join(MirOriginFact.Unknown))));

		var type = body.Locals[0].Type;
		var updated = joined.Replace([new MirLogicalProjection(MirProjectionKind.Field, 0, type)], 0, MirOriginFact.Independent);
		Assert.Equal(second, Assert.Single(updated.Roots));
		Assert.False(updated.IsComplete);
		Assert.Equal(expired, updated.MayBeExpired);
		Assert.Equal(second, Assert.Single(updated.Select(0).Roots));

		var ended = ImmutableHashSet.Create(second);
		var afterExit = updated.EndStorage(ended, ended);
		Assert.Empty(afterExit.Roots);
		Assert.True(afterExit.MayBeExpired);
		Assert.True(afterExit.Select(1).MayBeExpired);
		Assert.False(afterExit.IsComplete);
		Assert.True(afterExit.Equivalent(afterExit.EndStorage(ended, ended)));

		var replacement = updated.Replace([], 0, MirOriginFact.Independent);
		Assert.True(replacement.Equivalent(MirOriginFact.Independent));
	}

	/// <summary>
	/// A partial write to an opaque value can replace the selected
	/// component, but cannot assign unattributed dependencies to that
	/// component and then erase them. Whole replacement can do so.
	/// </summary>
	[Fact]
	public void PartialWriteRetainsOpaqueBackingAndExpiry()
	{
		var body = Lower();
		var root = body.Locals[0].Id;
		var type = body.Locals[0].Type;
		var opaque = new MirOriginFact(ImmutableHashSet.Create(root), false, true);
		var path = ImmutableArray.Create(new MirLogicalProjection(MirProjectionKind.Field, 0, type),
			new MirLogicalProjection(MirProjectionKind.Field, 1, type));
		var updated = opaque.Replace(path, 0, MirOriginFact.Independent);
		Assert.Equal(root, Assert.Single(updated.Roots));
		Assert.True(updated.MayBeExpired);
		Assert.True(updated.Select(0).Select(1).MayBeExpired);
		Assert.False(updated.Select(0).Select(1).IsComplete);
		Assert.Equal(root, Assert.Single(updated.Select(0).Select(1).Roots));
		Assert.True(updated.Equivalent(updated.Join(updated)));
		Assert.True(updated.Replace(path, 0, MirOriginFact.Independent).Equivalent(updated));
		Assert.True(updated.Replace([], 0, MirOriginFact.Independent).Equivalent(MirOriginFact.Independent));
	}

	/// <summary>
	/// Whole-value must retention can survive a swap of field origins
	/// even though no individual field retains a singleton identity.
	/// A missing alternative removes the guarantee, not the may root.
	/// </summary>
	[Fact]
	public void JoinSeparatesRequiredBackingFromPossibleBacking()
	{
		var body = Lower();
		var first = body.Locals[0].Id;
		var second = body.Locals[1].Id;
		var a = new MirOriginFact(ImmutableHashSet.Create(first));
		var b = new MirOriginFact(ImmutableHashSet.Create(second));
		var left = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, a).Add(1, b));
		var right = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, b).Add(1, a));
		var joined = left.Join(right);
		Assert.True(joined.IsComplete);
		Assert.True(joined.Roots.SetEquals(new[] { first, second }));
		Assert.True(joined.RequiredRoots.SetEquals(joined.Roots));
		Assert.Empty(joined.Select(0).RequiredRoots);
		Assert.Empty(joined.Select(1).RequiredRoots);
		Assert.True(joined.Equivalent(joined.Join(joined)));

		var onlyFirst = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, a).Add(1, a));
		var varying = joined.Join(onlyFirst);
		Assert.True(varying.IsComplete);
		Assert.True(varying.Roots.SetEquals(joined.Roots));
		Assert.Equal(first, Assert.Single(varying.RequiredRoots));
		Assert.True(varying.Equivalent(left.Join(right.Join(onlyFirst))));
		Assert.Empty(a.Join(MirOriginFact.Independent).RequiredRoots);
		Assert.Empty(a.Join(MirOriginFact.Unknown).RequiredRoots);

		var ended = ImmutableHashSet.Create(first);
		Assert.Empty(varying.EndStorage(ended, ended).RequiredRoots);
		var path = ImmutableArray.Create(new MirLogicalProjection(MirProjectionKind.Field, 0, body.Locals[0].Type));
		Assert.Empty(joined.Replace(path, 0, MirOriginFact.Independent).RequiredRoots);
	}

	/// <summary>
	/// A weak update of either possible field preserves both old and
	/// new edges. The untouched sibling keeps its exact dependency.
	/// </summary>
	[Fact]
	public void WeakFieldUpdatesOverapproximateConcreteAlternatives()
	{
		var body = Lower();
		var a = new MirOriginFact(ImmutableHashSet.Create(body.Locals[0].Id));
		var b = new MirOriginFact(ImmutableHashSet.Create(body.Locals[1].Id));
		var c = new MirOriginFact(ImmutableHashSet.Create(body.Locals[2].Id));
		var previous = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, a).Add(1, b));
		var type = body.Locals[0].Type;
		var left = ImmutableArray.Create(new MirLogicalProjection(MirProjectionKind.Field, 0, type));
		var right = ImmutableArray.Create(new MirLogicalProjection(MirProjectionKind.Field, 1, type));

		var first = previous.WeakReplace(left, 0, c);
		var second = previous.WeakReplace(right, 0, c);
		Assert.True(first.Select(0).Roots.SetEquals(a.Roots.Union(c.Roots)));
		Assert.True(first.Select(1).Equivalent(b));
		Assert.True(second.Select(0).Equivalent(a));
		Assert.True(second.Select(1).Roots.SetEquals(b.Roots.Union(c.Roots)));
		Assert.Empty(first.Select(0).RequiredRoots);
		Assert.True(first.Equivalent(previous.Join(previous.Replace(left, 0, c))));
		Assert.True(second.Equivalent(previous.Join(previous.Replace(right, 0, c))));
		Assert.True(first.Equivalent(first.WeakReplace(left, 0, c)));

		var dynamic = ImmutableArray.Create(new MirLogicalProjection(MirProjectionKind.DynamicIndex, -1, type));
		var array = previous.WeakReplace(dynamic, 0, c);
		Assert.True(array.Roots.SetEquals(a.Roots.Union(b.Roots).Union(c.Roots)));
		Assert.True(array.Select(0).Roots.IsSupersetOf(a.Roots.Union(c.Roots)));
		Assert.True(array.Select(1).Roots.IsSupersetOf(b.Roots.Union(c.Roots)));
		Assert.True(array.Select(2).Roots.IsSupersetOf(c.Roots));
		Assert.False(array.Select(2).IsComplete);

		var unknown = previous.HavocWrite(c with { MayBeExpired = true });
		Assert.True(unknown.Roots.SetEquals(array.Roots));
		Assert.True(unknown.Select(0).MayBeExpired);
		Assert.True(unknown.Select(1).MayBeExpired);
		Assert.False(unknown.IsComplete);
		Assert.Empty(unknown.RequiredRoots);
	}

	/// <summary>
	/// Enumerate the concrete alternatives of a dynamic array selection.
	/// Every element is a two-field descriptor. The selected suffix must
	/// not inherit unrelated field dependencies or expiry.
	/// </summary>
	[Theory]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	public void FiniteDynamicProjectionSelectsOnlyRequestedField(int extent)
	{
		var body = Lower();
		var first = body.Locals[0].Id;
		var second = body.Locals[1].Id;
		var type = body.Locals[0].Type;
		var live = new MirOriginFact(ImmutableHashSet.Create(first));
		var expired = new MirOriginFact(ImmutableHashSet.Create(second), false, true);
		var element = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, live).Add(1, expired));
		var array = MirOriginFact.Composite(Enumerable.Range(0, extent).ToImmutableDictionary(index => index, _ => element));
		var dynamic = new MirLogicalProjection(MirProjectionKind.DynamicIndex, -1, type) { Extent = extent };
		var path = ImmutableArray.Create(dynamic, new MirLogicalProjection(MirProjectionKind.Field, 0, type));
		var selected = array.SelectPath(path);
		Assert.True(selected.Equivalent(live));
		Assert.False(selected.MayBeExpired);
		Assert.Equal(first, Assert.Single(selected.RequiredRoots));

		var sibling = array.SelectPath(path.SetItem(1, new MirLogicalProjection(MirProjectionKind.Field, 1, type)));
		Assert.True(sibling.Equivalent(expired));
		var incomplete = array.Join(MirOriginFact.Unknown).SelectPath(path);
		Assert.False(incomplete.IsComplete);
		Assert.Contains(first, incomplete.Roots);

		var unknownExtent = array.SelectPath(path.SetItem(0, dynamic with { Extent = null }));
		Assert.False(unknownExtent.IsComplete);
		Assert.True(unknownExtent.MayBeExpired);
		Assert.Contains(second, unknownExtent.Roots);
	}

	/// <summary>
	/// The abstract weak update covers every possible concrete slot write.
	/// Compare with enumerated strong updates, not an expected state
	/// derived from the production weak-transfer routine.
	/// </summary>
	[Theory]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	public void FiniteDynamicWeakUpdatePreservesIndependentSiblings(int extent)
	{
		var body = Lower();
		var a = new MirOriginFact(ImmutableHashSet.Create(body.Locals[0].Id));
		var b = new MirOriginFact(ImmutableHashSet.Create(body.Locals[1].Id));
		var c = new MirOriginFact(ImmutableHashSet.Create(body.Locals[2].Id));
		var type = body.Locals[0].Type;
		var element = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, a).Add(1, b));
		var array = MirOriginFact.Composite(Enumerable.Range(0, extent).ToImmutableDictionary(index => index, _ => element));
		var field = new MirLogicalProjection(MirProjectionKind.Field, 0, type);
		var dynamic = new MirLogicalProjection(MirProjectionKind.DynamicIndex, -1, type) { Extent = extent };
		var updated = array.WeakReplace([dynamic, field], 0, c);
		MirOriginFact? oracle = null;
		for (var slot = 0; slot < extent; slot++)
		{
			var concrete = array.Replace([new MirLogicalProjection(MirProjectionKind.FixedIndex, slot, type), field], 0, c);
			oracle = oracle is null ? concrete : oracle.Join(concrete);
		}

		Assert.True(updated.IsComplete);
		Assert.True(updated.HasCompleteBackingOrigins);
		Assert.True(updated.RequiredRoots.IsSubsetOf(oracle!.RequiredRoots));
		for (var slot = 0; slot < extent; slot++)
		{
			var actual = updated.Select(slot);
			Assert.True(actual.Select(0).Equivalent(oracle!.Select(slot).Select(0)));
			Assert.True(actual.Select(1).Equivalent(b));
		}

		Assert.True(updated.Equivalent(updated.WeakReplace([dynamic, field], 0, c)));
	}

	/// <summary>
	/// Sparse abstract storage does not establish completeness merely
	/// because the physical array has a finite declared extent.
	/// </summary>
	[Fact]
	public void SparseDynamicProjectionDoesNotInventCompleteStorage()
	{
		var body = Lower();
		var root = new MirOriginFact(ImmutableHashSet.Create(body.Locals[0].Id));
		var incoming = new MirOriginFact(ImmutableHashSet.Create(body.Locals[1].Id));
		var type = body.Locals[0].Type;
		var sparse = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, root), false);
		var path = ImmutableArray.Create(new MirLogicalProjection(MirProjectionKind.DynamicIndex, -1, type) { Extent = 3 });
		var read = sparse.SelectPath(path);
		Assert.False(read.IsComplete);
		Assert.Contains(body.Locals[0].Id, read.Roots);
		var written = sparse.WeakReplace(path, 0, incoming);
		Assert.False(written.HasCompleteBackingOrigins);
		Assert.True(written.Roots.SetEquals(root.Roots.Union(incoming.Roots)));
		Assert.Contains(body.Locals[1].Id, written.Select(2).Roots);
	}

	/// <summary>
	/// Known inactive variants have no retention. Joining the active
	/// alternative with an inactive alternative preserves a complete
	/// may set, but cannot claim the active dependency on every path.
	/// </summary>
	[Fact]
	public void TaggedOriginDistinguishesInactiveFromUnknownPayload()
	{
		var body = Lower("NPO/BoundNullablePatterns.cvl", "Defaulted");
		var formation = Assert.Single(body.Blocks.SelectMany(block => block.Instructions).OfType<MirFormDefault>());
		var option = Assert.IsType<HirOptionShape>(body.StorageShapes[formation.Type]);
		var shape = option with { IsNpo = false };
		var root = body.Locals[0].Id;
		var active = MirOriginFact.Tagged(shape, shape.SomeOrdinal, new MirOriginFact(ImmutableHashSet.Create(root)));
		var absent = MirOriginFact.Tagged(shape, shape.NoneOrdinal, MirOriginFact.Independent);
		var joined = active.Join(absent);
		Assert.True(joined.IsComplete);
		Assert.True(joined.HasCompleteBackingOrigins);
		Assert.Equal(root, Assert.Single(joined.Roots));
		Assert.Empty(joined.RequiredRoots);
		Assert.True(joined.Select(shape.NoneOrdinal).Equivalent(MirOriginFact.Independent));
		Assert.True(joined.Equivalent(absent.Join(active)));
		Assert.True(joined.Equivalent(joined.Join(joined)));
		Assert.False(joined.Join(MirOriginFact.Unknown).IsComplete);
	}

	/// <summary>
	/// Exercises the actual transfer over typed MIR addresses and stores.
	/// The additional internal target represents a may-alias alternative,
	/// not a new source permission for writing through readonly references.
	/// </summary>
	[Theory]
	[InlineData(true, true)]
	[InlineData(false, true)]
	[InlineData(false, false)]
	public void IndirectDescriptorWritesRetainPossibleDependencies(bool exact, bool complete)
	{
		var body = Lower("NPO/BoundNullablePatterns.cvl", "Dispatch");
		var source = Assert.Single(body.Blocks, block => block.Instructions.OfType<MirTaggedValue>().Any());
		var formed = Assert.Single(source.Instructions.OfType<MirTaggedValue>());
		var shape = Assert.IsType<HirOptionShape>(body.StorageShapes[formed.Type]);
		var borrow = Assert.Single(source.Instructions.OfType<MirBorrow>(), loan =>
			((MirPlaceInstruction)body.Blocks[loan.Place.Block.Ordinal].Instructions[loan.Place.Ordinal]).Type.Equals(formed.Type));
		var root = Assert.IsType<MirLocalAddress>(body.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]).Local;
		var reference = new MirValueId(source.Id, source.Instructions.IndexOf(borrow));
		var incomingId = new MirValueId(source.Id, source.Instructions.IndexOf(formed));
		var inner = body.Locals.First(local => !local.Type.Equals(formed.Type)).Id;
		var alternative = new HirLocalId(body.SourceRevision, body.Locals.Length);
		var place = new MirPlaceId(source.Id, source.Instructions.Length);
		var updated = source with
		{
			Instructions = source.Instructions.Add(new MirDereferenceAddress(borrow.Origin, formed.Type, true, reference))
				.Add(new MirStore(formed.Origin, place, incomingId))
				.Add(new MirRead(formed.Origin, formed.Type, place))
		};
		body = body with
		{
			Locals = body.Locals.Add(body.Locals[root.Ordinal] with { Id = alternative }),
			Blocks = body.Blocks.SetItem(source.Id.Ordinal, updated)
		};

		var old = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(shape.SomeOrdinal,
			new MirOriginFact(ImmutableHashSet.Create(root))));
		var incoming = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(shape.SomeOrdinal,
			new MirOriginFact(ImmutableHashSet.Create(inner))));
		var targets = exact || !complete ? ImmutableHashSet.Create(root) : ImmutableHashSet.Create(root, alternative);
		var address = new MirOriginFact(targets, complete) { DirectLoan = exact ? reference : null };
		var origins = MirReferenceOrigins.Empty with
		{
			Locals = MirReferenceOrigins.Empty.Locals.Add(root, old).Add(alternative, old),
			Values = MirReferenceOrigins.Empty.Values.Add(reference, address).Add(incomingId, incoming),
			ExposedStorage = ImmutableHashSet.Create(alternative)
		};

		var storeOrdinal = place.Ordinal + 1;
		origins = origins.Apply(body, updated, storeOrdinal);
		if (exact)
		{
			Assert.True(origins.Locals[root].Equivalent(incoming));
			Assert.True(origins.Locals[alternative].Equivalent(old));
		}
		else
		{
			Assert.True(origins.Locals[root].Select(shape.SomeOrdinal).Roots.SetEquals(old.Roots.Union(incoming.Roots)));
			Assert.True(origins.Locals[alternative].Select(shape.SomeOrdinal).Roots.SetEquals(old.Roots.Union(incoming.Roots)));
			Assert.Empty(origins.Locals[root].RequiredRoots);
			Assert.Empty(origins.Locals[alternative].RequiredRoots);
		}

		var readOrdinal = storeOrdinal + 1;
		origins = origins.Apply(body, updated, readOrdinal);
		var read = origins.Values[new MirValueId(source.Id, readOrdinal)];
		Assert.True(exact ? read.Equivalent(incoming) : read.Roots.SetEquals(old.Roots.Union(incoming.Roots)));
		Assert.Equal(exact, read.IsComplete);
		if (complete)
		{
			// All candidates are known and the referent type matches.
			// Retain the logical payload rather than flattening it into
			// an unattributed root set. An indirect may read stays unknown.
			Assert.True(read.Select(shape.SomeOrdinal).Roots.SetEquals(read.Roots));
			Assert.Equal(exact, read.Select(shape.SomeOrdinal).IsComplete);
		}
	}

	/// <summary>
	/// Dynamic place recipes originate in the actual checked MIR index,
	/// not a later source variable lookup or an inferred byte offset.
	/// </summary>
	[Fact]
	public void DynamicPlaceRetainsVerifiedExtentAndEvaluatedIndex()
	{
		var body = Lower("MirEmission/DetachedArrayBoundsTrap.cvl", "Read");
		var block = Assert.Single(body.Blocks, candidate => candidate.Instructions.OfType<MirIndexAddress>().Any());
		var index = Assert.Single(block.Instructions.OfType<MirIndexAddress>());
		var place = new MirPlaceId(block.Id, block.Instructions.IndexOf(index));
		var path = Assert.IsType<MirDirectPlace>(MirDirectPlace.Resolve(body, place));
		var projection = Assert.Single(path.Projections);
		Assert.Equal(MirProjectionKind.DynamicIndex, projection.Kind);
		Assert.Equal(3, projection.Extent);
		Assert.Equal(index.Index, projection.Index);
		Assert.Equal(index.Type, projection.Type);
	}

	/// <summary>
	/// An internal global's logical field path does not acquire a local
	/// backing dependency. The test extends a real global-address graph
	/// to exercise the projection independently of source escape policy.
	/// </summary>
	[Fact]
	public void InternalGlobalFieldRetainsExternalBackingWithoutAliasProof()
	{
		var body = Lower("Provenance/GlobalOriginReturn.cvl", "GetGlobalPoint");
		var block = Assert.Single(body.Blocks, candidate => candidate.Instructions.OfType<MirGlobalAddress>().Any());
		var global = Assert.Single(block.Instructions.OfType<MirGlobalAddress>());
		var shape = Assert.IsType<HirStructShape>(body.StorageShapes[global.Type]);
		var root = new MirPlaceId(block.Id, block.Instructions.IndexOf(global));
		var field = new MirPlaceId(block.Id, block.Instructions.Length);
		var projected = block with
		{
			Instructions = block.Instructions.Add(new MirFieldAddress(global.Origin, shape.Fields[0].Type, false, root, 0))
		};
		body = body with { Blocks = body.Blocks.SetItem(block.Id.Ordinal, projected) };

		var origins = MirReferenceOrigins.Empty;
		Assert.True(origins.HasExternalBacking(body, root));
		Assert.True(origins.HasExternalBacking(body, field));
		Assert.Null(origins.Resolve(body, field));
	}

	/// <summary>
	/// Existing NPO and bound-method formations retain their actual
	/// borrowed local through construction and local descriptor storage.
	/// </summary>
	[Theory]
	[InlineData("NPO/BoundNullablePatterns.cvl", "Match", false)]
	[InlineData("Delegates/BoundMethodHir.cvl", "FromLocal", true)]
	public void FormedHandleRetainsBorrowedDependency(string file, string function, bool method)
	{
		var body = Lower(file, function);
		var block = Assert.Single(body.Blocks, candidate => candidate.Instructions.Any(instruction =>
			method ? instruction is MirBoundMethodDelegate : instruction is MirTaggedValue));
		var formed = Assert.Single(block.Instructions, instruction => method ? instruction is MirBoundMethodDelegate : instruction is MirTaggedValue);
		var index = block.Instructions.IndexOf(formed);
		var id = new MirValueId(block.Id, index);
		var flow = new MirArrayStateFlow(body, body.Scopes.ToDictionary(scope => scope.Id));
		var state = flow.Entry();
		for (var ordinal = 0; ordinal <= index; ordinal++)
		{
			Assert.True(flow.Apply(block, ordinal, [], ref state, true));
		}

		var fact = state.Origins.Values[id];
		var root = Assert.Single(fact.Roots);
		Assert.False(state.Origins.CanReturn(id, ImmutableHashSet.Create(root)));
		if (formed is MirTaggedValue tagged)
			Assert.Equal(root, Assert.Single(fact.Select(tagged.VariantOrdinal).Roots));

		var initialize = Assert.Single(block.Instructions.OfType<MirInitialize>(), instruction => instruction.Value == id);
		Assert.True(flow.Apply(block, block.Instructions.IndexOf(initialize), [], ref state, true));
		Assert.True(fact.Equivalent(state.Origins.Locals[initialize.Local]));
	}

	/// <summary>
	/// Both NPO pattern forms select the inner loan, not the address of
	/// the Option descriptor. Ordinary borrowed tagged payloads instead
	/// retain the enclosing storage dependency.
	/// </summary>
	[Theory]
	[InlineData("NPO/BoundNullablePatterns.cvl", "Match", true)]
	[InlineData("NPO/BoundNullablePatterns.cvl", "Dispatch", true)]
	[InlineData("Unions/BoundReferenceSwitch.cvl", "ReadPayload", false)]
	public void MatchedPayloadRetainsActualStorageDependency(string file, string function, bool npo)
	{
		var body = Lower(file, function);
		var matched = Assert.Single(body.Blocks, block => block.Instructions.OfType<MirPatternPayload>().Any());
		var payload = Assert.Single(matched.Instructions.OfType<MirPatternPayload>());
		var source = body.Blocks[payload.Subject.Block.Ordinal];
		var origins = MirReferenceOrigins.Empty;
		for (var ordinal = 0; ordinal < source.Instructions.Length; ordinal++)
		{
			origins = origins.Apply(body, source, ordinal);
		}

		var index = matched.Instructions.IndexOf(payload);
		origins = origins.Apply(body, matched, index);
		var result = new MirValueId(matched.Id, index);
		var descriptor = Assert.Single(source.Instructions.OfType<MirInitialize>(), initialize => body.Locals[initialize.Local.Ordinal].Type.Equals(payload.Owner)).Local;
		var root = npo
			? Assert.Single(source.Instructions.OfType<MirBorrow>(), borrow =>
				body.StorageShapes.GetValueOrDefault(((MirPlaceInstruction)body.Blocks[borrow.Place.Block.Ordinal].Instructions[borrow.Place.Ordinal]).Type) is not HirOptionShape)
			: null;
		var expected = npo
			? Assert.IsType<MirLocalAddress>(body.Blocks[root!.Place.Block.Ordinal].Instructions[root.Place.Ordinal]).Local : descriptor;
		var fact = origins.Values[result];
		Assert.True(fact.IsComplete);
		Assert.Equal(expected, Assert.Single(fact.Roots));
		Assert.False(origins.CanReturn(result, ImmutableHashSet.Create(expected)));
		var ended = ImmutableHashSet.Create(descriptor);
		Assert.Equal(!npo, origins.EndStorage(ended, ended).HasExpiredUse(new[] { result }));
		var referentEnded = ImmutableHashSet.Create(expected);
		Assert.True(origins.EndStorage(referentEnded, referentEnded).HasExpiredUse(new[] { result }));
	}

	/// <summary>
	/// A default NPO has no retained backing and no destruction recipe.
	/// Joining it with a present loan keeps the known possible referent
	/// without inventing an unavailable owner or an opaque target.
	/// </summary>
	[Fact]
	public void NullableDefaultJoinsAsAbsentDependency()
	{
		var body = Lower("NPO/BoundNullablePatterns.cvl", "Defaulted");
		var block = Assert.Single(body.Blocks, candidate => candidate.Instructions.OfType<MirFormDefault>().Any());
		var formation = Assert.Single(block.Instructions.OfType<MirFormDefault>());
		var shape = Assert.IsType<HirOptionShape>(body.StorageShapes[formation.Type]);
		Assert.True(shape.IsNpo);
		Assert.False(MirTypeContracts.IsOwned(formation.Type, body.StorageShapes));
		Assert.False(body.DropRecipes.ContainsKey(formation.Type));
		var index = block.Instructions.IndexOf(formation);
		var id = new MirValueId(block.Id, index);
		var absent = MirReferenceOrigins.Empty.Apply(body, block, index).Values[id];
		Assert.True(absent.IsComplete);
		Assert.Empty(absent.Roots);
		Assert.True(absent.Select(shape.SomeOrdinal).Equivalent(MirOriginFact.Independent));

		var root = body.Locals[0].Id;
		var present = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(shape.SomeOrdinal,
			new MirOriginFact(ImmutableHashSet.Create(root))));
		var joined = present.Join(absent);
		Assert.True(joined.IsComplete);
		Assert.Equal(root, Assert.Single(joined.Roots));
		Assert.True(joined.Equivalent(absent.Join(present)));
		Assert.True(joined.Equivalent(joined.Join(joined)));
		var ended = ImmutableHashSet.Create(root);
		Assert.True(joined.EndStorage(ended, ended).MayBeExpired);
		Assert.False(absent.EndStorage(ended, ended).MayBeExpired);
	}

	/// <summary>
	/// Even if an earlier effect lost the exposure set, a known target
	/// of an indirect write cannot retain stale slot state. Partial
	/// origin information does not narrow the unknown alternatives.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void IndirectWriteInvalidatesKnownTargetWithoutPriorExposure(bool complete)
	{
		var body = Lower();
		var block = Assert.Single(body.Blocks);
		var store = Assert.Single(block.Instructions.OfType<MirStore>());
		var dereference = Assert.IsType<MirDereferenceAddress>(body.Blocks[store.Place.Block.Ordinal].Instructions[store.Place.Ordinal]);
		var roots = body.Locals.Where(local => body.StorageShapes.GetValueOrDefault(local.Type) is HirStructShape).Select(local => local.Id).ToArray();
		Assert.Equal(2, roots.Length);
		var flow = new MirArrayStateFlow(body, body.Scopes.ToDictionary(scope => scope.Id));
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var state = empty with
		{
			Locals = empty.Locals.Add(roots[0], MirArrayStateFlow.Mask.Live).Add(roots[1], MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(roots[0]),
			Origins = empty.Origins with
			{
				Values = empty.Origins.Values.Add(dereference.Reference, new MirOriginFact(ImmutableHashSet.Create(roots[1]), complete))
			}
		};

		Assert.True(flow.Apply(block, block.Instructions.IndexOf(store), [], ref state, true));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, state.Locals[roots[1]].At(0));
		Assert.Equal(complete ? MirArrayStateFlow.Availability.Live : MirArrayStateFlow.Availability.Unknown, state.Locals[roots[0]].At(0));
	}

	/// <summary>
	/// An instance call receives the selected address directly. The
	/// receiver must participate in descriptor invalidation even when
	/// no separate mutable borrow instruction was emitted.
	/// </summary>
	[Fact]
	public void MutableReceiverParticipatesInOpaqueCallEffect()
	{
		var body = Lower(function: "MutateReceiver");
		var block = Assert.Single(body.Blocks);
		var call = Assert.Single(block.Instructions.OfType<MirInvoke>(), candidate => candidate.Selection.Receiver is not null);
		Assert.Equal(HirPassingMode.MutableReference, call.Selection.Receiver!.PassingMode);
		var place = call.Receiver!.Value;
		var receiver = Assert.IsType<MirLocalAddress>(body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal]).Local;
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var fact = new MirOriginFact(ImmutableHashSet.Create(receiver));
		var state = empty with { Origins = empty.Origins with { Locals = empty.Origins.Locals.Add(receiver, fact) } };
		var flow = new MirArrayStateFlow(body, body.Scopes.ToDictionary(scope => scope.Id));
		Assert.True(flow.Apply(block, block.Instructions.IndexOf(call), [], ref state, true));
		Assert.Contains(receiver, state.Origins.ExposedStorage);
		Assert.False(state.Origins.Locals[receiver].IsComplete);
		Assert.Contains(receiver, state.Origins.Locals[receiver].Roots);
		Assert.Empty(state.Origins.Locals[receiver].RequiredRoots);
	}

	/// <summary>
	/// A verified scalar compiler intrinsic does not invalidate exposed
	/// ownership facts. An ordinary source call still does, even with
	/// only scalar arguments and the same short name as an intrinsic.
	/// </summary>
	[Fact]
	public void VerifiedScalarIntrinsicDoesNotInventMemoryEffects()
	{
		var body = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		var local = body.Locals[0].Id;
		var empty = MirArrayStateFlow.Snapshot.Empty;
		var initial = empty with
		{
			Locals = empty.Locals.Add(local, MirArrayStateFlow.Mask.Live),
			Exposed = ImmutableHashSet.Create(local)
		};
		var flow = new MirArrayStateFlow(body, body.Scopes.ToDictionary(scope => scope.Id));
		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				if (block.Instructions[ordinal] is not (MirIntrinsic or MirInvoke))
					continue;

				var state = initial;
				Assert.True(flow.Apply(block, ordinal, [], ref state, true));
				var expected = block.Instructions[ordinal] is MirIntrinsic
					? MirArrayStateFlow.Availability.Live : MirArrayStateFlow.Availability.Unknown;
				Assert.Equal(expected, state.Locals[local].At(0));
			}
		}
	}

	/// <summary>
	/// Different evaluated loan sites can retain an exhaustive may set
	/// without promoting their union to an exact singleton. Exercise
	/// commutativity, idempotence, associativity and loss of evidence.
	/// </summary>
	[Fact]
	public void LoanAlternativesHaveIndependentPathCompleteness()
	{
		var body = Lower();
		var block = Assert.Single(body.Blocks);
		var borrows = block.Instructions.OfType<MirBorrow>().ToArray();
		var first = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[0]));
		var second = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[1]));
		var a = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[0].Place.Ordinal]).Local;
		var b = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[1].Place.Ordinal]).Local;
		var left = new MirOriginFact(ImmutableHashSet.Create(a)) { DirectLoan = first };
		var right = new MirOriginFact(ImmutableHashSet.Create(b)) { DirectLoan = second };
		var joined = left.Join(right);

		Assert.Null(joined.DirectLoan);
		Assert.True(joined.IsComplete);
		Assert.True(joined.LoanSites.SetEquals([first, second]));
		Assert.True(joined.Equivalent(right.Join(left)));
		Assert.True(joined.Equivalent(joined.Join(joined)));
		Assert.True(joined.Join(left).Equivalent(left.Join(right.Join(left))));
		Assert.Empty(joined.Join(MirOriginFact.Unknown).LoanSites);
		Assert.Empty(joined.Join(MirOriginFact.External).LoanSites);
		Assert.Empty(joined.Join(MirOriginFact.Independent).LoanSites);
		Assert.Empty(joined.EndStorage(ImmutableHashSet.Create(a), ImmutableHashSet.Create(a)).LoanSites);
		Assert.Empty(joined.WithoutLoanSites().LoanSites);
	}

	/// <summary>
	/// Use two actual evaluated borrow recipes from one graph. Joining
	/// them narrows a projected address to both logical paths, not to
	/// one fabricated loan or all exposed storage.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void MergedLoanRecipesRetainProjectedAddressAlternatives(bool opaque)
	{
		var body = Lower();
		var block = Assert.Single(body.Blocks);
		var borrows = block.Instructions.OfType<MirBorrow>().ToArray();
		var first = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[0]));
		var second = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[1]));
		var a = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[0].Place.Ordinal]);
		var b = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[1].Place.Ordinal]);
		var shape = Assert.IsType<HirStructShape>(body.StorageShapes[a.Type]);
		var dereference = new MirPlaceId(block.Id, block.Instructions.Length);
		var projected = new MirPlaceId(block.Id, dereference.Ordinal + 1);
		var updated = block with
		{
			Instructions = block.Instructions.Add(new MirDereferenceAddress(borrows[0].Origin, a.Type, true, first))
				.Add(new MirFieldAddress(borrows[0].Origin, shape.Fields[1].Type, true, dereference, 1))
		};
		body = body with { Blocks = body.Blocks.SetItem(block.Id.Ordinal, updated) };
		var joined = new MirOriginFact(ImmutableHashSet.Create(a.Local)) { DirectLoan = first };
		joined = joined.Join(new MirOriginFact(ImmutableHashSet.Create(b.Local)) { DirectLoan = second });
		if (opaque)
			joined = joined.Join(MirOriginFact.Unknown);

		var origins = MirReferenceOrigins.Empty with
		{
			Values = MirReferenceOrigins.Empty.Values.Add(first, joined)
		};
		Assert.Null(origins.ExactPlace(body, projected));
		var candidates = origins.CandidateLoanPaths(body, projected);
		if (opaque)
		{
			Assert.Null(candidates);
			return;
		}

		Assert.NotNull(candidates);
		Assert.True(candidates.Value.Select(path => path.Local).ToImmutableHashSet().SetEquals([a.Local, b.Local]));
		Assert.All(candidates.Value, path =>
		{
			var projection = Assert.Single(path.Projections);
			Assert.Equal(1, projection.Ordinal);
			Assert.Equal(MirProjectionKind.Field, projection.Kind);
			Assert.Equal(shape.Fields[1].Type, projection.Type);
		});
	}

	/// <summary>
	/// A may effect cannot erase an old local dependency or resurrect
	/// an expired handle. Already evaluated values are not overwritten
	/// when descriptor storage is invalidated.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void OpaqueWritesRetainMayDependenciesAndExpiry(bool expired)
	{
		var body = Lower();
		var root = body.Locals[0].Id;
		var slot = body.Locals[1].Id;
		var untouched = body.Locals[2].Id;
		var block = Assert.Single(body.Blocks);
		var borrow = block.Instructions.OfType<MirBorrow>().First();
		var id = new MirValueId(block.Id, block.Instructions.IndexOf(borrow));
		var old = new MirOriginFact(ImmutableHashSet.Create(root), true, expired) { DirectLoan = id };
		var composite = MirOriginFact.Composite(ImmutableDictionary<int, MirOriginFact>.Empty.Add(0, old));
		var state = MirReferenceOrigins.Empty with
		{
			Locals = MirReferenceOrigins.Empty.Locals.Add(slot, composite).Add(untouched, old),
			Values = MirReferenceOrigins.Empty.Values.Add(id, old),
			ExposedStorage = ImmutableHashSet.Create(slot)
		};
		var changed = state.InvalidateExposedStorage();
		Assert.Equal(root, Assert.Single(changed.Locals[slot].Roots));
		Assert.Equal(expired, changed.Locals[slot].MayBeExpired);
		Assert.False(changed.Locals[slot].IsComplete);
		Assert.False(changed.Locals[slot].HasCompleteBackingOrigins);
		Assert.Empty(changed.Locals[slot].RequiredRoots);
		Assert.Empty(changed.Locals[slot].Select(0).LoanSites);
		Assert.True(changed.Locals[untouched].Equivalent(old));
		Assert.True(changed.Values[id].Equivalent(old));
		Assert.True(changed.Equivalent(changed.InvalidateExposedStorage()));
		var ended = ImmutableHashSet.Create(root);
		Assert.True(changed.EndStorage(ended, ended).Locals[slot].MayBeExpired);
	}

	/// <summary>
	/// A registration captures the actual evaluated descriptor rather
	/// than a future value of its source slot. Repeated activations join
	/// possible captures; different actions remain independent.
	/// This synthetic transfer test does not grant source capture syntax.
	/// </summary>
	[Fact]
	public void PendingSnapshotRetainsItsOwnGenerationAndAction()
	{
		var body = Lower();
		var block = Assert.Single(body.Blocks);
		var borrows = block.Instructions.OfType<MirBorrow>().ToArray();
		var first = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[0]));
		var second = new MirValueId(block.Id, block.Instructions.IndexOf(borrows[1]));
		var a = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[0].Place.Ordinal]).Local;
		var b = Assert.IsType<MirLocalAddress>(block.Instructions[borrows[1].Place.Ordinal]).Local;
		var local = body.Locals[2].Id;
		var action = new HirRegionId(body.SourceRevision, 100);
		var other = new HirRegionId(body.SourceRevision, 101);
		var left = new MirOriginFact(ImmutableHashSet.Create(a)) { DirectLoan = first };
		var right = new MirOriginFact(ImmutableHashSet.Create(b)) { DirectLoan = second };
		var empty = MirReferenceOrigins.Empty;
		var before = empty with { Values = empty.Values.Add(first, left).Add(second, right) };
		var register = new MirDeferRegister(borrows[0].Origin, new HirOperationId(body.SourceRevision, 100), action, [local])
		{
			Snapshots = [new MirDeferSnapshot(local, first)]
		};
		var at = block.Instructions.Length;
		var updated = block with
		{
			Instructions = block.Instructions.Add(register)
				.Add(register with { Snapshots = [new MirDeferSnapshot(local, second)] })
				.Add(register with { Action = other })
				.Add(new MirDeferCaptureAddress(borrows[0].Origin, borrows[0].Type, action, local))
				.Add(new MirRead(borrows[0].Origin, borrows[0].Type, new MirPlaceId(block.Id, at + 3)))
		};
		body = body with { Blocks = body.Blocks.SetItem(block.Id.Ordinal, updated) };
		var state = before.Apply(body, updated, at);
		Assert.True(state.PendingCaptures[(action, local)].Equivalent(left));
		state = state.Apply(body, updated, at + 1).Apply(body, updated, at + 2);
		Assert.True(state.PendingCaptures[(action, local)].Roots.SetEquals([a, b]));
		Assert.True(state.PendingCaptures[(other, local)].Equivalent(left));
		Assert.True(state.Join(empty).PendingCaptures[(action, local)].Equivalent(state.PendingCaptures[(action, local)]));
		var read = state.Apply(body, updated, at + 4).Values[new MirValueId(block.Id, at + 4)];
		Assert.True(read.Equivalent(left.Join(right)));
		var ended = ImmutableHashSet.Create(a);
		var expired = state.EndStorage(ended, ended);
		Assert.True(expired.PendingCaptures[(action, local)].MayBeExpired);
		Assert.True(expired.PendingCaptures[(other, local)].MayBeExpired);
		var cleared = expired.ClearCaptures([action]);
		Assert.False(cleared.PendingCaptures.ContainsKey((action, local)));
		Assert.True(cleared.PendingCaptures.ContainsKey((other, local)));
	}

	/// <summary>
	/// An incoming aggregate's backing predates local acquisition.
	/// Selecting its descriptor fields or elements preserves external
	/// backing evidence, but never establishes an exact alias target.
	/// </summary>
	[Fact]
	public void ExternalCompositeProjectionDoesNotInventLocalAlias()
	{
		var body = Lower();
		var type = body.Locals[0].Type;
		var path = ImmutableArray.Create(new MirLogicalProjection(MirProjectionKind.Field, 0, type),
			new MirLogicalProjection(MirProjectionKind.DynamicIndex, -1, type) { Extent = 4 });
		var external = MirOriginFact.External.SelectPath(path);
		Assert.True(external.IsExternalBacking);
		Assert.False(external.IsComplete);
		Assert.Empty(external.LoanSites);
		Assert.False(MirOriginFact.Unknown.SelectPath(path).HasCompleteBackingOrigins);
	}

	private MirBody Lower(string file = "DefiniteAssignment/BoundReferenceAssignments.cvl", string function = "UpdateReference")
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}
}
