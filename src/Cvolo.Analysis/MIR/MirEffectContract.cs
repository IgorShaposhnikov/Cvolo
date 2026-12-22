using System.Collections.Immutable;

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
/// Ordered observable events of one operation. The contract is data, not an
/// open emitter dictionary with implicit defaults.
/// </summary>
internal sealed record MirOrderedEventContract
{
	internal MirOrderedEventContract(ImmutableArray<string> orderedEvents, bool observesState, bool mutatesState, bool mayDivert)
	{
		for (var index = 0; index < orderedEvents.Length; index++)
		{
			if (string.IsNullOrWhiteSpace(orderedEvents[index]))
				throw new ArgumentException("Ordered events must carry explicit names.", nameof(orderedEvents));
		}

		OrderedEvents = orderedEvents;
		ObservesState = observesState;
		MutatesState = mutatesState;
		MayDivert = mayDivert;
	}

	internal ImmutableArray<string> OrderedEvents { get; }
	internal bool ObservesState { get; }
	internal bool MutatesState { get; }
	internal bool MayDivert { get; }
	internal bool IsClosed => !OrderedEvents.IsDefault;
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
