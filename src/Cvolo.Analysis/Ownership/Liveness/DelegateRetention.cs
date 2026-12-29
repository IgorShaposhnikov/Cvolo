using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Ownership.Liveness;

/// <summary>
/// Semantic context carried by a safe delegate value. Static means a free
/// function or non-capturing lambda with no environment.
/// </summary>
internal enum DelegateContextKind
{
	/// <summary>
	/// The delegate is static and carries no environment or receiver.
	/// </summary>
	NullStatic,

	/// <summary>
	/// The delegate is bound to a receiver borrow.
	/// </summary>
	ReceiverBorrow,

	/// <summary>
	/// The delegate is closed over a lexical owner-scope environment.
	/// </summary>
	ScopedEnvironment,

	/// <summary>
	/// The delegate context is unknown or mixed.
	/// </summary>
	Unknown
}

/// <summary>
/// Capture mode of a lambda or delegate closure.
/// </summary>
internal enum DelegateCaptureMode
{
	/// <summary>
	/// The capture uses the language default mode.
	/// </summary>
	Default,

	/// <summary>
	/// The capture moves ownership of the value.
	/// </summary>
	Move,

	/// <summary>
	/// The capture borrows the value by reference.
	/// </summary>
	Ref
}

/// <summary>
/// Verdict for capture-source eligibility checked against resolved binding and
/// capability facts, not only the declared type.
/// </summary>
internal enum DelegateCaptureVerdict
{
	/// <summary>
	/// The capture is allowed by binding and capability facts.
	/// </summary>
	Allowed,

	/// <summary>
	/// The capture targets a direct reference binding.
	/// </summary>
	RejectedDirectReferenceBinding,

	/// <summary>
	/// The capture source carries mutable borrow capability.
	/// </summary>
	RejectedMutableCapability,

	/// <summary>
	/// A move-only source was captured in the default mode.
	/// </summary>
	RejectedDefaultModeMoveOnly,

	/// <summary>
	/// The receiver is a mutable refvar this source.
	/// </summary>
	RejectedRefvarReceiver,

	/// <summary>
	/// The receiver is mutable and cannot be captured safely.
	/// </summary>
	RejectedMutableReceiver
}

/// <summary>
/// Effect of one capture formation. The handle itself owns no environment;
/// only the environment owns moved captures, and readonly captures never destroy
/// their referent.
/// </summary>
internal sealed record DelegateCaptureEffect(
	DelegateCaptureMode Mode,
	bool CopiesSnapshot,
	bool MovesOwner,
	bool BorrowsReadonly,
	bool OwnsCapture,
	bool TransfersResource,
	bool CopiesSource,
	bool DestroysReferent);

