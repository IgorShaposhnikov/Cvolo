using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Emitter.LLVM.Codegen.TypeLowering;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Realizes the admitted integer/boolean MIR vocabulary. No source
/// expression, local name, overload lookup or AST control-flow lowering
/// is used. All branches, operands and phi incoming values are taken
/// from the exact strict graph.
/// </summary>
internal sealed class MirScalarBodyEmitter(CodegenContext codegen, MirScalarModulePlan plan, Action emitTrap)
{
	private LLVMBuilderRef Builder => codegen.Builder;

	internal void Emit()
	{
		// Check every declared physical signature before creating a body.
		foreach (var body in plan.Bodies)
		{
			if (!codegen.Globals.ContainsKey(body.Name) || !codegen.FunctionTypes.TryGetValue(body.Name, out var actual)
				|| !actual.Equals(InternalAbiLowering.Build(codegen, body.Abi)))
				throw new InvalidOperationException("Declared LLVM transport differs from the admitted MIR signature.");
		}

		foreach (var body in plan.Bodies)
		{
			EmitBody(body);
		}
	}

	private LLVMTypeRef Lower(TypeIdentity identity)
	{
		return codegen.Types.Lower(plan.Types[identity]);
	}

	private void EmitBody(MirScalarModulePlan.Body selected)
	{
		var graph = selected.Graph;
		var function = codegen.Globals[selected.Name];
		var prologue = function.AppendBasicBlock("mir_prologue");
		var blocks = graph.Blocks.ToDictionary(block => block.Id, block => function.AppendBasicBlock($"mir_{block.Id.Ordinal}"));
		var values = new Dictionary<MirValueId, LLVMValueRef>();
		var places = new Dictionary<MirPlaceId, LLVMValueRef>();
		var locals = new Dictionary<HirLocalId, LLVMValueRef>();

		Builder.PositionAtEnd(prologue);
		foreach (var local in graph.Locals)
		{
			var type = Lower(local.Type);
			var symbol = plan.Types[local.Type];
			if (codegen.PreparedCompilation is not { } preparation || !preparation.TryGetPreparedLayout(symbol, out var layout))
				throw new InvalidOperationException("MIR local lacks prepared physical storage.");

			AbiStorageVerifier.Verify(codegen, symbol.Name, type, layout.Size, layout.Alignment);
			var address = Builder.BuildAlloca(type, $"mir_local_{local.Id.Ordinal}");
			locals.Add(local.Id, address);
			if (local.IsParameter)
				Builder.BuildStore(function.GetParam((uint)local.Id.Ordinal), address);
		}

		Builder.BuildBr(blocks[graph.Entry]);

		// Phi nodes must precede all other instructions. Their incoming
		// values are installed after all dominating definitions exist,
		// including definitions on a later-emitted loop backedge.
		foreach (var block in graph.Blocks)
		{
			Builder.PositionAtEnd(blocks[block.Id]);
			for (var ordinal = 0; ordinal < block.Instructions.Length && block.Instructions[ordinal] is MirBlockParameter parameter; ordinal++)
			{
				values.Add(new MirValueId(block.Id, ordinal), Builder.BuildPhi(Lower(parameter.Type), $"mir_phi_{ordinal}"));
			}
		}

		// The block storage order is not an SSA emission order. A strict
		// dominator always has fewer dominators than the block it dominates.
		var flow = MirControlFlow.Create(graph) ?? throw new InvalidOperationException("Admitted MIR control flow is invalid.");
		foreach (var block in graph.Blocks.OrderBy(block => graph.Blocks.Count(candidate => flow.Dominates(candidate.Id, block.Id))))
		{
			Builder.PositionAtEnd(blocks[block.Id]);
			for (var ordinal = 0; ordinal < block.Instructions.Length; ordinal++)
			{
				var instruction = block.Instructions[ordinal];
				var id = new MirValueId(block.Id, ordinal);
				switch (instruction)
				{
					case MirBlockParameter or MirStorageBegin:
						break;

					case MirLocalAddress address:
						places.Add(new MirPlaceId(block.Id, ordinal), locals[address.Local]);
						break;

					case MirInitialize initialize:
						Builder.BuildStore(Value(initialize.Value), locals[initialize.Local]);
						break;

					case MirStore store:
						Builder.BuildStore(Value(store.Value), places[store.Place]);
						break;

					case MirValueInstruction value:
						var emitted = EmitValue(value);
						if (!value.Type.Equals(TypeSymbol.Void.Identity))
							values.Add(id, emitted);
						break;

					default:
						throw new InvalidOperationException("Unsupported MIR instruction escaped module admission.");
				}
			}

			switch (block.Terminator)
			{
				case MirGoto jump:
					Builder.BuildBr(blocks[jump.Edge.Target]);
					break;

				case MirBranch branch:
					Builder.BuildCondBr(Value(branch.Condition), blocks[branch.WhenTrue.Target], blocks[branch.WhenFalse.Target]);
					break;

				case MirIntegerBranch guard:
					Builder.BuildCondBr(EmitIntegerGuard(guard, Value(guard.Left), Value(guard.Right)), blocks[guard.Valid.Target], blocks[guard.Invalid.Target]);
					break;

				case MirReturn { Value: { } result }:
					Builder.BuildRet(Value(result));
					break;

				case MirReturn:
					Builder.BuildRetVoid();
					break;

				case MirTrap:
					emitTrap();
					break;

				default:
					throw new InvalidOperationException("Unsupported MIR terminator escaped module admission.");
			}
		}

		foreach (var block in graph.Blocks)
		{
			foreach (var edge in MirControlFlow.Successors(block.Terminator))
			{
				for (var ordinal = 0; ordinal < edge.Arguments.Length; ordinal++)
				{
					var phi = Value(new MirValueId(edge.Target, ordinal));
					phi.AddIncoming(new[] { Value(edge.Arguments[ordinal]) }, new[] { blocks[block.Id] }, 1);
				}
			}
		}

		LLVMValueRef Value(MirValueId id)
		{
			return values[id];
		}

		LLVMValueRef EmitValue(MirValueInstruction instruction)
		{
			return instruction switch
			{
				MirIntegerConstant constant => LLVMValueRef.CreateConstInt(Lower(constant.Type), constant.Value),
				MirBooleanConstant constant => LLVMValueRef.CreateConstInt(LLVMTypeRef.Int1, constant.Value ? 1UL : 0UL),
				MirRead read => Builder.BuildLoad2(Lower(read.Type), places[read.Place], "mir_read"),
				MirIntegerConvert convert => ConvertInteger(Value(convert.Operand), convert.SourceType, convert.Type),
				MirScalarUnary unary => EmitUnary(unary, Value(unary.Operand)),
				MirScalarBinary binary => EmitBinary(binary, Value(binary.Left), Value(binary.Right)),
				MirInvoke call => EmitCall(call),
				_ => throw new InvalidOperationException("Unsupported scalar MIR value escaped module admission.")
			};
		}

		LLVMValueRef EmitCall(MirInvoke call)
		{
			var target = plan.ByCallable[call.Selection.Signature.Callable];
			return Builder.BuildCall2(codegen.FunctionTypes[target.Name], codegen.Globals[target.Name], call.Arguments.Select(Value).ToArray(),
				call.Type.Equals(TypeSymbol.Void.Identity) ? "" : "mir_call");
		}
	}

