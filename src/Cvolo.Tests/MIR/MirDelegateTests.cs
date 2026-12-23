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

	/// <summary>
	/// A bound method keeps a read-only receiver loan and never copies the
	/// receiver aggregate into the delegate context.
	/// </summary>
	[Theory]
	[InlineData("FromLocal")]
	[InlineData("FromReference")]
	public void BoundMethodNeverCopiesReceiver(string name)
	{
		var (_, graph) = Lower("BoundMethodHir", name);
		var method = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirBoundMethodDelegate>()));
		Assert.NotNull(method.CallableAbi);
		Assert.Equal(MirCallableAbiKind.SafeUniformContext, method.CallableAbi!.Kind);
		Assert.True(method.CallableAbi.HasContextSlot);
		Assert.False(method.CallableAbi.ContextMayBeNull);
		Assert.Null(method.CallableAbi.NativeAbi);
		Assert.Equal(method.Target.Parameters.Skip(1).Select(parameter => parameter.Type), method.CallableAbi.Parameters);
		Assert.NotNull(method.ReceiverPlan);
		Assert.True(method.ReceiverPlan!.BorrowsReadonly);
		Assert.False(method.ReceiverPlan.CopiesReceiver);
		Assert.False(Assert.IsType<MirBorrow>(Instruction(graph, method.Receiver)).IsMutable);

		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(method));
		var copied = method with { ReceiverPlan = method.ReceiverPlan! with { CopiesReceiver = true } };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(method), copied) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// A closure cannot capture state through a mutable refvar receiver.
	/// Readonly receiver state remains an explicit read-only capture loan.
	/// </summary>
	[Fact]
	public void RefvarThisClosureRejected()
	{
		var (_, rejected) = AnalyzeProject("Delegates/ClosureCaptureRefvarThisFieldFail.cvl");
		Assert.True(rejected.Diagnostics.HasErrors);
		Assert.Contains(rejected.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == "CVL1323");
		var (_, boundContext) = AnalyzeProject("Delegates/RefvarThisBoundMethodReject.cvl");
		Assert.True(boundContext.Diagnostics.HasErrors);
		Assert.Contains(boundContext.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == "CVL1322");
		var (_, accepted) = AnalyzeProject("Delegates/ClosureReceiverFieldCapture.cvl");
		Assert.False(accepted.Diagnostics.HasErrors, string.Join(Environment.NewLine, accepted.Diagnostics.Diagnostics));
	}

	/// <summary>
	/// A move-only resource cannot be copied into a default closure snapshot.
	/// </summary>
	[Fact]
	public void MoveOnlyCaptureCannotBeConsumed()
	{
		var (_, context) = AnalyzeProject("Delegates/ClosureCaptureDefaultMoveOnlyFail.cvl");
		Assert.True(context.Diagnostics.HasErrors);
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == "CVL1306");
	}

	/// <summary>
	/// Readonly reference captures remain borrowed loans and are not moved or
	/// destroyed by the closure environment.
	/// </summary>
	[Fact]
	public void ReadonlyRefCaptureDoesNotDestroyReferent()
	{
		var (_, graph) = Lower("BoundLambdaBodies", "Borrowed");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirLambda>().Any());
		var lambda = Assert.Single(block.Instructions.OfType<MirLambda>());
		Assert.NotNull(lambda.Environment);
		var capture = Assert.Single(lambda.Environment!.Captures);
		Assert.Equal(LambdaCaptureMode.Ref, capture.Mode);
		Assert.True(capture.BorrowsReadonly);
		Assert.False(capture.CopiesSnapshot);
		Assert.False(capture.MovesOwner);
		Assert.False(capture.OwnsCapture);
		Assert.False(Assert.IsType<MirBorrow>(Instruction(graph, Assert.Single(lambda.Captures))).IsMutable);
		Assert.False(MirStructuralVerifier.IsValid(graph with
		{
			Blocks = graph.Blocks.SetItem(block.Id.Ordinal,
			block with
			{
				Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(lambda), lambda with
				{
					Environment = lambda.Environment! with { Captures = lambda.Environment!.Captures.SetItem(0, capture with { BorrowsReadonly = false }) }
				})
			})
		}));
	}

	/// <summary>
	/// A closure environment is owned by formation and cleaned at its lexical
	/// owner scope, never tied to one copied delegate value.
	/// </summary>
	[Fact]
	public void ClosureEnvironmentLivesUntilOwnerCleanup()
	{
		var (_, graph) = Lower("BoundLambdaBodies", "Snapshot");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirLambda>().Any());
		var lambda = Assert.Single(block.Instructions.OfType<MirLambda>());
		Assert.NotNull(lambda.Environment);
		Assert.True(lambda.Environment!.OwnedByFormation);
		Assert.True(lambda.Environment.CleanupAtOwnerScope);
		Assert.Equal(block.Scope, lambda.Environment.OwnerScope);
		Assert.Contains(graph.Scopes, scope => scope.Id == lambda.Environment.OwnerScope);
		Assert.Empty(graph.Blocks.SelectMany(candidate => candidate.Instructions).OfType<MirHeapReserve>());
		Assert.False(MirStructuralVerifier.IsValid(graph with
		{
			Blocks = graph.Blocks.SetItem(block.Id.Ordinal,
			block with
			{
				Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(lambda), lambda with
				{
					Environment = lambda.Environment! with { CleanupAtOwnerScope = false }
				})
			})
		}));
	}

	/// <summary>
	/// A generated forwarding thunk is published only with its complete
	/// verified body, not as an unverified or provisional graph.
	/// </summary>
	[Fact]
	public void GeneratedThunkRequiresCompleteVerifiedBody()
	{
		var (_, graph) = Lower("BoundDelegateCalls", "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirFunctionDelegate>().Any());
		var formation = Assert.Single(block.Instructions.OfType<MirFunctionDelegate>());
		Assert.Equal(MirGraphState.Verified, formation.Thunk.GraphState);
		Assert.True(MirSemanticVerifier.IsValid(formation.Thunk));
		var incomplete = formation with { Thunk = formation.Thunk with { GraphState = MirGraphState.StructurallyValid } };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(formation), incomplete) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// Safe closures use the uniform context ABI and preserve their source
	/// signature without inventing a native pointer or source context argument.
	/// </summary>
	[Fact]
	public void SafeClosureUsesUniformContextAbi()
	{
		var (_, graph) = Lower("BoundLambdaBodies", "Snapshot");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirLambda>().Any());
		var lambda = Assert.Single(block.Instructions.OfType<MirLambda>());
		var descriptor = Assert.IsType<MirCallableAbiDescriptor>(lambda.CallableAbi);
		Assert.Equal(MirCallableAbiKind.SafeUniformContext, descriptor.Kind);
		Assert.True(descriptor.HasContextSlot);
		Assert.False(descriptor.ContextMayBeNull);
		Assert.Null(descriptor.NativeAbi);
		Assert.Equal(lambda.Implementation.Signature.Parameters.Select(parameter => parameter.Type), descriptor.Parameters);
		Assert.Equal(lambda.Implementation.Signature.ReturnType, descriptor.ReturnType);
		Assert.True(MirDelegatePlanValidator.MatchesFormationShape(descriptor,
			Assert.IsType<HirDelegateShape>(graph.StorageShapes[lambda.Type]), lambda.Implementation.Signature, false, true));
		Assert.True(MirStructuralVerifier.IsValid(graph));
		Assert.False(MirStructuralVerifier.IsValid(graph with
		{
			Blocks = graph.Blocks.SetItem(block.Id.Ordinal,
			block with
			{
				Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(lambda), lambda with
				{
					CallableAbi = descriptor with { HasContextSlot = false }
				})
			})
		}));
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
