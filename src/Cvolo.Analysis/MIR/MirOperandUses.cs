namespace Cvolo.Analysis.MIR;

/// <summary>
/// Evaluated value uses in the closed MIR operation set. Address operands
/// retain their evaluated pointer, reference and index dependencies until
/// the address is used. Lexical storage and transitive handle retention
/// are separate flow domains, not guessed from SSA value liveness.
/// </summary>
internal static class MirOperandUses
{
	/// <summary>
	/// Enumerates the evaluated value operands consumed by one MIR
	/// instruction, expanding address dependencies where required.
	/// </summary>
	internal static IEnumerable<MirValueId> Values(MirBody body, MirInstruction instruction)
	{
		return instruction switch
		{
			MirDeferRegister register => register.Snapshots.Select(snapshot => snapshot.Value),
			MirEnumUnary unary => [unary.Operand],
			MirEnumBinary binary => [binary.Left, binary.Right],
			MirEnumTest test => [test.Operand],
			MirResultValue { Payload: { } payload } => [payload],
			MirResultPayload payload => [payload.Result],
			MirStringView view => AddressDependencies(body, view.Storage),
			MirStringComparison comparison => [comparison.Left, comparison.Right],
			MirStringConcatenation concatenation => [concatenation.Left, concatenation.Right],
			MirStringClone clone => [clone.Value],
			MirStringAsCString cString => [cString.Value],
			MirStringAsUtf8Pointer utf8Pointer => [utf8Pointer.Value],
			MirStringTryAsCString tryAsCString => [tryAsCString.Value],
			MirStringByteView byteView => [byteView.Value],
			MirStringScalarAt scalarAt => [scalarAt.Value, scalarAt.Index],
			MirStringByteLength byteLength => [byteLength.Value],
			MirStringScalarAtOffset scalarAtOffset => [scalarAtOffset.Value, scalarAtOffset.Offset],
			MirStringScalarWidthAt scalarWidth => [scalarWidth.Value, scalarWidth.Offset],
			MirRawAddress address => AddressDependencies(body, address.Place),
			MirRawCast cast => [cast.Operand],
			MirRawBinary binary => [binary.Left, binary.Right],
			MirRawDereference dereference => [dereference.Pointer],
			MirRawIndex index => [index.Pointer, index.Index],
			MirRawUnionAddress address => AddressDependencies(body, address.Receiver),
			MirRawUnionValue value => [value.Value],
			MirNativeInvoke invoke => invoke.Arguments,
			MirBoundMethodDelegate method => [method.Receiver],
			MirLambda lambda => lambda.Captures,
			MirDelegateInvoke invoke => invoke.Arguments.Prepend(invoke.Callable),
			MirIntrinsic intrinsic => intrinsic.Arguments,
			MirFormatPart part => [part.Value],
			MirInlineAsm assembly => assembly.Operands
				.Where(operand => operand.Input.HasValue)
				.Select(operand => operand.Input!.Value),
			MirIntegerConvert convert => [convert.Operand],
			MirFloatingConvert convert => [convert.Operand],
			MirScalarUnary unary => [unary.Operand],
			MirScalarBinary binary => [binary.Left, binary.Right],
			MirOptionPayload payload => [payload.Option],
			MirVariantTest test => [test.Operand],
			MirPatternPayload pattern => [pattern.Subject],
			MirValueField field => [field.Receiver],
			MirOptionalInvoke invoke => invoke.Arguments.Prepend(invoke.Receiver),
			MirIteratorInvoke invoke => AddressDependencies(body, invoke.Receiver),
			MirInvoke invoke => invoke.Receiver is { } receiver ? invoke.Arguments.Concat(AddressDependencies(body, receiver)) : invoke.Arguments,
			MirConstruct construct => construct.Arguments.Concat(AddressDependencies(body, construct.Destination)),
			MirBeginConstructorReplacement begin => begin.Arguments.Concat(AddressDependencies(body, begin.Destination)),
			MirConstructInto construct => construct.Arguments.Concat(AddressDependencies(body, construct.Destination)),
			MirBorrow borrow => AddressDependencies(body, borrow.Place).Concat(borrow.ConflictingLoans),
			MirQualifyReference qualify => [qualify.Operand],
			MirDereferenceAddress dereference => [dereference.Reference],
			MirRebindReference rebind => AddressDependencies(body, rebind.Slot).Append(rebind.Value),
			MirFieldAddress field => AddressDependencies(body, field.Receiver),
			MirPayloadAddress payload => AddressDependencies(body, payload.Receiver),
			MirIndexAddress index => AddressDependencies(body, index.Receiver).Append(index.Index),
			MirStructValue structure => structure.Fields.Select(field => field.Value),
			MirArrayValue array => array.Elements,
			MirTaggedValue { Payload: { } payload } => [payload],
			MirStageMove move => AddressDependencies(body, move.Source),
			MirIsLive query => AddressDependencies(body, query.Array).Append(query.Index),
			MirBeginReplacement begin => AddressDependencies(body, begin.Destination).Append(begin.Staged),
			MirDestroyOld destroy => AddressDependencies(body, destroy.Destination),
			MirInstallReplacement install => AddressDependencies(body, install.Destination).Append(install.Staged),
			MirPublishReplacement publish => AddressDependencies(body, publish.Destination),
			MirDiscardOwner discard => [discard.Value],
			MirSliceView slice => AddressDependencies(body, slice.Array),
			MirSliceLength length => [length.Slice],
			MirStringLength length => [length.Value],
			MirSliceAddress slice => [slice.Slice, slice.Index, slice.Length],
			MirHeapReserve { Count: { } count } => [count],
			MirHeapInitializeField field => AddressDependencies(body, field.Allocation).Append(field.Value),
			MirHeapInitializeElements elements => AddressDependencies(body, elements.Allocation),
			MirHeapPublish publish => AddressDependencies(body, publish.Allocation),
			MirAllocationSucceeded succeeded => AddressDependencies(body, succeeded.Allocation),
			MirAllocationErrorCode error => AddressDependencies(body, error.Allocation),
			MirRead read => AddressDependencies(body, read.Place),
			MirInitialize initialize => [initialize.Value],
			MirStore store => AddressDependencies(body, store.Place).Append(store.Value),
			MirOwnedExternalStore externalStore => AddressDependencies(body, externalStore.Place).Append(externalStore.Value),
			MirFinallyActivate or MirTakeDeferOwner or MirIntegerConstant or MirBooleanConstant or MirFloatingConstant
				or MirBlockParameter or MirCleanupValue or MirEnumConstant or MirResultValue or MirTypeDescriptor
				or MirStringConstant or MirRawNull or MirFunctionDelegate or MirNativeFunctionAddress or MirFormatSink
				or MirFormatText or MirFormatStringFinish or MirCharacterConstant or MirDefaultConstant or MirFormDefault or MirConstructionAddress
				or MirLocalAddress or MirDeferCaptureAddress or MirGlobalAddress or MirTaggedValue or MirHeapReserve
				or MirStorageBegin => [],
			_ => throw new InvalidOperationException("Unclassified MIR value uses.")
		};
	}

