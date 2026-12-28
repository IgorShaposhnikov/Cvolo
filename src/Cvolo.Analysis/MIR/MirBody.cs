using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Identity of one immutable graph. A new lowering or graph rewrite cannot
/// reuse the old revision, even when it retains the same bound body.
/// </summary>
internal sealed class MirGraphRevision
{
	private static long _nextIdentity;

	/// <summary>
	/// Monotone process-local identity used only to stamp analysis
	/// dependencies; revision equality itself remains reference equality.
	/// </summary>
	internal long Identity { get; } = System.Threading.Interlocked.Increment(ref _nextIdentity);
}

/// <summary>
/// Identifies one basic block within its exact immutable graph revision.
/// </summary>
internal readonly record struct MirBlockId(MirGraphRevision Revision, int Ordinal);

/// <summary>
/// Identifies one evaluated value by its producing block and instruction ordinal.
/// </summary>
internal readonly record struct MirValueId(MirBlockId Block, int Ordinal);

/// <summary>
/// Identifies one evaluated place by its defining block and instruction ordinal.
/// </summary>
internal readonly record struct MirPlaceId(MirBlockId Block, int Ordinal);

/// <summary>
/// Lexical identities are retained from HIR; graph operands and edges
/// instead belong to the exact MIR revision.
/// </summary>
internal sealed record MirScope(HirRegionId Id, HirRegionId? Parent, HirOrigin Origin)
{
	/// <summary>
	/// Ordered symbolic destruction obligations. Actual live children and
	/// flags must be determined on the incoming edge by ownership analysis.
	/// </summary>
	internal ImmutableArray<HirLocalId> OwnedCleanup { get; init; } = [];

	/// <summary>
	/// Marks a scope that authorizes unsafe lexical operations within it.
	/// </summary>
	internal bool IsUnsafe { get; init; }
}

/// <summary>
/// One normalized cleanup body shared by its actual invocation routes.
/// A registration identifies a defer; a null registration identifies finally.
/// </summary>
internal sealed record MirCleanupAction(HirRegionId Scope, MirBlockId Entry, HirOperationId? Registration, HirOrigin Origin)
{
	/// <summary>
	/// A capture-free registration that may execute zero or many times
	/// in one owner activation. Only the sole action of that owner may
	/// use a count rather than an ordered registration stack.
	/// </summary>
	internal bool IsCounted { get; init; }

	/// <summary>
	/// The owner uses a common ordered stack of registrations.
	/// Each execution pushes this action identity and its evaluated snapshots.
	/// </summary>
	internal bool IsStacked { get; init; }
}

/// <summary>
/// Base kind for non-value operations and control actions in a MIR body.
/// </summary>
internal abstract record MirInstruction(HirOrigin Origin);

/// <summary>
/// Activates finally on entry to its enclosing try control scope. This
/// obligation survives ordinary Result dispatch into any matching catch.
/// </summary>

/// <summary>
/// Activates finally on entry to its enclosing try control scope.
/// </summary>
internal sealed record MirFinallyActivate(HirOrigin Origin, HirRegionId Action) : MirInstruction(Origin);

/// <summary>
/// Activates the deferred action of the selected lexical owner.
/// Snapshots are evaluated operands copied or transferred into this
/// particular activation. Legacy lexical captures without explicit
/// transport retain their existing storage contract.
/// </summary>
internal sealed record MirDeferRegister(HirOrigin Origin, HirOperationId Registration, HirRegionId Action,
	ImmutableArray<HirLocalId> Captures) : MirInstruction(Origin)
{
	/// <summary>
	/// Evaluated registration-time snapshots carried by this activation.
	/// </summary>
	internal ImmutableArray<MirDeferSnapshot> Snapshots { get; init; } = [];
}

/// <summary>
/// Associates a capture identity with the actual registration-time value.
/// An owning snapshot additionally identifies its invocation-local owner.
/// </summary>
internal sealed record MirDeferSnapshot(HirLocalId Local, MirValueId Value)
{
	/// <summary>
	/// Invocation-local destination that receives an owning snapshot.
	/// </summary>
	internal HirLocalId? Destination { get; init; }

	/// <summary>
	/// Runtime field-state slots in declaration preorder, transported with
	/// this activation rather than inferred from its payload.
	/// </summary>
	internal int FieldStateCount { get; init; }
}

/// <summary>
/// Extracts a single owning snapshot from the current popped invocation.
/// The value must initialize its corresponding action-local storage.
/// </summary>
internal sealed record MirTakeDeferOwner(HirOrigin Origin, TypeIdentity Type, HirRegionId Action, HirLocalId Source) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// The same field-state domain as the registering snapshot.
	/// </summary>
	internal int FieldStateCount { get; init; }
}

/// <summary>
/// The instruction ordinal identifies its evaluated result. The initial
/// graph permits uses of dominating definitions and typed edge arguments.
/// A void invocation has no usable result.
/// </summary>
internal abstract record MirValueInstruction(HirOrigin Origin, TypeIdentity Type) : MirInstruction(Origin);

/// <summary>
/// Base kind for address-producing instructions with explicit writability.
/// </summary>
internal abstract record MirPlaceInstruction(HirOrigin Origin, TypeIdentity Type, bool IsWritable) : MirInstruction(Origin);

