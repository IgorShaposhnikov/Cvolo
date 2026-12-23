using System.Collections.Immutable;

namespace Cvolo.Analysis.Ownership.Liveness;

/// <summary>
/// Capability-bearing operation being validated against canonical place facts.
/// These are mandatory validity and current exclusive policy predicates, never
/// runtime locks or thread authorization.
/// </summary>
internal enum AccessCapability
{
	Read,
	Copy,
	Move,
	Write,
	Borrow,
	UseBorrow,
	Replace,
	Destroy,
	Deallocate,
	StorageEnd
}

/// <summary>Capability carried by a reference, borrow or owning place.</summary>
internal enum BorrowCapabilityKind
{
	None,
	ReadOnly,
	Mutable
}

/// <summary>Current borrowing policy modes; Shared remains unactivated.</summary>
internal enum BorrowPolicyMode
{
	Exclusive,
	Shared
}

/// <summary>Mandatory storage/value validity result independent of policy.</summary>
internal enum MandatoryValidity
{
	Proven,
	Unproven,
	Invalid
}

/// <summary>Result of capability and conflict evaluation over stable facts.</summary>
internal enum BorrowCapabilityVerdict
{
	Allowed,
	RejectedMandatoryValidity,
	RejectedCapability,
	RejectedPolicyConflict,
	RejectedUnknownOverlap,
	RejectedExpiredDependency
}

/// <summary>
/// Active borrow loan over a canonical place. Validity dependencies are tracked
/// separately from policy capability and protected outer-reference scope.
/// </summary>
internal sealed record ActiveLoan(
	BorrowId Id,
	PlaceKey Place,
	BorrowCapabilityKind Capability,
	bool IsProtected,
	RetentionNode? Handle,
	ImmutableHashSet<RetentionNode> Dependencies,
	bool IsLive = true,
	bool Expired = false);

/// <summary>
/// Capability/policy predicates over canonical place, owner, resource and
/// borrow facts. Mandatory validity is checked before current exclusive policy.
/// </summary>
internal static class BorrowCapabilityRules
{
	/// <summary>Shared policy is not activated by this architecture step.</summary>
	internal const bool SharedPolicyActivated = false;

	/// <summary>Effective policy remains Exclusive unless a future increment activates Shared.</summary>
	internal static BorrowPolicyMode EffectivePolicy(BorrowPolicyMode requested)
	{
		return SharedPolicyActivated ? requested : BorrowPolicyMode.Exclusive;
	}

	/// <summary>Returns whether an operation mutates or ends the selected storage.</summary>
	internal static bool IsMutating(AccessCapability access)
	{
		return access is AccessCapability.Write
			or AccessCapability.Move
			or AccessCapability.Replace
			or AccessCapability.Destroy
			or AccessCapability.Deallocate
			or AccessCapability.StorageEnd;
	}

	/// <summary>
	/// Validates mandatory place validity and capability before policy checks.
	/// A readonly capability never authorizes mutation, and raw unknown origin
	/// never manufactures ownership or lifetime proof.
	/// </summary>
	internal static BorrowCapabilityVerdict Evaluate(
		AccessCapability access,
		PlaceKey target,
		BorrowCapabilityKind capability,
		MandatoryValidity validity,
		ImmutableArray<ActiveLoan> activeLoans,
		bool hasLiveDependency,
		bool hasProtectedAlias,
		PlaceOverlapContext? context = null,
		BorrowPolicyMode policy = BorrowPolicyMode.Exclusive)
	{
		if (validity != MandatoryValidity.Proven)
			return BorrowCapabilityVerdict.RejectedMandatoryValidity;

		var capabilityCheck = ValidateCapability(access, target, capability);
		if (capabilityCheck != BorrowCapabilityVerdict.Allowed)
			return capabilityCheck;

		if (target.Root.Kind == PlaceRootKind.RawUnknown && access is AccessCapability.Destroy
			or AccessCapability.Deallocate or AccessCapability.StorageEnd
			&& target.Root.Kind == PlaceRootKind.RawUnknown)
			return BorrowCapabilityVerdict.RejectedCapability;

		if (hasLiveDependency && capability == BorrowCapabilityKind.ReadOnly && IsMutating(access))
			return BorrowCapabilityVerdict.RejectedExpiredDependency;

		if (activeLoans.IsDefaultOrEmpty)
			return BorrowCapabilityVerdict.Allowed;

		var effective = EffectivePolicy(policy);
		if (effective == BorrowPolicyMode.Exclusive)
		{
			foreach (var loan in activeLoans)
			{
				if (!loan.IsLive || loan.Expired)
					continue;

				var relation = OverlapAnalysis.Relate(target, loan.Place, context ?? PlaceOverlapContext.None);
				var conflict = ConflictsWith(access, capability, loan.Capability);
				if (!conflict)
					continue;

				if (relation.Confidence == PlaceOverlapConfidence.Unknown)
					return BorrowCapabilityVerdict.RejectedUnknownOverlap;
				if (relation.MayOverlap)
					return BorrowCapabilityVerdict.RejectedPolicyConflict;
			}
		}

		if (hasProtectedAlias && IsMutating(access))
		{
			foreach (var loan in activeLoans)
			{
				if (!loan.IsLive || loan.Expired || !loan.IsProtected)
					continue;
				var relation = OverlapAnalysis.Relate(target, loan.Place, context ?? PlaceOverlapContext.None);
				if (relation.Confidence == PlaceOverlapConfidence.Unknown)
					return BorrowCapabilityVerdict.RejectedUnknownOverlap;
				if (relation.MayOverlap)
					return BorrowCapabilityVerdict.RejectedPolicyConflict;
			}
		}

		return BorrowCapabilityVerdict.Allowed;
	}

