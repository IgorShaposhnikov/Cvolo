using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirScalarControlTests : CompilerTestBase
{
	/// <summary>
	/// The selected shift guard uses the original value width, even
	/// though the actual arithmetic operands have been widened.
	/// </summary>
	[Fact]
	public void ShiftGuardRetainsOriginalWidthAndOperands()
	{
		var (hir, graph) = Lower("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", "Shift");
		var source = Assert.Single(hir.Operations.OfType<HirBinary>());
		var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirIntegerBranch>());
		Assert.Equal(source.EdgeChecks, guard.Checks);
		Assert.Equal(32, guard.Checks.ValueBitWidth);
		var left = Assert.IsType<MirIntegerConvert>(Value(graph, guard.Left));
		Assert.Equal(TypeSymbol.Int.Identity, left.SourceType);
		Assert.Equal(TypeSymbol.Long.Identity, left.Type);
		var operation = Assert.IsType<MirScalarBinary>(graph.Blocks[guard.Valid.Target.Ordinal].Instructions[0]);
		Assert.Equal(guard.Left, operation.Left);
		Assert.Equal(guard.Right, operation.Right);
		Assert.Equal(guard.Checks, operation.EdgeChecks);
		Assert.Equal(MirTrapKind.IntegerDomain, Assert.IsType<MirTrap>(graph.Blocks[guard.Invalid.Target.Ordinal].Terminator).Kind);
	}

	/// <summary>
	/// The divide and float-to-integer conversion retain explicit
	/// terminating failure paths before the arithmetic or cast.
	/// </summary>
	[Fact]
	public void FloatingAndIntegerDomainsAreGuarded()
	{
		var (_, graph) = Lower("NumericConversions/BoundMirNumericDomains.cvl", "Calculate");
		var guards = graph.Blocks.Select(block => block.Terminator).OfType<MirIntegerBranch>().ToArray();
		Assert.Equal(2, guards.Length);
		var division = Assert.Single(guards, guard => guard.Checks.DivisorNonZero);
		Assert.False(division.Checks.SignedMinMinusOne);
		var cast = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirFloatCastBranch>());
		Assert.Equal(TypeSymbol.Int.Identity, cast.Target);
		var converted = Assert.IsType<MirScalarUnary>(graph.Blocks[cast.Valid.Target.Ordinal].Instructions[0]);
		Assert.Equal(cast.Operand, converted.Operand);
		Assert.Equal(ScalarUnaryKind.NumericCast, converted.Selection.Kind);
		Assert.Equal(MirTrapKind.FloatingIntegerRange, Assert.IsType<MirTrap>(graph.Blocks[cast.Invalid.Target.Ordinal].Terminator).Kind);
		Assert.NotEmpty(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirFloatingConvert>()));
	}

	/// <summary>
	/// Short-circuit paths carry the actual evaluated LHS directly to
	/// a boolean join. Only the other path contains the RHS call.
	/// </summary>
	[Fact]
	public void LogicalAndSkipsRightInvocation()
	{
		var (hir, graph) = Lower("NumericConversions/BoundMirNumericDomains.cvl", "Logical");
		var logical = Assert.Single(hir.Operations.OfType<HirBinary>(), binary => binary.Builtin == BuiltinBinaryOperatorKind.BooleanLogicalAnd);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>(), candidate => candidate.Origin == logical.Origin);
		Assert.Equal(branch.Condition, Assert.Single(branch.WhenFalse.Arguments));
		var right = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		Assert.Single(right.Instructions.OfType<MirInvoke>());
		var join = graph.Blocks[branch.WhenFalse.Target.Ordinal];
		Assert.Equal(TypeSymbol.Bool.Identity, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);
		Assert.Equal(join.Id, Assert.IsType<MirGoto>(right.Terminator).Edge.Target);
	}

	/// <summary>
	/// The selected Option result mode determines the actual value
	/// forwarded on Some and the lazy fallback on None.
	/// </summary>
	[Theory]
	[InlineData("ExtractBound", true, false)]
	[InlineData("PreserveBound", false, false)]
	[InlineData("WrapBound", false, true)]
	public void CoalesceKeepsSelectedResultMode(string name, bool extract, bool wrap)
	{
		var (hir, graph) = Lower("Coalesce/BoundFallback/BoundFallback.cvl", name);
		var source = Assert.Single(hir.Operations.OfType<HirCoalesce>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		var someEdge = Assert.IsType<MirGoto>(some.Terminator).Edge;
		var noneEdge = Assert.IsType<MirGoto>(none.Terminator).Edge;
		Assert.Equal(someEdge.Target, noneEdge.Target);
		if (extract)
			Assert.Equal(branch.Option, Assert.IsType<MirOptionPayload>(Value(graph, Assert.Single(someEdge.Arguments))).Option);
		else
			Assert.Equal(branch.Option, Assert.Single(someEdge.Arguments));

		if (wrap)
			Assert.IsType<MirTaggedValue>(Value(graph, Assert.Single(noneEdge.Arguments)));

		if (extract)
		{
			Assert.Empty(some.Instructions.OfType<MirInvoke>());
			Assert.Single(none.Instructions.OfType<MirInvoke>());
		}

		var join = graph.Blocks[someEdge.Target.Ordinal];
		Assert.Equal(source.Type, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);
	}

	/// <summary>
	/// Projected mutations retain a single place for the old read and
	/// store, and the side-effecting array index is invoked only once.
	/// </summary>
	[Fact]
	public void MutationReusesEvaluatedFieldAndIndex()
	{
		var (hir, graph) = Lower("IncrementDecrement/BoundProjectedMutation.cvl", "Calculate");
		foreach (var mutation in hir.Operations.OfType<HirMutation>())
		{
			var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
			var read = Assert.Single(instructions.OfType<MirRead>(), instruction => instruction.Origin == mutation.Origin);
			var store = Assert.Single(instructions.OfType<MirStore>(), instruction => instruction.Origin == mutation.Origin);
			Assert.Equal(read.Place, store.Place);
		}

		var index = Assert.Single(hir.Operations.OfType<HirIndexPlace>(), projection => hir.GetOperation(projection.Index) is HirCall);
		var selected = Assert.IsType<HirCall>(hir.GetOperation(index.Index));
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()),
			call => ReferenceEquals(call.Selection, selected.Selection));
	}

	/// <summary>
	/// Neither a missing guard nor a guard for a different width can
	/// authorize a potentially undefined primitive operation.
	/// </summary>
	[Theory]
	[InlineData("missing-checks")]
	[InlineData("wrong-shift-width")]
	[InlineData("different-operand")]
	public void RejectsMalformedIntegerGuard(string fault)
	{
		var (_, graph) = Lower("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", "Shift");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirIntegerBranch);
		var guard = Assert.IsType<MirIntegerBranch>(block.Terminator);
		var success = graph.Blocks[guard.Valid.Target.Ordinal];
		var operation = Assert.IsType<MirScalarBinary>(success.Instructions[0]);
		switch (fault)
		{
			case "missing-checks":
				success = success with { Instructions = success.Instructions.SetItem(0, operation with { EdgeChecks = default }) };
				break;

			case "wrong-shift-width":
				{
					var checks = guard.Checks with { ValueBitWidth = 64 };
					block = block with { Terminator = guard with { Checks = checks } };
					success = success with { Instructions = success.Instructions.SetItem(0, operation with { EdgeChecks = checks }) };
					break;
				}

			case "different-operand":
				block = block with { Terminator = guard with { Right = guard.Left } };
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(fault));
		}

		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block).SetItem(success.Id.Ordinal, success) };
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// User operators retain the exact selected signatures and reuse
	/// ordinary invocation after each operand has been evaluated once.
	/// </summary>
	[Theory]
	[InlineData("Calculate", 3)]
	[InlineData("Compound", 1)]
	public void UserOperatorsLowerToSelectedInvocations(string function, int operatorCount)
	{
		var (hir, graph) = Lower("OperatorOverloads/BoundMirOperatorOrder.cvl", function);
		var operators = hir.Operations.Where(operation => operation is HirUserBinary or HirUserUnary).ToArray();
		Assert.Equal(operatorCount, operators.Length);
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).ToArray();
		foreach (var operation in operators)
		{
			var signature = operation switch
			{
				HirUserBinary binary => binary.Signature,
				HirUserUnary unary => unary.Signature,
				_ => throw new InvalidOperationException()
			};
			var call = Assert.Single(calls, candidate => candidate.Origin == operation.Origin
				&& candidate.Selection.Signature.Callable.Equals(signature.Callable));
			Assert.Same(signature, call.Selection.Signature);
			Assert.Null(call.Receiver);
			Assert.Equal(signature.Parameters.Length, call.Arguments.Length);
			Assert.Equal(signature.Parameters.Select(parameter => parameter.Type),
				call.Arguments.Select(argument => Assert.IsAssignableFrom<MirValueInstruction>(Value(graph, argument)).Type));
		}

		foreach (var source in hir.Operations.OfType<HirCall>())
		{
			Assert.Single(calls, call => ReferenceEquals(call.Selection, source.Selection));
		}
	}

	/// <summary>
	/// The overload's float parameter receives the already selected
	/// conversion. Reversing operands of an otherwise well-typed binary
	/// overload must fail the same evaluation-order check as a direct call.
	/// </summary>
	[Fact]
	public void OperatorInvocationPreservesConversionAndOrder()
	{
		var (hir, graph) = Lower("BinaryBinding/Operators/BoundOperatorBody.cvl", "Calculate");
		var multiply = Assert.Single(hir.Operations.OfType<HirUserBinary>(), operation => operation.Operator == "*");
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).ToArray();
		var selected = Assert.Single(calls, call => ReferenceEquals(call.Selection.Signature, multiply.Signature));
		var conversion = Assert.IsType<MirFloatingConvert>(Value(graph, selected.Arguments[1]));
		Assert.Equal(TypeSymbol.Float.Identity, conversion.Type);

		var add = Assert.Single(hir.Operations.OfType<HirUserBinary>(), operation => operation.Operator == "+");
		var invocation = Assert.Single(calls, call => ReferenceEquals(call.Selection.Signature, add.Signature));
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(invocation));
		var invalid = invocation with { Arguments = [invocation.Arguments[1], invocation.Arguments[0]] };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(invocation), invalid) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// The argument-producing calls are on the Some edge only. Their
	/// selected aggregate identities and source order survive lowering.
	/// </summary>
	[Fact]
	public void OptionalAggregateArgumentsRemainOnSomeEdge()
	{
		var (hir, graph) = Lower("OptionalChaining/BoundAggregateChain/BoundAggregateChain.cvl", "ReadOptionalBox");
		var source = Assert.Single(hir.Operations.OfType<HirOptionalChain>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		var invoke = Assert.Single(some.Instructions.OfType<MirOptionalInvoke>());
		var method = Assert.IsType<HirOptionalMethod>(source.Member);
		Assert.Same(method.Signature, invoke.Signature);
		Assert.Equal(2, invoke.Arguments.Length);
		Assert.Equal(some.Id, invoke.Arguments[0].Block);
		Assert.Equal(some.Id, invoke.Arguments[1].Block);
		Assert.True(invoke.Arguments[0].Ordinal < invoke.Arguments[1].Ordinal);
		Assert.IsType<HirStructShape>(graph.StorageShapes[Assert.IsType<MirInvoke>(Value(graph, invoke.Arguments[0])).Type]);
		Assert.IsType<HirStructShape>(graph.StorageShapes[Assert.IsType<MirInvoke>(Value(graph, invoke.Arguments[1])).Type]);
		Assert.Empty(none.Instructions.OfType<MirInvoke>());
		Assert.Empty(none.Instructions.OfType<MirOptionalInvoke>());
		var invalid = invoke with { Arguments = [invoke.Arguments[1], invoke.Arguments[0]] };
		some = some with { Instructions = some.Instructions.SetItem(some.Instructions.IndexOf(invoke), invalid) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(some.Id.Ordinal, some) }));
	}

	/// <summary>
	/// Optional delegate invocation uses the guarded payload directly as
	/// the callable value, with arguments evaluated only on Some.
	/// Void invocations do not form an Option result.
	/// </summary>
	[Theory]
	[InlineData("ReadOptionalHandler", false)]
	[InlineData("ObserveOptionalHandler", true)]
	public void OptionalDelegateUsesGuardedCallable(string name, bool returnsVoid)
	{
		var (hir, graph) = Lower("OptionalChaining/BoundDelegateChain/BoundDelegateChain.cvl", name);
		var chain = Assert.Single(hir.Operations.OfType<HirOptionalChain>());
		var selected = Assert.IsType<HirOptionalDelegate>(chain.Member);
		var formation = Assert.Single(hir.Operations.OfType<HirOptionValue>(), value => value.Payload.HasValue);
		var formedCallable = Assert.IsType<HirLocalReference>(hir.GetOperation(formation.Payload!.Value));
		var shape = Assert.IsType<HirOptionShape>(hir.StorageShapes[formation.Type]);
		Assert.Equal(shape.SomeOrdinal, formation.VariantOrdinal);
		Assert.Equal(shape.Payload, formedCallable.Type);
		Assert.Equal(selected.Selection.Signature.Callable, formedCallable.Type);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		var invocation = Assert.Single(some.Instructions.OfType<MirDelegateInvoke>());
		Assert.Same(selected.Selection, invocation.Selection);
		Assert.Null(invocation.NativeAbi);
		var payload = Assert.IsType<MirOptionPayload>(Value(graph, invocation.Callable));
		Assert.Equal(branch.Option, payload.Option);
		Assert.Equal(payload.Type, invocation.Selection.Signature.Callable);
		Assert.Equal(2, invocation.Arguments.Length);
		Assert.All(invocation.Arguments, argument =>
		{
			Assert.Equal(some.Id, argument.Block);
			Assert.True(invocation.Callable.Ordinal < argument.Ordinal);
			Assert.IsType<MirInvoke>(Value(graph, argument));
		});
		Assert.Empty(none.Instructions.OfType<MirInvoke>());
		Assert.Empty(none.Instructions.OfType<MirDelegateInvoke>());
		Assert.Equal(returnsVoid, !some.Instructions.OfType<MirTaggedValue>().Any());
		var invalid = invocation with { Arguments = [invocation.Arguments[1], invocation.Arguments[0]] };
		some = some with { Instructions = some.Instructions.SetItem(some.Instructions.IndexOf(invocation), invalid) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(some.Id.Ordinal, some) }));
	}

	/// <summary>
	/// Each selected arm passes its actual nominal value to the typed
	/// join. The other arm's invocation is neither eager nor duplicated.
	/// </summary>
	[Theory]
	[InlineData("ChoosePoint")]
	[InlineData("ChooseColor")]
	[InlineData("ChooseOption")]
	public void ConditionalAggregateJoinsActualBranchValues(string function)
	{
		var (hir, graph) = Lower("Flow/BoundConditionalValues.cvl", function);
		var source = Assert.Single(hir.Operations.OfType<HirConditional>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var then = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var otherwise = graph.Blocks[branch.WhenFalse.Target.Ordinal];
		var thenCall = Assert.Single(then.Instructions.OfType<MirInvoke>());
		var elseCall = Assert.Single(otherwise.Instructions.OfType<MirInvoke>());
		Assert.Equal(source.Type, thenCall.Type);
		Assert.Equal(source.Type, elseCall.Type);
		var thenEdge = Assert.IsType<MirGoto>(then.Terminator).Edge;
		var elseEdge = Assert.IsType<MirGoto>(otherwise.Terminator).Edge;
		Assert.Equal(thenEdge.Target, elseEdge.Target);
		Assert.Same(thenCall, Value(graph, Assert.Single(thenEdge.Arguments)));
		Assert.Same(elseCall, Value(graph, Assert.Single(elseEdge.Arguments)));
		var join = graph.Blocks[thenEdge.Target.Ordinal];
		Assert.Equal(source.Type, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);
		Assert.DoesNotContain(graph.Blocks.SelectMany(block => block.Instructions), instruction => instruction is MirFormDefault);
		var invalid = then with { Terminator = new MirGoto(then.Terminator.Origin, thenEdge with { Arguments = [] }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(then.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// NPO is a logical Option through local lazy joins. An existing
	/// reference is preserved on Some; a fallback loan is formed only
	/// on None, without treating its payload as an owning value.
	/// </summary>
	[Theory]
	[InlineData("PreserveNpo", false)]
	[InlineData("WrapNpo", true)]
	public void NpoFallbackRetainsLogicalOptionAndLazyLoan(string name, bool wrap)
	{
		var (hir, graph) = Lower("Coalesce/BoundNpoFallback/BoundNpoFallback.cvl", name);
		var source = Assert.Single(hir.Operations.OfType<HirCoalesce>());
		Assert.Equal(CoalesceResultMode.PreserveOptionalOrFallback, source.Mode);
		var shape = Assert.IsType<HirOptionShape>(graph.StorageShapes[source.Type]);
		Assert.True(shape.IsNpo);
		var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[guard.Some.Target.Ordinal];
		var none = graph.Blocks[guard.None.Target.Ordinal];
		var present = Assert.IsType<MirGoto>(some.Terminator).Edge;
		var absent = Assert.IsType<MirGoto>(none.Terminator).Edge;
		Assert.Equal(guard.Option, Assert.Single(present.Arguments));
		Assert.Equal(present.Target, absent.Target);
		Assert.Empty(some.Instructions);
		var fallback = Assert.IsType<MirTaggedValue>(Value(graph, Assert.Single(absent.Arguments)));
		Assert.Equal(shape.SomeOrdinal, fallback.VariantOrdinal);
		Assert.Equal(shape.Type, fallback.Type);
		Assert.Equal(none.Id, fallback.Payload!.Value.Block);
		Assert.IsType<MirBorrow>(Value(graph, fallback.Payload.Value));
		Assert.Equal(wrap ? CoalesceRightConversion.Payload : CoalesceRightConversion.Optional, source.RightConversion);
		Assert.Equal(source.Type, Assert.IsType<MirBlockParameter>(graph.Blocks[present.Target.Ordinal].Instructions[0]).Type);
		Assert.DoesNotContain(graph.Blocks.SelectMany(block => block.Instructions), instruction => instruction is MirDiscardOwner or MirOptionPayload);

		var invalid = guard with { Some = guard.None };
		var header = Assert.Single(graph.Blocks, block => block.Terminator == guard);
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(header.Id.Ordinal, header with { Terminator = invalid }) }));
	}

	/// <summary>
	/// Conditional NPO values carry the selected Option, not a loaded
	/// referent or a fabricated default on the unselected path.
	/// </summary>
	[Fact]
	public void NpoConditionalRetainsSelectedReferenceValue()
	{
		var (hir, graph) = Lower("Coalesce/BoundNpoFallback/BoundNpoFallback.cvl", "SelectNpo");
		var source = Assert.Single(hir.Operations.OfType<HirConditional>());
		Assert.True(Assert.IsType<HirOptionShape>(graph.StorageShapes[source.Type]).IsNpo);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var present = Assert.IsType<MirGoto>(graph.Blocks[branch.WhenTrue.Target.Ordinal].Terminator).Edge;
		var absent = Assert.IsType<MirGoto>(graph.Blocks[branch.WhenFalse.Target.Ordinal].Terminator).Edge;
		Assert.Equal(present.Target, absent.Target);
		Assert.Equal(source.Type, Assert.IsType<MirBlockParameter>(graph.Blocks[present.Target.Ordinal].Instructions[0]).Type);
		Assert.Equal(source.Type, Assert.IsType<MirRead>(Value(graph, Assert.Single(present.Arguments))).Type);
		Assert.Equal(source.Type, Assert.IsType<MirRead>(Value(graph, Assert.Single(absent.Arguments))).Type);
	}

	/// <summary>
	/// NPO chain projection uses the guarded original reference.
	/// A field loads through its place and a method receives the same
	/// loan before any arguments; None performs neither operation.
	/// </summary>
	[Theory]
	[InlineData("ReadNpoField", false)]
	[InlineData("ReadNpoMethod", true)]
	public void NpoOptionalChainUsesOriginalLoan(string name, bool method)
	{
		var (hir, graph) = Lower("OptionalChaining/BoundNpoChain/BoundNpoChain.cvl", name);
		var source = Assert.Single(hir.Operations.OfType<HirOptionalChain>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		var payload = Assert.Single(some.Instructions.OfType<MirOptionPayload>());
		Assert.Equal(branch.Option, payload.Option);
		var loan = Assert.IsType<HirReferenceShape>(graph.StorageShapes[payload.Type]);
		Assert.False(loan.IsMutable);
		var payloadId = new MirValueId(some.Id, some.Instructions.IndexOf(payload));
		if (method)
		{
			var invoke = Assert.Single(some.Instructions.OfType<MirOptionalInvoke>());
			Assert.Equal(payloadId, invoke.Receiver);
			Assert.Equal(Assert.IsType<HirOptionalMethod>(source.Member).Signature, invoke.Signature);
			var argument = Assert.Single(invoke.Arguments);
			Assert.Equal(some.Id, argument.Block);
			Assert.True(argument.Ordinal > payloadId.Ordinal);
			Assert.IsType<MirInvoke>(Value(graph, argument));
		}
		else
		{
			var address = Assert.Single(some.Instructions.OfType<MirDereferenceAddress>());
			Assert.Equal(payloadId, address.Reference);
			Assert.Equal(loan.Referent, address.Type);
			Assert.False(address.IsWritable);
			var field = Assert.Single(some.Instructions.OfType<MirFieldAddress>());
			Assert.Equal(new MirPlaceId(some.Id, some.Instructions.IndexOf(address)), field.Receiver);
			Assert.Equal(Assert.IsType<HirOptionalField>(source.Member).Ordinal, field.FieldOrdinal);
			Assert.Equal(new MirPlaceId(some.Id, some.Instructions.IndexOf(field)), Assert.Single(some.Instructions.OfType<MirRead>()).Place);
		}

		Assert.DoesNotContain(none.Instructions, instruction => instruction is MirOptionPayload or MirDereferenceAddress
			or MirOptionalInvoke or MirInvoke or MirRead);
		var invalid = some with { Instructions = some.Instructions.SetItem(payloadId.Ordinal, payload with { Option = payloadId }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(some.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// A definite lexical transfer leaves no executable dead declaration,
	/// call, or fabricated CFG continuation. The remaining loop target is
	/// still reachable when a break exits the iteration.
	/// </summary>
	[Theory]
	[InlineData("Direct", 1, 0)]
	[InlineData("BothBranches", 2, 0)]
	[InlineData("LoopExit", 1, 1)]
	[InlineData("DeadDefer", 1, 0)]
	[InlineData("LabeledReturn", 1, 0)]
	[InlineData("LabeledBreak", 1, 0)]
	[InlineData("SwitchReturn", 2, 0)]
	[InlineData("SwitchBreak", 2, 0)]
	public void UnreachableSuffixDoesNotManufactureStorage(string name, int returns, int calls)
	{
		var (hir, graph) = Lower("DefiniteAssignment/BoundUnreachableSuffix.cvl", name);
		Assert.Equal(name == "LoopExit" ? 1 : 0, hir.Locals.Count(local => !local.IsParameter));
		Assert.Equal(returns, graph.Blocks.Count(block => block.Terminator is MirReturn));
		Assert.Equal(calls, graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>().Count());
		Assert.Empty(hir.Operations.OfType<HirDefer>());
		Assert.Empty(graph.CleanupActions);
		Assert.Equal(hir.Operations.OfType<HirDeclaration>().Count(),
			graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStorageBegin>().Count());
	}

	/// <summary>
	/// Switch dispatch evaluates its selected subject once and routes each
	/// case to its actual arm scope with a separate unmatched continuation.
	/// </summary>
	[Fact]
	public void SwitchCaseEvaluatesTagOnce()
	{
		var (hir, graph) = Lower("DefiniteAssignment/SwitchBoundControl.cvl", "Calculate");
		var source = Assert.Single(hir.Operations.OfType<HirSwitch>());
		var dispatch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirSwitch>());
		Assert.Equal(source.SubjectType, dispatch.Owner);
		Assert.NotNull(Value(graph, dispatch.Subject));
		Assert.Equal(1, graph.Blocks.Count(block => block.Terminator is MirSwitch));
		Assert.Equal(source.Arms.Length, dispatch.Cases.Length);
		Assert.Equal(source.Arms.Select(arm => arm.VariantOrdinal!.Value), dispatch.Cases.Select(item => item.VariantOrdinal));
		Assert.Equal(dispatch.Cases.Select(item => item.Edge.Target).Distinct().Count(), dispatch.Cases.Length);
		var successorTargets = MirControlFlow.Successors(dispatch).Select(edge => edge.Target).ToHashSet();
		Assert.Contains(dispatch.Otherwise.Target, successorTargets);
		foreach (var item in dispatch.Cases)
			Assert.Contains(item.Edge.Target, successorTargets);
		Assert.All(dispatch.Cases, item => Assert.Equal(source.Arms[dispatch.Cases.IndexOf(item)].Body.Id,
			graph.Blocks[item.Edge.Target.Ordinal].Scope));
	}

	/// <summary>
	/// A definite transfer prunes dead statements; an arbitrary orphan
	/// block remains structurally rejected rather than treated as reachable.
	/// </summary>
	[Fact]
	public void UnreachableBlockIsExplicitlyPrunedOrRejected()
	{
		var (_, graph) = Lower("DefiniteAssignment/BoundUnreachableSuffix.cvl", "Direct");
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(graph));
		Assert.All(graph.Blocks, block => Assert.True(flow.IsReachable(block.Id)));
		var orphan = new MirBlock(new MirBlockId(graph.Revision, graph.Blocks.Length), graph.RootScope, [],
			new MirReturn(graph.Blocks[0].Terminator.Origin, null, [graph.RootScope]));
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.Add(orphan) }));
	}

	/// <summary>
	/// A short-circuited optional chain evaluates no right-arm invocation
	/// or payload on the absent path; only the Some path carries its calls.
	/// </summary>
	[Fact]
	public void OptionalShortCircuitNeverEvaluatesRightArm()
	{
		var (_, graph) = Lower("OptionalChaining/BoundAggregateChain/BoundAggregateChain.cvl", "ReadOptionalBox");
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirOptionBranch>());
		var some = graph.Blocks[branch.Some.Target.Ordinal];
		var none = graph.Blocks[branch.None.Target.Ordinal];
		Assert.Single(some.Instructions.OfType<MirOptionalInvoke>());
		Assert.Empty(none.Instructions.OfType<MirInvoke>());
		Assert.Empty(none.Instructions.OfType<MirOptionalInvoke>());
		Assert.Empty(none.Instructions.OfType<MirOptionPayload>());
		Assert.DoesNotContain(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			invoke => none.Instructions.Contains(invoke));
		Assert.All(none.Instructions, instruction => Assert.IsNotType<MirOptionalInvoke>(instruction));
		var noneEdge = Assert.IsType<MirGoto>(none.Terminator).Edge;
		Assert.Equal(Assert.IsType<MirGoto>(some.Terminator).Edge.Target, noneEdge.Target);
	}

	/// <summary>
	/// A join parameter requires one explicitly typed transfer on every
	/// incoming edge; removing an edge value cannot manufacture a default.
	/// </summary>
	[Fact]
	public void JoinWithoutIncomingValueIsRejected()
	{
		var (_, graph) = Lower("Flow/BoundConditionalValues.cvl", "ChoosePoint");
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirBranch>());
		var then = graph.Blocks[branch.WhenTrue.Target.Ordinal];
		var joinEdge = Assert.IsType<MirGoto>(then.Terminator).Edge;
		Assert.Single(joinEdge.Arguments);
		Assert.IsType<MirBlockParameter>(graph.Blocks[joinEdge.Target.Ordinal].Instructions[0]);
		var invalid = then with { Terminator = new MirGoto(then.Terminator.Origin, joinEdge with { Arguments = [] }) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(then.Id.Ordinal, invalid) }));
		Assert.DoesNotContain(graph.Blocks.SelectMany(block => block.Instructions),
			instruction => instruction is MirFormDefault or MirDefaultConstant);
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	private static MirInstruction Value(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