/// <summary>
/// Produces an unsigned integer constant of the declared type.
/// </summary>
internal sealed record MirIntegerConstant(HirOrigin Origin, TypeIdentity Type, ulong Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// Produces a Boolean constant of the declared type.
/// </summary>
internal sealed record MirBooleanConstant(HirOrigin Origin, TypeIdentity Type, bool Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// Produces a floating constant from its exact stored bit pattern.
/// </summary>
internal sealed record MirFloatingConstant(HirOrigin Origin, TypeIdentity Type, ulong Bits) : MirValueInstruction(Origin, Type);

/// <summary>
/// A typed merge value is supplied by every incoming edge. It is never
/// initialized with a synthesized default.
/// </summary>
internal sealed record MirBlockParameter(HirOrigin Origin, TypeIdentity Type) : MirValueInstruction(Origin, Type);

/// <summary>
/// Recovers the actual staged operand on the unique continuation selected
/// by a cleanup resume. No ordinary value is manufactured for unstaged routes.
/// </summary>
internal sealed record MirCleanupValue(HirOrigin Origin, TypeIdentity Type, MirBlockId Invocation) : MirValueInstruction(Origin, Type);

/// <summary>
/// Produces a declared enum variant value.
/// </summary>
internal sealed record MirEnumConstant(HirOrigin Origin, TypeIdentity Type, int VariantOrdinal) : MirValueInstruction(Origin, Type);

/// <summary>
/// Retains the nominal conversion contract, including the checked
/// integer-to-enum conversion's Option result and declaration mask.
/// </summary>
internal sealed record MirEnumUnary(HirOrigin Origin, TypeIdentity Type, EnumUnaryKind Kind, TypeIdentity Enum,
	TypeIdentity SourceType, MirValueId Operand, long Mask) : MirValueInstruction(Origin, Type);

/// <summary>
/// Applies the selected binary operator to enum operands.
/// </summary>
internal sealed record MirEnumBinary(HirOrigin Origin, TypeIdentity Type, TypeIdentity Enum, string Operator,
	BuiltinBinaryOperatorKind Builtin, MirValueId Left, MirValueId Right) : MirValueInstruction(Origin, Type);

/// <summary>
/// Tests whether an enum operand matches the selected variant ordinal.
/// </summary>
internal sealed record MirEnumTest(HirOrigin Origin, MirValueId Operand, int VariantOrdinal) : MirValueInstruction(Origin, TypeSymbol.Bool.Identity);

/// <summary>
/// Forms a typed Result value with the selected tag and optional payload.
/// </summary>
internal sealed record MirResultValue(HirOrigin Origin, TypeIdentity Type, int VariantOrdinal, MirValueId? Payload) : MirValueInstruction(Origin, Type);

/// <summary>
/// Reads only the active alternative established by the incoming Result
/// branch for this exact value. If the Result owns resources, extracting
/// its active payload consumes the container and transfers responsibility.
/// </summary>
internal sealed record MirResultPayload(HirOrigin Origin, TypeIdentity Type, MirValueId Result, int VariantOrdinal) : MirValueInstruction(Origin, Type);

/// <summary>
/// Static string data and borrowed character-storage views are distinct.
/// Equality retains the selected address comparison contract.
/// </summary>
internal sealed record MirTypeDescriptor(HirOrigin Origin, TypeIdentity Type, TypeIdentity Subject, string Name, uint NameId) : MirValueInstruction(Origin, Type);

/// <summary>
/// Produces a static string constant.
/// </summary>
internal sealed record MirStringConstant(HirOrigin Origin, TypeIdentity Type, string Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// Forms a borrowed view over string storage with the selected conversion.
/// </summary>
internal sealed record MirStringView(HirOrigin Origin, TypeIdentity Type, MirPlaceId Storage, CallArgumentConversionKind Kind) : MirValueInstruction(Origin, Type);

/// <summary>
/// Compares two string operands with the selected operator.
/// </summary>
internal sealed record MirStringComparison(HirOrigin Origin, string Operator, MirValueId Left, MirValueId Right) : MirValueInstruction(Origin, TypeSymbol.Bool.Identity);

/// <summary>
/// Concatenates two string values into a new owned string.
/// </summary>
internal sealed record MirStringConcatenation(HirOrigin Origin, MirValueId Left, MirValueId Right) : MirValueInstruction(Origin, TypeSymbol.String.Identity);

/// <summary>
/// Reads the encoded length of a string value.
/// </summary>
internal sealed record MirStringLength(HirOrigin Origin, MirValueId Value) : MirValueInstruction(Origin, TypeSymbol.Int.Identity);

/// <summary>
/// Copies a string value into newly owned storage.
/// </summary>
internal sealed record MirStringClone(HirOrigin Origin, MirValueId Value) : MirValueInstruction(Origin, TypeSymbol.String.Identity);

/// <summary>
/// Borrows a string as a C string with the declared pointer type.
/// </summary>
internal sealed record MirStringAsCString(HirOrigin Origin, TypeIdentity Type, MirValueId Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// Borrows a string as a UTF-8 pointer with the declared pointer type.
/// </summary>
internal sealed record MirStringAsUtf8Pointer(HirOrigin Origin, TypeIdentity Type, MirValueId Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// Attempts to form a C string and reports absence through the Result.
/// </summary>
internal sealed record MirStringTryAsCString(HirOrigin Origin, TypeIdentity Type, MirValueId Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// Forms a borrowed byte view of a string with the selected character mode.
/// </summary>
internal sealed record MirStringByteView(HirOrigin Origin, TypeIdentity Type, MirValueId Value, bool AsNChar) : MirValueInstruction(Origin, Type);

/// <summary>
/// Reads one character scalar at the evaluated string index.
/// </summary>
internal sealed record MirStringScalarAt(HirOrigin Origin, MirValueId Value, MirValueId Index) : MirValueInstruction(Origin, TypeSymbol.Char.Identity);

/// <summary>
/// UTF-8 byte length of a string value. Sequential character iteration uses
/// the byte cursor bound so each encoded scalar is decoded at most once.
/// </summary>
internal sealed record MirStringByteLength(HirOrigin Origin, MirValueId Value) : MirValueInstruction(Origin, TypeSymbol.Int.Identity);

/// <summary>
/// Decodes the Unicode scalar beginning at a validated UTF-8 byte offset.
/// </summary>
internal sealed record MirStringScalarAtOffset(HirOrigin Origin, MirValueId Value, MirValueId Offset) : MirValueInstruction(Origin, TypeSymbol.Char.Identity);

/// <summary>
/// Encoded UTF-8 byte width of the scalar beginning at a validated byte offset.
/// </summary>
internal sealed record MirStringScalarWidthAt(HirOrigin Origin, MirValueId Value, MirValueId Offset) : MirValueInstruction(Origin, TypeSymbol.Int.Identity);

/// <summary>
/// Raw operations retain their source operand types and ordering. They do
/// not establish a safe loan or imply bounds or null checks.
/// </summary>

/// <summary>
/// Produces a null raw pointer of the declared pointer type.
/// </summary>
internal sealed record MirRawNull(HirOrigin Origin, TypeIdentity Type) : MirValueInstruction(Origin, Type);

/// <summary>
/// Forms a raw address from the evaluated place without a safe loan.
/// </summary>
internal sealed record MirRawAddress(HirOrigin Origin, TypeIdentity Type, MirPlaceId Place) : MirValueInstruction(Origin, Type);

/// <summary>
/// Reinterprets or converts a value with the selected raw cast kind.
/// </summary>
internal sealed record MirRawCast(HirOrigin Origin, TypeIdentity Type, TypeIdentity SourceType, MirValueId Operand, HirRawCastKind Kind) : MirValueInstruction(Origin, Type);

/// <summary>
/// Applies a raw binary operation to pointer or integer operands.
/// </summary>
internal sealed record MirRawBinary(HirOrigin Origin, TypeIdentity Type, TypeIdentity PointerType, string Operator,
	BuiltinBinaryOperatorKind Builtin, MirValueId Left, MirValueId Right) : MirValueInstruction(Origin, Type);

/// <summary>
/// Dereferences a raw pointer into a writable place without bounds or lifetime checks.
/// </summary>
internal sealed record MirRawDereference(HirOrigin Origin, TypeIdentity Type, MirValueId Pointer) : MirPlaceInstruction(Origin, Type, true);

/// <summary>
/// Indexes a raw pointer into a writable place without bounds checks.
/// </summary>
internal sealed record MirRawIndex(HirOrigin Origin, TypeIdentity Type, MirValueId Pointer, MirValueId Index) : MirPlaceInstruction(Origin, Type, true);

/// <summary>
/// Addresses a raw union field through its evaluated receiver.
/// </summary>
internal sealed record MirRawUnionAddress(HirOrigin Origin, TypeIdentity Type, bool IsWritable, MirPlaceId Receiver, int FieldOrdinal) : MirPlaceInstruction(Origin, Type, IsWritable);

/// <summary>
/// Reads a raw union field value with the selected field ordinal.
/// </summary>
internal sealed record MirRawUnionValue(HirOrigin Origin, TypeIdentity Type, int FieldOrdinal, MirValueId Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// Native transport is the selected ABI, including the physical promotions
/// of variadic operands. No hidden backend arguments enter this vector.
/// </summary>
internal sealed record MirNativeInvoke(HirOrigin Origin, TypeIdentity Type, HirCallSelection Selection,
	AbiSignatureIdentity Abi, ImmutableArray<MirValueId> Arguments, ImmutableArray<AbiScalarConversion> VariadicConversions) : MirValueInstruction(Origin, Type);

/// <summary>
/// Delegate formation retains an independently lowered callable body,
/// not an embedded executable HIR or a physical code address. The callable
/// descriptor fixes the safe uniform context contract explicitly.
/// </summary>

/// <summary>
/// Forms a context-free function delegate over an independently lowered thunk.
/// </summary>
internal sealed record MirFunctionDelegate(HirOrigin Origin, TypeIdentity Type, HirSignature Target, MirBody Thunk) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Prepared callable ABI descriptor shared by the delegate transport.
	/// </summary>
	internal MirCallableAbiDescriptor? CallableAbi { get; init; }
}

/// <summary>
/// Forms a delegate that binds a receiver to the target method.
/// </summary>
internal sealed record MirBoundMethodDelegate(HirOrigin Origin, TypeIdentity Type, HirSignature Target, MirValueId Receiver, MirBody Thunk) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Prepared callable ABI descriptor shared by the delegate transport.
	/// </summary>
	internal MirCallableAbiDescriptor? CallableAbi { get; init; }

	/// <summary>
	/// Prepared receiver passing plan for the bound method invocation.
	/// </summary>
	internal MirDelegateReceiverPlan? ReceiverPlan { get; init; }
}

/// <summary>
/// Forms a closure delegate from its lowered implementation and captured values.
/// </summary>
internal sealed record MirLambda(HirOrigin Origin, TypeIdentity Type, MirBody Implementation, ImmutableArray<MirValueId> Captures) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Prepared callable ABI descriptor shared by the delegate transport.
	/// </summary>
	internal MirCallableAbiDescriptor? CallableAbi { get; init; }

	/// <summary>
	/// Prepared environment layout for the closure captures.
	/// </summary>
	internal MirDelegateEnvironmentPlan? Environment { get; init; }
}

/// <summary>
/// Takes the address of a native target using its selected ABI identity.
/// </summary>
internal sealed record MirNativeFunctionAddress(HirOrigin Origin, TypeIdentity Type, HirSignature Target, AbiSignatureIdentity Abi) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Prepared callable ABI descriptor shared by the function address.
	/// </summary>
	internal MirCallableAbiDescriptor? CallableAbi { get; init; }
}

/// <summary>
/// The callable value is evaluated before the effective arguments.
/// Safe and native transports are distinct; only the native form has
/// an ABI identity and neither invents hidden source parameters.
/// </summary>

/// <summary>
/// Invokes an evaluated delegate value with its effective argument vector.
/// </summary>
internal sealed record MirDelegateInvoke(HirOrigin Origin, TypeIdentity Type, HirCallSelection Selection, MirValueId Callable,
	ImmutableArray<MirValueId> Arguments, AbiSignatureIdentity? NativeAbi) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Prepared callable ABI descriptor for the evaluated delegate.
	/// </summary>
	internal MirCallableAbiDescriptor? CallableAbi { get; init; }
}

/// <summary>
/// A closed intrinsic selection with evaluated source operands, not an
/// arbitrary backend symbol or an emitter-selected source operation.
/// </summary>
internal sealed record MirIntrinsic(HirOrigin Origin, TypeIdentity Type, HirCallSelection Selection,
	ImmutableArray<MirValueId> Arguments) : MirValueInstruction(Origin, Type);

/// <summary>
/// Identifies one formatting sink by its defining block and instruction ordinal.
/// </summary>
internal readonly record struct MirFormatSinkId(MirBlockId Block, int Ordinal);

/// <summary>
/// Resolves a lexical formatter or a fresh stdout sink once. Sink identity
/// is separate from ordinary values and is never copied into a source slot.
/// </summary>
internal sealed record MirFormatSink(HirOrigin Origin, FormattingContextKind Context, HirLocalId? Receiver) : MirInstruction(Origin);

/// <summary>
/// Writes a literal text segment to the selected formatting sink.
/// </summary>
internal sealed record MirFormatText(HirOrigin Origin, MirFormatSinkId Sink, string Text) : MirInstruction(Origin);

/// <summary>
/// One leaf formatting operation. Tagged alternatives are expanded into
/// CFG before this operation; no inactive payload is read by a leaf.
/// </summary>
internal sealed record MirFormatPart(HirOrigin Origin, MirFormatSinkId Sink, MirValueId Value, HirFormattingPlan Selection) : MirInstruction(Origin);

/// <summary>
/// Publishes the growable interpolation sink as one immutable UTF-8 string.
/// The sink must dominate this instruction and belong to the interpolation
/// context; the published value owns its backing storage.
/// </summary>
internal sealed record MirFormatStringFinish(HirOrigin Origin, TypeIdentity Type, MirFormatSinkId Sink) : MirValueInstruction(Origin, Type);

/// <summary>
/// Binds one inline assembly operand to its constraint, type, and optional value or output slot.
/// </summary>
internal sealed record MirAsmOperand(string? Name, string Constraint, TypeIdentity Type, MirValueId? Input, HirLocalId? Output);

/// <summary>
/// Inline assembly retains the written operands and conservative memory
/// effects. The output slot is a typing contract, not an implicit store.
/// </summary>
internal sealed record MirInlineAsm(HirOrigin Origin, TypeIdentity Type, string Template,
	ImmutableArray<MirAsmOperand> Operands, ImmutableArray<string> Clobbers, AsmOptions Options) : MirValueInstruction(Origin, Type);

/// <summary>
/// Produces an integer code point constant of the declared character type.
/// </summary>
internal sealed record MirCharacterConstant(HirOrigin Origin, TypeIdentity Type, int Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// Produces a checked default argument value with its bound domain kind.
/// </summary>
internal sealed record MirDefaultConstant(HirOrigin Origin, TypeIdentity Type, BoundDefaultArgument Value) : MirValueInstruction(Origin, Type);

/// <summary>
/// A source-selected logical default recipe, never an invented value at
/// a CFG join or an arbitrary zeroed storage image.
/// </summary>
internal sealed record MirFormDefault(HirOrigin Origin, TypeIdentity Type, FormationContextKind Formation) : MirValueInstruction(Origin, Type);

/// <summary>
/// Converts an integer operand to the declared target type.
/// </summary>
internal sealed record MirIntegerConvert(HirOrigin Origin, TypeIdentity Type, TypeIdentity SourceType, MirValueId Operand) : MirValueInstruction(Origin, Type);

/// <summary>
/// Converts a floating operand with the selected numeric conversion kind.
/// </summary>
internal sealed record MirFloatingConvert(HirOrigin Origin, TypeIdentity Type, TypeIdentity SourceType, MirValueId Operand,
	BinaryNumericConversionKind Kind) : MirValueInstruction(Origin, Type);

/// <summary>
/// Applies a selected scalar unary operation to one operand.
/// </summary>
internal sealed record MirScalarUnary(HirOrigin Origin, TypeIdentity Type, ResolvedScalarUnary Selection, MirValueId Operand) : MirValueInstruction(Origin, Type);

/// <summary>
/// Applies a scalar binary operator with the captured edge checks.
/// </summary>
internal sealed record MirScalarBinary(HirOrigin Origin, TypeIdentity Type, TypeIdentity OperationType, string Operator,
	BuiltinBinaryOperatorKind Builtin, MirValueId Left, MirValueId Right, bool UseUnsignedIntegerSemantics) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Integer overflow and range checks required for this binary operation.
	/// </summary>
	internal HirIntegerEdgeChecks EdgeChecks { get; init; }
}

/// <summary>
/// Active Some extraction is distinct from copying or reading an
/// inactive tagged payload. For an owning Option it consumes the holder.
/// </summary>
internal sealed record MirOptionPayload(HirOrigin Origin, TypeIdentity Type, MirValueId Option) : MirValueInstruction(Origin, Type);

/// <summary>
/// Tests whether a tagged operand carries the selected variant ordinal.
/// </summary>
internal sealed record MirVariantTest(HirOrigin Origin, MirValueId Operand, int VariantOrdinal) : MirValueInstruction(Origin, TypeSymbol.Bool.Identity);

/// <summary>
/// Matched-edge promotion copies a non-owning value, borrows a referenced
/// payload, or retains the inner loan of an NPO. It never moves an owner.
/// </summary>
internal sealed record MirPatternPayload(HirOrigin Origin, TypeIdentity Type, MirValueId Subject, TypeIdentity Owner, int VariantOrdinal) : MirValueInstruction(Origin, Type);

/// <summary>
/// Projects a field of a detached copyable aggregate without forming a
/// writable place or pretending that the temporary is source storage.
/// </summary>
internal sealed record MirValueField(HirOrigin Origin, TypeIdentity Type, MirValueId Receiver, int FieldOrdinal) : MirValueInstruction(Origin, Type);

/// <summary>
/// Calls the actual optional member on the Some payload. A detached
/// value supplies temporary storage; NPO supplies its existing loan.
/// The selected readonly receiver precedes all lazy arguments.
/// </summary>
internal sealed record MirOptionalInvoke(HirOrigin Origin, TypeIdentity Type, HirSignature Signature,
	MirValueId Receiver, ImmutableArray<MirValueId> Arguments) : MirValueInstruction(Origin, Type);

/// <summary>
/// Selects which structural iterator member an iterator instruction invokes.
/// </summary>
internal enum MirIteratorPhase
{
	/// <summary>
	/// Obtains the fresh enumerator for the current loop activation.
	/// </summary>
	GetEnumerator,

	/// <summary>
	/// Advances the current enumerator to its next element.
	/// </summary>
	MoveNext,

	/// <summary>
	/// Reads the current element of the active enumerator.
	/// </summary>
	Current
}

/// <summary>
/// Invokes one of the three selected structural iterator members with
/// its actual captured receiver. The full selection ties Current and
/// MoveNext to the same hidden loop-lifetime iterator slot.
/// </summary>
internal sealed record MirIteratorInvoke(HirOrigin Origin, TypeIdentity Type, HirEnumeratorSelection Selection,
	MirIteratorPhase Phase, MirPlaceId Receiver, HirLocalId Iterator) : MirValueInstruction(Origin, Type);

/// <summary>
/// Invocation retains the exact selected target and effective argument
/// contract. Operands are evaluated values, not source expressions.
/// </summary>
internal sealed record MirInvoke(HirOrigin Origin, TypeIdentity Type, HirCallSelection Selection,
	ImmutableArray<MirValueId> Arguments) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Evaluated receiver place for an instance invocation.
	/// </summary>
	internal MirPlaceId? Receiver { get; init; }
}

/// <summary>
/// A fresh logical construction destination is reserved before evaluating
/// arguments. It cannot be read or borrowed as an ordinary initialized place.
/// </summary>
internal sealed record MirConstructionAddress(HirOrigin Origin, TypeIdentity Type) : MirPlaceInstruction(Origin, Type, true);

/// <summary>
/// Constructs a fresh value into the reserved destination.
/// </summary>
internal sealed record MirConstruct(HirOrigin Origin, TypeIdentity Type, MirPlaceId Destination, HirCallSelection Selection,
	ImmutableArray<MirValueId> Arguments) : MirValueInstruction(Origin, Type);

/// <summary>
/// In-place construction replacement stages the arguments before the old
/// owner is destroyed; the constructor executes only on the real destination.
/// </summary>
internal sealed record MirBeginConstructorReplacement(HirOrigin Origin, MirPlaceId Destination, HirCallSelection Selection,
	ImmutableArray<MirValueId> Arguments, DestinationOwnershipState PreviousState, DestinationCleanupPlan Cleanup,
	TypeIdentity? Destructor) : MirInstruction(Origin);

/// <summary>
/// Constructs a value directly into an existing destination place.
/// </summary>
internal sealed record MirConstructInto(HirOrigin Origin, MirPlaceId Destination, HirCallSelection Selection,
	ImmutableArray<MirValueId> Arguments) : MirInstruction(Origin);

/// <summary>
/// Address formation is distinct from reading the slot. StorageBegin and
/// Initialize are also distinct: a declaration need not initialize storage.
/// </summary>
internal sealed record MirLocalAddress(HirOrigin Origin, TypeIdentity Type, bool IsWritable, HirLocalId Local) : MirPlaceInstruction(Origin, Type, IsWritable);

/// <summary>
/// Readonly address of a scalar snapshot belonging to the current cleanup
/// invocation. The registration's lexical storage is not the backing of
/// this place. Its lifetime ends when the invocation completes.
/// </summary>
internal sealed record MirDeferCaptureAddress(HirOrigin Origin, TypeIdentity Type, HirRegionId Action, HirLocalId Local) : MirPlaceInstruction(Origin, Type, false);

/// <summary>
/// Addresses the selected internal global storage without resolving its
/// source name or copying the current value.
/// </summary>
internal sealed record MirGlobalAddress(HirOrigin Origin, TypeIdentity Type, bool IsWritable, TypeIdentity Global) : MirPlaceInstruction(Origin, Type, IsWritable);

/// <summary>
/// Safe reference operations retain the referent and capability. Actual
/// lifetime, alias and initialization validity remain flow obligations.
/// </summary>
internal sealed record MirBorrow(HirOrigin Origin, TypeIdentity Type, MirPlaceId Place, bool IsMutable) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Marks a borrow that captures the evaluated array index.
	/// </summary>
	internal bool CapturesIndex { get; init; }

	/// <summary>
	/// Earlier incompatible loans checked at this borrow site.
	/// </summary>
	internal ImmutableArray<MirValueId> ConflictingLoans { get; init; } = [];
}