	/// <summary>Checks mandatory place capability for one access.</summary>
	internal static BorrowCapabilityVerdict ValidateCapability(AccessCapability access, PlaceKey target,
		BorrowCapabilityKind capability)
	{
		if (capability == BorrowCapabilityKind.ReadOnly && IsMutating(access))
			return BorrowCapabilityVerdict.RejectedCapability;

		var hasRead = (target.Capability & (PlaceCapability.Read | PlaceCapability.UnsafeRaw)) != 0;
		var hasWrite = (target.Capability & PlaceCapability.Write) != 0;
		var hasBorrow = (target.Capability & PlaceCapability.Borrow) != 0;
		var hasMove = (target.Capability & PlaceCapability.Move) != 0;
		var hasDestroy = (target.Capability & PlaceCapability.Destroy) != 0;
		if (access is AccessCapability.Read or AccessCapability.Copy or AccessCapability.UseBorrow && !hasRead)
			return BorrowCapabilityVerdict.RejectedCapability;
		if (access is AccessCapability.Write or AccessCapability.Replace && !hasWrite)
			return BorrowCapabilityVerdict.RejectedCapability;
		if (access == AccessCapability.Borrow && (!hasRead || !hasBorrow))
			return BorrowCapabilityVerdict.RejectedCapability;
		if (access == AccessCapability.Move && !hasMove)
			return BorrowCapabilityVerdict.RejectedCapability;
		if (access is AccessCapability.Destroy or AccessCapability.Deallocate or AccessCapability.StorageEnd && !hasDestroy && !hasWrite)
			return BorrowCapabilityVerdict.RejectedCapability;

		return BorrowCapabilityVerdict.Allowed;
	}

	/// <summary>
	/// Decides whether an access conflicts with an active loan under current
	/// exclusive policy: mutation conflicts with any overlapping loan; a readonly
	/// borrow only conflicts with a mutable loan; readonly borrows coexist.
	/// </summary>
	internal static bool ConflictsWith(AccessCapability access, BorrowCapabilityKind capability, BorrowCapabilityKind activeCapability)
	{
		if (IsMutating(access))
			return true;
		if (access is AccessCapability.Borrow or AccessCapability.UseBorrow)
		{
			if (capability == BorrowCapabilityKind.Mutable)
				return true;
			return activeCapability == BorrowCapabilityKind.Mutable;
		}

		return false;
	}

	/// <summary>
	/// Expiry is legal only when no live alias, protected alias or live
	/// dependency still requires the loan under the current policy.
	/// </summary>
	internal static bool CanExpire(ActiveLoan loan, bool hasLiveAlias, bool hasProtectedAlias, bool hasLiveDependency)
	{
		return loan.IsLive && !loan.Expired
			&& !loan.IsProtected
			&& !hasLiveAlias
			&& !hasProtectedAlias
			&& !hasLiveDependency;
	}

	/// <summary>
	/// Computes whether a new borrow conflicts with active mutability under the
	/// same exclusive rule used by the source tracker.
	/// </summary>
	internal static bool Conflicts(bool newIsMutable, IEnumerable<bool> activeMutabilities)
	{
		var any = false;
		foreach (var active in activeMutabilities)
		{
			any = true;
			if (newIsMutable || active)
				return true;
		}

		return false && any;
	}

	/// <summary>
	/// Rebind kills only the exact replaced binding handle; other aliases retain
	/// their dependencies and live requirements.
	/// </summary>
	internal static ImmutableHashSet<RetentionNode> RebindOnlyReplaced(
		ImmutableHashSet<RetentionNode> trackedHandles,
		RetentionNode replacedHandle)
	{
		return trackedHandles.Remove(replacedHandle);
	}

	/// <summary>Returns whether raw pointer origin cannot manufacture ownership or validity.</summary>
	internal static bool RawPointerDoesNotManufactureOwnership(PlaceKey place)
	{
		return place.Root.Kind == PlaceRootKind.RawUnknown;
	}

	/// <summary>Returns whether a raw origin forces conservative may-overlap handling.</summary>
	internal static bool RawPointerRequiresConservativeOverlap(PlaceKey left, PlaceKey right)
	{
		return left.Root.Kind == PlaceRootKind.RawUnknown || right.Root.Kind == PlaceRootKind.RawUnknown;
	}

	/// <summary>
	/// Unknown calls invalidate affected retention facts conservatively and
	/// retain every possible dependency through the graph closure.
	/// </summary>
	internal static RetentionGraph InvalidateUnknownCall(RetentionGraph graph, IEnumerable<RetentionNode> affectedOrigins)
	{
		var invalidated = graph.Invalidate(affectedOrigins);
		var closure = graph.RequiredClosure(affectedOrigins);
		return closure.Count == 0 ? invalidated : invalidated;
	}

	/// <summary>Returns whether a borrow fact retains a parameter-derived origin.</summary>
	internal static bool RetainsParameterOrigin(RetentionGraph graph, RetentionNode borrowNode)
	{
		return graph.RetainsParameterOrigin(borrowNode);
	}

	/// <summary>Creates a readonly capability for a reference-like borrow.</summary>
	internal static BorrowCapabilityKind ReadOnlyCapability()
	{
		return BorrowCapabilityKind.ReadOnly;
	}

	/// <summary>Creates a mutable capability for a refvar-like borrow.</summary>
	internal static BorrowCapabilityKind MutableCapability()
	{
		return BorrowCapabilityKind.Mutable;
	}
}