	/// <summary>
	/// Direct place operands, without recursively expanding their evaluated
	/// value dependencies. A descriptor slot can be read without publishing
	/// its address; consumers needing that distinction use both operand sets.
	/// </summary>
	internal static IEnumerable<MirPlaceId> Places(MirInstruction instruction)
	{
		return instruction switch
		{
			MirStringView view => [view.Storage],
			MirRawAddress address => [address.Place],
			MirRawUnionAddress address => [address.Receiver],
			MirIteratorInvoke invoke => [invoke.Receiver],
			MirInvoke { Receiver: { } receiver } => [receiver],
			MirConstruct construct => [construct.Destination],
			MirBeginConstructorReplacement begin => [begin.Destination],
			MirConstructInto construct => [construct.Destination],
			MirBorrow borrow => [borrow.Place],
			MirRebindReference rebind => [rebind.Slot],
			MirFieldAddress field => [field.Receiver],
			MirPayloadAddress payload => [payload.Receiver],
			MirIndexAddress index => [index.Receiver],
			MirStageMove move => [move.Source],
			MirIsLive query => [query.Array],
			MirBeginReplacement begin => [begin.Destination],
			MirDestroyOld destroy => [destroy.Destination],
			MirInstallReplacement install => [install.Destination],
			MirPublishReplacement publish => [publish.Destination],
			MirSliceView view => [view.Array],
			MirHeapInitializeField field => [field.Allocation],
			MirHeapInitializeElements elements => [elements.Allocation],
			MirHeapPublish publish => [publish.Allocation],
			MirAllocationSucceeded succeeded => [succeeded.Allocation],
			MirAllocationErrorCode error => [error.Allocation],
			MirRead read => [read.Place],
			MirStore store => [store.Place],
			MirOwnedExternalStore externalStore => [externalStore.Place],
			MirDeferRegister or MirFinallyActivate or MirTakeDeferOwner or MirIntegerConstant or MirBooleanConstant
				or MirFloatingConstant or MirBlockParameter or MirCleanupValue or MirEnumConstant or MirEnumUnary
				or MirEnumBinary or MirEnumTest or MirResultValue or MirResultPayload or MirTypeDescriptor or MirStringConstant
				or MirStringComparison or MirStringConcatenation or MirStringLength or MirStringClone or MirStringAsCString
				or MirStringAsUtf8Pointer or MirStringTryAsCString or MirStringByteView or MirStringScalarAt
				or MirStringByteLength or MirStringScalarAtOffset or MirStringScalarWidthAt or MirRawNull or MirRawCast or MirRawBinary or MirRawDereference or MirRawIndex
				or MirRawUnionValue or MirNativeInvoke or MirBoundMethodDelegate or MirLambda or MirDelegateInvoke
				or MirIntrinsic or MirFormatPart or MirFormatSink or MirFormatText or MirFormatStringFinish or MirInlineAsm or MirIntegerConvert
				or MirFloatingConvert or MirScalarUnary or MirScalarBinary or MirOptionPayload or MirVariantTest
				or MirPatternPayload or MirValueField or MirOptionalInvoke or MirInvoke or MirQualifyReference
				or MirDereferenceAddress or MirStructValue or MirArrayValue or MirTaggedValue or MirDiscardOwner
				or MirSliceLength or MirSliceAddress or MirHeapReserve or MirInitialize or MirStorageBegin
				or MirCharacterConstant or MirDefaultConstant or MirFormDefault or MirConstructionAddress
				or MirLocalAddress or MirDeferCaptureAddress or MirGlobalAddress or MirFunctionDelegate or MirNativeFunctionAddress => [],
			_ => throw new InvalidOperationException("Unclassified MIR place uses.")
		};
	}

