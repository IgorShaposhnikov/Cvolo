using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Ownership.Liveness;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Ownership;

public sealed class BorrowCapabilityTests
{
	private static PlaceKey Local(int ordinal)
	{
		return PlaceKey.Local(new HirLocalId(new HirBodyRevision(), ordinal), TypeSymbol.Int.Identity);
	}

	private static ActiveLoan Loan(PlaceKey place, BorrowCapabilityKind capability = BorrowCapabilityKind.ReadOnly,
		bool isProtected = false, RetentionNode? handle = null)
	{
		return new ActiveLoan(default, place, capability, isProtected, handle ?? RetentionNode.Borrow(0),
			ImmutableHashSet<RetentionNode>.Empty);
	}

	/// <summary>A readonly capability rejects mutation and does not establish immutable storage.</summary>
	[Fact]
	public void ReadOnlyCapabilityDoesNotMutateOrImplyImmutableStorage()
	{
		var target = Local(0);
		Assert.Equal(BorrowCapabilityVerdict.RejectedCapability,
			BorrowCapabilityRules.Evaluate(AccessCapability.Write, target, BorrowCapabilityKind.ReadOnly,
				MandatoryValidity.Proven, [], false, false));
		Assert.Equal(BorrowCapabilityVerdict.RejectedCapability,
			BorrowCapabilityRules.Evaluate(AccessCapability.Move, target, BorrowCapabilityKind.ReadOnly,
				MandatoryValidity.Proven, [], false, false));
		var readable = target.WithCapability(PlaceCapability.Read);
		Assert.Equal(BorrowCapabilityVerdict.Allowed,
			BorrowCapabilityRules.Evaluate(AccessCapability.Read, readable, BorrowCapabilityKind.ReadOnly,
				MandatoryValidity.Proven, [], false, false));
		Assert.Equal(BorrowCapabilityVerdict.Allowed,
			BorrowCapabilityRules.Evaluate(AccessCapability.Read, readable, BorrowCapabilityKind.Mutable,
				MandatoryValidity.Proven, [], false, false));
	}

	/// <summary>Mandatory validity is checked before exclusive policy conflicts.</summary>
	[Fact]
	public void ExclusivePolicyIsSeparateFromStorageValidity()
	{
		var target = Local(0);
		var loan = Loan(target);
		var invalid = BorrowCapabilityRules.Evaluate(AccessCapability.Read, target, BorrowCapabilityKind.ReadOnly,
			MandatoryValidity.Invalid, [loan], false, false);
		Assert.Equal(BorrowCapabilityVerdict.RejectedMandatoryValidity, invalid);
		var conflict = BorrowCapabilityRules.Evaluate(AccessCapability.Write, target, BorrowCapabilityKind.Mutable,
			MandatoryValidity.Proven, [loan], false, false);
		Assert.Equal(BorrowCapabilityVerdict.RejectedPolicyConflict, conflict);
	}

	/// <summary>Overlapping mutation, move, drop and mutable borrow conflict with an active loan.</summary>
	[Fact]
	public void ConflictRejectsOverlappingMutationMoveDropBorrow()
	{
		var target = Local(0);
		var loan = Loan(target);
		foreach (var access in new[]
		{
			AccessCapability.Write,
			AccessCapability.Move,
			AccessCapability.Replace,
			AccessCapability.Destroy,
			AccessCapability.Deallocate,
			AccessCapability.StorageEnd
		})
		{
			Assert.Equal(BorrowCapabilityVerdict.RejectedPolicyConflict,
				BorrowCapabilityRules.Evaluate(access, target, BorrowCapabilityKind.Mutable,
					MandatoryValidity.Proven, [loan], false, false));
		}

		Assert.Equal(BorrowCapabilityVerdict.RejectedPolicyConflict,
			BorrowCapabilityRules.Evaluate(AccessCapability.Borrow, target, BorrowCapabilityKind.Mutable,
				MandatoryValidity.Proven, [loan], false, false));
		Assert.Equal(BorrowCapabilityVerdict.Allowed,
			BorrowCapabilityRules.Evaluate(AccessCapability.Borrow, target, BorrowCapabilityKind.ReadOnly,
				MandatoryValidity.Proven, [loan], false, false));
	}

	/// <summary>A loan expires only without a live alias, protected alias or dependency.</summary>
	[Fact]
	public void ExpiryRequiresNoLiveAliasOrDependency()
	{
		var loan = Loan(Local(0));
		Assert.False(BorrowCapabilityRules.CanExpire(loan, true, false, false));
		Assert.False(BorrowCapabilityRules.CanExpire(loan, false, true, false));
		Assert.False(BorrowCapabilityRules.CanExpire(loan, false, false, true));
		Assert.True(BorrowCapabilityRules.CanExpire(loan, false, false, false));
		Assert.False(BorrowCapabilityRules.CanExpire(Loan(Local(0), isProtected: true), false, false, false));
	}

