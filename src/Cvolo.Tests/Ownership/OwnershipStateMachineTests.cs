using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

public sealed class OwnershipStateMachineTests
{
	/// <summary>
	/// A local overwrite is a replacement transaction: the old owner remains
	/// pending cleanup until the new generation is installed.
	/// </summary>
	[Fact]
	public void LocalResourceOverwrite()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var live = OwnershipDomainFixture.Live(local);
		var oldResource = Assert.Single(live.CommonCells()).Value.Owner.Resource;

		var replacing = live.BeginReplacement(local);
		var pending = Assert.Single(replacing.CommonCells()).Value;
		Assert.Equal(Availability.Replacing, pending.Availability.Value);
		Assert.Equal(OwnerDisposition.PendingCleanup, pending.Owner.Disposition);
		Assert.True(replacing.DefinitelyRequiresCleanup(local));

		var replaced = replacing.CompleteReplacement(local);
		var newCell = Assert.Single(replaced.CommonCells()).Value;
		Assert.True(newCell.IsLive);
		Assert.NotEqual(oldResource, newCell.Owner.Resource);
	}

	/// <summary>
	/// Overwriting one field cannot disturb an unrelated sibling owner.
	/// </summary>
	[Fact]
	public void FieldOverwrite()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var first = fixtures.Field(root, 0);
		var second = fixtures.Field(root, 1);
		var state = OwnershipDomainState.Empty.Initialize(first).Initialize(second);

		var replaced = state.BeginReplacement(first).CompleteReplacement(first);

		Assert.True(replaced.IsDefinitelyLive(first));
		Assert.True(replaced.IsDefinitelyLive(second));
		Assert.NotEqual(state.CommonCells()[first].Owner.Resource, replaced.CommonCells()[first].Owner.Resource);
	}

	/// <summary>
	/// Moving one field records transferred ownership only at that canonical place.
	/// </summary>
	[Fact]
	public void FieldMove()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var first = fixtures.Field(root, 0);
		var sibling = fixtures.Field(root, 1);
		var destination = fixtures.Root();
		var state = OwnershipDomainState.Empty.Initialize(first).Initialize(sibling);

		var moved = state.MarkMoved(first, destination);
		var source = moved.CommonCells()[first];

		Assert.Equal(Availability.Moved, source.Availability.Value);
		Assert.Equal(OwnerDisposition.Transferred, source.Owner.Disposition);
		Assert.True(moved.IsDefinitelyLive(sibling));
		Assert.True(moved.IsDefinitelyLive(destination));
		Assert.True(moved.MayRequireCleanup(destination));
	}

	/// <summary>
	/// A moved field can be initialized again with a fresh resource lineage.
	/// </summary>
	[Fact]
	public void ReinitializeMovedField()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var field = fixtures.Field(root, 0);
		var moved = OwnershipDomainFixture.Live(field).MarkMoved(field);
		var oldResource = moved.CommonCells()[field].Owner.Resource;

		var reinitialized = moved.Reinitialize(field);

		var cell = moved.Worlds.Length == 1 ? reinitialized.CommonCells()[field] : throw new InvalidOperationException();
		Assert.True(cell.IsLive);
		Assert.NotEqual(oldResource, cell.Owner.Resource);
		Assert.Equal(oldResource!.Value.NextLineage(), cell.Owner.Resource);
	}

	/// <summary>
	/// A partial move out of an aggregate with a user destructor is rejected
	/// before any ownership state can be consumed.
	/// </summary>
	[Fact]
	public void CustomDestructorPartialMoveRejected()
	{
		var fixtures = new OwnershipDomainFixture();
		var aggregate = fixtures.Root();
		var field = fixtures.Field(aggregate, 0);
		var state = OwnershipDomainFixture.Live(field);

		var legality = OwnershipMoveRules.ClassifyMove(state, field, fixtures.Root(),
			sourceAncestorHasUserDestructor: true);

		Assert.Equal(OwnershipMoveLegality.DestructorAncestorPartial, legality);
		Assert.True(state.IsDefinitelyLive(field));
	}

	/// <summary>
	/// Moving a place into itself is always illegal and preserves the source.
	/// </summary>
	[Fact]
	public void SelfMoveRejected()
	{
		var fixtures = new OwnershipDomainFixture();
		var local = fixtures.Root();
		var state = OwnershipDomainFixture.Live(local);

		var legality = OwnershipMoveRules.ClassifyMove(state, local, local);

		Assert.Equal(OwnershipMoveLegality.SelfOrIdentical, legality);
		Assert.True(state.IsDefinitelyLive(local));
	}

	/// <summary>
	/// A field self-move resolves to the same canonical field identity.
	/// </summary>
	[Fact]
	public void FieldSelfMoveRejected()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var field = fixtures.Field(root, 1);
		var state = OwnershipDomainFixture.Live(field);

		Assert.Equal(OwnershipMoveLegality.SelfOrIdentical,
			OwnershipMoveRules.ClassifyMove(state, field, field));
	}

	/// <summary>
	/// Replacing a sibling from another field preserves both distinct owner
	/// alternatives and installs the moved resource at the destination.
	/// </summary>
	[Fact]
	public void SiblingMoveReplacement()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var source = fixtures.Field(root, 0);
		var destination = fixtures.Field(root, 1);
		var state = OwnershipDomainState.Empty.Initialize(source).Initialize(destination);

		var moved = state.MarkMoved(source, destination);

		Assert.Equal(Availability.Moved, moved.CommonCells()[source].Availability.Value);
		Assert.True(moved.IsDefinitelyLive(destination));
		Assert.True(OwnershipMoveRules.RightHandSideStagedBeforeDestruction(source, destination));
	}

	/// <summary>
	/// Replacing a live sibling destroys only that slot while moving the other.
	/// </summary>
	[Fact]
	public void LiveSiblingOverwrite()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var source = fixtures.Field(root, 0);
		var destination = fixtures.Field(root, 1);
		var state = OwnershipDomainState.Empty.Initialize(source).Initialize(destination).MarkMoved(source, destination);

		Assert.True(state.IsDefinitelyLive(destination));
		Assert.False(state.MayRequireCleanup(source));
		Assert.False(state.IsDefinitelyUnavailable(destination));
	}

	/// <summary>
	/// An ancestor/descendant projection cannot be a disjoint move destination.
	/// </summary>
	[Fact]
	public void AncestorDescendantOverlapRejected()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var field = fixtures.Field(root, 0);
		var nested = fixtures.Field(field, 0);
		var state = OwnershipDomainFixture.Live(field);

		Assert.Equal(OwnershipMoveLegality.AncestorDescendantOverlap,
			OwnershipMoveRules.ClassifyMove(state, field, nested));
	}

	/// <summary>
	/// Unknown aliases may overlap and therefore remain rejected.
	/// </summary>
	[Fact]
	public void UnknownAliasOverlapRejected()
	{
		var fixtures = new OwnershipDomainFixture();
		var source = fixtures.Root();
		var destination = fixtures.Root();
		var state = OwnershipDomainFixture.Live(source);
		var context = new PlaceOverlapContext(UnknownAlias: true);

		Assert.Equal(OwnershipMoveLegality.UnknownAliasOverlap,
			OwnershipMoveRules.ClassifyMove(state, source, destination, context: context));
	}

	/// <summary>
	/// Moving one field leaves the aggregate partial rather than fabricating
	/// completeness for the whole owner.
	/// </summary>
	[Fact]
	public void PartialFieldMove()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var first = fixtures.Field(root, 0);
		var second = fixtures.Field(root, 1);
		var state = OwnershipDomainState.Empty.Initialize(first).Initialize(second).MarkMoved(first, fixtures.Root());
		var partial = PartialStateAnalysis.Derive(state, root, [first, second]);

		Assert.False(partial.IsComplete);
		Assert.Equal(new[] { second }, PartialStateAnalysis.SelectCleanupObligations(partial));
		Assert.True(PartialStateAnalysis.RequiresWholeValueCompleteness(partial));
	}

	/// <summary>
	/// Ownership failure outranks the duplicate moved-use warning while
	/// retaining independent initialization and active-variant diagnostics.
	/// </summary>
	[Fact]
	public void MovePrimaryDiagnosticPrecedence()
	{
		var fixtures = new OwnershipDomainFixture();
		var root = fixtures.Root();
		var payload = fixtures.VariantPayload(root, 0);
		var firstVariant = new VariantId(TypeSymbol.Int.Identity, 0);
		var secondVariant = new VariantId(TypeSymbol.Int.Identity, 1);
		var movedWorld = OwnershipDomainState.Empty.Initialize(payload, variant: firstVariant).MarkMoved(payload);
		var uninitializedWorld = OwnershipDomainState.Of(OwnershipWorld.Empty.Set(payload, OwnershipCell.Initial(payload)));
		var state = movedWorld.Join(uninitializedWorld);
		var selection = state.SelectDiagnostic(payload, secondVariant, moveOriginated: true);

		Assert.Equal(OwnershipDiagnosticPriority.OwnershipMove, selection.Primary);
		Assert.True(selection.SuppressDuplicateUseOfMoved);
		Assert.True(selection.PreserveUninitialized);
		Assert.True(selection.PreserveInactiveVariant);
	}
}