	/// <summary>
	/// Direct place operands at control-flow boundaries.
	/// </summary>
	internal static IEnumerable<MirPlaceId> Places(MirTerminator terminator)
	{
		return terminator switch
		{
			MirLiveBranch live => [live.Place],
			MirIndexConflictBranch conflict => [conflict.Place],
			MirArrayIterationBranch iteration => [iteration.Array],
			MirReturn returned => returned.TransferredBackings,
			MirBranch or MirResultBranch or MirEnterCleanup or MirBoundsBranch or MirIntegerBranch or MirFloatCastBranch
				or MirSliceBoundsBranch or MirSliceIterationBranch or MirSwitch or MirOptionBranch or MirGoto
				or MirDeferPending or MirDeferDispatch or MirResumeCleanup or MirTrap => [],
			_ => throw new InvalidOperationException("Unclassified MIR terminator place uses.")
		};
	}

	/// <summary>
	/// Values evaluated by the terminator itself. Edge arguments belong to
	/// individual feasible edges; a cleanup resume does not reuse the
	/// suspended ordinary value from its invocation.
	/// </summary>
	internal static IEnumerable<MirValueId> Values(MirBody body, MirTerminator terminator)
	{
		return terminator switch
		{
			MirBranch branch => [branch.Condition],
			MirResultBranch result => [result.Result],
			MirEnterCleanup { Staged: { } staged } => [staged],
			MirBoundsBranch bounds => [bounds.Index],
			MirLiveBranch live => AddressDependencies(body, live.Place),
			MirIndexConflictBranch conflict => AddressDependencies(body, conflict.Place).Concat(conflict.ConflictingLoans),
			MirIntegerBranch integer => [integer.Left, integer.Right],
			MirFloatCastBranch cast => [cast.Operand],
			MirSliceBoundsBranch bounds => [bounds.Slice, bounds.Index, bounds.Length],
			MirSliceIterationBranch iteration => [iteration.Slice, iteration.Index, iteration.Length],
			MirArrayIterationBranch iteration => AddressDependencies(body, iteration.Array).Append(iteration.Index),
			MirSwitch dispatch => [dispatch.Subject],
			MirOptionBranch option => [option.Option],
			MirReturn { Value: { } value } => [value],
			MirGoto or MirEnterCleanup or MirDeferPending or MirDeferDispatch or MirResumeCleanup or MirTrap or MirReturn => [],
			_ => throw new InvalidOperationException("Unclassified MIR terminator uses.")
		};
	}