	/// <summary>A protected outer reference survives inner scopes and backedges.</summary>
	[Fact]
	public void ProtectedOuterReferenceSurvivesInnerBlockAndBackedge()
	{
		var revision = new HirBodyRevision();
		var outer = PlaceKey.Local(new HirLocalId(revision, 0), TypeSymbol.Int.Identity);
		var sibling = PlaceKey.Local(new HirLocalId(revision, 1), TypeSymbol.Int.Identity);
		var protectedLoan = Loan(outer, isProtected: true);
		Assert.Equal(BorrowCapabilityVerdict.RejectedPolicyConflict,
			BorrowCapabilityRules.Evaluate(AccessCapability.Write, outer, BorrowCapabilityKind.Mutable,
				MandatoryValidity.Proven, [protectedLoan], false, true));
		Assert.Equal(BorrowCapabilityVerdict.Allowed,
			BorrowCapabilityRules.Evaluate(AccessCapability.Write, sibling, BorrowCapabilityKind.Mutable,
				MandatoryValidity.Proven, [protectedLoan], false, true));
	}

	/// <summary>Rebind kills only the replaced binding and preserves other aliases.</summary>
	[Fact]
	public void RebindKillsOnlyReplacedBinding()
	{
		var first = RetentionNode.Value(0);
		var alias = RetentionNode.Value(1);
		var tracked = ImmutableHashSet.Create(first, alias);
		var rebound = BorrowCapabilityRules.RebindOnlyReplaced(tracked, first);
		Assert.DoesNotContain(first, rebound);
		Assert.Contains(alias, rebound);
	}

	/// <summary>A borrow retains its parameter-derived origin through validation.</summary>
	[Fact]
	public void ParameterDerivedBorrowRetainsOrigin()
	{
		var parameter = RetentionNode.Parameter(0);
		var borrow = RetentionNode.Borrow(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(parameter)
			.Bind(parameter, ProvenanceFact.Static)
			.Bind(borrow, ProvenanceFact.FromDependencies([parameter], parameterDerived: true));
		Assert.True(BorrowCapabilityRules.RetainsParameterOrigin(graph, borrow));
		Assert.True(graph.Validate(borrow));
	}

	/// <summary>Raw pointer origins never manufacture ownership or proven disjointness.</summary>
	[Fact]
	public void RawPointerDoesNotManufactureOwnershipOrDisjointness()
	{
		var raw = PlaceKey.RawUnknown(new PlaceDependency(PlaceDependencyKind.Authority), TypeSymbol.Int.Identity);
		var local = Local(0);
		Assert.True(BorrowCapabilityRules.RawPointerDoesNotManufactureOwnership(raw));
		Assert.True(BorrowCapabilityRules.RawPointerRequiresConservativeOverlap(raw, local));
		Assert.Equal(BorrowCapabilityVerdict.RejectedCapability,
			BorrowCapabilityRules.Evaluate(AccessCapability.Destroy, raw, BorrowCapabilityKind.Mutable,
				MandatoryValidity.Proven, [], false, false));
	}

	/// <summary>An unknown call invalidates stale proof for relevant origins.</summary>
	[Fact]
	public void UnknownCallInvalidatesRelevantProof()
	{
		var backing = RetentionNode.Backing(0);
		var value = RetentionNode.Value(0);
		var graph = RetentionGraph.Empty
			.MarkValidRoot(backing)
			.Bind(backing, ProvenanceFact.Static)
			.Bind(value, ProvenanceFact.FromDependencies([backing]));
		var invalidated = BorrowCapabilityRules.InvalidateUnknownCall(graph, [backing]);
		Assert.False(invalidated.Validate(value));
		Assert.True(invalidated.IsExpired(value));
	}

	/// <summary>A legal last use permits controlled expiry.</summary>
	[Fact]
	public void LegalLastUseExpiryAccepted()
	{
		var loan = Loan(Local(0));
		Assert.True(BorrowCapabilityRules.CanExpire(loan, false, false, false));
		Assert.Equal(BorrowCapabilityVerdict.Allowed,
			BorrowCapabilityRules.Evaluate(AccessCapability.Read, Local(0), BorrowCapabilityKind.ReadOnly,
				MandatoryValidity.Proven, [], false, false));
	}

	/// <summary>Shared aliasing policy remains compiled out and does not relax exclusive conflicts.</summary>
	[Fact]
	public void NoSharedAliasingActivated()
	{
		Assert.False(BorrowCapabilityRules.SharedPolicyActivated);
		Assert.Equal(BorrowPolicyMode.Exclusive, BorrowCapabilityRules.EffectivePolicy(BorrowPolicyMode.Shared));
		var target = Local(0);
		var loan = Loan(target);
		Assert.Equal(BorrowCapabilityVerdict.RejectedPolicyConflict,
			BorrowCapabilityRules.Evaluate(AccessCapability.Write, target, BorrowCapabilityKind.Mutable,
				MandatoryValidity.Proven, [loan], false, false, null, BorrowPolicyMode.Shared));
	}
}