/// <summary>
/// Qualifies a reference value to the declared target reference type.
/// </summary>
internal sealed record MirQualifyReference(HirOrigin Origin, TypeIdentity Type, TypeIdentity SourceType, MirValueId Operand) : MirValueInstruction(Origin, Type);

/// <summary>
/// Dereferences a checked reference into a place with explicit writability.
/// </summary>
internal sealed record MirDereferenceAddress(HirOrigin Origin, TypeIdentity Type, bool IsWritable, MirValueId Reference) : MirPlaceInstruction(Origin, Type, IsWritable);

/// <summary>
/// Rebinds a reference slot to a newly evaluated value.
/// </summary>
internal sealed record MirRebindReference(HirOrigin Origin, MirPlaceId Slot, MirValueId Value) : MirInstruction(Origin);

/// <summary>
/// Addresses a field of the evaluated receiver place.
/// </summary>
internal sealed record MirFieldAddress(HirOrigin Origin, TypeIdentity Type, bool IsWritable, MirPlaceId Receiver, int FieldOrdinal) : MirPlaceInstruction(Origin, Type, IsWritable);

/// <summary>
/// Logical projection of an existing active tagged payload. Its liveness
/// and active-variant obligations must be proved before final emission.
/// </summary>
internal sealed record MirPayloadAddress(HirOrigin Origin, TypeIdentity Type, bool IsWritable, MirPlaceId Receiver,
	int VariantOrdinal) : MirPlaceInstruction(Origin, Type, IsWritable);

