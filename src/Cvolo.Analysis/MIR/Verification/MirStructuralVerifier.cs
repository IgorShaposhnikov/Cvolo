using System.Collections.Immutable;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Validates the closed MIR grammar and the structural integrity of one
/// frozen graph revision. This layer checks graph shape, schema admission,
/// typed operands, CFG reachability, edge arguments and scope transitions;
/// ownership, initialization, borrowing and cleanup proofs belong to the
/// semantic verifier.
/// </summary>
internal static class MirStructuralVerifier
{
	/// <summary>
	/// Rechecks a graph through the complete structural and semantic layers.
	/// Kept for callers that need a single verification entry point.
	/// </summary>
	internal static bool IsValid(MirBody body)
	{
		return IsValid(body, null);
	}

	/// <summary>
	/// Rechecks a graph against optional verified source effect evidence.
	/// </summary>
	internal static bool IsValid(MirBody body, MirCallEffects? effects,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null)
	{
		return IsStructurallyValid(body) && MirSemanticVerifier.IsValid(body, effects, backingDispositions);
	}

	/// <summary>
	/// Checks structural validity before the semantic symbolic analysis runs.
	/// </summary>
	internal static bool TryVerifySymbolic(MirBody body, out ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> exitCleanup,
		bool elaborated = false, MirCallEffects? effects = null, Dictionary<MirBlockId, ImmutableArray<MirPlaceId>>? inferredTransfers = null,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? backingDispositions = null)
	{
		return MirSemanticVerifier.TryVerifySymbolic(body, out exitCleanup, elaborated, effects, inferredTransfers, backingDispositions);
	}

	/// <summary>
	/// Checks structural validity before a partial private release query runs.
	/// </summary>
	internal static bool TryVerifyPrivateBackingReleases(MirBody body, MirCallEffects effects,
		out ImmutableDictionary<MirExitSite, ImmutableArray<MirLocalCleanup>> releases,
		Dictionary<MirExitSite, ImmutableArray<MirBackingDisposition>>? dispositions = null)
	{
		return MirSemanticVerifier.TryVerifyPrivateBackingReleases(body, effects, out releases, dispositions);
	}

	/// <summary>
	/// Verifies only the closed structural contract of a graph. Semantic
	/// facts, reachable cleanup obligations and stale-proof checks are
	/// deliberately excluded so both verifier layers can be tested directly.
	/// </summary>
	internal static bool IsStructurallyValid(MirBody body)
	{
		if (body is null)
		{
			return false;
		}

		try
		{
			return Validate(body);
		}
		catch (InvalidOperationException)
		{
			return false;
		}
		catch (IndexOutOfRangeException)
		{
			return false;
		}
		catch (ArgumentException)
		{
			return false;
		}
		catch (NullReferenceException)
		{
			return false;
		}
		catch (KeyNotFoundException)
		{
			return false;
		}
	}

