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

		Assert.Equal(first, Assert.Single(state.Origins.Values[firstValue]));
		Assert.Equal(second, Assert.Single(state.Origins.Values[secondValue]));
		Assert.Equal(second, Assert.Single(state.Origins.Locals[slot]));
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
		var left = empty with { Values = empty.Values.Add(value, ImmutableHashSet.Create(first)) };
		var right = empty with { Values = empty.Values.Add(value, ImmutableHashSet.Create(second)) };

		var joined = left.Join(right);
		Assert.True(joined.Values[value].SetEquals(new[] { first, second }));
		Assert.True(joined.Equivalent(right.Join(left)));
		Assert.True(joined.Equivalent(joined.Join(joined)));
		Assert.False(joined.Join(empty).Values.ContainsKey(value));
		Assert.False(joined.EndStorage(ImmutableHashSet.Create(first)).Values.ContainsKey(value));
		Assert.True(joined.EndStorage(ImmutableHashSet<HirLocalId>.Empty).Equivalent(joined));

		var suspended = joined.Suspend(block.Id, value);
		Assert.False(suspended.Values.ContainsKey(value));
		Assert.True(suspended.Suspended[block.Id].SetEquals(new[] { first, second }));
		Assert.False(suspended.EndStorage(ImmutableHashSet.Create(second)).Suspended.ContainsKey(block.Id));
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
