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
			|| !MirLowerer.SupportsSignature(body.Signature) || body.Blocks.IsDefaultOrEmpty || body.Scopes.IsDefaultOrEmpty
			|| body.Locals.IsDefault || body.Locals.Length < body.Signature.Parameters.Length
			|| !IsBlock(body.Entry))
		{
			return false;
		}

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
		var declarationBlocks = new Dictionary<HirLocalId, MirBlockId>();
		for (var index = 0; index < body.Locals.Length; index++)
		{
			var local = body.Locals[index];
			var isParameter = index < body.Signature.Parameters.Length;
			if (local.Id != new HirLocalId(body.SourceRevision, index) || !ScalarPrimitiveFacts.IsScalar(local.Type)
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

			foreach (var instruction in block.Instructions)
			{
				if (instruction is MirStorageBegin begin && (GetLocal(begin.Local) is not { IsParameter: false }
					|| !declarations.TryAdd(begin.Local, block.Scope) || !declarationBlocks.TryAdd(begin.Local, block.Id)))
				{
					return false;
				}
			}
		}

		if (declarations.Count != body.Locals.Length || scopes.Values.Any(scope => !OriginIsValid(scope.Origin)))
			return false;

		var visited = new HashSet<MirBlockId>();
		var pending = new Stack<MirBlockId>();
		pending.Push(body.Entry);
		while (pending.TryPop(out var blockId))
		{
			if (!visited.Add(blockId))
				continue;

			var block = body.Blocks[blockId.Ordinal];
			if (!VerifyBlock(block))
				return false;
		}

		return visited.Count == body.Blocks.Length;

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
			var begun = new HashSet<HirLocalId>();
			var initialized = new HashSet<HirLocalId>();
			for (var index = 0; index < block.Instructions.Length; index++)
			{
				var instruction = block.Instructions[index];
				if (instruction is null || !OriginIsValid(instruction.Origin))
					return false;

				switch (instruction)
				{
					case MirStorageBegin begin when begun.Add(begin.Local):
						break;

					case MirInitialize initialize when begun.Contains(initialize.Local) && initialized.Add(initialize.Local)
						&& GetLocal(initialize.Local) is { } local && Value(initialize.Value, index) is { } initial
						&& initial.Type.Equals(local.Type):
						break;

					case MirLocalAddress address when GetLocal(address.Local) is { } addressed && scopePath.Contains(declarations[address.Local])
						&& (addressed.IsParameter || declarationBlocks[address.Local] != block.Id || begun.Contains(address.Local))
						&& addressed.Type.Equals(address.Type) && addressed.IsMutable == address.IsWritable:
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
				if (!IsBlock(edge.Target) || edge.ExitedScopes.IsDefault || edge.EnteredScopes.IsDefault)
					return false;

				var expected = MirScopeTransitions.Between(scopes, block.Scope, body.Blocks[edge.Target.Ordinal].Scope, edge.Target);
				if (!edge.ExitedScopes.SequenceEqual(expected.ExitedScopes) || !edge.EnteredScopes.SequenceEqual(expected.EnteredScopes))
					return false;

				pending.Push(edge.Target);
				return true;
			}

			MirValueInstruction? Value(MirValueId id, int use)
			{
				return id.Block == block.Id && id.Ordinal >= 0 && id.Ordinal < use
					&& block.Instructions[id.Ordinal] is MirValueInstruction value && ScalarPrimitiveFacts.IsScalar(value.Type)
					? value : null;
			}

			MirPlaceInstruction? Place(MirPlaceId id, int use)
			{
				return id.Block == block.Id && id.Ordinal >= 0 && id.Ordinal < use
					? block.Instructions[id.Ordinal] as MirPlaceInstruction : null;
			}

			bool VerifyBinary(MirScalarBinary binary, int use)
			{
				var left = Value(binary.Left, use);
				var right = Value(binary.Right, use);
				if (left is null || right is null || binary.Left.Ordinal >= binary.Right.Ordinal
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
				if (!MirLowerer.SupportsCall(selection) || selection.Signature.Callable.IsDependent
					|| !ReferenceEquals(selection.Signature.Callable.Universe, body.Signature.Callable.Universe)
					|| !call.Type.Equals(selection.Signature.ReturnType) || call.Arguments.IsDefault
					|| call.Arguments.Length != selection.Arguments.Length)
				{
					return false;
				}

				var previous = -1;
				for (var index = 0; index < call.Arguments.Length; index++)
				{
					var id = call.Arguments[index];
					var argument = selection.Arguments[index];
					if (id.Ordinal <= previous || Value(id, use) is not { } actual || !actual.Type.Equals(argument.ParameterType) || actual.Origin != argument.Origin
						|| (actual is MirDefaultConstant) != (argument.Default is not null)
						|| argument.Default is { } defaultValue && (actual is not MirDefaultConstant literal
							|| literal.Value != defaultValue || literal.Origin != argument.Origin))
					{
						return false;
					}

					previous = id.Ordinal;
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