/// <summary>
/// Canonical delegate value fact: nominal type, concrete context kind, context
/// provenance, parameter-derived origins and possible invoke targets.
/// </summary>
internal sealed record DelegateValueFact(
	TypeIdentity NominalType,
	DelegateContextKind Context,
	RetentionNode? Environment,
	RetentionNode? Receiver,
	ImmutableHashSet<RetentionNode> ParameterOrigins,
	ImmutableHashSet<RetentionNode> MayInvokeTargets,
	bool ParameterDerived = false,
	bool Unknown = false)
{
	/// <summary>
	/// Creates a static, context-free delegate value with an optional invoke target.
	/// </summary>
	internal static DelegateValueFact Static(TypeIdentity nominalType, RetentionNode? target = null)
	{
		var targets = target is { } site
			? ImmutableHashSet.Create(site)
			: ImmutableHashSet<RetentionNode>.Empty;

		return new DelegateValueFact(
			nominalType,
			DelegateContextKind.NullStatic,
			null,
			null,
			ImmutableHashSet<RetentionNode>.Empty,
			targets);
	}

	/// <summary>
	/// Creates a delegate closed over a lexical owner-scope environment.
	/// </summary>
	internal static DelegateValueFact ScopedEnvironment(
		TypeIdentity nominalType,
		RetentionNode environment,
		IEnumerable<RetentionNode>? dependencies = null,
		IEnumerable<RetentionNode>? parameterOrigins = null,
		bool parameterDerived = false)
	{
		return new DelegateValueFact(
			nominalType,
			DelegateContextKind.ScopedEnvironment,
			environment,
			null,
			(parameterOrigins ?? []).ToImmutableHashSet(),
			ImmutableHashSet<RetentionNode>.Empty,
			parameterDerived || parameterOrigins is not null);
	}

	/// <summary>
	/// Creates a delegate bound to a receiver borrow.
	/// </summary>
	internal static DelegateValueFact ReceiverBorrow(TypeIdentity nominalType, RetentionNode receiver)
	{
		return new DelegateValueFact(
			nominalType,
			DelegateContextKind.ReceiverBorrow,
			null,
			receiver,
			ImmutableHashSet<RetentionNode>.Empty,
			ImmutableHashSet<RetentionNode>.Empty);
	}

	/// <summary>
	/// Creates a delegate carrying a parameter-derived marker.
	/// </summary>
	internal static DelegateValueFact FromParameter(TypeIdentity nominalType, IEnumerable<RetentionNode> origins)
	{
		var selected = origins.ToImmutableHashSet();

		return new DelegateValueFact(
			nominalType,
			DelegateContextKind.Unknown,
			null,
			null,
			selected,
			ImmutableHashSet<RetentionNode>.Empty,
			true);
	}

	/// <summary>
	/// Creates an explicitly unknown delegate value.
	/// </summary>
	internal static DelegateValueFact UnknownValue(TypeIdentity nominalType)
	{
		return new DelegateValueFact(
			nominalType,
			DelegateContextKind.Unknown,
			null,
			null,
			ImmutableHashSet<RetentionNode>.Empty,
			ImmutableHashSet<RetentionNode>.Empty,
			false,
			true);
	}

	/// <summary>
	/// Conservatively joins two delegate facts at control-flow merges.
	/// </summary>
	internal DelegateValueFact Join(DelegateValueFact other)
	{
		var context = Context == other.Context ? Context : DelegateContextKind.Unknown;

		return new DelegateValueFact(
			NominalType,
			context,
			Environment == other.Environment ? Environment : null,
			Receiver == other.Receiver ? Receiver : null,
			ParameterOrigins.Union(other.ParameterOrigins),
			MayInvokeTargets.Union(other.MayInvokeTargets),
			ParameterDerived || other.ParameterDerived,
			Unknown || other.Unknown);
	}

	/// <summary>
	/// Preserves context, marker and dependencies through safe projection,
	/// dereference, index, slice, optional, generic substitution or aggregate
	/// copying. Projection never erases parameter-derived provenance.
	/// </summary>
	internal DelegateValueFact Project(TypeIdentity projectedNominalType, int? componentOrdinal = null)
	{
		return this with { NominalType = projectedNominalType };
	}

	/// <summary>
	/// Indicates whether this value proves a static null-context origin.
	/// </summary>
	internal bool IsStatic
	{
		get
		{
			if (Unknown)
				return false;

			if (Context != DelegateContextKind.NullStatic)
				return false;

			if (ParameterDerived)
				return false;

			return ParameterOrigins.IsEmpty;
		}
	}
}