/// <summary>
/// Addresses an array element within the captured extent.
/// </summary>
internal sealed record MirIndexAddress(HirOrigin Origin, TypeIdentity Type, bool IsWritable, MirPlaceId Receiver, MirValueId Index, int Extent) : MirPlaceInstruction(Origin, Type, IsWritable);

/// <summary>
/// Associates a field ordinal with the evaluated value of that field.
/// </summary>
internal readonly record struct MirFieldValue(int FieldOrdinal, MirValueId Value);

/// <summary>
/// Forms a struct value from its evaluated field values.
/// </summary>
internal sealed record MirStructValue(HirOrigin Origin, TypeIdentity Type, ImmutableArray<MirFieldValue> Fields) : MirValueInstruction(Origin, Type);

/// <summary>
/// Forms an array value from its evaluated element values.
/// </summary>
internal sealed record MirArrayValue(HirOrigin Origin, TypeIdentity Type, ImmutableArray<MirValueId> Elements) : MirValueInstruction(Origin, Type);

/// <summary>
/// Forms a tagged value with the selected variant and optional payload.
/// </summary>
internal sealed record MirTaggedValue(HirOrigin Origin, TypeIdentity Type, int VariantOrdinal, MirValueId? Payload) : MirValueInstruction(Origin, Type);

