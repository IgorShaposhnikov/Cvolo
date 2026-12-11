using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Checks the exact frozen graph, including typed operand availability,
/// scope transitions and selected scalar contracts. It does not certify
/// definite assignment of source locals or any ownership/effect proof.
/// </summary>
internal static class MirStructuralVerifier
{
	internal static bool IsValid(MirBody body)
	{
		if (body.NativeIntegerBits is not (32 or 64) || body.Signature.Callable.IsDependent
			|| !MirTypeContracts.SupportsSignature(body.Signature, body.StorageShapes) || body.Blocks.IsDefaultOrEmpty || body.Scopes.IsDefaultOrEmpty
			|| body.Locals.IsDefault || body.Locals.Length < body.Signature.Parameters.Length
			|| !IsBlock(body.Entry))
		{
			return false;
		}

		if (body.GlobalStorage.Any(pair => !pair.Key.Equals(pair.Value.Identity) || !pair.Key.IsNominalDeclaration
			|| !ReferenceEquals(pair.Key.Universe, body.Signature.Callable.Universe) || string.IsNullOrWhiteSpace(pair.Value.QualifiedName)
			|| pair.Value.IsForeign || pair.Value.ForeignLinkage is not null || !MirTypeContracts.SupportsValue(pair.Value.Type, body.StorageShapes)))
			return false;

		var scopes = new Dictionary<HirRegionId, MirScope>();
		foreach (var scope in body.Scopes)
		{
			if (!ReferenceEquals(scope.Id.Revision, body.SourceRevision) || scope.Id.Ordinal < 0
				|| (scope.Parent is { } parent ? !scopes.ContainsKey(parent) : scope.Id != body.RootScope)
				|| !scopes.TryAdd(scope.Id, scope))
			{
				return false;
			}
		}

		if (!scopes.TryGetValue(body.RootScope, out var root) || root.Parent is not null || body.Blocks[body.Entry.Ordinal].Scope != body.RootScope)
			return false;

		var declarations = new Dictionary<HirLocalId, HirRegionId>();
		var declarationSites = new Dictionary<HirLocalId, (MirBlockId Block, int Ordinal)>();
		var initializationSites = new HashSet<HirLocalId>();
		for (var index = 0; index < body.Locals.Length; index++)
		{
			var local = body.Locals[index];
			var isParameter = index < body.Signature.Parameters.Length;
			if (local.Id != new HirLocalId(body.SourceRevision, index) || !MirTypeContracts.SupportsValue(local.Type, body.StorageShapes)
				|| local.IsHeapAllocated || local.IsParameter != isParameter || !OriginIsValid(local.Origin)
				|| isParameter && (local.IsMutable || !local.Type.Equals(body.Signature.Parameters[index].Type)))
			{
				return false;
			}

			if (isParameter)
				declarations.Add(local.Id, body.RootScope);
		}

		for (var index = 0; index < body.Blocks.Length; index++)
		{
			var block = body.Blocks[index];
			if (block.Id != new MirBlockId(body.Revision, index) || !scopes.ContainsKey(block.Scope) || block.Instructions.IsDefault)
				return false;

			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				if (instruction is MirStorageBegin begin && (GetLocal(begin.Local) is not { IsParameter: false }
					|| !declarations.TryAdd(begin.Local, block.Scope) || !declarationSites.TryAdd(begin.Local, (block.Id, ordinal))))
				{
					return false;
				}

				if (instruction is MirInitialize initialize && !initializationSites.Add(initialize.Local))
					return false;

				if (instruction is MirBlockParameter && (block.Id == body.Entry
					|| ordinal > 0 && block.Instructions[ordinal - 1] is not MirBlockParameter))
					return false;
			}
		}

		if (declarations.Count != body.Locals.Length || scopes.Values.Any(scope => !OriginIsValid(scope.Origin)))
			return false;

		var flow = MirControlFlow.Create(body);
		if (flow is null)
			return false;

		var cleanup = MirCleanupRouting.Create(body, flow, scopes);
		return cleanup is not null && body.Blocks.All(VerifyBlock) && MirCleanupActivationVerifier.IsValid(body, scopes);

		bool OriginIsValid(HirOrigin origin)
		{
			return origin is not null && origin.FilePath == root.Origin.FilePath;
		}