	private LLVMValueRef ConvertInteger(LLVMValueRef operand, TypeIdentity source, TypeIdentity target)
	{
		var type = Lower(target);
		if (operand.TypeOf.IntWidth == type.IntWidth)
			return operand;

		if (operand.TypeOf.IntWidth > type.IntWidth)
			return Builder.BuildTrunc(operand, type, "mir_trunc");

		return ScalarPrimitiveFacts.IsSignedInteger(source)
			? Builder.BuildSExt(operand, type, "mir_sext")
			: Builder.BuildZExt(operand, type, "mir_zext");
	}

	private LLVMValueRef EmitUnary(MirScalarUnary unary, LLVMValueRef operand)
	{
		return unary.Selection.Kind switch
		{
			ScalarUnaryKind.Plus => operand,
			ScalarUnaryKind.Negate => Builder.BuildNeg(operand),
			ScalarUnaryKind.BitwiseNot or ScalarUnaryKind.LogicalNot => Builder.BuildNot(operand),
			ScalarUnaryKind.IntegerCast => ConvertInteger(operand, unary.Selection.OperandType, unary.Type),
			_ => throw new InvalidOperationException("Unsupported scalar MIR unary operation.")
		};
	}

	private LLVMValueRef EmitBinary(MirScalarBinary binary, LLVMValueRef left, LLVMValueRef right)
	{
		var unsigned = binary.UseUnsignedIntegerSemantics;
		return binary.Builtin switch
		{
			BuiltinBinaryOperatorKind.IntegerArithmetic => binary.Operator switch
			{
				"+" => Builder.BuildAdd(left, right),
				"-" => Builder.BuildSub(left, right),
				"*" => Builder.BuildMul(left, right),
				"/" => unsigned ? Builder.BuildUDiv(left, right) : Builder.BuildSDiv(left, right),
				"%" => unsigned ? Builder.BuildURem(left, right) : Builder.BuildSRem(left, right),
				_ => throw new InvalidOperationException("Unsupported scalar MIR arithmetic.")
			},
			BuiltinBinaryOperatorKind.IntegerComparison or BuiltinBinaryOperatorKind.BooleanComparison =>
				Builder.BuildICmp(Comparison(binary.Operator, unsigned), left, right),
			BuiltinBinaryOperatorKind.IntegerBitwise => binary.Operator switch
			{
				"&" => Builder.BuildAnd(left, right),
				"|" => Builder.BuildOr(left, right),
				"^" => Builder.BuildXor(left, right),
				_ => throw new InvalidOperationException("Unsupported scalar MIR bitwise operation.")
			},
			BuiltinBinaryOperatorKind.ShiftLeft => Builder.BuildShl(left, right),
			BuiltinBinaryOperatorKind.ShiftRightArithmetic => Builder.BuildAShr(left, right),
			BuiltinBinaryOperatorKind.ShiftRightLogical => Builder.BuildLShr(left, right),
			_ => throw new InvalidOperationException("Unsupported scalar MIR binary operation.")
		};
	}