	/// <summary>
	/// A computed address can retain its original evaluated reference or
	/// index after another expression is evaluated. A reservation count is
	/// only used when allocating, not each time its result is addressed.
	/// </summary>
	private static IEnumerable<MirValueId> AddressDependencies(MirBody body, MirPlaceId place)
	{
		var instruction = body.Blocks[place.Block.Ordinal].Instructions[place.Ordinal];

		return instruction switch
		{
			MirDereferenceAddress dereference => [dereference.Reference],
			MirRawDereference dereference => [dereference.Pointer],
			MirRawIndex index => [index.Pointer, index.Index],
			MirSliceAddress slice => [slice.Slice, slice.Index, slice.Length],
			MirIndexAddress index => AddressDependencies(body, index.Receiver).Append(index.Index),
			MirFieldAddress field => AddressDependencies(body, field.Receiver),
			MirRawUnionAddress field => AddressDependencies(body, field.Receiver),
			MirPayloadAddress payload => AddressDependencies(body, payload.Receiver),
			MirLocalAddress or MirDeferCaptureAddress or MirGlobalAddress or MirConstructionAddress or MirHeapReserve => [],
			_ => throw new InvalidOperationException("Unclassified MIR address dependencies.")
		};
	}

	/// <summary>
	/// Every owning input of these operations transfers exactly once.
	/// Scalar operands pass through unchanged; branch discriminators and
	/// replacement preparation merely inspect the still-live temporary.
	/// </summary>
	internal static IEnumerable<MirValueId> Consumed(MirInstruction instruction)
	{
		return instruction switch
		{
			MirDeferRegister register => register.Snapshots.Select(snapshot => snapshot.Value),
			MirInitialize initialize => [initialize.Value],
			MirStore store => [store.Value],
			MirOwnedExternalStore externalStore => [externalStore.Value],
			MirInstallReplacement install => [install.Staged],
			MirConstruct construct => construct.Arguments,
			MirConstructInto construct => construct.Arguments,
			MirDiscardOwner discard => [discard.Value],
			MirStructValue structure => structure.Fields.Select(field => field.Value),
			MirArrayValue array => array.Elements,
			MirTaggedValue { Payload: { } payload } => [payload],
			MirResultValue { Payload: { } payload } => [payload],
			MirResultPayload payload => [payload.Result],
			MirOptionPayload payload => [payload.Option],
			MirInvoke invoke => invoke.Arguments,
			MirDelegateInvoke invoke => invoke.Arguments,
			MirNativeInvoke invoke => invoke.Arguments,
			MirOptionalInvoke invoke => invoke.Arguments,
			MirIntrinsic intrinsic => intrinsic.Arguments,
			_ => []
		};
	}
}