	/// <summary>
	/// Runs structural validation over the envelope, scopes, locals, blocks,
	/// operands and extension plans of one graph.
	/// </summary>
	private static bool Validate(MirBody body)
	{
		if (!ValidateEnvelope(body))
			return false;

		var scopes = new Dictionary<HirRegionId, MirScope>();
		if (!BuildScopes(body, scopes, out var root))
			return false;

		if (!ValidateLocals(body, root))
			return false;

		var values = new Dictionary<MirValueId, MirValueInstruction>();
		var places = new Dictionary<MirPlaceId, MirPlaceInstruction>();
		if (!ValidateBlocks(body, scopes, root, values, places))
			return false;

		var flow = MirControlFlow.Create(body);
		if (flow is null)
			return false;

		if (!ValidateExtensionPlans(body, root))
			return false;

		if (!ValidateIntrinsicTerminality(body))
			return false;

		for (var index = 0; index < body.Blocks.Length; index++)
		{
			var block = body.Blocks[index];
			if (!ValidateBlockOperands(body, flow, block, values, places, scopes))
				return false;
		}

		if (body.GraphState != MirGraphState.Built)
		{
			var function = MirFunction.Create(body);
			if (function is null || !function.MatchesRevision(body.Revision))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Validates the body instance, environment, signature and entry envelope.
	/// </summary>
	private static bool ValidateEnvelope(MirBody body)
	{
		if (body.BodyInstanceId is not { } instance || !ReferenceEquals(instance.Revision, body.Revision))
			return false;

		if (instance.Source.Snapshot is null || instance.Source.Ordinal < 0)
			return false;

		if (body.EnvironmentId is not { } environment || environment.Source.Snapshot is null)
			return false;

		if (string.IsNullOrWhiteSpace(environment.Source.ResolutionKey)
			|| environment.Source.SubstitutionKey is null)
		{
			return false;
		}

		if (body.NativeIntegerBits is not (32 or 64) || body.Signature.Callable.IsDependent)
			return false;

		if (!MirTypeContracts.SupportsSignature(body.Signature, body.StorageShapes))
			return false;

		if (body.Blocks.IsDefaultOrEmpty || body.Scopes.IsDefaultOrEmpty || body.Locals.IsDefault)
			return false;

		if (body.CleanupActions.IsDefault || body.CaptureSlots.IsDefault)
			return false;

		if (body.Locals.Length < body.Signature.Parameters.Length)
			return false;

		return body.Entry.Ordinal >= 0 && body.Entry.Ordinal < body.Blocks.Length
			&& ReferenceEquals(body.Entry.Revision, body.Revision);
	}

	/// <summary>
	/// Builds the scope map in parent-before-child order and resolves the root scope.
	/// </summary>
	private static bool BuildScopes(MirBody body, Dictionary<HirRegionId, MirScope> scopes, out MirScope root)
	{
		root = null!;
		foreach (var scope in body.Scopes)
		{
			if (scope is null || !ReferenceEquals(scope.Id.Revision, body.SourceRevision))
				return false;

			if (scope.Id.Ordinal < 0)
				return false;

			if (scope.Parent is { } parent)
			{
				if (!scopes.ContainsKey(parent))
					return false;
			}
			else if (scope.Id != body.RootScope)
			{
				return false;
			}

			if (!scopes.TryAdd(scope.Id, scope))
				return false;
		}

		if (!scopes.TryGetValue(body.RootScope, out var rootScope) || rootScope.Parent is not null)
			return false;

		if (body.Blocks[body.Entry.Ordinal].Scope != body.RootScope)
			return false;

		foreach (var scope in scopes.Values)
		{
			if (!OriginValid(scope.Origin, rootScope) || scope.OwnedCleanup.IsDefault)
				return false;
		}

		root = rootScope;

		return true;
	}

	/// <summary>
	/// Validates captured, parameter and context local definitions against their
	/// source identities and signature declarations.
	/// </summary>
	private static bool ValidateLocals(MirBody body, MirScope root)
	{
		if (body.LambdaOrigin is not null && body.ForwardingThunk is not null)
			return false;

		if (body.ForwardingThunk is { } forwarding
			&& forwarding.ContextReceiver is { } contextSlot
			&& contextSlot != new HirLocalId(body.SourceRevision, body.Signature.Parameters.Length))
		{
			return false;
		}

		var expectedLocals = body.Signature.Parameters.Length + body.CaptureSlots.Length
			+ (body.ForwardingThunk?.ContextReceiver.HasValue == true ? 1 : 0);
		if (body.Locals.Length < expectedLocals)
			return false;

		for (var index = 0; index < body.Locals.Length; index++)
		{
			var local = body.Locals[index];
			if (local is null || local.Id != new HirLocalId(body.SourceRevision, index))
				return false;

			if (local.Type is null || !OriginValid(local.Origin, root))
				return false;

			if (local.IsHeapAllocated && local.IsParameter)
				return false;

			var isParameter = index < body.Signature.Parameters.Length;
			var captureIndex = index - body.Signature.Parameters.Length;
			var isCapture = captureIndex >= 0 && captureIndex < body.CaptureSlots.Length;
			var isContext = body.ForwardingThunk?.ContextReceiver == local.Id;
			if (local.IsParameter != (isParameter || isCapture || isContext))
				return false;

			if (isParameter)
			{
				var parameter = body.Signature.Parameters[index];
				if (local.IsMutable || !local.Type.Equals(parameter.Type))
					return false;
			}

			if (isCapture)
			{
				var slot = body.CaptureSlots[captureIndex];
				if (slot.Local != local.Id || local.IsMutable || !slot.Type.Equals(local.Type))
					return false;
			}

			if (isContext && (local.IsMutable
				|| body.StorageShapes.GetValueOrDefault(local.Type) is not HirReferenceShape { IsMutable: false }))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Validates every block's identity, scope membership, instructions and
	/// duplicate value and place definitions.
	/// </summary>
	private static bool ValidateBlocks(MirBody body, Dictionary<HirRegionId, MirScope> scopes, MirScope root,
		Dictionary<MirValueId, MirValueInstruction> values, Dictionary<MirPlaceId, MirPlaceInstruction> places)
	{
		for (var index = 0; index < body.Blocks.Length; index++)
		{
			var block = body.Blocks[index];
			if (block is null || block.Id != new MirBlockId(body.Revision, index))
				return false;

			if (!scopes.ContainsKey(block.Scope) || block.Instructions.IsDefault)
				return false;

			if (block.Terminator is null || !MirInstructionSchema.IsAdmitted(block.Terminator))
				return false;

			if (!OriginValid(block.Terminator.Origin, root))
				return false;

			ValidateCleanupActions(body, block);

			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is null || !MirInstructionSchema.IsAdmitted(instruction))
					return false;

				if (!OriginValid(instruction.Origin, root))
					return false;

				if (instruction is MirBlockParameter parameter)
				{
					if (block.Id == body.Entry || ordinal > 0 && block.Instructions[ordinal - 1] is not MirBlockParameter)
						return false;

					if (parameter.Type is null)
						return false;
				}

				if (instruction is MirValueInstruction value)
				{
					if (value.Type is null || !values.TryAdd(new MirValueId(block.Id, ordinal), value))
						return false;
				}

				if (instruction is MirPlaceInstruction place)
				{
					if (place.Type is null || !places.TryAdd(new MirPlaceId(block.Id, ordinal), place))
						return false;
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Checks that non-returning intrinsics appear last in a block whose only
	/// terminator is a trap without successors.
	/// </summary>
	private static bool ValidateIntrinsicTerminality(MirBody body)
	{
		foreach (var block in body.Blocks)
		{
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				if (block.Instructions[ordinal] is not MirIntrinsic intrinsic
					|| intrinsic.Selection.Intrinsic is not { } selected
					|| !MirIntrinsicContract.IsNonReturning(selected.Operation))
				{
					continue;
				}

				if (ordinal != block.Instructions.Length - 1 || block.Terminator is not MirTrap
					|| MirControlFlow.Successors(block.Terminator).Any())
				{
					return false;
				}
			}
		}

		return true;
	}

	/// <summary>
	/// Checks every allocation, panic and text extension plan against the graph
	/// and root origin.
	/// </summary>
	private static bool ValidateExtensionPlans(MirBody body, MirScope root)
	{
		if (body.AllocationPlans.IsDefault || body.PanicPlans.IsDefault || body.TextPlans.IsDefault)
			return false;

		if (body.AllocationPlans.Any(plan => plan is null || !OriginValid(plan.Origin, root)
			|| !MirAllocationPlanValidator.IsValid(body, plan)))
		{
			return false;
		}

		if (body.PanicPlans.Any(plan => plan is null || !OriginValid(plan.Origin, root)
			|| !MirPanicPlanValidator.IsValid(body, plan)))
		{
			return false;
		}

		return !body.TextPlans.Any(plan => plan is null || !OriginValid(plan.Origin, root)
			|| !MirTextPlanValidator.IsValid(body, plan));
	}

	/// <summary>
	/// Checks that every cleanup action entry points to a block of this graph revision.
	/// </summary>
	private static void ValidateCleanupActions(MirBody body, MirBlock block)
	{
		foreach (var action in body.CleanupActions)
		{
			if (action is null || !ReferenceEquals(action.Entry.Revision, body.Revision)
				|| action.Entry.Ordinal < 0 || action.Entry.Ordinal >= body.Blocks.Length)
			{
				throw new InvalidOperationException();
			}
		}
	}

	/// <summary>
	/// Validates each instruction shape and operand availability, then the block
	/// terminator.
	/// </summary>
	private static bool ValidateBlockOperands(MirBody body, MirControlFlow flow, MirBlock block,
		Dictionary<MirValueId, MirValueInstruction> values, Dictionary<MirPlaceId, MirPlaceInstruction> places,
		Dictionary<HirRegionId, MirScope> scopes)
	{
		for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
		{
			var instruction = block.Instructions[ordinal];
			if (!ValidateInstructionShape(body, block, instruction, ordinal, values, places, flow))
				return false;

			if (!ValidateOperandAvailability(body, flow, block, ordinal, values, places, instruction))
				return false;
		}

		if (!ValidateTerminator(body, flow, block, values, places, scopes))
			return false;

		return true;
	}

	/// <summary>
	/// Checks the typed shape of one instruction against the instruction schema
	/// and the graph's value and place tables.
	/// </summary>
	private static bool ValidateInstructionShape(MirBody body, MirBlock block, MirInstruction instruction, int ordinal,
		Dictionary<MirValueId, MirValueInstruction> values, Dictionary<MirPlaceId, MirPlaceInstruction> places,
		MirControlFlow flow)
	{
		switch (instruction)
		{
			case MirInvoke invoke:
				return CallShapeMatches(invoke.Selection, invoke.Type, invoke.Arguments, values);
			case MirOptionalInvoke optional:
				return OptionalInvokeShapeMatches(optional, values);
			case MirIteratorInvoke iterator:
				return IteratorInvokeShapeMatches(iterator, values, places);
			case MirIntrinsic intrinsic:
				return VerifyIntrinsicShape(intrinsic, values);
			case MirNativeInvoke native:
				return NativeInvokeShapeMatches(native, values);
			case MirDelegateInvoke delegateInvoke:
				return delegateInvoke.CallableAbi is not null
					&& ArgumentsMatchValues(delegateInvoke.Selection, delegateInvoke.Arguments, values);
			case MirFunctionDelegate function:
				return function.Thunk is not null && function.CallableAbi is not null
					&& body.StorageShapes.GetValueOrDefault(function.Type) is HirDelegateShape functionShape
					&& MirDelegatePlanValidator.MatchesFormationShape(function.CallableAbi, functionShape, function.Target, false, false);
			case MirBoundMethodDelegate method:
				return method.Thunk is not null && method.CallableAbi is not null && method.ReceiverPlan is not null
					&& ValueExists(method.Receiver, values)
					&& body.StorageShapes.GetValueOrDefault(method.Type) is HirDelegateShape methodShape
					&& MirDelegatePlanValidator.MatchesFormationShape(method.CallableAbi, methodShape, method.Target, true, false);
			case MirLambda lambda:
				return lambda.Implementation is not null && lambda.CallableAbi is not null && lambda.Environment is not null
					&& !lambda.Captures.IsDefault
					&& lambda.Captures.All(capture => ValueExists(capture, values));
			case MirNativeFunctionAddress address:
				return address.CallableAbi is not null
					&& MirDelegatePlanValidator.IsValidNativeDescriptor(address.CallableAbi, address.Target, address.Abi);
			case MirCharacterConstant character:
				return character.Type.Equals(TypeSymbol.Char.Identity);
			case MirBooleanConstant boolean:
				return boolean.Type.Equals(TypeSymbol.Bool.Identity);
			case MirFloatingConstant floating:
				return floating.Type.Equals(TypeSymbol.Double.Identity)
					|| floating.Type.Equals(TypeSymbol.Float.Identity) && floating.Bits <= uint.MaxValue;
			case MirStringConstant text:
				return text.Type.Equals(TypeSymbol.String.Identity) && text.Value is not null;
			case MirStringComparison comparison:
				return comparison.Operator is "==" or "!="
					&& comparison.Left != comparison.Right
					&& ValueExists(comparison.Left, values) && ValueExists(comparison.Right, values);
			case MirStringConcatenation concatenation:
				return ValueExists(concatenation.Left, values) && ValueExists(concatenation.Right, values)
					&& ValueType(concatenation.Left, values).Equals(TypeSymbol.String.Identity)
					&& ValueType(concatenation.Right, values).Equals(TypeSymbol.String.Identity);
			case MirStringLength length:
				return length.Type.Equals(TypeSymbol.Int.Identity)
					&& ValueExists(length.Value, values)
					&& ValueType(length.Value, values).Equals(TypeSymbol.String.Identity);
			case MirStringClone clone:
				return clone.Type.Equals(TypeSymbol.String.Identity)
					&& ValueExists(clone.Value, values)
					&& ValueType(clone.Value, values).Equals(TypeSymbol.String.Identity);
			case MirStringAsCString cString:
				return cString.Type.Equals(new RawPointerTypeSymbol(TypeSymbol.NChar).Identity)
					&& ValueExists(cString.Value, values)
					&& ValueType(cString.Value, values).Equals(TypeSymbol.String.Identity);
			case MirStringAsUtf8Pointer utf8Pointer:
				return utf8Pointer.Type.Equals(new RawPointerTypeSymbol(TypeSymbol.Byte).Identity)
					&& ValueExists(utf8Pointer.Value, values)
					&& ValueType(utf8Pointer.Value, values).Equals(TypeSymbol.String.Identity);
			case MirStringTryAsCString tryAsCString:
				return body.StorageShapes.GetValueOrDefault(tryAsCString.Type) is HirResultShape tryResult
					&& tryResult.Ok.Payload.Equals(new RawPointerTypeSymbol(TypeSymbol.NChar).Identity)
					&& ValueExists(tryAsCString.Value, values)
					&& ValueType(tryAsCString.Value, values).Equals(TypeSymbol.String.Identity);
			case MirStringByteView byteView:
				var viewElement = byteView.AsNChar ? TypeSymbol.NChar : TypeSymbol.Byte;
				return byteView.Type.Equals(new SliceTypeSymbol(viewElement).Identity)
					&& ValueExists(byteView.Value, values)
					&& ValueType(byteView.Value, values).Equals(TypeSymbol.String.Identity);
			case MirStringScalarAt scalarAt:
				return scalarAt.Type.Equals(TypeSymbol.Char.Identity)
					&& ValueExists(scalarAt.Value, values)
					&& ValueType(scalarAt.Value, values).Equals(TypeSymbol.String.Identity)
					&& ValueExists(scalarAt.Index, values)
					&& ValueType(scalarAt.Index, values).Equals(TypeSymbol.Int.Identity);
			case MirStringByteLength byteLength:
				return byteLength.Type.Equals(TypeSymbol.Int.Identity)
					&& ValueExists(byteLength.Value, values)
					&& ValueType(byteLength.Value, values).Equals(TypeSymbol.String.Identity);
			case MirStringScalarAtOffset scalarAtOffset:
				return scalarAtOffset.Type.Equals(TypeSymbol.Char.Identity)
					&& ValueExists(scalarAtOffset.Value, values)
					&& ValueType(scalarAtOffset.Value, values).Equals(TypeSymbol.String.Identity)
					&& ValueExists(scalarAtOffset.Offset, values)
					&& ValueType(scalarAtOffset.Offset, values).Equals(TypeSymbol.Int.Identity);
			case MirStringScalarWidthAt scalarWidth:
				return scalarWidth.Type.Equals(TypeSymbol.Int.Identity)
					&& ValueExists(scalarWidth.Value, values)
					&& ValueType(scalarWidth.Value, values).Equals(TypeSymbol.String.Identity)
					&& ValueExists(scalarWidth.Offset, values)
					&& ValueType(scalarWidth.Offset, values).Equals(TypeSymbol.Int.Identity);
			case MirIntegerConvert conversion:
				return conversion.SourceType.Equals(ValueType(conversion.Operand, values))
					&& ScalarPrimitiveFacts.IsInteger(conversion.SourceType)
					&& ScalarPrimitiveFacts.IsInteger(conversion.Type);
			case MirFloatingConvert conversion:
				if (!conversion.SourceType.Equals(ValueType(conversion.Operand, values)))
				{
					return false;
				}

				return conversion.Kind switch
				{
					BinaryNumericConversionKind.IntegerToFloating => ScalarPrimitiveFacts.IsInteger(conversion.SourceType)
						&& ScalarPrimitiveFacts.IsFloating(conversion.Type),
					BinaryNumericConversionKind.FloatToDouble => conversion.SourceType.Equals(TypeSymbol.Float.Identity)
						&& conversion.Type.Equals(TypeSymbol.Double.Identity),
					_ => false
				};
			case MirScalarUnary unary:
				return ValueExists(unary.Operand, values);
			case MirScalarBinary binary:
				return ValueExists(binary.Left, values) && ValueExists(binary.Right, values);
			case MirEnumUnary unary:
				return ValueExists(unary.Operand, values);
			case MirEnumBinary binary:
				return ValueExists(binary.Left, values) && ValueExists(binary.Right, values);
			case MirEnumTest test:
				return ValueExists(test.Operand, values);
			case MirOptionPayload optionPayload:
				return ValueExists(optionPayload.Option, values);
			case MirResultValue result:
				return result.Payload is not { } payloadValue || ValueExists(payloadValue, values);
			case MirResultPayload payloadInstruction:
				return ValueExists(payloadInstruction.Result, values);
			case MirPatternPayload pattern:
				return ValueExists(pattern.Subject, values);
			case MirVariantTest test:
				return ValueExists(test.Operand, values);
			case MirValueField field:
				return ValueExists(field.Receiver, values);
			case MirRawCast cast:
				return ValueExists(cast.Operand, values);
			case MirRawBinary binary:
				return ValueExists(binary.Left, values) && ValueExists(binary.Right, values);
			case MirRawDereference dereference:
				return ValueExists(dereference.Pointer, values);
			case MirRawIndex index:
				return ValueExists(index.Pointer, values) && ValueExists(index.Index, values);
			case MirRawUnionValue value:
				return ValueExists(value.Value, values);
			case MirInlineAsm assembly:
				return ValidateAssemblyShape(assembly);
			case MirFormatPart part:
				return part.Selection is not null && ValueExists(part.Value, values)
					&& ValidSinkReference(body, flow, block, part.Sink, ordinal, values);
			case MirFormatText text:
				return text.Text is not null && ValidSinkReference(body, flow, block, text.Sink, ordinal, values);
			case MirFormatSink sink:
				return ValidateFormatSinkShape(sink);
			case MirFormatStringFinish finish:
				return finish.Type.Equals(TypeSymbol.String.Identity)
					&& ValidSinkReference(body, flow, block, finish.Sink, ordinal, values)
					&& body.Blocks[finish.Sink.Block.Ordinal].Instructions[finish.Sink.Ordinal] is MirFormatSink
					{
						Context: FormattingContextKind.StringInterpolation
					};
			case MirHeapReserve { Count: { } count }:
				return ValueExists(count, values);
			case MirHeapInitializeElements elements:
				return PlaceExists(elements.Allocation, places);
			case MirAllocationSucceeded succeeded:
				return PlaceExists(succeeded.Allocation, places);
			case MirAllocationErrorCode error:
				return PlaceExists(error.Allocation, places);
			case MirRead read:
				return PlaceExists(read.Place, places);
			case MirStore store:
				return PlaceExists(store.Place, places) && ValueExists(store.Value, values);
			case MirOwnedExternalStore externalStore:
				return PlaceExists(externalStore.Place, places) && ValueExists(externalStore.Value, values);
			case MirInitialize initialize:
				return ValueExists(initialize.Value, values);
			case MirStorageBegin:
				return true;
			case MirBlockParameter:
				return true;
			default:
				return true;
		}
	}

	/// <summary>
	/// Checks that an intrinsic selection is closed and matches its declared
	/// operator and argument types, or is a valid non-returning intrinsic.
	/// </summary>
	private static bool VerifyIntrinsicShape(MirIntrinsic intrinsic, Dictionary<MirValueId, MirValueInstruction> values)
	{
		if (intrinsic.Selection is not { Intrinsic: { } selected } selection)
			return false;

		if (!selection.Signature.ReturnType.Equals(intrinsic.Type))
			return false;

		if (MirIntrinsicContract.IsClosedOperation(selected.Operation))
		{
			if (!selected.Matches(selection))
				return false;

			return ArgumentsMatchValues(intrinsic.Selection, intrinsic.Arguments, values);
		}

		if (!MirIntrinsicContract.IsNonReturning(selected.Operation))
			return false;

		if (!intrinsic.Type.Equals(TypeSymbol.Void.Identity))
			return false;

		if (!selection.Signature.Parameters.IsEmpty || !selection.Arguments.IsEmpty)
			return false;

		if (selection.WrittenArgumentCount != 0)
			return false;

		return intrinsic.Arguments.IsEmpty;
	}

	/// <summary>
	/// Checks the native call selection, signature, variadic conversions and
	/// every evaluated argument type.
	/// </summary>
	private static bool NativeInvokeShapeMatches(MirNativeInvoke native,
		Dictionary<MirValueId, MirValueInstruction> values)
	{
		var selection = native.Selection;
		if (selection is null)
			return false;

		var signature = selection.Signature;
		if (signature is null)
			return false;

		if (native.Arguments.IsDefault || native.VariadicConversions.IsDefault)
			return false;

		if (selection.Arguments.IsDefault || native.Arguments.Length != selection.Arguments.Length)
			return false;

		if (!selection.IsNative || !selection.IsValid())
			return false;

		if (!native.Type.Equals(signature.ReturnType))
			return false;

		if (native.VariadicConversions.Length != native.Arguments.Length - signature.Parameters.Length)
			return false;

		var parameterTypes = signature.Parameters.Select(parameter => parameter.Type);
		if (!native.Abi.MatchesNativeSourceSignature(signature.ReturnType, parameterTypes, selection.IsVariadic))
			return false;

		for (var index = 0; index < native.Arguments.Length; index++)
		{
			var argument = native.Arguments[index];
			if (ValueType(argument, values) is not { } type)
				return false;

			var selected = selection.Arguments[index];
			if (index >= signature.Parameters.Length)
			{
				if (selected.Conversion is not { Kind: CallArgumentConversionKind.Variadic, Source: { } source, Target: null })
					return false;

				if (!type.Equals(source))
					return false;
			}
			else if (!type.Equals(selected.ParameterType))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Checks that a format sink context and receiver availability agree.
	/// </summary>
	private static bool ValidateFormatSinkShape(MirFormatSink sink)
	{
		return sink.Context switch
		{
			FormattingContextKind.ConsoleWrite or FormattingContextKind.ConsoleWriteLine
				or FormattingContextKind.StringInterpolation => sink.Receiver is null,
			FormattingContextKind.FormatterWrite => sink.Receiver is not null,
			_ => false
		};
	}

	/// <summary>
	/// Checks that a format sink reference points to an admitted sink defined
	/// earlier in the same block or dominated by it.
	/// </summary>
	private static bool ValidSinkReference(MirBody body, MirControlFlow flow, MirBlock block, MirFormatSinkId sink,
		int ordinal, Dictionary<MirValueId, MirValueInstruction> values)
	{
		if (!BlockExists(body, sink.Block))
			return false;

		if (sink.Ordinal < 0 || sink.Ordinal >= body.Blocks[sink.Block.Ordinal].Instructions.Length)
			return false;

		if (body.Blocks[sink.Block.Ordinal].Instructions[sink.Ordinal] is not MirFormatSink candidate)
			return false;

		if (!ValidateFormatSinkShape(candidate))
			return false;

		if (sink.Block == block.Id)
			return sink.Ordinal < ordinal;

		return flow.Dominates(sink.Block, block.Id);
	}

	/// <summary>
	/// Checks inline assembly options, constraints, operand forms and result type.
	/// </summary>
	private static bool ValidateAssemblyShape(MirInlineAsm assembly)
	{
		if (assembly.Template is null || assembly.Operands.IsDefault || assembly.Clobbers.IsDefault)
			return false;

		if ((assembly.Options & ~(AsmOptions.Volatile | AsmOptions.AlignStack | AsmOptions.Intel)) != 0)
			return false;

		if (!assembly.Clobbers.All(InlineAsmValidator.IsValidClobber))
			return false;

		var outputs = 0;
		foreach (var operand in assembly.Operands)
		{
			if (!ScalarPrimitiveFacts.IsScalar(operand.Type))
				return false;

			if (string.IsNullOrWhiteSpace(operand.Constraint))
				return false;

			if (!InlineAsmValidator.IsValidConstraint(operand.Constraint))
				return false;

			if (operand.Constraint.StartsWith('='))
			{
				if (operand.Input is not null || operand.Output is null)
					return false;

				outputs++;
				if (outputs != 1)
					return false;
			}
			else if (operand.Output is not null || operand.Input is null)
				return false;
		}

		return (outputs == 0) == assembly.Type.Equals(TypeSymbol.Void.Identity);
	}

	/// <summary>
	/// Checks the optional invoke signature, receiver value and argument types.
	/// </summary>
	private static bool OptionalInvokeShapeMatches(MirOptionalInvoke optional,
		Dictionary<MirValueId, MirValueInstruction> values)
	{
		var signature = optional.Signature;
		if (signature is null || signature.ReturnType is null || signature.Parameters.IsDefault)
			return false;

		if (optional.Arguments.IsDefault || signature.Parameters.Length != optional.Arguments.Length + 1)
			return false;

		if (!signature.ReturnType.Equals(optional.Type))
			return false;

		if (!ValueExists(optional.Receiver, values))
			return false;

		for (var index = 0; index < optional.Arguments.Length; index++)
		{
			var argument = optional.Arguments[index];
			if (ValueType(argument, values) is not { } type)
				return false;

			if (!type.Equals(signature.Parameters[index + 1].Type))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks the iterator selection phase, receiver place and return type.
	/// </summary>
	private static bool IteratorInvokeShapeMatches(MirIteratorInvoke iterator,
		Dictionary<MirValueId, MirValueInstruction> values, Dictionary<MirPlaceId, MirPlaceInstruction> places)
	{
		var selection = iterator.Selection;
		if (selection is null)
			return false;

		if (!PlaceExists(iterator.Receiver, places))
			return false;

		var signature = iterator.Phase switch
		{
			MirIteratorPhase.GetEnumerator => selection.GetEnumerator,
			MirIteratorPhase.MoveNext => selection.MoveNext,
			MirIteratorPhase.Current => selection.Current,
			_ => null
		};
		if (signature is null)
			return false;

		if (signature.ReturnType is null)
			return false;

		return signature.ReturnType.Equals(iterator.Type);
	}

	/// <summary>
	/// Checks a call selection, argument count and expected result type.
	/// </summary>
	private static bool CallShapeMatches(HirCallSelection selection, TypeIdentity resultType,
		ImmutableArray<MirValueId> arguments, Dictionary<MirValueId, MirValueInstruction> values)
	{
		if (selection is null || selection.Signature is null)
			return false;

		if (selection.Arguments.IsDefault || arguments.IsDefault || arguments.Length != selection.Arguments.Length)
			return false;

		var expectedReturn = selection.Receiver?.Source.Kind == HirReceiverKind.DelegatingDestination
			? TypeSymbol.Void.Identity
			: selection.Signature.ReturnType;
		if (!expectedReturn.Equals(resultType))
			return false;

		return ArgumentsMatchValues(selection, arguments, values);
	}

	/// <summary>
	/// Checks each argument value exists and matches its selected parameter type.
	/// </summary>
	private static bool ArgumentsMatchValues(HirCallSelection selection, ImmutableArray<MirValueId> arguments,
		Dictionary<MirValueId, MirValueInstruction> values)
	{
		if (selection.Arguments.IsDefault || arguments.IsDefault || arguments.Length != selection.Arguments.Length)
			return false;

		for (var index = 0; index < arguments.Length; index++)
		{
			if (ValueType(arguments[index], values) is not { } type)
				return false;

			if (!type.Equals(selection.Arguments[index].ParameterType))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks that every value and place operand of an instruction is available
	/// before the instruction ordinal.
	/// </summary>
	private static bool ValidateOperandAvailability(MirBody body, MirControlFlow flow, MirBlock block, int ordinal,
		Dictionary<MirValueId, MirValueInstruction> values, Dictionary<MirPlaceId, MirPlaceInstruction> places,
		MirInstruction instruction)
	{
		foreach (var value in MirOperandUses.Values(body, instruction))
		{
			if (!ValueAvailable(body, flow, block, value, ordinal, values))
				return false;
		}

		foreach (var place in MirOperandUses.Places(instruction))
		{
			if (!PlaceAvailable(body, flow, block, place, ordinal, places))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Validates the terminator operands, guard conditions, successor edges and
	/// parameter arguments of one block.
	/// </summary>
	private static bool ValidateTerminator(MirBody body, MirControlFlow flow, MirBlock block,
		Dictionary<MirValueId, MirValueInstruction> values, Dictionary<MirPlaceId, MirPlaceInstruction> places,
		Dictionary<HirRegionId, MirScope> scopes)
	{
		var use = block.Instructions.Length;
		foreach (var value in MirOperandUses.Values(body, block.Terminator))
		{
			if (!ValueAvailable(body, flow, block, value, use, values))
				return false;
		}

		foreach (var place in MirOperandUses.Places(block.Terminator))
		{
			if (!PlaceAvailable(body, flow, block, place, use, places))
				return false;
		}

		switch (block.Terminator)
		{
			case MirBranch branch when ValueType(branch.Condition, values) is not { } condition
				|| !condition.Equals(TypeSymbol.Bool.Identity):
				return false;
			case MirIntegerBranch integer when ValueType(integer.Left, values) is not { } left
				|| ValueType(integer.Right, values) is not { } right
				|| !left.Equals(right) || !ScalarPrimitiveFacts.IsInteger(left):
				return false;
			case MirFloatCastBranch cast when ValueType(cast.Operand, values) is not { } source
				|| !ScalarPrimitiveFacts.IsFloating(source) || !ScalarPrimitiveFacts.IsInteger(cast.Target):
				return false;
			case MirBoundsBranch bounds when bounds.Extent <= 0:
				return false;
			case MirOptionBranch optional when ValueType(optional.Option, values) is not { } option
				|| body.StorageShapes.GetValueOrDefault(option) is not HirOptionShape:
				return false;
			case MirResultBranch resultBranch when ValueType(resultBranch.Result, values) is not { } result
				|| body.StorageShapes.GetValueOrDefault(result) is not HirResultShape:
				return false;
			case MirSwitch dispatch when dispatch.Cases.IsDefault:
				return false;
			case MirReturn returned:
				if (!ValidateReturn(body, scopes, block, returned, values))
					return false;

				break;
		}

		foreach (var edge in MirControlFlow.Successors(block.Terminator))
		{
			if (edge is null)
				return false;

			if (!BlockExists(body, edge.Target))
				return false;

			if (edge.ExitedScopes.IsDefault || edge.EnteredScopes.IsDefault || edge.Arguments.IsDefault)
				return false;

			var target = body.Blocks[edge.Target.Ordinal];
			if (!scopes.ContainsKey(target.Scope))
				return false;

			var expected = MirScopeTransitions.Between(scopes, block.Scope, target.Scope, edge.Target);
			if (!edge.ExitedScopes.SequenceEqual(expected.ExitedScopes))
				return false;

			if (!edge.EnteredScopes.SequenceEqual(expected.EnteredScopes))
				return false;

			var parameters = target.Instructions
				.TakeWhile(instruction => instruction is MirBlockParameter)
				.Cast<MirBlockParameter>()
				.ToArray();
			if (edge.Arguments.Length != parameters.Length)
				return false;

			for (var index = 0; index < parameters.Length; index++)
			{
				var argument = edge.Arguments[index];
				if (ValueType(argument, values) is not { } type)
					return false;

				if (!type.Equals(parameters[index].Type))
					return false;

				if (!ValueAvailable(body, flow, block, argument, use, values))
					return false;
			}

			if (edge.CompletedScope is { } completed)
			{
				if (!scopes.ContainsKey(completed))
					return false;

				if (!edge.ExitedScopes.Contains(completed))
					return false;
			}
		}

		if (block.Terminator is MirIntegerBranch integerGuard)
		{
			if (!ValidateIntegerGuard(body, integerGuard, values))
				return false;
		}

		if (block.Terminator is MirFloatCastBranch castGuard)
		{
			if (!ValidateFloatCastGuard(body, castGuard))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Checks that an integer guard is followed by a matching scalar binary
	/// instruction with valid primitive operand types.
	/// </summary>
	private static bool ValidateIntegerGuard(MirBody body, MirIntegerBranch integer,
		Dictionary<MirValueId, MirValueInstruction> values)
	{
		if (integer.Checks == default)
			return false;

		var guarded = body.Blocks[integer.Valid.Target.Ordinal].Instructions.FirstOrDefault();
		if (guarded is not MirScalarBinary binary)
			return false;

		if (binary.Left != integer.Left || binary.Right != integer.Right)
			return false;

		if (binary.EdgeChecks != integer.Checks)
			return false;

		if (!values.TryGetValue(binary.Left, out var left) || !values.TryGetValue(binary.Right, out var right))
			return false;

		var leftType = left is MirIntegerConvert leftConversion ? leftConversion.SourceType : left.Type;
		var rightType = right is MirIntegerConvert rightConversion ? rightConversion.SourceType : right.Type;

		return HirVerifier.IsValidPrimitiveBinary(body.NativeIntegerBits, binary.OperationType, binary.Type,
			binary.Operator, binary.Builtin, binary.EdgeChecks, binary.UseUnsignedIntegerSemantics, leftType, rightType);
	}

	/// <summary>
	/// Checks that a floating cast guard is followed by the matching numeric cast
	/// instruction.
	/// </summary>
	private static bool ValidateFloatCastGuard(MirBody body, MirFloatCastBranch cast)
	{
		var guarded = body.Blocks[cast.Valid.Target.Ordinal].Instructions.FirstOrDefault();
		if (guarded is not MirScalarUnary unary)
			return false;

		if (unary.Operand != cast.Operand)
			return false;

		if (!unary.Type.Equals(cast.Target))
			return false;

		return unary.Selection.Kind == ScalarUnaryKind.NumericCast;
	}

	/// <summary>
	/// Validates the returned value type and exact exit scope path of a return.
	/// </summary>
	private static bool ValidateReturn(MirBody body, Dictionary<HirRegionId, MirScope> scopes, MirBlock block,
		MirReturn returned, Dictionary<MirValueId, MirValueInstruction> values)
	{
		if (returned.ExitedScopes.IsDefault || returned.TransferredBackings.IsDefault)
			return false;

		var expectedPath = MirScopeTransitions.ExitPath(scopes, block.Scope);
		if (!returned.ExitedScopes.SequenceEqual(expectedPath))
			return false;

		if (returned.TransferredBackings.Distinct().Count() != returned.TransferredBackings.Length)
			return false;

		if (returned.Value is { } value)
		{
			if (ValueType(value, values) is not { } type)
				return false;

			return type.Equals(body.Signature.ReturnType);
		}

		return body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity)
			&& returned.TransferredBackings.IsEmpty;
	}

	/// <summary>
	/// Checks that a value definition exists and dominates or precedes its use.
	/// </summary>
	private static bool ValueAvailable(MirBody body, MirControlFlow flow, MirBlock useBlock, MirValueId id, int use,
		Dictionary<MirValueId, MirValueInstruction> values)
	{
		if (!values.ContainsKey(id))
			return false;

		if (!BlockExists(body, id.Block))
			return false;

		var definition = body.Blocks[id.Block.Ordinal];
		if (id.Ordinal < 0 || id.Ordinal >= definition.Instructions.Length)
			return false;

		if (id.Block == useBlock.Id)
			return id.Ordinal < use;

		return flow.Dominates(id.Block, useBlock.Id);
	}

	/// <summary>
	/// Checks that a place definition exists and dominates or precedes its use.
	/// </summary>
	private static bool PlaceAvailable(MirBody body, MirControlFlow flow, MirBlock useBlock, MirPlaceId id, int use,
		Dictionary<MirPlaceId, MirPlaceInstruction> places)
	{
		if (!places.ContainsKey(id))
			return false;

		if (!BlockExists(body, id.Block))
			return false;

		var definition = body.Blocks[id.Block.Ordinal];
		if (id.Ordinal < 0 || id.Ordinal >= definition.Instructions.Length)
			return false;

		if (id.Block == useBlock.Id)
			return id.Ordinal < use;

		return flow.Dominates(id.Block, useBlock.Id);
	}

	/// <summary>
	/// Checks whether the value table contains the given value identity.
	/// </summary>
	private static bool ValueExists(MirValueId id, Dictionary<MirValueId, MirValueInstruction> values)
	{
		return values.ContainsKey(id);
	}

	/// <summary>
	/// Checks whether the place table contains the given place identity.
	/// </summary>
	private static bool PlaceExists(MirPlaceId id, Dictionary<MirPlaceId, MirPlaceInstruction> places)
	{
		return places.ContainsKey(id);
	}

	/// <summary>
	/// Returns the declared type of a known value identity, or null when absent.
	/// </summary>
	private static TypeIdentity? ValueType(MirValueId id, Dictionary<MirValueId, MirValueInstruction> values)
	{
		return values.TryGetValue(id, out var value) ? value.Type : null;
	}

	/// <summary>
	/// Checks whether the block identity belongs to the current graph revision.
	/// </summary>
	private static bool BlockExists(MirBody body, MirBlockId id)
	{
		return ReferenceEquals(id.Revision, body.Revision)
			&& id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
	}

	/// <summary>
	/// Checks that an origin belongs to the same source file as the root scope.
	/// </summary>
	private static bool OriginValid(HirOrigin origin, MirScope root)
	{
		return origin is not null && origin.FilePath == root.Origin.FilePath;
	}
}