/// <summary>
/// Atomically transfers the exact source responsibility into a temporary
/// and invalidates source availability and drop state at extraction.
/// Runtime-selected moves consume the same guarded index as the address.
/// </summary>
internal sealed record MirStageMove(HirOrigin Origin, TypeIdentity Type, MirPlaceId Source, bool RuntimeSelected) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// A whole fixed-array move transfers actual logical slot state with
	/// its payload, not an implicit all-live aggregate load.
	/// </summary>
	internal OwnershipArrayStatePlan? ArrayState { get; init; }
}

/// <summary>
/// A nontrapping liveness query; an out-of-range index returns false.
/// It never reads the selected payload.
/// </summary>
internal sealed record MirIsLive(HirOrigin Origin, MirPlaceId Array, MirValueId Index, int Extent) : MirValueInstruction(Origin, TypeSymbol.Bool.Identity);

/// <summary>
/// Symbolic replacement transaction. The staged operand already owns its
/// value when BeginReplacement executes. DestroyOld carries the actual
/// selected cleanup contract for later analysis and elaboration, not an
/// unconditional destructor invocation or a proof of old liveness.
/// </summary>
internal sealed record MirBeginReplacement(HirOrigin Origin, MirPlaceId Destination, MirValueId Staged,
	DestinationOwnershipState? PreviousState, DestinationCleanupPlan Cleanup, TypeIdentity? Destructor) : MirInstruction(Origin);

/// <summary>
/// Destroys the previous destination owner during a replacement transaction.
/// </summary>
internal sealed record MirDestroyOld(HirOrigin Origin, MirPlaceId Destination) : MirInstruction(Origin)
{
	/// <summary>
	/// Elaborated cleanup operations bound to this destruction.
	/// </summary>
	internal ImmutableArray<MirBoundCleanupStep> Operations { get; init; } = [];
}

/// <summary>
/// Installs the staged value into the destination after old-owner destruction.
/// </summary>
internal sealed record MirInstallReplacement(HirOrigin Origin, MirPlaceId Destination, MirValueId Staged) : MirInstruction(Origin);

/// <summary>
/// Publishes the completed replacement at the destination.
/// </summary>
internal sealed record MirPublishReplacement(HirOrigin Origin, MirPlaceId Destination) : MirInstruction(Origin);

/// <summary>
/// Discharges a discarded temporary's actual remaining ownership. The
/// concrete drop sequence is determined by the later cleanup analysis.
/// </summary>
internal sealed record MirDiscardOwner(HirOrigin Origin, MirValueId Value) : MirInstruction(Origin)
{
	/// <summary>
	/// Elaborated cleanup operations bound to this discarded owner.
	/// </summary>
	internal ImmutableArray<MirBoundCleanupStep> Operations { get; init; } = [];
}

/// <summary>
/// A view carries existing backing storage and length, not an owning
/// array copy. Its provenance remains attached to the captured place.
/// </summary>
internal sealed record MirSliceView(HirOrigin Origin, TypeIdentity Type, MirPlaceId Array, int Extent) : MirValueInstruction(Origin, Type);

/// <summary>
/// Reads the captured length of a slice value.
/// </summary>
internal sealed record MirSliceLength(HirOrigin Origin, MirValueId Slice) : MirValueInstruction(Origin, TypeSymbol.Int.Identity);

/// <summary>
/// Addresses a slice element within the evaluated slice length.
/// </summary>
internal sealed record MirSliceAddress(HirOrigin Origin, TypeIdentity Type, MirValueId Slice, MirValueId Index, MirValueId Length)
	: MirPlaceInstruction(Origin, Type, true);

/// <summary>
/// Reserves backing storage under the existing heap policy. Object fields
/// are initialized in place after reservation; array counts are evaluated
/// once before allocation. This is not an ordinary usable address until
/// the declaration publishes the backing owner.
/// </summary>
internal sealed record MirHeapReserve(HirOrigin Origin, TypeIdentity Type, HirLocalId Local, HirHeapKind Kind,
	TypeIdentity AllocatedType, MirValueId? Count, MirAllocationDescriptor? Descriptor = null) : MirPlaceInstruction(Origin, Type, true);

/// <summary>
/// Initializes one field of a reserved heap object.
/// </summary>
internal sealed record MirHeapInitializeField(HirOrigin Origin, MirPlaceId Allocation, int FieldOrdinal, MirValueId Value) : MirInstruction(Origin);

/// <summary>
/// Publishes the reserved heap allocation as a live owner.
/// </summary>
internal sealed record MirHeapPublish(HirOrigin Origin, MirPlaceId Allocation) : MirInstruction(Origin);

/// <summary>
/// Initializes every allocated array element in place in logical order
/// using the admitted default formation. The element type must support
/// resource-free default formation; no raw byte fill is used as a T value.
/// </summary>
internal sealed record MirHeapInitializeElements(HirOrigin Origin, MirPlaceId Allocation, TypeIdentity ElementType)
	: MirInstruction(Origin);

/// <summary>
/// Reports whether the selected heap reservation acquired usable backing.
/// Sentinel and logically empty zero-count reservations succeed without a
/// provider call; hosted allocations succeed only on a non-null backing.
/// </summary>
internal sealed record MirAllocationSucceeded(HirOrigin Origin, TypeIdentity Type, MirPlaceId Allocation)
	: MirValueInstruction(Origin, Type);

/// <summary>
/// Stable allocation failure code for a completed fallible attempt. The
/// value is produced only on the failure successor and never invokes panic.
/// </summary>
internal sealed record MirAllocationErrorCode(HirOrigin Origin, TypeIdentity Type, MirPlaceId Allocation)
	: MirValueInstruction(Origin, Type);

