using System.Collections.Immutable;
using Cvolo.Analysis.Effects;

namespace Cvolo.Analysis.MIR;

internal enum MirSchemaFamily
{
	Operation,
	Terminator
}

internal enum MirResultCategory
{
	None,
	Value,
	Place,
	FormatSink
}

/// <summary>
/// Closed, immutable description of one admitted MIR operation or
/// terminator. A kind has exactly one schema and one semantic transfer
/// owner; unknown runtime types are rejected rather than guessed.
/// </summary>
internal sealed record MirOperationSchema(
	Type OperationType,
	MirSchemaFamily Family,
	MirTransferOwner TransferOwner,
	ImmutableArray<MirOperandClass> Operands,
	MirResultCategory Result,
	MirSelectedPlanSet SelectedPlans,
	MirOrderedEventContract Events,
	MirObligationContract Obligations,
	MirTerminationContract Termination)
{
	internal bool IsClosed =>
		OperationType is not null
		&& !Operands.IsDefaultOrEmpty
		&& Operands.All(kind => Enum.IsDefined(kind))
		&& SelectedPlans is { IsClosed: true }
		&& Events is { IsClosed: true }
		&& Obligations is { IsClosed: true }
		&& Termination is not null;
}

internal static class MirInstructionSchema
{
	private static readonly MirOrderedEventContract ReadOnlyEvents = MirEffectContractBuilder.Build("read-only",
		[OutcomeKey.NormalReturn],
		Event("operands", new Read(OriginSet.Of(OriginPath.Parameter(0, "operands")))),
		Event("result", new Read(OriginSet.Of(OriginPath.Parameter(1, "result")))));
	private static readonly MirOrderedEventContract StorageEvents = MirEffectContractBuilder.Build("storage",
		[OutcomeKey.NormalReturn],
		Event("destination", new Write(OriginSet.Of(OriginPath.Parameter(0, "destination")))),
		Event("source", new Read(OriginSet.Of(OriginPath.Parameter(1, "source")))),
		Event("state", new Read(OriginSet.Of(OriginPath.Parameter(2, "state")))));
	private static readonly MirOrderedEventContract CallEvents = MirEffectContractBuilder.Build("call-boundary",
		[OutcomeKey.NormalReturn, OutcomeKey.ApprovedFailure("call-boundary"), OutcomeKey.NonReturn("call-boundary")],
		Event("receiver", new Read(OriginSet.Of(OriginPath.Parameter(0, "receiver")))),
		Event("arguments", new Call(new BoundTarget(OriginSet.Of(OriginPath.Parameter(1, "arguments")), "closed-mir-call"), EffectBoundaryContract.Closed("closed-mir-call", allowsApprovedFailure: true))),
		Event("effects", new Write(OriginSet.Of(OriginPath.Parameter(2, "effects")))),
		Event("result", new Read(OriginSet.Of(OriginPath.Parameter(3, "result")))));
	private static readonly MirOrderedEventContract CleanupEvents = MirEffectContractBuilder.Build("cleanup",
		[OutcomeKey.NormalReturn, OutcomeKey.NonReturn("panic")],
		Event("obligation", new Write(OriginSet.Of(OriginPath.Parameter(0, "obligation")))),
		Event("activation", new Read(OriginSet.Of(OriginPath.Parameter(1, "activation")))));
	private static readonly MirOrderedEventContract BranchEvents = MirEffectContractBuilder.Build("branch",
		[OutcomeKey.NormalReturn],
		Event("condition", new Read(OriginSet.Of(OriginPath.Parameter(0, "condition")))),
		Event("selected-edge", new Read(OriginSet.Of(OriginPath.Parameter(1, "selected-edge")))));
	private static readonly MirOrderedEventContract SwitchEvents = MirEffectContractBuilder.Build("switch",
		[OutcomeKey.NormalReturn],
		Event("discriminator", new Read(OriginSet.Of(OriginPath.Parameter(0, "discriminator")))),
		Event("ordered-cases", new Read(OriginSet.Of(OriginPath.Parameter(1, "ordered-cases")))));
	private static readonly MirOrderedEventContract ReturnEvents = MirEffectContractBuilder.Build("return",
		[OutcomeKey.NormalReturn],
		Event("result", new Read(OriginSet.Of(OriginPath.Parameter(0, "result")))),
		Event("cleanup", new Write(OriginSet.Of(OriginPath.Parameter(1, "cleanup")))));
	private static readonly MirOrderedEventContract TrapEvents = MirEffectContractBuilder.Build("trap",
		[OutcomeKey.NonReturn("trap")],
		Event("trap", new Unknown(OriginSet.Of(OriginPath.Parameter(0, "trap")))));
	private static readonly MirObligationContract NoObligations = new([MirObligationKind.None]);
	private static readonly MirObligationContract TypedOperand = new([MirObligationKind.TypedOperand]);
	private static readonly MirObligationContract StorageObligation = new([MirObligationKind.StorageValidity, MirObligationKind.Initialization]);
	private static readonly MirObligationContract OwnershipObligation = new([MirObligationKind.OwnershipTransfer]);
	private static readonly MirObligationContract DestructionObligation = new([MirObligationKind.OwnershipDestruction]);
	private static readonly MirObligationContract BorrowObligation = new([MirObligationKind.BorrowDependency]);
	private static readonly MirObligationContract VariantObligation = new([MirObligationKind.VariantActivity]);
	private static readonly MirObligationContract BoundsObligation = new([MirObligationKind.BoundsGuard]);
	private static readonly MirObligationContract CleanupObligation = new([MirObligationKind.CleanupActivation]);
	private static readonly ImmutableDictionary<Type, MirOperationSchema> Schemas = BuildSchemas();

