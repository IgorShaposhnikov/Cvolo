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
	BodyConstants,
	BodyValues,
	BodyEnums,
	BodyStrings,
	BodyRawPointers,
	BodyResults,
	BodyOptions,
	BodyUnions,
	BodyStorage,
	BodyPlaces,
	BodyCalls,
	BodyDelegates,
	BodyIntrinsics,
	BodyFormatting,
	BodyAsm,
	BodyCleanup,
	BodyReplacement,
	BodyHeap,
	BodySlices,
	BodyControlFlow,
	BodyTraps
}

internal enum MirObligationKind
{
	None,
	TypedOperand,
	StorageValidity,
	Initialization,
	DefiniteAssignment,
	OwnershipTransfer,
	OwnershipDestruction,
	BorrowDependency,
	VariantActivity,
	BoundsGuard,
	CleanupActivation,
	EscapeBoundary,
	EffectClosure
}

internal enum MirTerminationKind
{
	Continues,
	Branches,
	Switches,
	Returns,
	Traps
}

internal sealed record MirSelectedPlanRef(string PlanKey, string Contract)
{
	internal bool IsClosed => !string.IsNullOrWhiteSpace(PlanKey) && !string.IsNullOrWhiteSpace(Contract);
}

/// <summary>
/// Closed typed transfer contract of one operation or terminator. Ordered
/// events carry typed Effect variants, explicit preconditions, required
/// capabilities, post-state fact changes, invalidations and termination
/// outcomes. Raw string event names and semantic booleans are not stored.
/// </summary>
internal sealed record MirOrderedEventContract
{
	internal MirOrderedEventContract(ImmutableArray<EffectEvent> orderedEvents,
		ImmutableArray<EffectPrecondition> preconditions,
		ImmutableArray<EffectCapabilityRequirement> requiredCapabilities,
		ImmutableArray<EffectFactChange> factChanges,
		ImmutableArray<EffectInvalidation> invalidations,
		ImmutableArray<OutcomeKey> outcomes)
	{
		if (orderedEvents.IsDefaultOrEmpty || orderedEvents.Any(item => item is null || !item.IsClosed))
			throw new ArgumentException("Ordered typed effects must be closed and non-empty.", nameof(orderedEvents));
		if (preconditions.IsDefault || preconditions.Any(item => item is null || !item.IsClosed))
			throw new ArgumentException("Effect preconditions must be closed.", nameof(preconditions));
		if (requiredCapabilities.IsDefault || requiredCapabilities.Any(item => item is null || !item.IsClosed))
			throw new ArgumentException("Effect capability requirements must be closed.", nameof(requiredCapabilities));
		if (factChanges.IsDefault || factChanges.Any(item => item is null || !item.IsClosed))
			throw new ArgumentException("Effect fact changes must be closed.", nameof(factChanges));
		if (invalidations.IsDefault || invalidations.Any(item => item is null || !item.IsClosed))
			throw new ArgumentException("Effect invalidations must be closed.", nameof(invalidations));
		if (outcomes.IsDefaultOrEmpty || outcomes.Any(item => item is null || !item.IsClosed))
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
	internal bool IsClosed => !OrderedEvents.IsDefaultOrEmpty && OrderedEvents.All(item => item.IsClosed)
		&& !Preconditions.IsDefault && Preconditions.All(item => item.IsClosed)
		&& !RequiredCapabilities.IsDefault && RequiredCapabilities.All(item => item.IsClosed)
		&& !FactChanges.IsDefault && FactChanges.All(item => item.IsClosed)
		&& !Invalidations.IsDefault && Invalidations.All(item => item.IsClosed)
		&& !Outcomes.IsDefaultOrEmpty && Outcomes.All(item => item.IsClosed);
	internal bool ObservesState => OrderedEvents.Any(item => item.Effect is Read or Call or Borrow or Unknown or UseBorrow);
	internal bool MutatesState => OrderedEvents.Any(item => item.Effect is Write or Initialize or Move or Replace or Destroy or Borrow or Invalidate or Call or Unknown);
	internal bool MayDivert => OrderedEvents.Any(item => item.Effect is Call or Unknown);
}

internal sealed record MirObligationContract(ImmutableArray<MirObligationKind> Obligations)
{
	internal bool IsClosed => !Obligations.IsDefault;
}

internal sealed record MirTerminationContract(MirTerminationKind Kind);

internal sealed record MirSelectedPlanSet(ImmutableArray<MirSelectedPlanRef> Refs)
{
	internal bool IsClosed => !Refs.IsDefault && Refs.All(plan => plan.IsClosed);
}

/// <summary>
/// Builds closed typed MIR effect contracts from explicit event lists while
/// preserving ordered event identity and deriving capabilities/facts only
/// from typed effects rather than string labels or booleans.
/// </summary>
internal static class MirEffectContractBuilder
{
	internal static MirOrderedEventContract Build(string proofKind, ImmutableArray<OutcomeKey> outcomes, params EffectEvent[] events)
	{
		var subjects = events.SelectMany(item => item.Effect.Targets.Paths)
			.Distinct().OrderBy(path => path.CanonicalKey, StringComparer.Ordinal).ToArray();
		var subjectSet = subjects.Length == 0 ? OriginSet.Empty : OriginSet.Of(subjects);
		var preconditions = ImmutableArray.Create(new EffectPrecondition("closed-typed-operation:" + proofKind, subjectSet));
		var capabilities = events.Select(item => new EffectCapabilityRequirement(Capability(item.Effect), subjectSet, proofKind))
			.GroupBy(item => (item.Capability, item.ProofKind)).Select(group => group.First()).ToImmutableArray();
		var factChanges = events.Where(item => item.Effect is Write or Initialize or Replace or Destroy or Move or Invalidate)
			.Select(item => new EffectFactChange(item.Identity, item.Effect.Targets, item.Effect is not Invalidate))
			.ToImmutableArray();
		var invalidations = events.Select(item => item.Effect.InvalidatedDependencies)
			.Where(set => !set.IsEmpty || set.IsUnknown)
			.Select(set => new EffectInvalidation(set)).ToImmutableArray();
		return new MirOrderedEventContract(events.ToImmutableArray(), preconditions, capabilities, factChanges, invalidations, outcomes);
	}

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