/// <summary>
/// Reads the value stored at the evaluated place with optional borrow-only semantics.
/// </summary>
internal sealed record MirRead(HirOrigin Origin, TypeIdentity Type, MirPlaceId Place) : MirValueInstruction(Origin, Type)
{
	/// <summary>
	/// Marks a read that exists only to borrow an owned composite value for
	/// a read-only consumer such as formatting, not to copy its ownership.
	/// </summary>
	internal bool BorrowOnly { get; init; }
}

/// <summary>
/// Begins a new activation of the selected local storage.
/// </summary>
internal sealed record MirStorageBegin(HirOrigin Origin, HirLocalId Local) : MirInstruction(Origin);

/// <summary>
/// Initializes the selected local storage with an evaluated value.
/// </summary>
internal sealed record MirInitialize(HirOrigin Origin, HirLocalId Local, MirValueId Value) : MirInstruction(Origin);

/// <summary>
/// Stores an evaluated value into the selected place.
/// </summary>
internal sealed record MirStore(HirOrigin Origin, MirPlaceId Place, MirValueId Value) : MirInstruction(Origin);

/// <summary>
/// Transfers an owned value into writable storage reached through a borrowed
/// reference. The source value is consumed and the external destination becomes
/// responsible for its eventual cleanup.
/// </summary>
internal sealed record MirOwnedExternalStore(HirOrigin Origin, MirPlaceId Place, MirValueId Value) : MirInstruction(Origin);

/// <summary>
/// Every edge explicitly leaves and enters lexical scopes. Exit order is
/// inner to outer; entry order is outer to inner. These are structural
/// scope transitions, not proof of resource cleanup.
/// </summary>
internal sealed record MirEdge(MirBlockId Target, ImmutableArray<HirRegionId> ExitedScopes, ImmutableArray<HirRegionId> EnteredScopes)
{
	/// <summary>
	/// Evaluated arguments delivered to the target block parameters.
	/// </summary>
	internal ImmutableArray<MirValueId> Arguments { get; init; } = [];

	/// <summary>
	/// Elaborated cleanup operations executed along this edge.
	/// </summary>
	internal ImmutableArray<MirBoundCleanupStep> CleanupOperations { get; init; } = [];

	/// <summary>
	/// Identifies a direct normal completion of one lexical activation
	/// for the source backend adapter. Cleanup still belongs to this edge.
	/// </summary>
	internal HirRegionId? CompletedScope { get; init; }

	/// <summary>
	/// Explicit transfer boundary before entering the next cleanup group.
	/// The edge program remains the sole source of release obligations.
	/// </summary>
	internal MirCleanupBoundary? CleanupBoundary { get; init; }
}

/// <summary>
/// Revision-local identity of the entry into one explicit exit action.
/// </summary>
internal sealed record MirCleanupBoundary(HirOperationId Transfer, int Ordinal);

/// <summary>
/// Base kind for block terminators governing CFG transfer and exits.
/// </summary>
internal abstract record MirTerminator(HirOrigin Origin);

/// <summary>
/// Transfers control unconditionally along one edge.
/// </summary>
internal sealed record MirGoto(HirOrigin Origin, MirEdge Edge) : MirTerminator(Origin)
{
	/// <summary>
	/// Source jump identity of the final transfer edge. Earlier cleanup
	/// boundaries are recorded on their own edges.
	/// </summary>
	internal HirOperationId? SourceJump { get; init; }

	/// <summary>
	/// Checked Result step whose Err leaves the success region after
	/// its registered cleanup actions have completed.
	/// </summary>
	internal HirOperationId? SourceError { get; init; }
}

/// <summary>
/// Branches on an evaluated Boolean condition.
/// </summary>
internal sealed record MirBranch(HirOrigin Origin, MirValueId Condition, MirEdge WhenTrue, MirEdge WhenFalse) : MirTerminator(Origin);

/// <summary>
/// Inspects the logical Result tag once. Both successors retain the
/// same evaluated operand identity; this is not exception unwinding.
/// </summary>
internal sealed record MirResultBranch(HirOrigin Origin, MirValueId Result, MirEdge Ok, MirEdge Err) : MirTerminator(Origin);

/// <summary>
/// Enters a shared action and captures its invocation identity and optional
/// already evaluated continuation value. The invocation block is the route
/// identity within this revision; this transfer has no direct normal bypass.
/// </summary>
internal sealed record MirEnterCleanup(HirOrigin Origin, HirRegionId Action, MirEdge Entry, MirValueId? Staged) : MirTerminator(Origin);

/// <summary>
/// Tests the actual pending count of the selected owner activation.
/// The pending successor invokes exactly one action; entering that
/// cleanup consumes one registration before the action runs.
/// </summary>
internal sealed record MirDeferPending(HirOrigin Origin, HirRegionId Action, MirEdge Pending, MirEdge Empty) : MirTerminator(Origin);

/// <summary>
/// Dispatches the actual top registration of one owner activation.
/// Only the matching arm is taken; its cleanup entry consumes that one
/// activation. The empty edge is taken only when the whole stack is empty.
/// </summary>
internal sealed record MirDeferDispatch(HirOrigin Origin, HirRegionId Owner, ImmutableArray<MirDeferDispatchArm> Arms, MirEdge Empty) : MirTerminator(Origin);

/// <summary>
/// Maps one matching action identity to the dispatch edge taken for it.
/// </summary>
internal sealed record MirDeferDispatchArm(HirRegionId Action, MirEdge Edge);

/// <summary>
/// Associates one cleanup invocation identity with its continuation edge.
/// </summary>
internal sealed record MirCleanupRoute(MirBlockId Invocation, MirEdge Continuation);

/// <summary>
/// Continues on the exact route established by the active cleanup invocation,
/// not on an arbitrary successor. The corresponding continuation recovers
/// any staged value through MirCleanupValue.
/// </summary>
internal sealed record MirResumeCleanup(HirOrigin Origin, HirRegionId Action, ImmutableArray<MirCleanupRoute> Routes) : MirTerminator(Origin);

/// <summary>
/// The successful successor authorizes only this captured index and extent.
/// The failure successor terminates without implicit unwinding.
/// </summary>

/// <summary>
/// Branches on whether an index falls inside the captured extent.
/// </summary>
internal sealed record MirBoundsBranch(HirOrigin Origin, MirValueId Index, int Extent, MirEdge Valid, MirEdge Invalid) : MirTerminator(Origin);

/// <summary>
/// Branches on the current availability of a place.
/// </summary>
internal sealed record MirLiveBranch(HirOrigin Origin, MirPlaceId Place, MirEdge Live, MirEdge Unavailable) : MirTerminator(Origin);

/// <summary>
/// Compares the selected logical index with the captured indices of the
/// earlier incompatible loans, not their addresses or source expressions.
/// The failure edge terminates before forming the new reference.
/// </summary>
internal sealed record MirIndexConflictBranch(HirOrigin Origin, MirPlaceId Place, bool IsMutable,
	ImmutableArray<MirValueId> ConflictingLoans, MirEdge Disjoint, MirEdge Conflict) : MirTerminator(Origin);

/// <summary>
/// Integer edge conditions are the selected primitive contract, including
/// the original value width for a shift. Failure has no normal successor.
/// </summary>
internal sealed record MirIntegerBranch(HirOrigin Origin, MirValueId Left, MirValueId Right, HirIntegerEdgeChecks Checks,
	MirEdge Valid, MirEdge Invalid) : MirTerminator(Origin);