	private static LLVMIntPredicate Comparison(string operation, bool unsigned)
	{
		return operation switch
		{
			"==" => LLVMIntPredicate.LLVMIntEQ,
			"!=" => LLVMIntPredicate.LLVMIntNE,
			"<" => unsigned ? LLVMIntPredicate.LLVMIntULT : LLVMIntPredicate.LLVMIntSLT,
			">" => unsigned ? LLVMIntPredicate.LLVMIntUGT : LLVMIntPredicate.LLVMIntSGT,
			"<=" => unsigned ? LLVMIntPredicate.LLVMIntULE : LLVMIntPredicate.LLVMIntSLE,
			">=" => unsigned ? LLVMIntPredicate.LLVMIntUGE : LLVMIntPredicate.LLVMIntSGE,
			_ => throw new InvalidOperationException("Unsupported scalar MIR comparison.")
		};
	}

	/// <summary>
	/// Emits only the selected domain predicate. The graph already
	/// contains the valid and trapping successors. Unsigned comparison
	/// with the original width rejects negative counts as well.
	/// </summary>
	private LLVMValueRef EmitIntegerGuard(MirIntegerBranch guard, LLVMValueRef left, LLVMValueRef right)
	{
		var checks = guard.Checks;
		if (checks.ShiftCountDomain)
			return Builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, right, LLVMValueRef.CreateConstInt(right.TypeOf, (ulong)checks.ValueBitWidth));

		if (!checks.DivisorNonZero)
			throw new InvalidOperationException("Unknown scalar MIR integer guard.");

		var valid = Builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, right, LLVMValueRef.CreateConstInt(right.TypeOf, 0));
		if (!checks.SignedMinMinusOne)
			return valid;

		var minimum = LLVMValueRef.CreateConstInt(left.TypeOf, 1UL << (checks.ValueBitWidth - 1));
		var minusOne = LLVMValueRef.CreateConstInt(right.TypeOf, ulong.MaxValue);
		var overflow = Builder.BuildAnd(Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, left, minimum),
			Builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, right, minusOne));
		return Builder.BuildAnd(valid, Builder.BuildNot(overflow));
	}
}