		bool IsBlock(MirBlockId id)
		{
			return ReferenceEquals(id.Revision, body.Revision) && id.Ordinal >= 0 && id.Ordinal < body.Blocks.Length;
		}

		HirLocal? GetLocal(HirLocalId id)
		{
			return ReferenceEquals(id.Revision, body.SourceRevision) && id.Ordinal >= 0 && id.Ordinal < body.Locals.Length
				? body.Locals[id.Ordinal] : null;
		}

		bool VerifyBlock(MirBlock block)
		{
			var scopePath = MirScopeTransitions.ExitPath(scopes, block.Scope);
			for (var index = 0; index < block.Instructions.Length; index++)
			{
				var instruction = block.Instructions[index];
				if (instruction is null || !OriginIsValid(instruction.Origin))
					return false;

				switch (instruction)
				{
					case MirStorageBegin:
						break;

					case MirFinallyActivate:
						break;

					case MirDeferRegister registration when !registration.Captures.IsDefault
						&& registration.Captures.All(capture => GetLocal(capture) is { IsParameter: false, IsMutable: false }
							&& LocalAvailable(capture, index)):
						break;

					case MirCleanupValue staged when cleanup!.IsContinuationValue(block.Id, index, staged):
						break;

					case MirInitialize initialize when LocalAvailable(initialize.Local, index)
						&& GetLocal(initialize.Local) is { IsParameter: false } local && Value(initialize.Value, index) is { } initial
						&& initial.Type.Equals(local.Type):
						break;

					case MirLocalAddress address when GetLocal(address.Local) is { } addressed && LocalAvailable(address.Local, index)
						&& addressed.Type.Equals(address.Type) && addressed.IsMutable == address.IsWritable:
						break;

					case MirGlobalAddress address when ValidGlobal(address):
						break;

					case MirRead read when Place(read.Place, index) is { } readPlace && readPlace.Type.Equals(read.Type):
						break;

					case MirStore store when Place(store.Place, index) is { IsWritable: true } target
						&& Value(store.Value, index) is { } stored && target.Type.Equals(stored.Type):
						break;

					case MirIntegerConstant literal when IsIntegerConstant(literal):
						break;

					case MirBooleanConstant literal when literal.Type.Equals(TypeSymbol.Bool.Identity):
						break;

					case MirFloatingConstant literal when literal.Type.Equals(TypeSymbol.Double.Identity)
						|| literal.Type.Equals(TypeSymbol.Float.Identity) && literal.Bits <= uint.MaxValue:
						break;

					case MirBlockParameter parameter when MirTypeContracts.SupportsValue(parameter.Type, body.StorageShapes):
						break;

					case MirEnumConstant enumeration when body.StorageShapes.GetValueOrDefault(enumeration.Type) is HirEnumShape shape
						&& MirTypeContracts.SupportsValue(enumeration.Type, body.StorageShapes)
						&& enumeration.VariantOrdinal >= 0 && enumeration.VariantOrdinal < shape.Values.Length:
						break;

					case MirEnumTest test when Value(test.Operand, index) is { } tested
						&& body.StorageShapes.GetValueOrDefault(tested.Type) is HirEnumShape enumeration
						&& test.VariantOrdinal >= 0 && test.VariantOrdinal < enumeration.Values.Length:
						break;

					case MirResultValue result when VerifyResult(result, index):
						break;

					case MirResultPayload payload when VerifyPayload(payload, index):
						break;

					case MirCharacterConstant literal when literal.Type.Equals(TypeSymbol.Char.Identity):
						break;

					case MirDefaultConstant literal when HirVerifier.IsValidScalarDefault(body.NativeIntegerBits, literal.Type, literal.Value):
						break;

					case MirIntegerConvert conversion when Value(conversion.Operand, index) is { } original
						&& original.Type.Equals(conversion.SourceType) && ScalarPrimitiveFacts.IsInteger(conversion.SourceType)
						&& ScalarPrimitiveFacts.IsInteger(conversion.Type) && !conversion.SourceType.Equals(conversion.Type):
						break;

					case MirScalarUnary unary when Value(unary.Operand, index) is { } operand && unary.Selection.IsValid()
						&& !unary.Selection.IsMutation && unary.Selection.Kind != ScalarUnaryKind.NumericCast
						&& operand.Type.Equals(unary.Selection.OperandType) && unary.Type.Equals(unary.Selection.ResultType):
						break;

					case MirScalarBinary binary when VerifyBinary(binary, index):
						break;

					case MirInvoke call when VerifyCall(call, index):
						break;

					default:
						return false;
				}
			}

			if (block.Terminator is null || !OriginIsValid(block.Terminator.Origin))
				return false;

			switch (block.Terminator)
			{
				case MirGoto jump:
					return VerifyEdge(jump.Edge);

				case MirBranch branch:
					return Value(branch.Condition, block.Instructions.Length) is { } condition
						&& condition.Type.Equals(TypeSymbol.Bool.Identity) && VerifyEdge(branch.WhenTrue) && VerifyEdge(branch.WhenFalse);

				case MirResultBranch resultBranch:
					return Value(resultBranch.Result, block.Instructions.Length) is { } tagged
						&& body.StorageShapes.GetValueOrDefault(tagged.Type) is HirResultShape
						&& resultBranch.Ok.Target != resultBranch.Err.Target && VerifyEdge(resultBranch.Ok) && VerifyEdge(resultBranch.Err);

				case MirEnterCleanup enter:
					return (enter.Staged is not { } staged || Value(staged, block.Instructions.Length) is not null)
						&& VerifyEdge(enter.Entry);

				case MirResumeCleanup resume:
					return !resume.Routes.IsDefaultOrEmpty && resume.Routes.All(route => VerifyEdge(route.Continuation));

				case MirReturn returned:
					return !returned.ExitedScopes.IsDefault && returned.ExitedScopes.SequenceEqual(scopePath)
						&& (returned.Value is { } result
							? Value(result, block.Instructions.Length) is { } value && value.Type.Equals(body.Signature.ReturnType)
							: body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity));

				default:
					return false;
			}

