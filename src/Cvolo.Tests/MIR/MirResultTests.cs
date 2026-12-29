using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirResultTests : CompilerTestBase
{
	private const string ResultFile = "TryCatch/BoundResultBody.cvl";

	/// <summary>
	/// Whole Result transport retains the selected nominal result and never
	/// introduces an implicit checked branch in a raw return.
	/// </summary>
	[Fact]
	public void ResultConstructionAndRawForwarding()
	{
		var (producerHir, producer) = Lower(ResultFile, "ProduceBoundResult");
		var shape = Assert.Single(producer.StorageShapes.Values.OfType<HirResultShape>());
		var variants = producer.Blocks.SelectMany(block => block.Instructions.OfType<MirResultValue>()).ToArray();
		Assert.Equal(2, variants.Length);
		Assert.All(variants, variant => Assert.Equal(shape.Type, variant.Type));
		var error = Assert.Single(variants, variant => variant.VariantOrdinal == shape.Err.Ordinal);
		var errorValue = Assert.IsType<MirEnumConstant>(Instruction(producer, error.Payload!.Value));
		Assert.Equal(shape.Err.Payload, errorValue.Type);
		var enumeration = Assert.IsType<HirEnumShape>(producer.StorageShapes[errorValue.Type]);
		Assert.Equal(3L, enumeration.Values[errorValue.VariantOrdinal]);
		Assert.Equal(producerHir.Signature.ReturnType, producer.Signature.ReturnType);

		var (forwardHir, forward) = Lower(ResultFile, "ForwardBoundResult");
		var entry = Assert.Single(forward.Blocks);
		var call = Assert.Single(entry.Instructions.OfType<MirInvoke>());
		Assert.Same(Assert.Single(forwardHir.Operations.OfType<HirCall>()).Selection, call.Selection);
		Assert.Equal(forward.Signature.ReturnType, call.Type);
		Assert.Same(call, Instruction(forward, Assert.IsType<MirReturn>(entry.Terminator).Value!.Value));
		Assert.Empty(entry.Instructions.OfType<MirResultPayload>());
	}

	/// <summary>
	/// Catch branches on the single complete invocation. The Err fallback
	/// executes only on its edge; the Ok payload is read only under its guard.
	/// The result join has one actual incoming operand from each predecessor.
	/// </summary>
	[Fact]
	public void CatchExpressionUsesGuardedPayloadAndTypedJoin()
	{
		var (hir, graph) = Lower(ResultFile, "RecoverBoundResult");
		var entry = graph.Blocks[graph.Entry.Ordinal];
		var branch = Assert.IsType<MirResultBranch>(entry.Terminator);
		var selected = Assert.Single(entry.Instructions.OfType<MirInvoke>());
		Assert.Same(selected, Instruction(graph, branch.Result));
		Assert.Equal("5", Assert.IsType<MirDefaultConstant>(Instruction(graph, selected.Arguments[1])).Value.Value);

		var source = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		Assert.Same(Assert.IsType<HirCall>(hir.GetOperation(source.Operand)).Selection, selected.Selection);
		var shape = Assert.IsType<HirResultShape>(graph.StorageShapes[selected.Type]);

		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var payload = Assert.Single(ok.Instructions.OfType<MirResultPayload>());
		Assert.Equal(shape.Ok.Ordinal, payload.VariantOrdinal);
		Assert.Equal(branch.Result, payload.Result);
		Assert.Empty(ok.Instructions.OfType<MirInvoke>());
		Assert.Empty(err.Instructions.OfType<MirResultPayload>());

		var fallback = Assert.Single(err.Instructions.OfType<MirInvoke>());
		Assert.Same(Assert.IsType<HirCall>(hir.GetOperation(source.Fallback)).Selection, fallback.Selection);
		var okEdge = Assert.IsType<MirGoto>(ok.Terminator).Edge;
		var errEdge = Assert.IsType<MirGoto>(err.Terminator).Edge;
		Assert.Equal(okEdge.Target, errEdge.Target);
		Assert.Same(payload, Instruction(graph, Assert.Single(okEdge.Arguments)));
		Assert.Same(fallback, Instruction(graph, Assert.Single(errEdge.Arguments)));
		var join = graph.Blocks[okEdge.Target.Ordinal];
		var merged = Assert.IsType<MirBlockParameter>(Assert.Single(join.Instructions));
		Assert.Equal(TypeSymbol.Int.Identity, merged.Type);
		Assert.Same(merged, Instruction(graph, Assert.IsType<MirReturn>(join.Terminator).Value!.Value));
	}

	/// <summary>
	/// A checked branch proof must name the actual Result, variant and edge.
	/// Joins require available, correctly typed incoming operands rather
	/// than arbitrary instructions from sibling branches.
	/// </summary>
	[Theory]
	[InlineData("wrong-variant")]
	[InlineData("missing-tag-guard")]
	[InlineData("missing-join-argument")]
	[InlineData("wrong-join-type")]
	[InlineData("non-dominating-join-argument")]
	[InlineData("stale-result-operand")]
	public void RejectsInvalidResultGraph(string fault)
	{
		var (_, graph) = Lower(ResultFile, "RecoverBoundResult");
		var entry = graph.Blocks[graph.Entry.Ordinal];
		var branch = Assert.IsType<MirResultBranch>(entry.Terminator);
		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var payload = Assert.Single(ok.Instructions.OfType<MirResultPayload>());
		var outgoing = Assert.IsType<MirGoto>(ok.Terminator);
		var errOutgoing = Assert.IsType<MirGoto>(err.Terminator);
		var result = Assert.IsType<MirInvoke>(Instruction(graph, branch.Result));
		var shape = Assert.IsType<HirResultShape>(graph.StorageShapes[result.Type]);

		switch (fault)
		{
			case "wrong-variant":
				ok = ok with { Instructions = ok.Instructions.SetItem(ok.Instructions.IndexOf(payload), payload with { VariantOrdinal = shape.Err.Ordinal }) };
				break;

			case "missing-tag-guard":
				{
					var condition = new MirValueId(entry.Id, entry.Instructions.Length);
					entry = entry with
					{
						Instructions = entry.Instructions.Add(new MirBooleanConstant(branch.Origin, TypeSymbol.Bool.Identity, true)),
						Terminator = new MirBranch(branch.Origin, condition, branch.Ok, branch.Err)
					};
					break;
				}

			case "missing-join-argument":
				ok = ok with { Terminator = outgoing with { Edge = outgoing.Edge with { Arguments = [] } } };
				break;

			case "wrong-join-type":
				ok = ok with { Terminator = outgoing with { Edge = outgoing.Edge with { Arguments = [branch.Result] } } };
				break;

			case "non-dominating-join-argument":
				ok = ok with { Terminator = outgoing with { Edge = outgoing.Edge with { Arguments = errOutgoing.Edge.Arguments } } };
				break;

			case "stale-result-operand":
				{
					var stale = new MirValueId(new MirBlockId(new MirGraphRevision(), entry.Id.Ordinal), branch.Result.Ordinal);
					ok = ok with { Instructions = ok.Instructions.SetItem(ok.Instructions.IndexOf(payload), payload with { Result = stale }) };
					break;
				}

			default:
				throw new ArgumentOutOfRangeException(nameof(fault));
		}

		graph = graph with { Blocks = graph.Blocks.SetItem(entry.Id.Ordinal, entry).SetItem(ok.Id.Ordinal, ok) };
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// Each checked step retains its invocation. Raw Result destinations
	/// have no failure edge; checked Errs of one nominal type share dispatch,
	/// leaving the try scope before catch and finally.
	/// </summary>
	[Fact]
	public void CheckedAndRawStepsShareOnlyNominalErrorDispatch()
	{
		var (hir, graph) = Lower("TryCatch/BoundResultSelection.cvl", "main");
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var steps = attempt.Body.Statements.Select(id => Assert.IsType<HirTryStep>(hir.GetOperation(id))).ToArray();
		var calls = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()).ToArray();
		var guards = graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().ToArray();
		Assert.Equal(5, calls.Length);
		Assert.Equal(3, guards.Length);

		foreach (var step in steps)
		{
			var call = Assert.Single(calls, candidate => ReferenceEquals(candidate.Selection, step.Selection.Selection));
			var guard = guards.SingleOrDefault(candidate => ReferenceEquals(Instruction(graph, candidate.Result), call));
			if (step.Selection.Disposition == HirResultDisposition.Raw)
				Assert.Null(guard);
			else
				Assert.NotNull(guard);
		}

		var dispatchTargets = new List<MirBlockId>();
		foreach (var guard in guards)
		{
			var error = graph.Blocks[guard.Err.Target.Ordinal];
			var payload = Assert.Single(error.Instructions.OfType<MirResultPayload>());
			Assert.Equal(Assert.Single(attempt.ErrorAlternatives), payload.Type);
			var edge = Assert.IsType<MirGoto>(error.Terminator).Edge;
			Assert.Equal(attempt.Body.Id, Assert.Single(edge.ExitedScopes));
			Assert.Same(payload, Instruction(graph, Assert.Single(edge.Arguments)));
			dispatchTargets.Add(edge.Target);
		}

		var dispatch = graph.Blocks[Assert.Single(dispatchTargets.Distinct()).Ordinal];
		var test = Assert.Single(dispatch.Instructions.OfType<MirEnumTest>());
		Assert.Equal(Assert.Single(attempt.Catches).Pattern.VariantOrdinal, test.VariantOrdinal);
		var parameter = Assert.IsType<MirBlockParameter>(Instruction(graph, test.Operand));
		Assert.Equal(Assert.Single(attempt.ErrorAlternatives), parameter.Type);
		var selection = Assert.IsType<MirBranch>(dispatch.Terminator);
		Assert.Equal(Assert.Single(attempt.Catches).Body.Id, graph.Blocks[selection.WhenTrue.Target.Ordinal].Scope);

		var cleanup = Assert.Single(graph.Blocks, block => block.Scope == attempt.Finally!.Id);
		var unmatched = graph.Blocks[selection.WhenFalse.Target.Ordinal];
		var invocation = Assert.IsType<MirEnterCleanup>(unmatched.Terminator);
		Assert.Equal(cleanup.Id, invocation.Entry.Target);
		Assert.Null(invocation.Staged);
		var resumed = Assert.IsType<MirResumeCleanup>(cleanup.Terminator);
		Assert.Contains(resumed.Routes, route => route.Invocation == unmatched.Id);
		Assert.Single(cleanup.Instructions.OfType<MirStore>());
	}

	/// <summary>
	/// Inner and outer catches initialize separate lexical bindings from
	/// their actual Err values, with distinct finally regions.
	/// </summary>
	[Fact]
	public void NestedTryRegionsKeepBindingsAndFinally()
	{
		var (hir, graph) = Lower("TryCatch/BoundTryRegions.cvl", "EvaluateTryRegions");
		var attempts = hir.Operations.OfType<HirTry>().ToArray();
		Assert.Equal(2, attempts.Length);
		Assert.Equal(2, graph.Blocks.Count(block => block.Terminator is MirResultBranch));
		foreach (var attempt in attempts)
		{
			var handler = Assert.Single(attempt.Catches);
			var binding = handler.Binding!.Value;
			var block = Assert.Single(graph.Blocks, candidate => candidate.Scope == handler.Body.Id);
			var initialization = Assert.Single(block.Instructions.OfType<MirInitialize>());
			Assert.Equal(binding, initialization.Local);
			Assert.Equal(hir.Locals[binding.Ordinal].Type, Assert.IsType<MirBlockParameter>(Instruction(graph, initialization.Value)).Type);
			var cleanup = Assert.Single(graph.Blocks, candidate => candidate.Scope == attempt.Finally!.Id);
			Assert.Single(cleanup.Instructions.OfType<MirStore>());
		}
	}

	/// <summary>
	/// Copyable aggregates and enums use the actual Result payload and
	/// fallback value at one typed join, followed by the selected local store.
	/// No owner state or synthesized aggregate is necessary.
	/// </summary>
	[Theory]
	[InlineData("AssignPair")]
	[InlineData("AssignEnum")]
	public void CatchAssignmentStoresCopyableJoin(string name)
	{
		var (hir, graph) = Lower("TryCatch/BoundCopyableCatch.cvl", name);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var assignment = Assert.Single(hir.Operations.OfType<HirAssignment>());
		Assert.Equal(catcher.Id, assignment.Value);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var ok = graph.Blocks[branch.Ok.Target.Ordinal];
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var success = Assert.IsType<MirGoto>(ok.Terminator).Edge;
		var failure = Assert.IsType<MirGoto>(err.Terminator).Edge;
		Assert.Equal(success.Target, failure.Target);
		var payload = Assert.IsType<MirResultPayload>(Instruction(graph, Assert.Single(success.Arguments)));
		Assert.Equal(branch.Result, payload.Result);
		Assert.Equal(catcher.Type, payload.Type);
		Assert.Equal(catcher.Type, Assert.IsType<MirInvoke>(Instruction(graph, Assert.Single(failure.Arguments))).Type);
		var join = graph.Blocks[success.Target.Ordinal];
		Assert.Equal(catcher.Type, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);
		var store = Assert.Single(join.Instructions.OfType<MirStore>());
		Assert.Equal(new MirValueId(join.Id, 0), store.Value);
		Assert.Empty(ok.Instructions.OfType<MirStore>());
		Assert.Empty(err.Instructions.OfType<MirStore>());
		Assert.Empty(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDiscardOwner>()));
	}

	/// <summary>
	/// Discarding a copyable aggregate fallback evaluates its effects only
	/// on Err without reading Ok or requiring any value at the join.
	/// </summary>
	[Theory]
	[InlineData("DiscardPair")]
	[InlineData("IgnorePair")]
	public void CatchDiscardDoesNotManufactureAggregateJoin(string name)
	{
		var (hir, graph) = Lower("TryCatch/BoundCopyableCatch.cvl", name);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchDiscard>());
		Assert.Null(catcher.ErrorBinding);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var fallback = Assert.Single(err.Instructions.OfType<MirInvoke>());
		Assert.IsType<HirStructShape>(graph.StorageShapes[fallback.Type]);
		var edge = Assert.IsType<MirGoto>(err.Terminator).Edge;
		Assert.Equal(branch.Ok.Target, edge.Target);
		Assert.Empty(edge.Arguments);
		Assert.Empty(graph.Blocks[edge.Target.Ordinal].Instructions.OfType<MirBlockParameter>());
		Assert.Empty(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirResultPayload>()));
		Assert.Empty(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDiscardOwner>()));
	}

	/// <summary>
	/// Selected catch seams remain in their lexical activation instead of
	/// becoming ordinary source pattern tests. Loop continuations leave
	/// the iteration scope and retain the existing bound loop target.
	/// </summary>
	[Theory]
	[InlineData("Branch", false)]
	[InlineData("Loop", true)]
	[InlineData("WithDefer", false)]
	public void CatchSeamsPreserveLexicalActivation(string name, bool loop)
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchLexicalScopes.cvl", name, prepareExecution: true);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var source = graph.Blocks[branch.Result.Block.Ordinal];
		Assert.IsType<MirInvoke>(Instruction(graph, branch.Result));
		Assert.Equal(catcher.Type, Assert.IsType<MirResultPayload>(graph.Blocks[branch.Ok.Target.Ordinal].Instructions[0]).Type);
		var success = Assert.IsType<MirGoto>(graph.Blocks[branch.Ok.Target.Ordinal].Terminator).Edge;
		var failure = Assert.IsType<MirGoto>(graph.Blocks[branch.Err.Target.Ordinal].Terminator).Edge;
		Assert.Equal(success.Target, failure.Target);
		var join = graph.Blocks[success.Target.Ordinal];
		Assert.Equal(source.Scope, join.Scope);
		Assert.Equal(catcher.Type, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);

		if (loop)
		{
			var iteration = Assert.Single(hir.Operations.OfType<HirWhile>());
			Assert.Equal(iteration.Body.Id, source.Scope);
			var continuation = Assert.IsType<MirGoto>(join.Terminator).Edge;
			Assert.Contains(iteration.Body.Id, continuation.ExitedScopes);
		}
		else if (name == "WithDefer")
		{
			Assert.Single(hir.Operations.OfType<HirDefer>());
			Assert.IsType<MirEnterCleanup>(join.Terminator);
		}
		else
		{
			Assert.Equal(Assert.Single(hir.Operations.OfType<HirIf>()).Then.Id, source.Scope);
		}
	}

	/// <summary>
	/// The outer defer has one registration and never runs while a selected
	/// arrow handler produces its result or completes a discarded fallback.
	/// </summary>
	[Theory]
	[InlineData("ArrowValue", false)]
	[InlineData("ArrowDiscard", true)]
	public void ArrowCatchDoesNotLeaveEnclosingDeferScope(string name, bool discarded)
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", name, prepareExecution: true);
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var handler = discarded
			? Assert.Single(hir.Operations.OfType<HirCatchDiscard>()).Handler
			: Assert.IsType<HirRegion>(Assert.Single(hir.Operations.OfType<HirCatchValue>()).Handler);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		Assert.Equal(handler.Id, err.Scope);
		Assert.Single(err.Instructions.OfType<MirResultPayload>());
		Assert.Empty(err.Instructions.OfType<MirDeferRegister>());
		var edge = Assert.IsType<MirGoto>(err.Terminator).Edge;
		Assert.Contains(handler.Id, edge.ExitedScopes);
		Assert.DoesNotContain(defer.Scope, edge.ExitedScopes);
		Assert.Equal(discarded ? 0 : 1, edge.Arguments.Length);
		Assert.Equal(defer.Scope, graph.Blocks[edge.Target.Ordinal].Scope);
		Assert.DoesNotContain(handler.Statements, id => hir.GetOperation(id) is HirReturn or HirDefer);
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirEnterCleanup>());
	}

	/// <summary>
	/// A checked try and a later explicit catch share the bound invocation
	/// contract but not their error destinations or lexical cleanup scopes.
	/// </summary>
	[Fact]
	public void DisjointTryAndCatchKeepDistinctResultEdges()
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", "Mixed", prepareExecution: true);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var step = Assert.Single(hir.Operations.OfType<HirTryStep>());
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var guards = graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().ToArray();
		Assert.Equal(2, guards.Length);
		var checkedEdge = Assert.Single(guards, guard => ReferenceEquals(
			Assert.IsType<MirInvoke>(Instruction(graph, guard.Result)).Selection, step.Selection.Selection));
		var explicitEdge = Assert.Single(guards, guard => ReferenceEquals(
			Assert.IsType<MirInvoke>(Instruction(graph, guard.Result)).Selection, Assert.IsType<HirCall>(hir.GetOperation(catcher.Operand)).Selection));
		Assert.NotEqual(checkedEdge.Result, explicitEdge.Result);
		Assert.Equal(attempt.Body.Id, graph.Blocks[checkedEdge.Result.Block.Ordinal].Scope);
		Assert.Equal(hir.Root.Id, graph.Blocks[explicitEdge.Result.Block.Ordinal].Scope);
		Assert.NotEqual(checkedEdge.Err.Target, explicitEdge.Err.Target);
		Assert.Contains(graph.Blocks, block => block.Scope == attempt.Finally!.Id);
	}

	/// <summary>
	/// Handler-local actions run in reverse registration order before its
	/// continuation. A selected value is staged through both actions;
	/// discarded arrow tails are never evaluated or staged.
	/// </summary>
	[Theory]
	[InlineData("LocalArrowValue", false)]
	[InlineData("LocalArrowDiscard", true)]
	public void ArrowLocalDefersCarryOnlySelectedHandlerResult(string name, bool discarded)
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", name, prepareExecution: true);
		var handler = discarded
			? Assert.Single(hir.Operations.OfType<HirCatchDiscard>()).Handler
			: Assert.IsType<HirRegion>(Assert.Single(hir.Operations.OfType<HirCatchValue>()).Handler);
		var registrations = handler.Statements.Select(hir.GetOperation).OfType<HirDefer>().ToArray();
		Assert.Equal(2, registrations.Length);
		Assert.All(registrations, registration => Assert.Equal(handler.Id, registration.Scope));
		var outer = Assert.Single(hir.Operations.OfType<HirDefer>(), registration => registration.Scope == hir.Root.Id);
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[branch.Err.Target.Ordinal];
		var first = Assert.IsType<MirEnterCleanup>(err.Terminator);
		Assert.Equal(registrations[1].Action.Id, first.Action);
		Assert.Equal(!discarded, first.Staged.HasValue);
		var firstResume = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(),
			resume => resume.Action == first.Action);
		var afterFirst = graph.Blocks[Assert.Single(firstResume.Routes).Continuation.Target.Ordinal];
		var second = Assert.IsType<MirEnterCleanup>(afterFirst.Terminator);
		Assert.Equal(registrations[0].Action.Id, second.Action);
		Assert.Equal(!discarded, second.Staged.HasValue);
		if (second.Staged is { } staged)
		{
			Assert.Equal(err.Id, Assert.IsType<MirCleanupValue>(Instruction(graph, staged)).Invocation);
		}

		Assert.NotEqual(outer.Action.Id, first.Action);
		Assert.NotEqual(outer.Action.Id, second.Action);
		Assert.Equal(discarded ? 0 : 1, err.Instructions.OfType<MirInvoke>().Count());
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirEnterCleanup>(), enter => enter.Action == outer.Action.Id);
	}

	/// <summary>
	/// An explicit recovery inside a checked region stays in that region.
	/// Its distinct error type must not become an outer checked alternative;
	/// the subsequent checked step uses the actual joined recovery local.
	/// </summary>
	[Theory]
	[InlineData("NestedExplicit", false)]
	[InlineData("NestedArrow", true)]
	public void ExplicitCatchInsideTryDoesNotEscapeAsCheckedError(string name, bool arrow)
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", name, prepareExecution: true);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var declaration = Assert.Single(attempt.Body.Statements.Select(hir.GetOperation).OfType<HirDeclaration>(),
			item => item.Initializer == catcher.Id);
		var step = Assert.Single(hir.Operations.OfType<HirTryStep>());
		var explicitCall = Assert.IsType<HirCall>(hir.GetOperation(catcher.Operand));
		var explicitShape = Assert.IsType<HirResultShape>(hir.StorageShapes[explicitCall.Type]);
		Assert.NotEqual(explicitShape.Err.Payload, Assert.Single(attempt.ErrorAlternatives));
		Assert.Equal(step.Selection.Shape.Err.Payload, Assert.Single(attempt.ErrorAlternatives));

		var guards = graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().ToArray();
		Assert.Equal(2, guards.Length);
		var recovered = Assert.Single(guards, guard => ReferenceEquals(
			Assert.IsType<MirInvoke>(Instruction(graph, guard.Result)).Selection, explicitCall.Selection));
		var checkedGuard = Assert.Single(guards, guard => ReferenceEquals(
			Assert.IsType<MirInvoke>(Instruction(graph, guard.Result)).Selection, step.Selection.Selection));
		var explicitErr = graph.Blocks[recovered.Err.Target.Ordinal];
		var exit = explicitErr;
		if (arrow)
		{
			var handler = Assert.IsType<HirRegion>(catcher.Handler);
			Assert.Equal(handler.Id, explicitErr.Scope);
			var local = Assert.Single(handler.Statements.Select(hir.GetOperation).OfType<HirDefer>());
			var enter = Assert.IsType<MirEnterCleanup>(explicitErr.Terminator);
			Assert.Equal(local.Action.Id, enter.Action);
			Assert.NotNull(enter.Staged);
			var resume = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(),
				item => item.Action == enter.Action);
			exit = graph.Blocks[Assert.Single(resume.Routes).Continuation.Target.Ordinal];
			Assert.Equal(handler.Id, exit.Scope);
			Assert.Contains(exit.Instructions, instruction => instruction is MirCleanupValue value && value.Invocation == explicitErr.Id);
		}

		var recoveredEdge = Assert.IsType<MirGoto>(exit.Terminator).Edge;
		Assert.DoesNotContain(attempt.Body.Id, recoveredEdge.ExitedScopes);
		if (arrow)
			Assert.Equal(catcher.Handler!.Id, Assert.Single(recoveredEdge.ExitedScopes));
		else
			Assert.Empty(recoveredEdge.ExitedScopes);

		var join = graph.Blocks[recoveredEdge.Target.Ordinal];
		Assert.Equal(attempt.Body.Id, join.Scope);
		Assert.Equal(declaration.Local, Assert.Single(join.Instructions.OfType<MirInitialize>()).Local);
		Assert.Equal(join.Id, checkedGuard.Result.Block);
		var checkedErr = graph.Blocks[checkedGuard.Err.Target.Ordinal];
		Assert.IsType<MirEnterCleanup>(checkedErr.Terminator);
		Assert.Equal(arrow ? 1 : 0, explicitErr.Instructions.OfType<MirDeferRegister>().Count());
	}

	/// <summary>
	/// Scalar catch return staging precedes both handler-local and callable
	/// exit actions. The resulting typed value crosses the cleanup routes.
	/// </summary>
	[Theory]
	[InlineData("ReturnArrow", false)]
	[InlineData("ReturnArrowLocalOnly", false)]
	[InlineData("ReturnInsideTry", true)]
	public void CatchReturnStagesValueBeforeEnclosingExit(string name, bool checkedRegion)
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", name, prepareExecution: true);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var handler = Assert.IsType<HirRegion>(catcher.Handler);
		var local = Assert.Single(handler.Statements.Select(hir.GetOperation).OfType<HirDefer>());
		var declaration = Assert.Single(hir.Operations.OfType<HirDeclaration>(), item => item.Initializer == catcher.Id);
		Assert.Equal(TypeSymbol.Int.Identity, hir.Locals[declaration.Local.Ordinal].Type);

		var call = Assert.IsType<HirCall>(hir.GetOperation(catcher.Operand));
		var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>(),
			branch => ReferenceEquals(Assert.IsType<MirInvoke>(Instruction(graph, branch.Result)).Selection, call.Selection));
		var err = graph.Blocks[guard.Err.Target.Ordinal];
		var enter = Assert.IsType<MirEnterCleanup>(err.Terminator);
		Assert.Equal(local.Action.Id, enter.Action);
		Assert.NotNull(enter.Staged);
		var resume = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(),
			item => item.Action == enter.Action);
		var continuation = graph.Blocks[Assert.Single(resume.Routes).Continuation.Target.Ordinal];
		var outgoing = Assert.IsType<MirGoto>(continuation.Terminator).Edge;
		Assert.Equal(handler.Id, Assert.Single(outgoing.ExitedScopes));
		var join = graph.Blocks[outgoing.Target.Ordinal];
		Assert.Equal(declaration.Local, Assert.Single(join.Instructions.OfType<MirInitialize>()).Local);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.IsType<MirBlockParameter>(join.Instructions[0]).Type);

		if (checkedRegion)
		{
			var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
			Assert.Contains(graph.Blocks.Select(block => block.Terminator).OfType<MirEnterCleanup>(),
				action => action.Action == attempt.Finally!.Id && action.Staged.HasValue);
		}

		Assert.Contains(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>(), returned => returned.Value.HasValue);
	}

	/// <summary>
	/// An assignment's recovery value is selected before handler-local
	/// cleanup. The written destination receives the joined value only
	/// after that cleanup has resumed and the handler scope has exited.
	/// </summary>
	[Fact]
	public void CatchAssignmentStagesRecoveryBeforeHandlerDefer()
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", "AssignArrow", prepareExecution: true);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var handler = Assert.IsType<HirRegion>(catcher.Handler);
		var assignment = Assert.Single(hir.Operations.OfType<HirAssignment>(), item => item.Value == catcher.Id);
		var local = Assert.Single(handler.Statements.Select(hir.GetOperation).OfType<HirDefer>());
		var guard = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var err = graph.Blocks[guard.Err.Target.Ordinal];
		var enter = Assert.IsType<MirEnterCleanup>(err.Terminator);
		Assert.Equal(local.Action.Id, enter.Action);
		Assert.NotNull(enter.Staged);
		Assert.Single(err.Instructions.OfType<MirInvoke>());
		var resume = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(),
			item => item.Action == enter.Action);
		var continuation = graph.Blocks[Assert.Single(resume.Routes).Continuation.Target.Ordinal];
		var outgoing = Assert.IsType<MirGoto>(continuation.Terminator).Edge;
		Assert.Equal(handler.Id, Assert.Single(outgoing.ExitedScopes));
		var join = graph.Blocks[outgoing.Target.Ordinal];
		var store = Assert.Single(join.Instructions.OfType<MirStore>());
		Assert.Equal(new MirValueId(join.Id, 0), store.Value);
		Assert.Equal(assignment.Origin, store.Origin);
		Assert.DoesNotContain(err.Instructions.OfType<MirStore>(), item => item.Origin == assignment.Origin);
	}

	/// <summary>
	/// A shared finally can select an explicit Result recovery on each
	/// actual invocation without creating a second outer error dispatch.
	/// Both try outcomes use the same cleanup graph and resume route.
	/// </summary>
	[Fact]
	public void ExplicitCatchInsideFinallySharesCleanupGraph()
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", "FinallyExplicit", prepareExecution: true);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var cleanup = Assert.IsType<HirRegion>(attempt.Finally);
		var catcher = Assert.Single(hir.Operations.OfType<HirCatchValue>());
		var call = Assert.IsType<HirCall>(hir.GetOperation(catcher.Operand));
		var step = Assert.Single(hir.Operations.OfType<HirTryStep>());
		var branches = graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().ToArray();
		Assert.Equal(2, branches.Length);
		Assert.NotEqual(Assert.IsType<HirResultShape>(hir.StorageShapes[call.Type]).Err.Payload,
			Assert.Single(attempt.ErrorAlternatives));
		Assert.Equal(step.Selection.Shape.Err.Payload, Assert.Single(attempt.ErrorAlternatives));

		var plan = Assert.Single(graph.CleanupActions, action => action.Scope == cleanup.Id);
		var recovery = Assert.Single(branches, branch =>
			ReferenceEquals(Assert.IsType<MirInvoke>(Instruction(graph, branch.Result)).Selection, call.Selection));
		Assert.Equal(plan.Entry, recovery.Result.Block);
		var ok = Assert.IsType<MirGoto>(graph.Blocks[recovery.Ok.Target.Ordinal].Terminator).Edge;
		var err = Assert.IsType<MirGoto>(graph.Blocks[recovery.Err.Target.Ordinal].Terminator).Edge;
		Assert.Equal(ok.Target, err.Target);
		Assert.Empty(err.ExitedScopes);
		var join = graph.Blocks[err.Target.Ordinal];
		Assert.Equal(cleanup.Id, join.Scope);
		Assert.IsType<MirBlockParameter>(join.Instructions[0]);
		var resume = Assert.IsType<MirResumeCleanup>(join.Terminator);
		Assert.Equal(cleanup.Id, resume.Action);
		Assert.Equal(2, resume.Routes.Length);
		Assert.All(resume.Routes, route => Assert.Equal(cleanup.Id,
			Assert.IsType<MirEnterCleanup>(graph.Blocks[route.Invocation.Ordinal].Terminator).Action));
	}

	/// <summary>
	/// A definite return in the success region does not execute a later
	/// checked call of the same nominal error type or allocate dead storage.
	/// The actual checked failure and finally retain their selected edges.
	/// </summary>
	[Fact]
	public void CheckedTryOmitsDeadSuffixWithoutChangingDispatch()
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", "DeadTrySuffix", prepareExecution: true);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var step = Assert.Single(hir.Operations.OfType<HirTryStep>());
		Assert.Equal(step.Selection.Shape.Err.Payload, Assert.Single(attempt.ErrorAlternatives));
		var exit = Assert.IsType<HirBlock>(hir.GetOperation(attempt.Body.Statements[^1]));
		Assert.False(exit.IsBreakTarget);
		Assert.IsType<HirReturn>(hir.GetOperation(exit.Body.Statements[^1]));
		Assert.Empty(attempt.Body.Statements.Select(hir.GetOperation).OfType<HirDeclaration>());
		AssertReturnStages(hir, graph, 7);
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirInvoke>(),
			call => ReferenceEquals(call.Selection, step.Selection.Selection));
		Assert.Single(graph.CleanupActions, action => action.Scope == attempt.Finally!.Id);
	}

	/// <summary>
	/// Unreachable checked steps and their exclusive handlers introduce no
	/// executable storage or dispatch; the actual finally still runs.
	/// </summary>
	[Theory]
	[InlineData("DeadNominalHandler", 1)]
	[InlineData("DeadAllHandlers", 0)]
	public void CheckedTryProjectsReachableNominalHandlers(string name, int errors)
	{
		var (hir, graph) = Lower("TryCatch/BoundCatchCleanupComposition.cvl", name, prepareExecution: true);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		Assert.Equal(errors, attempt.ErrorAlternatives.Length);
		Assert.Equal(errors, attempt.Catches.Length);
		Assert.Equal(errors, hir.Operations.OfType<HirTryStep>().Count());
		AssertReturnStages(hir, graph, errors == 0 ? [7UL] : [7UL, 5UL]);
		Assert.Empty(hir.Operations.OfType<HirDefer>());
		Assert.Equal(errors + 1, hir.Operations.OfType<HirCall>().Count());
		Assert.Equal(errors, graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().Count());
		Assert.Single(graph.CleanupActions, action => action.Scope == attempt.Finally!.Id);
	}

	/// <summary>
	/// The legacy selected finally rewrite stages each returned literal
	/// before cleanup. These real locals must remain; no dead declaration
	/// or recovery call may acquire storage in their place.
	/// </summary>
	private static void AssertReturnStages(HirBody hir, MirBody graph, params ulong[] expected)
	{
		var declarations = hir.Operations.OfType<HirDeclaration>().ToArray();
		Assert.Equal(expected.Length, declarations.Length);
		Assert.Equal(expected, declarations.Select(declaration =>
			Assert.IsType<HirInteger>(hir.GetOperation(declaration.Initializer!.Value)).Value).ToArray());
		Assert.Equal(declarations.Select(declaration => declaration.Local).OrderBy(local => local.Ordinal),
			hir.Locals.Where(local => !local.IsParameter).Select(local => local.Id).OrderBy(local => local.Ordinal));
		foreach (var declaration in declarations)
		{
			Assert.Single(hir.Operations.OfType<HirReturn>(), returned => returned.Value is { } value
				&& hir.GetOperation(value) is HirLocalReference reference && reference.Local == declaration.Local);
		}

		var storage = graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStorageBegin>().ToArray();
		Assert.Equal(expected.Length, storage.Length);
		Assert.Equal(declarations.Select(declaration => declaration.Local).OrderBy(local => local.Ordinal),
			storage.Select(begin => begin.Local).OrderBy(local => local.Ordinal));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name, bool prepareExecution = false)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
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
