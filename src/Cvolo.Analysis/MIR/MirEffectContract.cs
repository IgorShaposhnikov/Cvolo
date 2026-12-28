using System.Collections.Immutable;
using Cvolo.Analysis.Effects;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Event, obligation and termination contracts attached to a closed MIR
/// operation schema. Every schema has exactly one semantic transfer owner;
/// an operation cannot be admitted by an emitter lookup alone.
/// </summary>
internal enum MirTransferOwner
{
	/// <summary>
	/// Owns transfer of constants held by the body constants region.
	/// </summary>
	BodyConstants,

	/// <summary>
	/// Owns transfer of ordinary scalar body values.
	/// </summary>
	BodyValues,

	/// <summary>
	/// Owns transfer of enum values and enum representation tests.
	/// </summary>
	BodyEnums,

	/// <summary>
	/// Owns transfer of string values and payload ownership.
	/// </summary>
	BodyStrings,

	/// <summary>
	/// Owns transfer of raw pointer values.
	/// </summary>
	BodyRawPointers,

	/// <summary>
	/// Owns transfer of result values and their active payload.
	/// </summary>
	BodyResults,

	/// <summary>
	/// Owns transfer of option values and their active payload.
	/// </summary>
	BodyOptions,

	/// <summary>
	/// Owns transfer of union values and their active variant.
	/// </summary>
	BodyUnions,

	/// <summary>
	/// Owns transfer of storage lifecycle operations.
	/// </summary>
	BodyStorage,

	/// <summary>
	/// Owns transfer of place reads, writes, and projections.
	/// </summary>
	BodyPlaces,

	/// <summary>
	/// Owns transfer of call boundaries and their effects.
	/// </summary>
	BodyCalls,

	/// <summary>
	/// Owns transfer of delegate formation and invocation.
	/// </summary>
	BodyDelegates,

	/// <summary>
	/// Owns transfer of intrinsic operations.
	/// </summary>
	BodyIntrinsics,

	/// <summary>
	/// Owns transfer of formatting sink operations.
	/// </summary>
	BodyFormatting,

	/// <summary>
	/// Owns transfer of inline assembly operations.
	/// </summary>
	BodyAsm,

	/// <summary>
	/// Owns transfer of cleanup entry and route operations.
	/// </summary>
	BodyCleanup,

	/// <summary>
	/// Owns transfer of replacement transactions.
	/// </summary>
	BodyReplacement,

	/// <summary>
	/// Owns transfer of heap allocation operations.
	/// </summary>
	BodyHeap,

	/// <summary>
	/// Owns transfer of slice formation and access operations.
	/// </summary>
	BodySlices,

	/// <summary>
	/// Owns transfer of control-flow terminators and branches.
	/// </summary>
	BodyControlFlow,

	/// <summary>
	/// Owns transfer of trap terminators.
	/// </summary>
	BodyTraps
}

/// <summary>
/// Closed obligation categories carried by an effect contract.
/// </summary>
internal enum MirObligationKind
{
	/// <summary>
	/// No obligation is required.
	/// </summary>
	None,

	/// <summary>
	/// Requires the operand to carry the expected type.
	/// </summary>
	TypedOperand,

	/// <summary>
	/// Requires the addressed storage region to be valid.
	/// </summary>
	StorageValidity,

	/// <summary>
	/// Requires the target storage to be initialized.
	/// </summary>
	Initialization,

	/// <summary>
	/// Requires every consumed place to be definitely assigned.
	/// </summary>
	DefiniteAssignment,

	/// <summary>
	/// Requires ownership to transfer to the consuming operation.
	/// </summary>
	OwnershipTransfer,

	/// <summary>
	/// Requires the owned value to be destroyed on exit.
	/// </summary>
	OwnershipDestruction,

	/// <summary>
	/// Requires the borrowed referent to outlive the loan.
	/// </summary>
	BorrowDependency,

	/// <summary>
	/// Requires the accessed variant to be active.
	/// </summary>
	VariantActivity,

	/// <summary>
	/// Requires a bounds guard before the protected access.
	/// </summary>
	BoundsGuard,

	/// <summary>
	/// Requires activation of the selected cleanup route.
	/// </summary>
	CleanupActivation,

	/// <summary>
	/// Requires the result not to escape the current boundary.
	/// </summary>
	EscapeBoundary,

	/// <summary>
	/// Requires every effect of the operation to be closed.
	/// </summary>
	EffectClosure
}

/// <summary>
/// Normal continuation outcomes of a closed MIR operation or terminator.
/// </summary>
internal enum MirTerminationKind
{
	/// <summary>
	/// Falls through to the normal continuation block.
	/// </summary>
	Continues,

	/// <summary>
	/// Selects between two continuation branches.
	/// </summary>
	Branches,

