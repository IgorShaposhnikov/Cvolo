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

	private MirBody Lower()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/BoundReferenceAssignments.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "UpdateReference");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}
}