/// <summary>
/// Environment ownership and lifetime fact. Environment storage is owned by
/// the lexical owner scope and owns moved captures exactly once.
/// </summary>
internal sealed record DelegateEnvironmentFact(
	RetentionNode Environment,
	RetentionNode OwnerScope,
	ImmutableHashSet<RetentionNode> OwnedCaptureOwners,
	ImmutableHashSet<RetentionNode> BorrowedCaptureDependencies,
	bool OwnedByFormation,
	bool CleanupAtOwnerScope,
	bool Active,
	bool MaybeActive,
	bool Expired = false)
{
	/// <summary>
	/// Creates an active environment at a lexical owner scope with optional owned and borrowed captures.
	/// </summary>
	internal static DelegateEnvironmentFact Create(
		RetentionNode environment,
		RetentionNode ownerScope,
		IEnumerable<RetentionNode>? ownedCaptureOwners = null,
		IEnumerable<RetentionNode>? borrowedCaptureDependencies = null)
	{
		return new DelegateEnvironmentFact(
			environment,
			ownerScope,
			(ownedCaptureOwners ?? []).ToImmutableHashSet(),
			(borrowedCaptureDependencies ?? []).ToImmutableHashSet(),
			true,
			true,
			true,
			false);
	}

	/// <summary>
	/// Joins conditional or loop formations. The environment may be active on
	/// only one alternative, so cleanup remains conditional.
	/// </summary>
	internal DelegateEnvironmentFact Join(DelegateEnvironmentFact other)
	{
		var sameEnvironment = Environment == other.Environment && OwnerScope == other.OwnerScope;

		return new DelegateEnvironmentFact(
			Environment,
			OwnerScope,
			OwnedCaptureOwners.Union(other.OwnedCaptureOwners),
			BorrowedCaptureDependencies.Union(other.BorrowedCaptureDependencies),
			OwnedByFormation && other.OwnedByFormation,
			CleanupAtOwnerScope && other.CleanupAtOwnerScope,
			Active && other.Active && sameEnvironment,
			MaybeActive || other.MaybeActive || Active || other.Active,
			Expired || other.Expired);
	}

	/// <summary>
	/// Computes owner-scope cleanup. Only active environments clean up, and
	/// borrowed capture dependencies are released without destroying referents.
	/// </summary>
	internal DelegateEnvironmentCleanup CleanupAtScope(RetentionNode scope, bool activeOnPath)
	{
		if (Expired)
			return new DelegateEnvironmentCleanup(false, [], []);

		if (scope != OwnerScope || !CleanupAtOwnerScope)
			return new DelegateEnvironmentCleanup(false, [], []);

		if (!activeOnPath || !Active)
		{
			return new DelegateEnvironmentCleanup(false, [], BorrowedCaptureDependencies);
		}

		var ownedCaptureOwners = OwnedCaptureOwners
			.Where(capture => OwnedByFormation)
			.ToImmutableArray();

		return new DelegateEnvironmentCleanup(
			true,
			ownedCaptureOwners,
			BorrowedCaptureDependencies);
	}
}

/// <summary>
/// Cleanup actions at the lexical environment owner scope.
/// </summary>
internal sealed record DelegateEnvironmentCleanup(
	bool DestroysEnvironment,
	ImmutableArray<RetentionNode> DestroyedOwnedCaptures,
	ImmutableHashSet<RetentionNode> ReleasedBorrowDependencies);

/// <summary>
/// Boundary use of a parameter-derived safe delegate.
/// </summary>
internal enum DelegateBoundaryUse
{
	/// <summary>
	/// The delegate is invoked directly.
	/// </summary>
	Invoke,

	/// <summary>
	/// The delegate is copied into a local variable.
	/// </summary>
	CopyLocal,

	/// <summary>
	/// The delegate is forwarded to a non-escaping parameter.
	/// </summary>
	ForwardNonEscaping,

	/// <summary>
	/// The delegate is returned directly to the caller.
	/// </summary>
	ReturnDirect,

	/// <summary>
	/// The delegate is returned inside an aggregate value.
	/// </summary>
	ReturnAggregate,

	/// <summary>
	/// The delegate is stored in a long-lived destination.
	/// </summary>
	StoreLongLived
}

/// <summary>
/// Store validation result for escaping destination writes.
/// </summary>
internal enum DelegateStoreVerdict
{
	/// <summary>
	/// The store is allowed by delegate retention policy.
	/// </summary>
	Allowed,

	/// <summary>
	/// The stored delegate carries a parameter-derived origin.
	/// </summary>
	RejectedParameterDerived,

	/// <summary>
	/// The stored delegate closes over a scoped environment.
	/// </summary>
	RejectedEnvironmentContext,

	/// <summary>
	/// The stored delegate borrows its receiver.
	/// </summary>
	RejectedReceiverBorrow,

	/// <summary>
	/// The stored delegate context is unknown.
	/// </summary>
	RejectedUnknown,

	/// <summary>
	/// The stored aggregate mixes escaping and non-escaping delegate states.
	/// </summary>
	RejectedMixedAggregate,

	/// <summary>
	/// The stored optional state is unavailable or invalid.
	/// </summary>
	RejectedInvalidOptional
}

/// <summary>
/// Escape verdict for a delegate leaving a boundary.
/// </summary>
internal enum DelegateEscapeVerdict
{
	/// <summary>
	/// The escape is allowed by delegate retention policy.
	/// </summary>
	Allowed,

	/// <summary>
	/// The escaping delegate carries a parameter-derived origin.
	/// </summary>
	RejectedParameterDerived,

	/// <summary>
	/// The escaping delegate closes over a scoped environment.
	/// </summary>
	RejectedEnvironment,

	/// <summary>
	/// The escaping delegate borrows its receiver.
	/// </summary>
	RejectedReceiver,