			bool VerifyEdge(MirEdge edge)
			{
				if (!IsBlock(edge.Target) || edge.ExitedScopes.IsDefault || edge.EnteredScopes.IsDefault || edge.Arguments.IsDefault)
					return false;

				var expected = MirScopeTransitions.Between(scopes, block.Scope, body.Blocks[edge.Target.Ordinal].Scope, edge.Target);
				if (!edge.ExitedScopes.SequenceEqual(expected.ExitedScopes) || !edge.EnteredScopes.SequenceEqual(expected.EnteredScopes))
					return false;

				var parameters = body.Blocks[edge.Target.Ordinal].Instructions.TakeWhile(instruction => instruction is MirBlockParameter)
					.Cast<MirBlockParameter>().ToArray();
				if (edge.Arguments.Length != parameters.Length)
					return false;

				for (var index = 0; index < parameters.Length; index++)
				{
					if (Value(edge.Arguments[index], block.Instructions.Length) is not { } argument
						|| !argument.Type.Equals(parameters[index].Type))
						return false;
				}

				return true;
			}

			bool Available(MirBlockId definition, int ordinal, int use)
			{
				return IsBlock(definition) && ordinal >= 0 && ordinal < body.Blocks[definition.Ordinal].Instructions.Length
					&& (definition == block.Id ? ordinal < use : flow!.Dominates(definition, block.Id));
			}

			bool LocalAvailable(HirLocalId id, int use)
			{
				return GetLocal(id) is { } local && scopePath.Contains(declarations[id])
					&& cleanup!.AllowsLocal(scopePath, declarations[id], id)
					&& (local.IsParameter || declarationSites.TryGetValue(id, out var site) && Available(site.Block, site.Ordinal, use));
			}

