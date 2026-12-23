using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Joining ownership, active payload, and reference-origin facts must retain
/// only what holds on every path and must never fabricate stronger proof.
/// </summary>
public sealed class CrossDomainJoinTests : CompilerTestBase
{
	/// <summary>
	/// Conditional initialization cannot turn a missing local into a live
	/// owner; the joined availability remains unknown.
	/// </summary>
	[Fact]
	public void ConditionalInitializationDoesNotFabricateLiveState()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var hir = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(hir)).Body;
		var local = body.Locals[0].Id;
		var initialized = new MirArrayStateFlow.Snapshot(
			ImmutableDictionary<HirLocalId, MirArrayStateFlow.Mask>.Empty.Add(local, MirArrayStateFlow.Mask.Live),
			ImmutableDictionary<MirValueId, MirArrayStateFlow.Mask>.Empty);
		var uninitialized = MirArrayStateFlow.Snapshot.Empty;

		var joined = initialized.Join(uninitialized);

		Assert.True(joined.Equivalent(uninitialized.Join(initialized)));
		Assert.True(joined.Equivalent(joined.Join(joined)));
		Assert.False(joined.Locals.TryGetValue(local, out var mask) && mask.At(0) == MirArrayStateFlow.Availability.Live);
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, joined.Locals.GetValueOrDefault(local, MirArrayStateFlow.Mask.Unknown).At(0));
		Assert.False(joined.Origins.Values.ContainsKey(new MirValueId(new MirBlockId(body.Revision, 0), 0)));
	}

	/// <summary>
	/// Moving a root on one branch makes the root conditionally moved at
	/// the join instead of definitely moved or definitely reusable.
	/// </summary>
	[Fact]
	public void ConditionalMoveJoinsAsConditionallyMovedRoot()
	{
		var joined = MirArrayStateFlow.Mask.Moved.Join(MirArrayStateFlow.Mask.Live);

		Assert.False(joined.RootMoved);
		Assert.True(joined.RootConditionallyMoved);
		Assert.True(joined.RootMayBeMoved);
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, joined.At(0));
		Assert.True(joined.Equivalent(MirArrayStateFlow.Mask.Live.Join(MirArrayStateFlow.Mask.Moved)));

		var definitelyMoved = MirArrayStateFlow.Mask.Moved.Join(MirArrayStateFlow.Mask.Moved);
		Assert.True(definitelyMoved.RootMoved);
		Assert.True(definitelyMoved.RootMayBeMoved);
	}

	/// <summary>
	/// A weak indexed update conservatively joins old and new slot
	/// availability without marking unaffected slots wrongly.
	/// </summary>
	[Fact]
	public void WeakUpdateIsConservativeAcrossPaths()
	{
		var live = MirArrayStateFlow.Mask.Live;
		var updated = live.WeakSet(MirArrayStateFlow.Availability.Unavailable);

		Assert.Equal(MirArrayStateFlow.Availability.Unknown, updated.At(0));
		Assert.Equal(MirArrayStateFlow.Availability.Unknown, updated.Default);
		Assert.Equal(MirArrayStateFlow.Availability.Live, live.At(0));
		Assert.True(live.WeakSet(MirArrayStateFlow.Availability.Live).Equivalent(live));
	}

	/// <summary>
	/// An active payload that is live on one path and absent on another
	/// remains unknown after the join.
	/// </summary>
	[Fact]
	public void ActiveVariantJoinDoesNotInventPayloadPresence()
	{
		var withPayload = MirArrayStateFlow.Mask.Live with { ActivePayload = MirArrayStateFlow.Availability.Live };
		var withoutPayload = MirArrayStateFlow.Mask.Unavailable with { ActivePayload = MirArrayStateFlow.Availability.Unavailable };

		var joined = withPayload.Join(withoutPayload);

		Assert.Equal(MirArrayStateFlow.Availability.Unknown, joined.ActivePayload);
		Assert.NotEqual(MirArrayStateFlow.Availability.Live, joined.ActivePayload);
		var stable = withPayload.Join(withPayload);
		Assert.Equal(MirArrayStateFlow.Availability.Live, stable.ActivePayload);
	}

	/// <summary>
	/// Borrow origins keep both possible roots but lose complete-target and
	/// direct-loan proof when an opaque alternative joins the set.
	/// </summary>
	[Fact]
	public void BorrowJoinKeepsAlternativesWithoutFabricatingDirectLoan()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var hir = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(hir)).Body;
		var first = body.Locals[0].Id;
		var second = body.Locals[^1].Id;
		var loan = new MirValueId(new MirBlockId(body.Revision, 0), 0);
		var otherLoan = new MirValueId(new MirBlockId(body.Revision, 0), 1);
		var left = new MirOriginFact(ImmutableHashSet.Create(first)) { DirectLoan = loan };
		var right = new MirOriginFact(ImmutableHashSet.Create(second)) { DirectLoan = otherLoan };

		var joined = left.Join(right);

		Assert.True(joined.Roots.SetEquals(new[] { first, second }));
		Assert.True(joined.IsComplete);
		Assert.True(joined.RequiredRoots.IsEmpty);
		Assert.Null(joined.DirectLoan);
		Assert.True(joined.AlternativeLoans.SetEquals(new[] { loan, otherLoan }));

		var opaque = joined.Join(MirOriginFact.Unknown);
		Assert.False(opaque.IsComplete);
		Assert.False(opaque.HasCompleteBackingOrigins);
		Assert.Null(opaque.DirectLoan);
		Assert.True(opaque.Roots.SetEquals(new[] { first, second }));
		Assert.True(opaque.Equivalent(MirOriginFact.Unknown.Join(joined)));
	}

	/// <summary>
	/// Reference-origin snapshots only join values present on both paths;
	/// absent values are not restored or fabricated by the join.
	/// </summary>
	[Fact]
	public void SnapshotOriginJoinDoesNotRestoreAbsentValues()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var hir = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var body = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(hir)).Body;
		var value = new MirValueId(new MirBlockId(body.Revision, 0), 0);
		var fact = new MirOriginFact(ImmutableHashSet.Create(body.Locals[0].Id));
		var left = MirArrayStateFlow.Snapshot.Empty with
		{
			Origins = MirReferenceOrigins.Empty with
			{
				Values = MirReferenceOrigins.Empty.Values.Add(value, fact)
			}
		};
		var right = MirArrayStateFlow.Snapshot.Empty;

		var joined = left.Join(right);

		Assert.True(joined.Equivalent(right.Join(left)));
		if (joined.Origins.Values.TryGetValue(value, out var joinedFact))
		{
			Assert.False(joinedFact.IsComplete);
			Assert.Null(joinedFact.DirectLoan);
		}

		Assert.False(joined.Origins.Values.ContainsKey(value) && joined.Origins.Values[value].IsComplete);
	}
}