	/// <summary>
	/// The escaping delegate context is unknown.
	/// </summary>
	RejectedUnknown
}

/// <summary>
/// Canonical capture, environment, parameter-exposure and escape policy rules
/// over retention facts and current capability checks. No Shared or new
/// source authorization is introduced.
/// </summary>
internal static class DelegateRetentionRules
{
	/// <summary>
	/// Indicates that current policy permits safe delegates only under exclusive and readonly rules.
	/// </summary>
	internal const bool SharedPolicyActivated = false;

	/// <summary>
	/// Checks capture eligibility on the resolved binding facts.
	/// </summary>
	internal static DelegateCaptureVerdict InspectCapture(
		DelegateCaptureMode mode,
		bool isReferenceBinding,
		bool hasMutableBorrowCapability,
		bool isMoveOnly)
	{
		if (isReferenceBinding)
			return DelegateCaptureVerdict.RejectedDirectReferenceBinding;

		if (hasMutableBorrowCapability)
			return DelegateCaptureVerdict.RejectedMutableCapability;

		if (mode == DelegateCaptureMode.Default && isMoveOnly)
			return DelegateCaptureVerdict.RejectedDefaultModeMoveOnly;

		return DelegateCaptureVerdict.Allowed;
	}

	/// <summary>
	/// Checks capture for a receiver or refvar this source.
	/// </summary>
	internal static DelegateCaptureVerdict InspectReceiver(bool receiverIsRefvarThis, bool receiverMutable)
	{
		if (receiverIsRefvarThis && receiverMutable)
			return DelegateCaptureVerdict.RejectedRefvarReceiver;

		if (receiverMutable)
			return DelegateCaptureVerdict.RejectedMutableReceiver;

		return DelegateCaptureVerdict.Allowed;
	}

	/// <summary>
	/// Computes the exact capture formation effect for a legal source.
	/// </summary>
	internal static DelegateCaptureEffect CaptureEffect(
		DelegateCaptureMode mode,
		bool sourceIsOwningResource,
		bool sourceIsCopyable)
	{
		return mode switch
		{
			DelegateCaptureMode.Default => new DelegateCaptureEffect(
				mode,
				true,
				false,
				false,
				false,
				false,
				sourceIsCopyable,
				false),
			DelegateCaptureMode.Move => sourceIsOwningResource
				? new DelegateCaptureEffect(
					mode,
					false,
					true,
					false,
					true,
					true,
					false,
					false)
				: new DelegateCaptureEffect(
					mode,
					false,
					false,
					false,
					false,
					false,
					sourceIsCopyable,
					false),
			DelegateCaptureMode.Ref => new DelegateCaptureEffect(
				mode,
				false,
				false,
				true,
				false,
				false,
				false,
				false),
			_ => new DelegateCaptureEffect(
				mode,
				false,
				false,
				false,
				false,
				false,
				false,
				false)
		};
	}

	/// <summary>
	/// Returns whether a readonly capture must never destroy its referent.
	/// </summary>
	internal static bool ReadonlyCaptureDestroysReferent(DelegateCaptureEffect effect)
	{
		return effect.BorrowsReadonly && effect.DestroysReferent;
	}

	/// <summary>
	/// Returns whether an owned moved capture is destroyed exactly once at owner scope.
	/// </summary>
	internal static bool OwnsMovedCaptureExactlyOnce(
		DelegateEnvironmentFact environment,
		DelegateEnvironmentCleanup cleanup)
	{
		if (!cleanup.DestroysEnvironment)
			return false;

		var ownedCaptures = environment.OwnedCaptureOwners
			.Where(capture => environment.OwnedByFormation);
		if (!cleanup.DestroyedOwnedCaptures.SequenceEqual(ownedCaptures))
			return false;

		return cleanup.DestroyedOwnedCaptures.Length <= environment.OwnedCaptureOwners.Count;
	}

