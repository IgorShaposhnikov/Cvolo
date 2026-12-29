using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirNativeTests : CompilerTestBase
{
	/// <summary>
	/// Raw operations preserve their selected representation and source
	/// operand widths without turning the address into a safe loan.
	/// </summary>
	[Fact]
	public void RawPointerOperationsRetainOperands()
	{
		var (hir, graph) = Lower("BinaryBinding/Builtins/BoundRawPointerBody.cvl", "Calculate");
		Assert.True(graph.AllowsUnsafe);
		var operations = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		Assert.Equal(hir.Operations.OfType<HirRawCast>().Count(), operations.OfType<MirRawCast>().Count());
		var reversed = Assert.Single(operations.OfType<MirRawBinary>(), binary => binary.Builtin == BuiltinBinaryOperatorKind.RawPointerAddReversed);
		Assert.Equal(TypeSymbol.Long.Identity, Assert.IsAssignableFrom<MirValueInstruction>(Instruction(graph, reversed.Left)).Type);
		Assert.Equal(reversed.PointerType, Assert.IsAssignableFrom<MirValueInstruction>(Instruction(graph, reversed.Right)).Type);
		Assert.NotEmpty(operations.OfType<MirRawAddress>());
		Assert.NotEmpty(operations.OfType<MirRawDereference>());
		Assert.Empty(operations.OfType<MirBorrow>());
		Assert.False(MirStructuralVerifier.IsValid(graph with { AllowsUnsafe = false }));
	}

	/// <summary>
	/// Foreign object identity and linkage remain selected at binding.
	/// A raw access cannot be authorized by the global type alone.
	/// </summary>
	[Fact]
	public void ImportedPointerRetainsLinkageAndUnsafeAuthority()
	{
		var (hir, graph) = Lower("UnsafeCAbi/BoundForeignRawPointer.cvl", "Read");
		var global = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirGlobalAddress>()));
		var storage = graph.GlobalStorage[global.Global];
		Assert.Equal(hir.GlobalStorage[global.Global], storage);
		Assert.True(storage.IsForeign);
		Assert.Equal("native_pointer", storage.ForeignLinkage!.Symbol);
		Assert.False(MirStructuralVerifier.IsValid(graph with { AllowsUnsafe = false }));
	}

	/// <summary>
	/// Calls preserve the selected C signature and lexical caller authority.
	/// A native entry retains its export contract separately.
	/// </summary>
	[Fact]
	public void NativeCallsAndExportRetainAbi()
	{
		var (hir, graph) = Lower("UnsafeCAbi/BoundNativeCalls.cvl", "Calculate");
		var source = hir.Operations.OfType<HirCall>().ToArray();
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirNativeInvoke>()).ToArray();
		Assert.Equal(2, calls.Length);
		foreach (var call in calls)
		{
			var selected = Assert.Single(source, candidate => candidate.Selection == call.Selection);
			Assert.Equal(selected.NativeAbi, call.Abi);
		}

		var scope = Assert.Single(graph.Scopes, candidate => candidate.IsUnsafe);
		Assert.False(MirStructuralVerifier.IsValid(graph with { Scopes = graph.Scopes.SetItem(graph.Scopes.IndexOf(scope), scope with { IsUnsafe = false }) }));
		var (_, nativeBody) = Lower("UnsafeCAbi/BoundNativeCalls.cvl", "Flip");
		Assert.Null(nativeBody.NativeExport);
		var (exportHir, exported) = Lower("ExposeExtern/ExposeBoolParams.cvl", "CheckFlag");
		Assert.NotNull(exported.NativeExport);
		Assert.Equal("native_check_flag", exported.NativeExport.LinkageName);
		Assert.Equal(exportHir.NativeExport, exported.NativeExport);
	}

	/// <summary>
	/// Variadic scalar transport retains the actual argument vector and
	/// the selected physical promotions, including the zero-extra case.
	/// </summary>
	[Fact]
	public void NativeVariadicPromotionsAreExplicit()
	{
		var (hir, graph) = Lower("UnsafeCAbi/BoundVariadicCalls.cvl", "PrintValues");
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirNativeInvoke>()).ToArray();
		Assert.Equal(2, calls.Length);
		var call = Assert.Single(calls, candidate => candidate.Arguments.Length == 4);
		Assert.Equal(new[] { AbiScalarConversion.ZeroExtendToInt32, AbiScalarConversion.ZeroExtendToInt32, AbiScalarConversion.None },
			call.VariadicConversions);
		Assert.Empty(Assert.Single(calls, candidate => candidate.Arguments.Length == 1).VariadicConversions);
		var selected = Assert.Single(hir.Operations.OfType<HirCall>(), candidate => candidate.Arguments.Length == 4);
		Assert.Equal(selected.NativeAbi, call.Abi);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(call));
		var invalid = call with { VariadicConversions = call.VariadicConversions.SetItem(0, AbiScalarConversion.None) };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(call), invalid) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// Native physical receipts retain the exact frozen ABI identity,
	/// including the fixed portion of variadic calls and export transport.
	/// Structurally identical target facts resolve that identity across
	/// snapshots, while a distinct target cannot resolve it.
	/// </summary>
	[Theory]
	[InlineData("UnsafeCAbi/BoundNativeCalls.cvl", "Calculate", false)]
	[InlineData("UnsafeCAbi/BoundVariadicCalls.cvl", "PrintValues", true)]
	[InlineData("ExposeExtern/ExposeBoolParams.cvl", "CheckFlag", false)]
	public void NativePhysicalReceiptsPreserveExactTransport(string file, string function, bool variadic)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var graph = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
		var contracts = new PreparedPhysicalContracts(context, [graph], []);
		var demand = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirNativeInvoke>()).Select(call => call.Abi).ToHashSet();
		if (graph.NativeExport is { } export)
			demand.Add(export.Abi);

		Assert.NotEmpty(demand);
		Assert.Equal(demand.Count, contracts.NativeAbi.Count);
		var rebuiltTarget = TargetContext.Create(context.Target.Triple, context.Target.PointerBytes,
			context.Target.DataLayout, context.Target.SupportsNativeAggregateAbi);
		var rebuiltService = new AbiPlanService(new TypeLayoutService(rebuiltTarget));
		var distinctTriple = context.Target.IsWindows ? "x86_64-pc-linux-gnu" : "x86_64-pc-windows-msvc";
		var distinctTarget = TargetContext.Create(distinctTriple, context.Target.PointerBytes,
			context.Target.DataLayout, context.Target.SupportsNativeAggregateAbi);
		var distinctService = new AbiPlanService(new TypeLayoutService(distinctTarget));
		Assert.Equal(context.Target, rebuiltTarget);
		Assert.NotEqual(context.Target, distinctTarget);
		var types = context.CapturePreparedPhysicalTypes();
		foreach (var identity in demand)
		{
			var plan = Assert.IsType<AbiSignaturePlan>(contracts.NativeAbi[identity]);
			Assert.Equal(identity, plan.Identity);
			Assert.Equal(AbiSignatureKind.Native, plan.Kind);
			Assert.Equal(variadic, plan.IsVariadic);
			Assert.Same(context.Target, plan.Target);
			var rebuiltPlan = identity.ResolvePreparedPlan(rebuiltService, type => types[type].SingleOrDefault());
			Assert.NotNull(rebuiltPlan);
			Assert.True(plan.IsCompatibleWith(rebuiltPlan));
			Assert.Equal(rebuiltTarget, rebuiltPlan.Target);
			Assert.Null(identity.ResolvePreparedPlan(distinctService, type => types[type].SingleOrDefault()));
			Assert.Null(identity.ResolvePreparedPlan(context.AbiPlans, _ => TypeSymbol.Null));
		}

		Assert.True(contracts.MatchesCurrent(context));
	}

	/// <summary>
	/// Assembly's output identifies a typing slot, not an implicit
	/// assignment. Input values are captured before the invocation.
	/// </summary>
	[Fact]
	public void AssemblyRetainsSelectedConstraintsAndResult()
	{
		var (hir, graph) = Lower("Asm/BoundInlineAsm.cvl", "Calculate");
		var selected = Assert.Single(hir.Operations.OfType<HirInlineAsm>());
		var assembly = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInlineAsm>()));
		Assert.Equal(selected.Template, assembly.Template);
		Assert.Equal(selected.Options, assembly.Options);
		Assert.Equal(selected.Clobbers.ToArray(), assembly.Clobbers.ToArray());
		var output = Assert.Single(assembly.Operands, operand => operand.Output.HasValue);
		Assert.Equal(selected.Operands.Single(operand => operand.Output.HasValue).Output, output.Output);
		Assert.Null(output.Input);
		Assert.IsType<MirRead>(Instruction(graph, Assert.Single(assembly.Operands, operand => operand.Input.HasValue).Input!.Value));
		Assert.False(MirStructuralVerifier.IsValid(graph with { AllowsUnsafe = false }));
	}

	/// <summary>
	/// A native call cannot substitute another selected ABI identity or a
	/// different variadic promotion vector for its frozen source signature.
	/// </summary>
	[Fact]
	public void NativeCallRejectsWrongAbiAndVariadicContract()
	{
		var (_, graph) = Lower("UnsafeCAbi/BoundNativeCalls.cvl", "Calculate");
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirNativeInvoke>()).ToArray();
		Assert.Equal(2, calls.Length);
		Assert.NotEqual(calls[0].Abi, calls[1].Abi);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(calls[0]));
		var wrongAbi = calls[0] with { Abi = calls[1].Abi };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(calls[0]), wrongAbi) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));

		var (_, variadicGraph) = Lower("UnsafeCAbi/BoundVariadicCalls.cvl", "PrintValues");
		var variadic = Assert.Single(variadicGraph.Blocks.SelectMany(candidate => candidate.Instructions.OfType<MirNativeInvoke>()),
			call => call.Arguments.Length == 4);
		var variadicBlock = Assert.Single(variadicGraph.Blocks, candidate => candidate.Instructions.Contains(variadic));
		var wrongConversion = variadic with { VariadicConversions = variadic.VariadicConversions.SetItem(0, AbiScalarConversion.None) };
		variadicBlock = variadicBlock with
		{
			Instructions = variadicBlock.Instructions.SetItem(variadicBlock.Instructions.IndexOf(variadic), wrongConversion)
		};
		Assert.False(MirStructuralVerifier.IsValid(variadicGraph with { Blocks = variadicGraph.Blocks.SetItem(variadicBlock.Id.Ordinal, variadicBlock) }));
	}

	/// <summary>
	/// Inline assembly must declare a valid constraint on every operand and
	/// an explicit clobber declaration; omission cannot imply memory effects.
	/// </summary>
	[Fact]
	public void InlineAsmRejectsMissingConstraintOrClobber()
	{
		var (_, graph) = Lower("Asm/BoundInlineAsm.cvl", "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirInlineAsm>().Any());
		var assembly = Assert.Single(block.Instructions.OfType<MirInlineAsm>());
		var operand = assembly.Operands[0] with { Constraint = "" };
		var missingConstraint = assembly with { Operands = assembly.Operands.SetItem(0, operand) };
		var constraintBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(assembly), missingConstraint) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, constraintBlock) }));
		var missingClobbers = assembly with { Clobbers = default };
		var clobberBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(assembly), missingClobbers) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, clobberBlock) }));
	}

	/// <summary>
	/// An intrinsic selection must belong to the closed compiler catalog and
	/// retain its exact operation identity; unknown names have no semantics.
	/// </summary>
	[Fact]
	public void IntrinsicCannotBypassClosedCatalog()
	{
		var (_, graph) = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirIntrinsic>().Any());
		var intrinsic = block.Instructions.OfType<MirIntrinsic>().First();
		Assert.True(MirIntrinsicContract.IsClosedOperation(intrinsic.Selection.Intrinsic!.Operation));
		Assert.False(MirIntrinsicContract.IsClosedOperation("bogus"));
		var unknown = intrinsic with
		{
			Selection = intrinsic.Selection with
			{
				Intrinsic = intrinsic.Selection.Intrinsic with { Operation = "bogus" }
			}
		};
		var unknownBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(intrinsic), unknown) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, unknownBlock) }));
		var missing = intrinsic with { Selection = intrinsic.Selection with { Intrinsic = null } };
		var missingBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(intrinsic), missing) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, missingBlock) }));
		var terminal = intrinsic with
		{
			Selection = intrinsic.Selection with
			{
				Intrinsic = intrinsic.Selection.Intrinsic with { Operation = "abort" }
			}
		};
		var terminalBlock = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(intrinsic), terminal) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, terminalBlock) }));
	}

	/// <summary>
	/// An indirect native call retains the selected native pointer ABI and
	/// calling convention through both the address value and invocation.
	/// </summary>
	[Fact]
	public void IndirectNativeCallRetainsCallingConvention()
	{
		var (_, graph) = Lower("Delegates/BoundNativeDelegate.cvl", "Calculate");
		var address = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirNativeFunctionAddress>()));
		var invoke = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDelegateInvoke>()));
		Assert.NotNull(address.CallableAbi);
		Assert.Equal(MirCallableAbiKind.NativePointer, address.CallableAbi!.Kind);
		Assert.False(address.CallableAbi.HasContextSlot);
		Assert.Equal(address.Abi, address.CallableAbi.NativeAbi);
		Assert.NotNull(invoke.CallableAbi);
		Assert.Equal(MirCallableAbiKind.NativePointer, invoke.CallableAbi!.Kind);
		Assert.False(invoke.CallableAbi.HasContextSlot);
		Assert.Equal(invoke.NativeAbi, invoke.CallableAbi.NativeAbi);
		Assert.Equal(address.Abi, invoke.NativeAbi);
		Assert.True(address.Abi.MatchesNativeSourceSignature(address.Target.ReturnType, address.Target.Parameters.Select(parameter => parameter.Type)));
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(address));
		var replaced = address with { CallableAbi = address.CallableAbi with { Kind = MirCallableAbiKind.SafeUniformContext, HasContextSlot = true } };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(address), replaced) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// A non-returning intrinsic terminates in a trap and cannot be followed
	/// by a continuation instruction or a normal successor edge.
	/// </summary>
	[Fact]
	public void NonReturningIntrinsicHasNoContinuation()
	{
		Assert.True(MirIntrinsicContract.IsNonReturning("abort"));
		Assert.False(MirIntrinsicContract.HasContinuation("abort"));
		Assert.True(MirIntrinsicContract.HasContinuation("abs"));
		var (_, graph) = Lower("DefaultFunctionParameters/ScalarNumericBoundBody.cvl", "Shift");
		var trapBlock = Assert.Single(graph.Blocks, candidate => candidate.Terminator is MirTrap);
		var origin = trapBlock.Terminator.Origin;
		var signature = new HirSignature(graph.Signature.Callable, "abort", TypeSymbol.Void.Identity, []);
		var selection = new HirCallSelection(signature, CallableKind.Free, 0, false, false, false, 0, [])
		{
			Intrinsic = new HirIntrinsicSelection(signature.Callable, "abort", SafetyTier.Safe)
		};
		var terminal = new MirIntrinsic(origin, TypeSymbol.Void.Identity, selection, []);
		var amended = trapBlock with { Instructions = [terminal] };
		var validGraph = graph with { Blocks = graph.Blocks.SetItem(trapBlock.Id.Ordinal, amended) };
		Assert.True(MirStructuralVerifier.IsValid(validGraph));
		var continuation = new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 0);
		var continued = trapBlock with { Instructions = [terminal, continuation] };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(trapBlock.Id.Ordinal, continued) }));
	}

	[Theory]
	[InlineData("Label")]
	[InlineData("Name")]
	[InlineData("Different")]
	[InlineData("ArrayView")]
	[InlineData("SliceView")]
	public void StringOperationsLowerWithoutRebinding(string function)
	{
		var (hir, graph) = Lower("Strings/BoundStringBody.cvl", function);
		var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		Assert.Equal(hir.Operations.OfType<HirString>().Count(), instructions.OfType<MirStringConstant>().Count());
		Assert.Equal(hir.Operations.OfType<HirStringComparison>().Count(), instructions.OfType<MirStringComparison>().Count());
		Assert.Equal(hir.Operations.OfType<HirStringView>().Count(), instructions.OfType<MirStringView>().Count());
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string function)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	private static MirInstruction Instruction(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