/// <summary>
/// Rejects unordered, infinite or out-of-range floating operands before
/// the corresponding integer conversion is permitted.
/// </summary>
internal sealed record MirFloatCastBranch(HirOrigin Origin, MirValueId Operand, TypeIdentity Target, MirEdge Valid, MirEdge Invalid) : MirTerminator(Origin);

/// <summary>
/// Checks the original-width subscript against the captured descriptor's
/// length before forming a safe slice address.
/// </summary>
internal sealed record MirSliceBoundsBranch(HirOrigin Origin, MirValueId Slice, MirValueId Index, MirValueId Length,
	MirEdge Valid, MirEdge Invalid) : MirTerminator(Origin);

/// <summary>
/// Tests the captured slice index for the current iteration; exhaustion
/// exits normally and the in-range edge carries the bounds fact.
/// </summary>
internal sealed record MirSliceIterationBranch(HirOrigin Origin, MirValueId Slice, MirValueId Index, MirValueId Length,
	MirEdge InRange, MirEdge Exhausted) : MirTerminator(Origin);

/// <summary>
/// Tests the captured fixed-array index for the current iteration.
/// Exhaustion exits normally; the true edge establishes the exact bounds
/// fact used by the element projection, without an extra trap.
/// </summary>
internal sealed record MirArrayIterationBranch(HirOrigin Origin, MirPlaceId Array, MirValueId Index, int Extent,
	MirEdge InRange, MirEdge Exhausted) : MirTerminator(Origin);

/// <summary>
/// Associates one variant ordinal with the dispatch edge taken for it.
/// </summary>
internal sealed record MirSwitchCase(int VariantOrdinal, MirEdge Edge);

/// <summary>
/// Dispatches the once-evaluated subject using bound logical variants.
/// Unmatched enum values follow the explicit trap edge when there is no
/// default arm; ordinary tagged unions retain their normal exit.
/// </summary>
internal sealed record MirSwitch(HirOrigin Origin, MirValueId Subject, TypeIdentity Owner,
	ImmutableArray<MirSwitchCase> Cases, MirEdge Otherwise, bool TrapUnmatched) : MirTerminator(Origin);

/// <summary>
/// Branches on whether an Option value carries a payload.
/// </summary>
internal sealed record MirOptionBranch(HirOrigin Origin, MirValueId Option, MirEdge Some, MirEdge None) : MirTerminator(Origin);

/// <summary>
/// Classifies the runtime trap reason at a terminating path.
/// </summary>
internal enum MirTrapKind
{
	/// <summary>
	/// An array or slice index lies outside the checked extent.
	/// </summary>
	Bounds,

	/// <summary>
	/// An owner operation observed storage without a live owner.
	/// </summary>
	UnavailableOwner,

	/// <summary>
	/// An integer arithmetic or conversion result is out of domain.
	/// </summary>
	IntegerDomain,

	/// <summary>
	/// A floating operand cannot be represented by the target integer type.
	/// </summary>
	FloatingIntegerRange,

	/// <summary>
	/// An enum switch received a value without an explicit arm.
	/// </summary>
	UnmatchedEnum,

	/// <summary>
	/// Evaluating a mutable loan conflicts with an earlier active loan.
	/// </summary>
	IndexConflict,

	/// <summary>
	/// A required heap or array allocation failed.
	/// </summary>
	AllocationFailure,

	/// <summary>
	/// A C string operation found an embedded NUL byte.
	/// </summary>
	InteriorNul
}

/// <summary>
/// Terminates execution by raising the selected runtime trap.
/// </summary>
internal sealed record MirTrap(HirOrigin Origin, MirTrapKind Kind) : MirTerminator(Origin);

/// <summary>
/// Returns from the callable with an optional evaluated value and cleanup operations.
/// </summary>
internal sealed record MirReturn(HirOrigin Origin, MirValueId? Value, ImmutableArray<HirRegionId> ExitedScopes) : MirTerminator(Origin)
{
	/// <summary>
	/// The distinct published reservations whose release obligations are
	/// transferred by this return, rather than discharged locally.
	/// </summary>
	internal ImmutableArray<MirPlaceId> TransferredBackings { get; init; } = [];

	/// <summary>
	/// Retains the checked source disposition for an empty as well as a
	/// nonempty transfer. The verifier independently checks its effects.
	/// </summary>
	internal bool HasExactBackingSelection { get; init; }

	/// <summary>
	/// Original lowered HIR return identity for the emission adapter.
	/// Implicit returns have no source operation.
	/// </summary>
	internal HirOperationId? SourceReturn { get; init; }

	/// <summary>
	/// Elaborated cleanup operations executed before the return.
	/// </summary>
	internal ImmutableArray<MirBoundCleanupStep> CleanupOperations { get; init; } = [];
}

/// <summary>
/// Identifies a normal scope exit by its actual source and successor.
/// A null target identifies the final return, never an abort.
/// </summary>
internal readonly record struct MirExitSite(MirBlockId Source, MirBlockId? Target);

/// <summary>
/// One active reservation leaving its lexical storage. Unresolved is
/// exclusive to partial release queries and certifies neither retention
/// nor transfer.
/// </summary>
internal enum MirBackingDispositionKind
{
	/// <summary>
	/// The exit path does not prove whether retention or release occurs.
	/// </summary>
	Unresolved,

	/// <summary>
	/// The reservation backing is released on this exit.
	/// </summary>
	Release,

	/// <summary>
	/// The reservation backing is transferred out on this exit.
	/// </summary>
	Transfer
}

/// <summary>
/// Carries the reservation identity from the activation solver, not a
/// source name or a reconstructed set of possible allocations.
/// </summary>
internal readonly record struct MirBackingDisposition(HirLocalId Local, MirPlaceId Reservation, MirBackingDispositionKind Kind)
{
	/// <summary>
	/// The reservation may not have been acquired on this exit.
	/// </summary>
	internal bool ConditionalBacking { get; init; }

	/// <summary>
	/// A whole value may have been published, but not on every path.
	/// </summary>
	internal bool ConditionalValue { get; init; }

	/// <summary>
	/// Some path acquired backing without publishing a whole value.
	/// Absence alone does not establish an unpublished reservation.
	/// </summary>
	internal bool MayBeUnpublished { get; init; }
}

/// <summary>
/// Symbolic live-only cleanup for an activated storage slot. A value
/// may already have moved or be partially initialized; elaboration
/// must test its actual state before destroying any payload. Heap
/// backing additionally requires the selected allocation release.
/// </summary>
internal sealed record MirLocalCleanup(HirLocalId Local, bool ReleasesBacking)
{
	/// <summary>
	/// A reserved but unpublished heap object has acquired backing
	/// without a live whole value. Only publication enables its recipe.
	/// Stack owners continue to use the ordinary availability guard.
	/// </summary>
	internal bool DestroysValue { get; init; } = true;

	/// <summary>
	/// Release must test whether the single reservation was acquired.
	/// </summary>
	internal bool ConditionalBacking { get; init; }

	/// <summary>
	/// The value recipe is possible but must test actual publication.
	/// </summary>
	internal bool ConditionalValue { get; init; }

	/// <summary>
	/// An acquired but unpublished reservation can reach this cleanup.
	/// Its backing must be released independently of whole-value state.
	/// </summary>
	internal bool MayBeUnpublished { get; init; }
}

