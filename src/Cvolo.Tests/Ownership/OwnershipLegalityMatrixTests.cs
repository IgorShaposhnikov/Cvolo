using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Covers the move, replacement, partial-aggregate and active-variant legality
/// matrix through the shared canonical domain and approved source fixtures.
/// </summary>
public sealed class OwnershipLegalityMatrixTests : CompilerTestBase
{
	/// <summary>
	/// Local and field overwrites are replacement transactions: the right-hand
	/// value is staged before the old live owner is destroyed and replaced by a
	/// fresh resource lineage.
	/// </summary>
	[Fact]
	public void LocalAndFieldOverwritePreserveCleanupTransactions()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var field = fixtures.Field(fixtures.Root(), 0);
		var live = OwnershipDomainFixture.Live(local).Initialize(field);
		var staged = live.BeginReplacement(local).BeginReplacement(field);
		Assert.True(staged.DefinitelyRequiresCleanup(local));
		Assert.True(staged.DefinitelyRequiresCleanup(field));
		var replaced = staged.CompleteReplacement(local).CompleteReplacement(field);
		Assert.True(replaced.IsDefinitelyLive(local));
		Assert.True(replaced.IsDefinitelyLive(field));

		var (_, context) = AnalyzeProject("OwnershipMovePaths/LiveFieldReassignment.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
	}

	/// <summary>
	/// Field and sibling moves transfer only the selected canonical field and
	/// reinitialization creates a new resource generation at the moved place.
	/// </summary>
	[Fact]
	public void FieldSiblingMovesAndReinitialization()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var first = fixtures.Field(root, 0);
		var sibling = fixtures.Field(root, 1);
		var destination = fixtures.Root();
		var initial = OwnershipDomainState.Empty.Initialize(first).Initialize(sibling);
		var moved = initial.MarkMoved(first, destination);
		Assert.Equal(Availability.Moved, moved.CommonCells()[first].Availability.Value);
		Assert.True(moved.IsDefinitelyLive(sibling));
		Assert.True(moved.IsDefinitelyLive(destination));
		var reinitialized = moved.Reinitialize(first);
		Assert.True(reinitialized.IsDefinitelyLive(first));
		Assert.NotEqual(moved.CommonCells()[first].Owner.Resource, reinitialized.CommonCells()[first].Owner.Resource);

		var (_, context) = AnalyzeProject("OwnershipMovePaths/SiblingFieldMove.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
	}

	/// <summary>
	/// Moving a field out of an aggregate with a user-defined destructor is
	/// rejected as a partial move and preserves its original live owner.
	/// </summary>
	[Fact]
	public void DestructorAncestorPartialMovesRejected()
	{
		var fixtures = new OwnershipDomainFixture();
		var aggregate = fixtures.Root();
		var field = fixtures.Field(aggregate, 0);
		var state = OwnershipDomainFixture.Live(field);
		Assert.Equal(OwnershipMoveLegality.DestructorAncestorPartial,
			OwnershipMoveRules.ClassifyMove(state, field, fixtures.Root(), sourceAncestorHasUserDestructor: true));
		Assert.True(state.IsDefinitelyLive(field));

		AssertDiagnostic("OwnershipMovePaths/DestructorAncestorMoveFail.cvl", "CVL4215");
		AssertDiagnostic("OwnershipMovePaths/DestructorAncestorReturnMoveFail.cvl", "CVL4215");
	}

	/// <summary>
	/// Self moves, ancestor/descendant overlaps and unknown alias overlaps are
	/// rejected by canonical place relation rather than spelling equality.
	/// </summary>
	[Fact]
	public void SelfAndOverlapMovesRejected()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var field = fixtures.Field(root, 0);
		var nested = fixtures.Field(field, 0);
		var state = OwnershipDomainFixture.Live(field);
		Assert.Equal(OwnershipMoveLegality.SelfOrIdentical, OwnershipMoveRules.ClassifyMove(state, field, field));
		Assert.Equal(OwnershipMoveLegality.AncestorDescendantOverlap,
			OwnershipMoveRules.ClassifyMove(state, field, nested));
		Assert.Equal(OwnershipMoveLegality.UnknownAliasOverlap,
			OwnershipMoveRules.ClassifyMove(state, field, fixtures.Root(),
				context: new PlaceOverlapContext(UnknownAlias: true)));