			MirValueInstruction? Value(MirValueId id, int use)
			{
				return Available(id.Block, id.Ordinal, use)
					&& body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] is MirValueInstruction value
					&& MirTypeContracts.SupportsValue(value.Type, body.StorageShapes) ? value : null;
			}

			MirPlaceInstruction? Place(MirPlaceId id, int use)
			{
				if (!Available(id.Block, id.Ordinal, use))
					return null;

				return body.Blocks[id.Block.Ordinal].Instructions[id.Ordinal] switch
				{
					MirLocalAddress address when LocalAvailable(address.Local, use) => address,
					MirGlobalAddress address when ValidGlobal(address) => address,
					_ => null
				};
			}

			bool ValidGlobal(MirGlobalAddress address)
			{
				return body.GlobalStorage.TryGetValue(address.Global, out var global) && global.Type.Equals(address.Type)
					&& global.IsMutable == address.IsWritable;
			}

			bool Before(MirValueId earlier, MirValueId later)
			{
				return earlier.Block == later.Block ? earlier.Ordinal < later.Ordinal : flow!.Dominates(earlier.Block, later.Block);
			}

			bool VerifyResult(MirResultValue result, int use)
			{
				if (!MirTypeContracts.SupportsValue(result.Type, body.StorageShapes)
					|| body.StorageShapes.GetValueOrDefault(result.Type) is not HirResultShape shape)
					return false;

				var variant = result.VariantOrdinal == shape.Ok.Ordinal ? shape.Ok
					: result.VariantOrdinal == shape.Err.Ordinal ? shape.Err : null;
				return variant is not null && (result.Payload is { } operand
					? Value(operand, use) is { } payload && payload.Type.Equals(variant.Payload)
					: variant.Payload.Equals(TypeSymbol.Void.Identity));
			}

			bool VerifyPayload(MirResultPayload payload, int use)
			{
				if (Value(payload.Result, use) is not { } result
					|| body.StorageShapes.GetValueOrDefault(result.Type) is not HirResultShape shape
					|| flow!.Predecessors(block.Id) is not { Count: 1 } predecessors
					|| body.Blocks[predecessors[0].Ordinal].Terminator is not MirResultBranch guard
					|| guard.Result != payload.Result)
					return false;

				var variant = guard.Ok.Target == block.Id ? shape.Ok : guard.Err.Target == block.Id ? shape.Err : null;
				return variant is not null && payload.VariantOrdinal == variant.Ordinal
					&& payload.Type.Equals(variant.Payload) && !payload.Type.Equals(TypeSymbol.Void.Identity);
			}

			bool VerifyBinary(MirScalarBinary binary, int use)
			{
				var left = Value(binary.Left, use);
				var right = Value(binary.Right, use);
				if (left is null || right is null || !Before(binary.Left, binary.Right)
					|| !left.Type.Equals(binary.OperationType) || !right.Type.Equals(binary.OperationType)
					|| binary.Builtin is BuiltinBinaryOperatorKind.BooleanLogicalAnd or BuiltinBinaryOperatorKind.BooleanLogicalOr)
				{
					return false;
				}

				var leftType = left is MirIntegerConvert leftConversion ? leftConversion.SourceType : left.Type;
				var rightType = right is MirIntegerConvert rightConversion ? rightConversion.SourceType : right.Type;
				return HirVerifier.IsValidPrimitiveBinary(body.NativeIntegerBits, binary.OperationType, binary.Type, binary.Operator,
					binary.Builtin, default, binary.UseUnsignedIntegerSemantics, leftType, rightType);
			}

			bool VerifyCall(MirInvoke call, int use)
			{
				var selection = call.Selection;
				if (!MirTypeContracts.SupportsCall(selection, body.StorageShapes) || selection.Signature.Callable.IsDependent
					|| !ReferenceEquals(selection.Signature.Callable.Universe, body.Signature.Callable.Universe)
					|| !call.Type.Equals(selection.Signature.ReturnType) || call.Arguments.IsDefault
					|| call.Arguments.Length != selection.Arguments.Length)
				{
					return false;
				}

				MirValueId? previous = null;
				for (var index = 0; index < call.Arguments.Length; index++)
				{
					var id = call.Arguments[index];
					var argument = selection.Arguments[index];
					if (previous is { } earlier && !Before(earlier, id) || Value(id, use) is not { } actual || !actual.Type.Equals(argument.ParameterType) || actual.Origin != argument.Origin
						|| (actual is MirDefaultConstant) != (argument.Default is not null)
						|| argument.Default is { } defaultValue && (actual is not MirDefaultConstant literal
							|| literal.Value != defaultValue || literal.Origin != argument.Origin))
					{
						return false;
					}

					previous = id;
				}

				return true;
			}
		}

		bool IsIntegerConstant(MirIntegerConstant constant)
		{
			var width = ScalarPrimitiveFacts.IntegerWidth(constant.Type, body.NativeIntegerBits);
			if (width == 0)
				return false;

			if (ScalarPrimitiveFacts.IsSignedInteger(constant.Type))
				width--;

			return width == 64 || constant.Value < (1UL << width);
		}
	}
}