	/// <summary>
	/// Dispatches to one of several switch cases.
	/// </summary>
	Switches,

	/// <summary>
	/// Returns from the current callable.
	/// </summary>
	Returns,

	/// <summary>
	/// Terminates execution through a trap.
	/// </summary>
	Traps
}

/// <summary>
/// One selected plan reference identified by its plan key and contract name.
/// </summary>
internal sealed record MirSelectedPlanRef(string PlanKey, string Contract)
{
	/// <summary>
	/// Checks that both the plan key and the contract name are non-empty.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (string.IsNullOrWhiteSpace(PlanKey))
				return false;

			return !string.IsNullOrWhiteSpace(Contract);
		}
	}
}

/// <summary>
/// Closed typed transfer contract of one operation or terminator. Ordered
/// events carry typed Effect variants, explicit preconditions, required
/// capabilities, post-state fact changes, invalidations and termination
/// outcomes. Raw string event names and semantic booleans are not stored.
/// </summary>
internal sealed record MirOrderedEventContract
{
	/// <summary>
	/// Validates that every supplied contract array is closed and stores the
	/// ordered effect transfer data.
	/// </summary>
	internal MirOrderedEventContract(ImmutableArray<EffectEvent> orderedEvents,
		ImmutableArray<EffectPrecondition> preconditions,
		ImmutableArray<EffectCapabilityRequirement> requiredCapabilities,
		ImmutableArray<EffectFactChange> factChanges,
		ImmutableArray<EffectInvalidation> invalidations,
		ImmutableArray<OutcomeKey> outcomes)
	{
		if (orderedEvents.IsDefaultOrEmpty || orderedEvents.Any(effectEvent => effectEvent is null || !effectEvent.IsClosed))
			throw new ArgumentException("Ordered typed effects must be closed and non-empty.", nameof(orderedEvents));

		if (preconditions.IsDefault || preconditions.Any(precondition => precondition is null || !precondition.IsClosed))
			throw new ArgumentException("Effect preconditions must be closed.", nameof(preconditions));

		if (requiredCapabilities.IsDefault || requiredCapabilities.Any(capability => capability is null || !capability.IsClosed))
			throw new ArgumentException("Effect capability requirements must be closed.", nameof(requiredCapabilities));

		if (factChanges.IsDefault || factChanges.Any(factChange => factChange is null || !factChange.IsClosed))
			throw new ArgumentException("Effect fact changes must be closed.", nameof(factChanges));

		if (invalidations.IsDefault || invalidations.Any(invalidation => invalidation is null || !invalidation.IsClosed))
			throw new ArgumentException("Effect invalidations must be closed.", nameof(invalidations));

		if (outcomes.IsDefaultOrEmpty || outcomes.Any(outcome => outcome is null || !outcome.IsClosed))
			throw new ArgumentException("Effect outcomes must be closed and non-empty.", nameof(outcomes));

		OrderedEvents = orderedEvents;
		Preconditions = preconditions;
		RequiredCapabilities = requiredCapabilities;
		FactChanges = factChanges;
		Invalidations = invalidations;
		Outcomes = outcomes;
	}

	internal ImmutableArray<EffectEvent> OrderedEvents { get; }
	internal ImmutableArray<EffectPrecondition> Preconditions { get; }
	internal ImmutableArray<EffectCapabilityRequirement> RequiredCapabilities { get; }
	internal ImmutableArray<EffectFactChange> FactChanges { get; }
	internal ImmutableArray<EffectInvalidation> Invalidations { get; }
	internal ImmutableArray<OutcomeKey> Outcomes { get; }

	/// <summary>
	/// Checks that every ordered event, precondition, capability, fact change,
	/// invalidation, and outcome is present and closed.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (OrderedEvents.IsDefaultOrEmpty)
				return false;

			if (!OrderedEvents.All(effectEvent => effectEvent.IsClosed))
				return false;

			if (Preconditions.IsDefault)
				return false;

			if (!Preconditions.All(precondition => precondition.IsClosed))
				return false;

			if (RequiredCapabilities.IsDefault)
				return false;

			if (!RequiredCapabilities.All(capability => capability.IsClosed))
				return false;

			if (FactChanges.IsDefault)
				return false;

			if (!FactChanges.All(factChange => factChange.IsClosed))
				return false;

			if (Invalidations.IsDefault)
				return false;

			if (!Invalidations.All(invalidation => invalidation.IsClosed))
				return false;

			if (Outcomes.IsDefaultOrEmpty)
				return false;