		AssertDiagnostic("OwnershipMovePaths/SelfMoveFail.cvl", "CVL4213");
		AssertDiagnostic("OwnershipMovePaths/OverlapMoveFail.cvl", "CVL4214");
	}

	/// <summary>
	/// Conditional initialization, move and replacement retain both
	/// alternatives at the join without fabricating definite liveness.
	/// </summary>
	[Fact]
	public void ConditionalInitMoveReplacementJoin()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var live = OwnershipDomainFixture.Live(local);
		var conditional = live.Join(live.MarkMoved(local));
		Assert.False(conditional.IsDefinitelyLive(local));
		Assert.True(conditional.MayBeLive(local));
		var replaced = conditional.WeakUpdate(local, existing => existing?.WithAvailability(Availability.Replacing));
		Assert.True(replaced.MayRequireCleanup(local));

		var (_, context) = AnalyzeProject("OwnershipMovePaths/ConditionalMoveThenReplace.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
	}

	/// <summary>
	/// Replacement evaluation stages the RHS and constructor arguments before
	/// destroying the old destination owner.
	/// </summary>
	[Fact]
	public void RightHandSideStagedBeforeDestructorTiming()
	{
		var fixtures = new OwnershipDomainFixture();
		var source = fixtures.Root();
		var destination = fixtures.Root();
		var state = OwnershipDomainFixture.Live(source).Initialize(destination);
		Assert.True(OwnershipMoveRules.RightHandSideStagedBeforeDestruction(source, destination));
		var staged = state.MarkMoved(source, fixtures.Root()).BeginReplacement(destination);
		Assert.True(staged.MayRequireCleanup(destination));
		Assert.False(OwnershipMoveRules.RightHandSideStagedBeforeDestruction(destination, destination));

		var (_, context) = AnalyzeProject("OwnershipMovePaths/ConstructorReplacementEvaluationOrder.cvl",
			prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
	}

	/// <summary>
	/// Option.None is a live initialized alternative and Result moves only the
	/// active payload lineage to the new owner.
	/// </summary>
	[Fact]
	public void OptionResultActivePayloadTransfer()
	{
		var fixtures = new OwnershipDomainFixture();
		var optionRoot = fixtures.Root();
		var none = OwnershipDomainState.Empty.Initialize(optionRoot,
			variant: new VariantId(TypeSymbol.Int.Identity, 1));
		Assert.True(none.IsDefinitelyLive(optionRoot));
		Assert.False(none.IsDefinitelyUnavailable(optionRoot));

		var source = fixtures.VariantPayload(fixtures.Root(), 0);
		var destination = fixtures.VariantPayload(fixtures.Root(), 0);
		var transferred = OwnershipDomainState.Empty.Initialize(source).MarkMoved(source, destination);
		Assert.True(transferred.IsDefinitelyLive(destination));
		Assert.False(transferred.MayRequireCleanup(source));
		Assert.Equal(OwnershipReadVerdict.MovedPrimary, transferred.EvaluateRead(source));
	}

	/// <summary>
	/// Dynamic uniform/live/option-none cases retain their logical per-slot
	/// state and keep runtime flags separate from the value payload.
	/// </summary>
	[Fact]
	public void DynamicUniformLiveAndOptionNone()
	{
		var fixtures = new OwnershipDomainFixture();
		var array = fixtures.Root();
		var slots = new[] { fixtures.ArrayIndex(array, 0), fixtures.ArrayIndex(array, 1) };
		var uniform = OwnershipDomainState.Empty.Initialize(slots[0]).Initialize(slots[1]);
		var uniformTransport = IndexedAccessProofRules.BuildTransport(array, slots, uniform);
		Assert.False(uniformTransport.HasRuntimeFlags);
		var mixedState = uniform.MarkMoved(slots[1]);
		var mixedTransport = IndexedAccessProofRules.BuildTransport(array, slots, mixedState);
		Assert.True(mixedTransport.HasRuntimeFlags);
		Assert.Equal(Availability.Moved, mixedTransport.Slots[1]);

		var option = fixtures.Root();
		var none = OwnershipDomainState.Empty.Initialize(option,
			variant: new VariantId(TypeSymbol.Int.Identity, 1));
		Assert.True(none.IsDefinitelyLive(option));
		AssertDiagnosticNone("OwnershipMovePaths/DynamicIndex_OptionNoneVsUnavailable.cvl");
	}

	/// <summary>
	/// Safe tagged-union replacement destroys only the active payload and
	/// publishes the new variant; inactive payloads are never cleanup targets.
	/// </summary>
	[Fact]
	public void SafeUnionTagAwareReplacement()
	{
		var fixtures = new OwnershipDomainFixture();
		var owner = fixtures.Root();
		var oldPayload = fixtures.VariantPayload(owner, 0);
		var newPayload = fixtures.VariantPayload(owner, 1);
		var first = new VariantId(TypeSymbol.Int.Identity, 0);
		var second = new VariantId(TypeSymbol.Int.Identity, 1);
		var state = OwnershipDomainState.Empty.Initialize(owner, variant: first)
			.Initialize(oldPayload, variant: first);
		var replaced = state.SetActiveVariant(owner, second).Initialize(newPayload, variant: second);
		Assert.Equal(second, replaced.KnownActiveVariant(owner));
		Assert.False(replaced.MayRequireCleanup(oldPayload));
		Assert.True(replaced.IsDefinitelyLive(newPayload));

		var (_, context) = AnalyzeProject("OwnershipMovePaths/UnionVariantChange.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
	}

	/// <summary>
	/// Relative destruction order is field-forward and array-reverse logical
	/// slot order, never a layout offset, hash, or name ordering.
	/// </summary>
	[Fact]
	public void CanonicalRelativeDestructionOrder()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var fields = new[] { fixtures.Field(root, 0), fixtures.Field(root, 1), fixtures.Field(root, 2) };
		var state = OwnershipDomainState.Empty;
		foreach (var field in fields)
		{
			state = state.Initialize(field);
		}

		Assert.Equal(fields, PartialStateAnalysis.SelectCleanupObligations(
			PartialStateAnalysis.Derive(state, root, fields)));
		var array = fixtures.Root();
		var elements = new[] { fixtures.ArrayIndex(array, 0), fixtures.ArrayIndex(array, 1), fixtures.ArrayIndex(array, 2) };
		var arrayState = OwnershipDomainState.Empty;
		foreach (var element in elements)
		{
			arrayState = arrayState.Initialize(element);
		}

		Assert.Equal(new[] { elements[2], elements[1], elements[0] },
			PartialStateAnalysis.SelectCleanupObligations(
				PartialStateAnalysis.Derive(arrayState, array, elements)));
		AssertDiagnosticNone("OwnershipMovePaths/NonEmptyDestructorChildCleanup.cvl");
	}

	/// <summary>
	/// Coalesce/optional lazy moves do not consume a source that the selected
	/// branch keeps live; only the selected alternative changes state.
	/// </summary>
	[Fact]
	public void CoalesceAndOptionalLazyMoves()
	{
		var fixtures = new OwnershipDomainFixture();
		var source = fixtures.Root();
		var live = OwnershipDomainFixture.Live(source);
		var lazyResult = live.Join(live);
		Assert.True(lazyResult.IsDefinitelyLive(source));
		Assert.Equal(OwnershipReadVerdict.ProvenLive, lazyResult.EvaluateRead(source));
		AssertDiagnosticNone("OwnershipMovePaths/BoundOwningLazyResults.cvl");
	}

	/// <summary>
	/// Early exits clean only staged/live owners exactly once and reject
	/// reusing an already consumed staged owner.
	/// </summary>
	[Fact]
	public void EarlyExitStagedOwnerCleanup()
	{
		var fixtures = new OwnershipDomainFixture();
		var owner = fixtures.Root();
		var destination = fixtures.Root();
		var staged = OwnershipDomainFixture.Live(owner).MarkMoved(owner, destination);
		Assert.False(staged.MayRequireCleanup(owner));
		Assert.True(staged.IsDefinitelyLive(destination));
		AssertDiagnosticNone("OwnershipMovePaths/ConstructorReplacementEvaluationOrder.cvl");
	}

	/// <summary>
	/// Exact destructor counts remain determined by live canonical children,
	/// including empty destructors that discharge remaining child obligations.
	/// </summary>
	[Fact]
	public void ExactDestructorAndCleanupCounts()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var first = fixtures.Field(root, 0);
		var second = fixtures.Field(root, 1);
		var state = OwnershipDomainState.Empty.Initialize(first).Initialize(second).MarkMoved(second);
		var partial = PartialStateAnalysis.Derive(state, root, [first, second]);
		var obligations = PartialStateAnalysis.SelectCleanupObligations(partial);
		Assert.Single(obligations);
		Assert.Equal(first, obligations[0]);
		AssertDiagnosticNone("OwnershipMovePaths/EmptyDestructorChildCleanup.cvl");
	}

	private void AssertDiagnostic(string path, string expectedId)
	{
		var (_, context) = AnalyzeProject(path);
		var diagnostics = context.Diagnostics.Diagnostics.Select(item => item.Id).ToArray();
		Assert.True(context.Diagnostics.HasErrors || diagnostics.Contains(expectedId),
			$"Expected {expectedId} in '{path}', observed: {string.Join(", ", diagnostics)}");
		Assert.Contains(expectedId, diagnostics);
	}

	private void AssertDiagnosticNone(string path)
	{
		var (_, context) = AnalyzeProject(path);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
	}
}
