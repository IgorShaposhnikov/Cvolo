using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Core.AST.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirDelegateTests : CompilerTestBase
{
	/// <summary>
	/// A safe function delegate uses an independent forwarding graph and
	/// invokes the captured callable before evaluating its argument.
	/// </summary>
	[Fact]
	public void FunctionDelegateHasIndependentForwardingGraph()
	{
		var (hir, graph) = Lower("BoundDelegateCalls", "Calculate");
		var selected = Assert.Single(hir.Operations.OfType<HirFunctionDelegate>());
		var formation = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirFunctionDelegate>()));
		Assert.Equal(selected.Target, formation.Target);
		Assert.NotSame(graph.Revision, formation.Thunk.Revision);
		Assert.Equal(selected.Thunk.Revision, formation.Thunk.SourceRevision);
		Assert.True(MirStructuralVerifier.IsValid(formation.Thunk));
		var target = Assert.Single(formation.Thunk.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		Assert.Equal(formation.Target.Callable, target.Selection.Signature.Callable);
		var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDelegateInvoke>()));
		Assert.Null(call.NativeAbi);
		Assert.IsType<MirRead>(Instruction(graph, call.Callable));
		Assert.True(call.Callable.Ordinal < Assert.Single(call.Arguments).Ordinal);

		var (_, apply) = Lower("BoundDelegateCalls", "Apply");
		Assert.Single(apply.Blocks.SelectMany(block => block.Instructions.OfType<MirDelegateInvoke>()));
	}

	/// <summary>
	/// A bound method keeps the original readonly receiver loan in its
	/// context, not a copied aggregate or an extra declared argument.
	/// </summary>
	[Theory]
	[InlineData("FromLocal")]
	[InlineData("FromReference")]
	public void BoundMethodRetainsReceiverAndThunk(string name)
	{
		var (hir, graph) = Lower("BoundMethodHir", name);
		var selected = Assert.Single(hir.Operations.OfType<HirBoundMethodDelegate>());
		var method = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirBoundMethodDelegate>()));
		Assert.Equal(selected.Target, method.Target);
		Assert.Equal(selected.Thunk.Revision, method.Thunk.SourceRevision);
		Assert.False(Assert.IsType<MirBorrow>(Instruction(graph, method.Receiver)).IsMutable);
		Assert.NotNull(method.Thunk.ForwardingThunk!.ContextReceiver);
		Assert.Empty(method.Thunk.Signature.Parameters);
		Assert.Single(method.Thunk.Locals);
		var invoke = Assert.Single(method.Thunk.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		Assert.NotNull(invoke.Receiver);
		Assert.Empty(invoke.Arguments);
	}

	/// <summary>
	/// Lambda capture values initialize the independent generated body's
	/// environment in order. Borrow captures do not become scalar copies.
	/// </summary>
	[Theory]
	[InlineData("NoCapture", 0, LambdaCaptureMode.Default)]
	[InlineData("Snapshot", 1, LambdaCaptureMode.Default)]
	[InlineData("MovedScalar", 1, LambdaCaptureMode.Move)]
	[InlineData("Borrowed", 1, LambdaCaptureMode.Ref)]
	[InlineData("BlockBody", 1, LambdaCaptureMode.Default)]
	[InlineData("ContextualArgument", 1, LambdaCaptureMode.Default)]
	public void LambdaRetainsGeneratedBodyAndCaptureMode(string name, int count, LambdaCaptureMode mode)
	{
		var (hir, graph) = Lower("BoundLambdaBodies", name);
		var selected = Assert.Single(hir.Operations.OfType<HirLambda>());
		var lambda = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirLambda>()));
		Assert.Equal(selected.Implementation.Revision, lambda.Implementation.SourceRevision);
		Assert.NotSame(graph.Revision, lambda.Implementation.Revision);
		Assert.True(MirStructuralVerifier.IsValid(lambda.Implementation));
		Assert.Equal(count, lambda.Captures.Length);
		Assert.Equal(count, lambda.Implementation.CaptureSlots.Length);
		Assert.Single(lambda.Implementation.Signature.Parameters);
		if (count == 0)
			return;

		var capture = Assert.Single(lambda.Implementation.CaptureSlots);
		Assert.Equal(mode, capture.Mode);
		var operand = Instruction(graph, Assert.Single(lambda.Captures));
		if (mode == LambdaCaptureMode.Ref)
			Assert.False(Assert.IsType<MirBorrow>(operand).IsMutable);
		else
			Assert.IsType<MirRead>(operand);
	}

	/// <summary>
	/// Native function address formation and indirect invocation retain
	/// their actual ABI and do not create a safe forwarding thunk.
	/// </summary>
	[Fact]
	public void NativeDelegateUsesSelectedAbiWithoutSafeThunk()
	{
		var (hir, graph) = Lower("BoundNativeDelegate", "Calculate");
		var selected = Assert.Single(hir.Operations.OfType<HirNativeFunctionAddress>());
		var address = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirNativeFunctionAddress>()));
		var invoke = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDelegateInvoke>()));
		Assert.Equal(selected.Abi, address.Abi);
		Assert.Equal(address.Abi, invoke.NativeAbi);
		Assert.True(invoke.Selection.IsNative);
		Assert.Empty(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirFunctionDelegate>()));
		var scope = Assert.Single(graph.Scopes, candidate => candidate.IsUnsafe);
		Assert.False(MirStructuralVerifier.IsValid(graph with { Scopes = graph.Scopes.SetItem(graph.Scopes.IndexOf(scope), scope with { IsUnsafe = false }) }));
	}

	/// <summary>
	/// A closure cannot reuse its parent's graph or change the capture
	/// vector independently of its generated environment contract.
	/// </summary>
	[Theory]
	[InlineData("parent")]
	[InlineData("missing-capture")]
	public void RejectsInvalidLambdaGraph(string fault)
	{
		var (_, graph) = Lower("BoundLambdaBodies", "Snapshot");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirLambda>().Any());
		var lambda = Assert.Single(block.Instructions.OfType<MirLambda>());
		var invalid = fault == "parent" ? lambda with { Implementation = graph } : lambda with { Captures = [] };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(lambda), invalid) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// The forwarding target must retain the complete selected signature,
	/// even when the callable identity itself has not changed.
	/// </summary>
	[Fact]
	public void RejectsMismatchedForwardingSignature()
	{
		var (_, graph) = Lower("BoundDelegateCalls", "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirFunctionDelegate>().Any());
		var formation = Assert.Single(block.Instructions.OfType<MirFunctionDelegate>());
		Assert.NotEmpty(formation.Target.Parameters);
		var invalid = formation with { Target = formation.Target with { Parameters = [] } };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(formation), invalid) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// Safe aggregate calls retain nominal value identities and a separate
	/// generated body with the same parameter and result contract.
	/// </summary>
	[Theory]
	[InlineData("FromGroup", false, false)]
	[InlineData("FromLambda", true, false)]
	[InlineData("FromEnum", false, true)]
	public void AggregateDelegateRetainsSelectedValueSignature(string function, bool isLambda, bool isEnum)
	{
		var (_, graph) = Lower("BoundAggregateDelegates", function);
		var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		var invoke = Assert.Single(instructions.OfType<MirDelegateInvoke>());
		var shape = Assert.IsType<HirDelegateShape>(graph.StorageShapes[invoke.Selection.Signature.Callable]);
		if (isEnum)
			Assert.IsType<HirEnumShape>(graph.StorageShapes[shape.ReturnType]);
		else
			Assert.IsType<HirStructShape>(graph.StorageShapes[shape.ReturnType]);

		Assert.Equal(shape.ReturnType, Assert.Single(shape.Parameters));
		Assert.Equal(shape.ReturnType, invoke.Type);
		Assert.Null(invoke.NativeAbi);
		Assert.Equal(shape.ReturnType, Assert.IsAssignableFrom<MirValueInstruction>(Instruction(graph, Assert.Single(invoke.Arguments))).Type);

		var generated = isLambda ? Assert.Single(instructions.OfType<MirLambda>()).Implementation
			: Assert.Single(instructions.OfType<MirFunctionDelegate>()).Thunk;
		Assert.NotSame(graph.Revision, generated.Revision);
		Assert.Equal(shape.ReturnType, generated.Signature.ReturnType);
		Assert.Equal(shape.Parameters.ToArray(), generated.Signature.Parameters.Select(parameter => parameter.Type).ToArray());
		Assert.True(MirStructuralVerifier.IsValid(generated));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string function)
	{
		var (_, context) = AnalyzeProject($"Delegates/{file}.cvl");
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