			return Outcomes.All(outcome => outcome.IsClosed);
		}
	}

	/// <summary>
	/// Reports whether any ordered event observes program state.
	/// </summary>
	internal bool ObservesState
	{
		get => OrderedEvents.Any(effectEvent => effectEvent.Effect is Read or Call or Borrow or Unknown or UseBorrow);
	}

	/// <summary>
	/// Reports whether any ordered event mutates program state.
	/// </summary>
	internal bool MutatesState
	{
		get => OrderedEvents.Any(effectEvent => effectEvent.Effect is Write or Initialize or Move or Replace or Destroy or Borrow or Invalidate or Call or Unknown);
	}

	/// <summary>
	/// Reports whether any ordered event may divert control flow.
	/// </summary>
	internal bool MayDivert
	{
		get => OrderedEvents.Any(effectEvent => effectEvent.Effect is Call or Unknown);
	}
}

/// <summary>
/// Closed set of obligations required by one MIR operation contract.
/// </summary>
internal sealed record MirObligationContract(ImmutableArray<MirObligationKind> Obligations)
{
	/// <summary>
	/// Checks that the obligation array was explicitly supplied.
	/// </summary>
	internal bool IsClosed => !Obligations.IsDefault;
}

/// <summary>
/// Termination outcome class of one MIR operation contract.
/// </summary>
internal sealed record MirTerminationContract(MirTerminationKind Kind);

/// <summary>
/// Closed set of selected plan references used by one MIR operation.
/// </summary>
internal sealed record MirSelectedPlanSet(ImmutableArray<MirSelectedPlanRef> Refs)
{
	/// <summary>
	/// Checks that the reference set is present and every plan reference is
	/// complete.
	/// </summary>
	internal bool IsClosed
	{
		get
		{
			if (Refs.IsDefault)
				return false;

			return Refs.All(plan => plan.IsClosed);
		}
	}
}

/// <summary>
/// Builds closed typed MIR effect contracts from explicit event lists while
/// preserving ordered event identity and deriving capabilities/facts only
/// from typed effects rather than string labels or booleans.
/// </summary>
internal static class MirEffectContractBuilder
{
	/// <summary>
	/// Builds one closed ordered event contract, deriving subjects,
	/// preconditions, capabilities, fact changes, and invalidations from the
	/// supplied typed effect events.
	/// </summary>
	internal static MirOrderedEventContract Build(string proofKind, ImmutableArray<OutcomeKey> outcomes,
		params EffectEvent[] events)
	{
		var subjects = events
			.SelectMany(effectEvent => effectEvent.Effect.Targets.Paths)
			.Distinct()
			.OrderBy(path => path.CanonicalKey, StringComparer.Ordinal)
			.ToArray();
		var subjectSet = subjects.Length == 0 ? OriginSet.Empty : OriginSet.Of(subjects);
		var preconditionKey = "closed-typed-operation:" + proofKind;
		var preconditions = ImmutableArray.Create(new EffectPrecondition(preconditionKey, subjectSet));
		var capabilities = events
			.Select(effectEvent => new EffectCapabilityRequirement(Capability(effectEvent.Effect), subjectSet, proofKind))
			.GroupBy(requirement => (requirement.Capability, requirement.ProofKind))
			.Select(matchingRequirements => matchingRequirements.First())
			.ToImmutableArray();
		var factChanges = events
			.Where(effectEvent => effectEvent.Effect is Write or Initialize or Replace or Destroy or Move or Invalidate)
			.Select(effectEvent => new EffectFactChange(effectEvent.Identity, effectEvent.Effect.Targets, effectEvent.Effect is not Invalidate))
			.ToImmutableArray();
		var invalidations = events
			.Select(effectEvent => effectEvent.Effect.InvalidatedDependencies)
			.Where(invalidatedOrigins => !invalidatedOrigins.IsEmpty || invalidatedOrigins.IsUnknown)
			.Select(invalidatedOrigins => new EffectInvalidation(invalidatedOrigins))
			.ToImmutableArray();

		return new MirOrderedEventContract(
			events.ToImmutableArray(),
			preconditions,
			capabilities,
			factChanges,
			invalidations,
			outcomes);
	}

	/// <summary>
	/// Maps one typed effect to the capability required to perform it.
	/// </summary>
	private static CapabilityKind Capability(Effect effect)
	{
		return effect switch
		{
			Read => CapabilityKind.Read,
			Write => CapabilityKind.Write,
			Initialize => CapabilityKind.Initialize,
			Move => CapabilityKind.Move,
			Replace => CapabilityKind.Replace,
			Destroy => CapabilityKind.Destroy,
			Borrow => CapabilityKind.Borrow,
			UseBorrow => CapabilityKind.Read,
			RetainOrEscape => CapabilityKind.Borrow,
			Invalidate => CapabilityKind.Write,
			Call => CapabilityKind.Call,
			Unknown => CapabilityKind.Write,
			_ => throw new ArgumentOutOfRangeException(nameof(effect), effect.GetType().Name)
		};
	}
}
