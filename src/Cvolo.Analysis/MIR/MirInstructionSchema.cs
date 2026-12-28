using System.Collections.Immutable;
using Cvolo.Analysis.Effects;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Distinguishes executable MIR operations from control-flow terminators in
/// the closed schema registry.
/// </summary>
internal enum MirSchemaFamily
{
	/// <summary>
	/// An executable instruction that produces an optional result and
	/// continues to the next instruction.
	/// </summary>
	Operation,

	/// <summary>
	/// A control-flow terminator that ends its block and selects successors.
	/// </summary>
	Terminator
}

/// <summary>
/// Classifies the typed result category produced by one MIR operation
/// schema.
/// </summary>
internal enum MirResultCategory
{
	/// <summary>
	/// The operation produces no continuation value, place or format sink.
	/// </summary>
	None,

	/// <summary>
	/// The operation produces a typed value identifier.
	/// </summary>
	Value,

	/// <summary>
	/// The operation produces a place identifier.
	/// </summary>
	Place,

	/// <summary>
	/// The operation produces a format sink identifier.
	/// </summary>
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
	internal bool IsClosed
	{
		get
		{
			if (OperationType is null)
			{
				return false;
			}

			if (Operands.IsDefaultOrEmpty)
			{
				return false;
			}

			if (!Operands.All(kind => Enum.IsDefined(kind)))
			{
				return false;
			}

			if (SelectedPlans is not { IsClosed: true })
			{
				return false;
			}

			if (Events is not { IsClosed: true })
			{
				return false;
			}

			if (Obligations is not { IsClosed: true })
			{
				return false;
			}

			return Termination is not null;
		}
	}
}

/// <summary>
/// Owns the closed schema registry for every admitted MIR operation and
/// terminator type and rejects unknown or incomplete runtime types.
/// </summary>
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

	/// <summary>
	/// Resolves the unique closed schema registered for one runtime
	/// operation or terminator type.
	/// </summary>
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

	/// <summary>
	/// Checks that an instruction has a registered closed operation schema
	/// before it is admitted into a MIR block.
	/// </summary>
	internal static bool IsAdmitted(MirInstruction instruction)
	{
		if (!TryGet(instruction.GetType(), out var schema))
		{
			return false;
		}

		return schema.Family == MirSchemaFamily.Operation && schema.IsClosed;
	}

	/// <summary>
	/// Checks that a terminator has a registered closed terminator schema
	/// before it is admitted into a MIR block.
	/// </summary>
	internal static bool IsAdmitted(MirTerminator terminator)
	{
		if (!TryGet(terminator.GetType(), out var schema))
		{
			return false;
		}

		return schema.Family == MirSchemaFamily.Terminator && schema.IsClosed;
	}

	/// <summary>
	/// Checks that a runtime operation type has a registered closed schema
	/// regardless of its family.
	/// </summary>
	internal static bool IsAdmitted(Type operationType)
	{
		if (!TryGet(operationType, out var schema))
		{
			return false;
		}

		return schema.IsClosed;
	}

	/// <summary>
	/// Builds the immutable registry of closed operation and terminator
	/// schemas shared by the MIR builder.
	/// </summary>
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

	/// <summary>
	/// Creates one ordered effect event bound to its identity within a
	/// schema contract.
	/// </summary>
	private static EffectEvent Event(string identity, Effect effect)
	{
		return new EffectEvent(identity, effect);
	}

	/// <summary>
	/// Creates and registers closed schemas for a group of operations that
	/// share one transfer owner, operand contract and event contract.
	/// </summary>
	private static void Add(ImmutableDictionary<Type, MirOperationSchema>.Builder builder, MirSchemaFamily family,
		MirTransferOwner owner, ImmutableArray<MirOperandClass> operands, MirObligationContract obligations,
		MirOrderedEventContract events, MirTerminationKind termination, params Type[] types)
	{
		var plans = new MirSelectedPlanSet([new MirSelectedPlanRef(owner.ToString(), "closed-mir-schema-v1")]);

		foreach (var type in types)
		{
			var result = ClassifyResult(type);
			var schema = new MirOperationSchema(type, family, owner, operands, result, plans, events, obligations,
				new MirTerminationContract(termination));
			var isAdmittedSchema = schema.IsClosed;
			if (isAdmittedSchema)
			{
				isAdmittedSchema = builder.TryAdd(type, schema);
			}

			if (!isAdmittedSchema)
			{
				throw new InvalidOperationException($"Duplicate or incomplete MIR schema for {type.Name}.");
			}
		}
	}

	/// <summary>
	/// Classifies the continuation result category of one operation type
	/// from its instruction base shape and format-sink special case.
	/// </summary>
	private static MirResultCategory ClassifyResult(Type type)
	{
		if (type == typeof(MirFormatSink))
		{
			return MirResultCategory.FormatSink;
		}

		if (typeof(MirValueInstruction).IsAssignableFrom(type))
		{
			return MirResultCategory.Value;
		}

		if (typeof(MirPlaceInstruction).IsAssignableFrom(type))
		{
			return MirResultCategory.Place;
		}

		return MirResultCategory.None;
	}
}