	internal static ImmutableArray<MirOperationSchema> All { get; } = Schemas.Values
		.OrderBy(schema => schema.Family)
		.ThenBy(schema => schema.OperationType.FullName, StringComparer.Ordinal)
		.ToImmutableArray();

	internal static bool TryGet(Type? operationType, out MirOperationSchema schema)
	{
		if (operationType is not null && Schemas.TryGetValue(operationType, out var found))
		{
			schema = found;
			return true;
		}

		schema = null!;
		return false;
	}

	internal static bool IsAdmitted(MirInstruction instruction)
	{
		return TryGet(instruction.GetType(), out var schema) && schema.Family == MirSchemaFamily.Operation && schema.IsClosed;
	}

	internal static bool IsAdmitted(MirTerminator terminator)
	{
		return TryGet(terminator.GetType(), out var schema) && schema.Family == MirSchemaFamily.Terminator && schema.IsClosed;
	}

	internal static bool IsAdmitted(Type operationType)
	{
		return TryGet(operationType, out var schema) && schema.IsClosed;
	}

	private static ImmutableDictionary<Type, MirOperationSchema> BuildSchemas()
	{
		var builder = ImmutableDictionary.CreateBuilder<Type, MirOperationSchema>();
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyCleanup, [MirOperandClass.Value, MirOperandClass.Edge],
			NoObligations, CleanupEvents, MirTerminationKind.Continues, typeof(MirFinallyActivate), typeof(MirDeferRegister),
			typeof(MirTakeDeferOwner), typeof(MirCleanupValue), typeof(MirDiscardOwner));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyConstants, [MirOperandClass.Value],
			TypedOperand, ReadOnlyEvents, MirTerminationKind.Continues, typeof(MirIntegerConstant), typeof(MirBooleanConstant),
			typeof(MirFloatingConstant), typeof(MirCharacterConstant), typeof(MirTypeDescriptor), typeof(MirRawNull),
			typeof(MirDefaultConstant), typeof(MirBlockParameter));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyValues, [MirOperandClass.Value],
			TypedOperand, ReadOnlyEvents, MirTerminationKind.Continues, typeof(MirFormDefault), typeof(MirIntegerConvert),
			typeof(MirFloatingConvert), typeof(MirScalarUnary), typeof(MirScalarBinary), typeof(MirStructValue),
			typeof(MirArrayValue), typeof(MirTaggedValue), typeof(MirValueField));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyEnums, [MirOperandClass.Value],
			TypedOperand, ReadOnlyEvents, MirTerminationKind.Continues, typeof(MirEnumConstant), typeof(MirEnumUnary),
			typeof(MirEnumBinary), typeof(MirEnumTest));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyStrings, [MirOperandClass.Value, MirOperandClass.Place],
			TypedOperand, StorageEvents, MirTerminationKind.Continues, typeof(MirStringConstant), typeof(MirStringView),
			typeof(MirStringComparison), typeof(MirStringConcatenation), typeof(MirStringLength), typeof(MirStringClone),
			typeof(MirStringAsCString), typeof(MirStringAsUtf8Pointer), typeof(MirStringTryAsCString),
			typeof(MirStringByteView), typeof(MirStringScalarAt), typeof(MirStringByteLength),
			typeof(MirStringScalarAtOffset), typeof(MirStringScalarWidthAt));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyRawPointers, [MirOperandClass.Value, MirOperandClass.Place],
			TypedOperand, StorageEvents, MirTerminationKind.Continues, typeof(MirRawAddress), typeof(MirRawCast),
			typeof(MirRawBinary), typeof(MirRawDereference), typeof(MirRawIndex), typeof(MirRawUnionAddress), typeof(MirRawUnionValue));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyResults, [MirOperandClass.Value, MirOperandClass.Place],
			VariantObligation, StorageEvents, MirTerminationKind.Continues, typeof(MirResultValue), typeof(MirResultPayload));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyOptions, [MirOperandClass.Value, MirOperandClass.Place],
			VariantObligation, StorageEvents, MirTerminationKind.Continues, typeof(MirOptionPayload), typeof(MirVariantTest));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyUnions, [MirOperandClass.Place, MirOperandClass.Place],
			VariantObligation, StorageEvents, MirTerminationKind.Continues, typeof(MirPatternPayload));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyStorage, [MirOperandClass.Place, MirOperandClass.Storage],
			StorageObligation, StorageEvents, MirTerminationKind.Continues, typeof(MirStorageBegin), typeof(MirInitialize),
			typeof(MirRead), typeof(MirStore), typeof(MirOwnedExternalStore), typeof(MirConstructionAddress), typeof(MirConstruct),
			typeof(MirConstructInto), typeof(MirBeginConstructorReplacement), typeof(MirBeginReplacement));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyPlaces, [MirOperandClass.Place, MirOperandClass.Owner],
			BorrowObligation, StorageEvents, MirTerminationKind.Continues, typeof(MirLocalAddress), typeof(MirDeferCaptureAddress),
			typeof(MirGlobalAddress), typeof(MirFieldAddress), typeof(MirPayloadAddress), typeof(MirIndexAddress),
			typeof(MirDereferenceAddress), typeof(MirQualifyReference), typeof(MirRebindReference), typeof(MirBorrow));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyReplacement, [MirOperandClass.Place, MirOperandClass.Owner],
			DestructionObligation, StorageEvents, MirTerminationKind.Continues, typeof(MirStageMove), typeof(MirIsLive),
			typeof(MirDestroyOld), typeof(MirInstallReplacement), typeof(MirPublishReplacement));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyHeap, [MirOperandClass.Storage, MirOperandClass.Owner],
			OwnershipObligation, StorageEvents, MirTerminationKind.Continues, typeof(MirHeapReserve),
			typeof(MirHeapInitializeField), typeof(MirHeapPublish), typeof(MirHeapInitializeElements),
			typeof(MirAllocationSucceeded), typeof(MirAllocationErrorCode));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodySlices, [MirOperandClass.Place, MirOperandClass.Value],
			BoundsObligation, StorageEvents, MirTerminationKind.Continues, typeof(MirSliceView), typeof(MirSliceLength),
			typeof(MirSliceAddress));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyCalls, [MirOperandClass.Callable, MirOperandClass.Value],
			TypedOperand, CallEvents, MirTerminationKind.Continues, typeof(MirInvoke), typeof(MirOptionalInvoke),
			typeof(MirIteratorInvoke), typeof(MirNativeInvoke));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyDelegates, [MirOperandClass.Callable, MirOperandClass.Value],
			TypedOperand, CallEvents, MirTerminationKind.Continues, typeof(MirFunctionDelegate), typeof(MirBoundMethodDelegate),
			typeof(MirLambda), typeof(MirNativeFunctionAddress), typeof(MirDelegateInvoke));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyIntrinsics, [MirOperandClass.Callable, MirOperandClass.Value],
			TypedOperand, CallEvents, MirTerminationKind.Continues, typeof(MirIntrinsic));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyFormatting, [MirOperandClass.Value, MirOperandClass.PlanRef],
			TypedOperand, StorageEvents, MirTerminationKind.Continues, typeof(MirFormatSink), typeof(MirFormatText),
			typeof(MirFormatPart), typeof(MirFormatStringFinish));
		Add(builder, MirSchemaFamily.Operation, MirTransferOwner.BodyAsm, [MirOperandClass.Value, MirOperandClass.PlanRef],
			TypedOperand, CallEvents, MirTerminationKind.Continues, typeof(MirInlineAsm));

		Add(builder, MirSchemaFamily.Terminator, MirTransferOwner.BodyControlFlow, [MirOperandClass.Edge],
			NoObligations, BranchEvents, MirTerminationKind.Branches, typeof(MirGoto), typeof(MirEnterCleanup),
			typeof(MirDeferPending), typeof(MirDeferDispatch), typeof(MirResumeCleanup));
		Add(builder, MirSchemaFamily.Terminator, MirTransferOwner.BodyControlFlow, [MirOperandClass.Value, MirOperandClass.Edge],
			NoObligations, BranchEvents, MirTerminationKind.Branches, typeof(MirBranch), typeof(MirResultBranch),
			typeof(MirBoundsBranch), typeof(MirIntegerBranch), typeof(MirFloatCastBranch), typeof(MirSliceBoundsBranch),
			typeof(MirSliceIterationBranch), typeof(MirArrayIterationBranch), typeof(MirOptionBranch));
		Add(builder, MirSchemaFamily.Terminator, MirTransferOwner.BodyControlFlow, [MirOperandClass.Place, MirOperandClass.Edge],
			NoObligations, BranchEvents, MirTerminationKind.Branches, typeof(MirLiveBranch), typeof(MirIndexConflictBranch));
		Add(builder, MirSchemaFamily.Terminator, MirTransferOwner.BodyControlFlow, [MirOperandClass.Value, MirOperandClass.Edge],
			NoObligations, SwitchEvents, MirTerminationKind.Switches, typeof(MirSwitch));
		Add(builder, MirSchemaFamily.Terminator, MirTransferOwner.BodyControlFlow, [MirOperandClass.Value, MirOperandClass.Edge],
			DestructionObligation, ReturnEvents, MirTerminationKind.Returns, typeof(MirReturn));
		Add(builder, MirSchemaFamily.Terminator, MirTransferOwner.BodyTraps, [MirOperandClass.PlanRef],
			NoObligations, TrapEvents, MirTerminationKind.Traps, typeof(MirTrap));

		return builder.ToImmutable();
	}

	private static EffectEvent Event(string identity, Effect effect)
	{
		return new EffectEvent(identity, effect);
	}

	private static void Add(ImmutableDictionary<Type, MirOperationSchema>.Builder builder, MirSchemaFamily family,
		MirTransferOwner owner, ImmutableArray<MirOperandClass> operands, MirObligationContract obligations,
		MirOrderedEventContract events, MirTerminationKind termination, params Type[] types)
	{
		var plans = new MirSelectedPlanSet([new MirSelectedPlanRef(owner.ToString(), "closed-mir-schema-v1")]);
		foreach (var type in types)
		{
			var result = type == typeof(MirFormatSink) ? MirResultCategory.FormatSink
				: typeof(MirValueInstruction).IsAssignableFrom(type) ? MirResultCategory.Value
				: typeof(MirPlaceInstruction).IsAssignableFrom(type) ? MirResultCategory.Place
				: MirResultCategory.None;
			var schema = new MirOperationSchema(type, family, owner, operands, result, plans, events, obligations,
				new MirTerminationContract(termination));
			if (!schema.IsClosed || !builder.TryAdd(type, schema))
				throw new InvalidOperationException($"Duplicate or incomplete MIR schema for {type.Name}.");
		}
	}
}