	/// <summary>
	/// Applies the write-side escaping-store algorithm. Non-escaping writes are
	/// governed by ordinary checks; escaping writes validate every possible
	/// active contained delegate subvalue.
	/// </summary>
	internal static DelegateStoreVerdict ValidateStore(
		bool escapingDestination,
		DelegateValueFact? source,
		bool allStaticAggregate = false,
		bool mixedAggregate = false,
		bool optionalNone = false,
		bool optionalUnavailable = false,
		bool unknownActive = false)
	{
		if (!escapingDestination)
			return DelegateStoreVerdict.Allowed;

		if (optionalUnavailable)
			return DelegateStoreVerdict.RejectedInvalidOptional;

		if (optionalNone)
			return DelegateStoreVerdict.Allowed;

		if (unknownActive)
			return DelegateStoreVerdict.RejectedUnknown;

		if (mixedAggregate)
			return DelegateStoreVerdict.RejectedMixedAggregate;

		if (allStaticAggregate)
			return DelegateStoreVerdict.Allowed;

		if (source is null)
			return DelegateStoreVerdict.Allowed;

		if (source.ParameterDerived || !source.ParameterOrigins.IsEmpty)
			return DelegateStoreVerdict.RejectedParameterDerived;

		return source.Context switch
		{
			DelegateContextKind.NullStatic when !source.Unknown => DelegateStoreVerdict.Allowed,
			DelegateContextKind.ScopedEnvironment => DelegateStoreVerdict.RejectedEnvironmentContext,
			DelegateContextKind.ReceiverBorrow => DelegateStoreVerdict.RejectedReceiverBorrow,
			_ => DelegateStoreVerdict.RejectedUnknown
		};
	}

	/// <summary>
	/// Validates parameter-derived marker uses. Invoke, local copy and forwarding
	/// to a compatible non-escaping parameter are allowed; returns and long-lived
	/// stores are rejected with the marker intact.
	/// </summary>
	internal static bool ValidateBoundaryUse(DelegateValueFact fact, DelegateBoundaryUse use)
	{
		if (!fact.ParameterDerived && fact.ParameterOrigins.IsEmpty)
			return true;

		return use is DelegateBoundaryUse.Invoke
			or DelegateBoundaryUse.CopyLocal
			or DelegateBoundaryUse.ForwardNonEscaping;
	}

	/// <summary>
	/// Classifies a delegate value leaving a return or long-lived boundary.
	/// </summary>
	internal static DelegateEscapeVerdict ValidateEscape(DelegateValueFact fact)
	{
		if (fact.ParameterDerived || !fact.ParameterOrigins.IsEmpty)
			return DelegateEscapeVerdict.RejectedParameterDerived;

		if (fact.Unknown)
			return DelegateEscapeVerdict.RejectedUnknown;

		return fact.Context switch
		{
			DelegateContextKind.NullStatic => DelegateEscapeVerdict.Allowed,
			DelegateContextKind.ScopedEnvironment => DelegateEscapeVerdict.RejectedEnvironment,
			DelegateContextKind.ReceiverBorrow => DelegateEscapeVerdict.RejectedReceiver,
			_ => DelegateEscapeVerdict.RejectedUnknown
		};
	}

	/// <summary>
	/// Returns whether a type may expose a safe delegate through safe projections.
	/// </summary>
	internal static bool MayExposeSafeDelegate(TypeSymbol type)
	{
		return DelegateTypeHelpers.MayExposeSafeDelegate(type);
	}

	/// <summary>
	/// Returns whether a type contains a safe delegate inline.
	/// </summary>
	internal static bool ContainsSafeDelegate(TypeSymbol type)
	{
		return DelegateTypeHelpers.ContainsSafeDelegate(type);
	}

	/// <summary>
	/// Returns whether a type is a raw unsafe pointer rather than a safe projection.
	/// </summary>
	internal static bool IsRawUnsafePointer(TypeSymbol type)
	{
		return type is PointerTypeSymbol { IsMutable: true };
	}

	/// <summary>
	/// Returns whether a type carries mutable borrow capability transitively.
	/// </summary>
	internal static bool ContainsMutableBorrowCapability(TypeSymbol type)
	{
		return DelegateTypeHelpers.ContainsMutableBorrowCapability(type);
	}

	/// <summary>
	/// Returns whether a type is an escaping store destination under delegate policy.
	/// </summary>
	internal static bool IsEscapingStoreDestination(TypeSymbol type)
	{
		return DelegateTypeHelpers.IsDelegateEscapingStoreDestination(type);
	}

	/// <summary>
	/// Returns whether a declared safe delegate type is provenance independent.
	/// </summary>
	internal static bool IsProvenanceIndependentReturn(TypeSymbol type)
	{
		return DelegateTypeHelpers.IsProvenanceIndependentReturn(type);
	}
}