/// <summary>
/// One basic block with its lexical scope, ordered instructions, and terminator.
/// </summary>
internal sealed record MirBlock(MirBlockId Id, HirRegionId Scope, ImmutableArray<MirInstruction> Instructions, MirTerminator Terminator)
{
	/// <summary>
	/// Presentation label frozen by lowering for readable physical block names;
	/// identity and control-flow edges remain the block id and terminator.
	/// </summary>
	internal string? DisplayName { get; init; }
}

/// <summary>
/// Semantic authority for one normalized executable body: the typed CFG,
/// explicit effects, and cleanup obligations admitted only after structural
/// and semantic verification. Emitters may realize this graph only through a
/// verified module gate; legacy syntax emission never authorizes a MIR proof.
/// Ownership and effect proof receipts live on the same immutable revision.
/// </summary>
internal sealed record MirBody(MirGraphRevision Revision, HirBodyRevision SourceRevision, HirSignature Signature,
	int NativeIntegerBits, ImmutableArray<HirLocal> Locals, HirRegionId RootScope, ImmutableArray<MirScope> Scopes,
	MirBlockId Entry, ImmutableArray<MirBlock> Blocks)
{
	internal ImmutableDictionary<TypeIdentity, HirStorageShape> StorageShapes { get; init; } = ImmutableDictionary<TypeIdentity, HirStorageShape>.Empty;
	internal ImmutableArray<MirCleanupAction> CleanupActions { get; init; } = [];

	/// <summary>
	/// Ordered nonempty storage obligations on actual normal exits.
	/// Computed using activation-aware flow, not every declaration in
	/// a lexical region. Empty exits have no entry.
	/// </summary>
	internal ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> ExitCleanup { get; init; }
		= ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>>.Empty;

	/// <summary>
	/// Marks a finalized graph whose exit cleanup was selected by an
	/// independent private backing-release proof. Unresolved reservations
	/// retain their runtime backing instead of receiving a normal cleanup.
	/// </summary>
	internal bool PrivateBackingRelease { get; init; }

	/// <summary>
	/// Selected logical destruction recipes shared by scope exits,
	/// replacement and discarded owners. No physical layout or name lookup.
	/// </summary>
	internal ImmutableDictionary<TypeIdentity, ImmutableArray<MirDropStep>> DropRecipes { get; init; }
		= ImmutableDictionary<TypeIdentity, ImmutableArray<MirDropStep>>.Empty;

	internal HirLocalId? Receiver { get; init; }
	internal TypeIdentity? ConstructorOwner { get; init; }
	internal TypeIdentity? DestructorOwner { get; init; }
	internal bool HasDelegation { get; init; }
	internal bool AllowsUnsafe { get; init; }
	internal HirNativeExport? NativeExport { get; init; }
	internal HirOrigin? LambdaOrigin { get; init; }
	internal ImmutableArray<HirCaptureSlot> CaptureSlots { get; init; } = [];
	internal HirForwardingThunk? ForwardingThunk { get; init; }
	internal ImmutableDictionary<TypeIdentity, HirGlobalStorage> GlobalStorage { get; init; } = ImmutableDictionary<TypeIdentity, HirGlobalStorage>.Empty;

	/// <summary>
	/// Exact body instance identity and graph lifecycle state stamped by the
	/// builder. Publication handoff consumes only the exact revision/state.
	/// </summary>
	internal MirBodyInstanceId? BodyInstanceId { get; init; }
	internal MirEnvironmentId? EnvironmentId { get; init; }
	internal MirGraphState GraphState { get; init; } = MirGraphState.Built;
	internal MirCleanupReceipt? CleanupReceipt { get; init; }

	/// <summary>
	/// Synthetic internal seam plans. Public HIR lowering leaves these empty;
	/// extension admission may attach explicit plans only after structural
	/// verification validates their provider, ownership, terminal, and
	/// control-flow contracts.
	/// </summary>
	internal ImmutableArray<MirAllocationPlan> AllocationPlans { get; init; } = [];
	internal ImmutableArray<MirPanicPlan> PanicPlans { get; init; } = [];
	internal ImmutableArray<MirTextPlan> TextPlans { get; init; } = [];

	/// <summary>
	/// Canonical owner, allocation and typed exit action plans derived from
	/// the elaborated graph revision. Absence never falls back to an empty plan.
	/// </summary>
	internal MirCleanupFactSnapshot? CleanupFacts { get; init; }
}

/// <summary>
/// Base result of lowering one HIR body into a MIR graph.
/// </summary>
internal abstract record MirLoweringResult;

/// <summary>
/// Successful lowering result carrying the exact produced MIR body.
/// </summary>
internal sealed record MirLoweredBody(MirBody Body) : MirLoweringResult;

/// <summary>
/// Classifies why a concrete HIR body could not be lowered.
/// </summary>
internal enum MirUnavailableKind
{
	/// <summary>
	/// The checked HIR body was unavailable at lowering time.
	/// </summary>
	UnavailableHir,

	/// <summary>
	/// The HIR body is structurally or semantically invalid.
	/// </summary>
	InvalidHir,

	/// <summary>
	/// The body uses an operation outside the supported lowering subset.
	/// </summary>
	UnsupportedOperation,

	/// <summary>
	/// Lowering produced a graph that failed structural validation.
	/// </summary>
	InvalidGraph
}

/// <summary>
/// Unsupported concrete HIR is a migration obligation, not a new language
/// diagnostic. Preserve recovery/dependent input rather than fabricating a graph.
/// </summary>
internal sealed record MirUnavailableBody(MirUnavailableKind Kind, HirOrigin Origin, string Reason,
	HirUnavailableBody? Source = null) : MirLoweringResult;

/// <summary>
/// Closed compiler intrinsic catalog. Unknown names never acquire return or
/// continuation authority; non-returning side-effect operations are
/// conservatively terminal and cannot be followed by a continuation.
/// </summary>
internal static class MirIntrinsicContract
{
	/// <summary>
	/// Names of compiler intrinsics with a closed verified operation contract.
	/// </summary>
	private static readonly ImmutableHashSet<string> Operations =
	[
		"abs", "smin", "smax", "umin", "umax", "ctlz", "cttz", "ctpop", "bswap", "rotl", "rotr",
		"sqrt", "sin", "cos", "exp", "exp2", "log", "log2", "log10", "fabs", "floor", "ceil", "trunc", "round",
		"pow", "minnum", "maxnum", "copysign", "fma",
		"fpc.nan", "fpc.inf", "fpc.finite", "fpc.normal", "fpc.subnormal", "fpc.zero", "fpc.negzero", "fpc.neg"
	];

	/// <summary>
	/// Names of closed intrinsics that never return to a continuation.
	/// </summary>
	private static readonly ImmutableHashSet<string> NonReturningOperations =
	[
		"abort", "panic", "trap", "unreachable"
	];

	/// <summary>
	/// Checks whether the name selects a closed intrinsic operation.
	/// </summary>
	internal static bool IsClosedOperation(string? operation)
	{
		return !string.IsNullOrWhiteSpace(operation) && Operations.Contains(operation);
	}

	/// <summary>
	/// Checks whether the name selects an intrinsic that never returns.
	/// </summary>
	internal static bool IsNonReturning(string? operation)
	{
		return !string.IsNullOrWhiteSpace(operation) && NonReturningOperations.Contains(operation);
	}

	/// <summary>
	/// Checks whether the intrinsic can continue after completing.
	/// </summary>
	internal static bool HasContinuation(string? operation)
	{
		return !IsNonReturning(operation);
	}
}
