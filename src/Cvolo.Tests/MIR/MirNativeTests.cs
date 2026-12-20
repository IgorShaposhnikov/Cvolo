using Cvolo.Analysis;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;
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
