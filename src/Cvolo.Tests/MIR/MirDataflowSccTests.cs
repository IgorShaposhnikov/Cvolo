using Cvolo.Analysis.Dataflow;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Forward and backward scheduling must retain reachable nonreturning
/// components, block argument definitions, conditional joins, and cleanup
/// invocation identities.
/// </summary>
public sealed class MirDataflowSccTests : CompilerTestBase
{
	/// <summary>
	/// A nonreturning kernel or event loop still seeds its reachable use even
	/// though it has no exit edge.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void NonreturningKernelLoopSeedsReachableUse(bool used)
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var header = new MirBlockId(body.Revision, 1);
		var bodyBlock = new MirBlockId(body.Revision, 2);
		var value = new MirValueId(entry, 0);
		var dead = new MirValueId(entry, 1);
		var headerEdge = Edge(header);
		var bodyEdge = Edge(bodyBlock);
		var backEdge = Edge(header);
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope,
				[
					new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true),
					new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, false)
				], new MirGoto(origin, headerEdge)),
				new MirBlock(header, body.RootScope, [], new MirGoto(origin, bodyEdge)),
				new MirBlock(bodyBlock, body.RootScope, [],
					used ? new MirBranch(origin, value, backEdge, backEdge) : new MirGoto(origin, backEdge))
			]
		};
		var first = Position(entry);
		var second = Position(header);
		var third = Position(bodyBlock);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[first] = [new MirFlowTransition(second, headerEdge)],
			[second] = [new MirFlowTransition(third, bodyEdge)],
			[third] = [new MirFlowTransition(second, backEdge)]
		};

		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Equal(used, result.Incoming[second].Contains(value));
		Assert.Equal(used, result.Incoming[third].Contains(value));
		Assert.DoesNotContain(dead, result.Before(first, 2));
		Assert.True(result.Facts.Matches(body.Revision, body.BodyInstanceId, MirValueLiveness.PolicyRevision));
		Assert.True(result.Facts.DependencyVersions.ContainsKey("mir.graph"));
	}

	/// <summary>
	/// Nested loops with block-argument alias transport keep the transported
	/// value live along the backedge while killing the target parameter
	/// identity at its definition.
	/// </summary>
	[Fact]
	public void NestedLoopsWithBlockArgumentAliasTransportConverge()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var outer = new MirBlockId(body.Revision, 1);
		var inner = new MirBlockId(body.Revision, 2);
		var innerBody = new MirBlockId(body.Revision, 3);
		var seed = new MirValueId(entry, 0);
		var outerParameter = new MirValueId(outer, 0);
		var innerEdge = Edge(inner);
		var bodyEdge = Edge(innerBody);
		var innerBackEdge = Edge(inner) with { Arguments = [outerParameter] };
		var outerBackEdge = Edge(outer) with { Arguments = [outerParameter] };
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 7)], new MirGoto(origin, Edge(outer) with { Arguments = [seed] })),
				new MirBlock(outer, body.RootScope,
				[new MirBlockParameter(origin, TypeSymbol.Int.Identity)], new MirGoto(origin, innerEdge)),
				new MirBlock(inner, body.RootScope, [], new MirBranch(origin, outerParameter, bodyEdge, outerBackEdge)),
				new MirBlock(innerBody, body.RootScope, [], new MirGoto(origin, innerBackEdge))
			]
		};
		var entryPosition = Position(entry);
		var outerPosition = Position(outer);
		var innerPosition = Position(inner);
		var innerBodyPosition = Position(innerBody);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[entryPosition] = [new MirFlowTransition(outerPosition, Edge(outer) with { Arguments = [seed] })],
			[outerPosition] = [new MirFlowTransition(innerPosition, innerEdge)],
			[innerPosition] =
			[
				new MirFlowTransition(innerBodyPosition, bodyEdge),
				new MirFlowTransition(outerPosition, outerBackEdge)
			],
			[innerBodyPosition] = [new MirFlowTransition(innerPosition, innerBackEdge)]
		};

		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Contains(outerParameter, result.Incoming[innerPosition]);
		Assert.Contains(outerParameter, result.Incoming[innerBodyPosition]);
		Assert.DoesNotContain(outerParameter, result.Incoming[outerPosition]);
		Assert.Contains(seed, result.Before(entryPosition, 1));
	}

	/// <summary>
	/// Conditional exits join backward facts from both arms; a branch-local
	/// use contributes to every predecessor on its route.
	/// </summary>
	[Fact]
	public void ConditionalExitsJoinBackwardFacts()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var left = new MirBlockId(body.Revision, 1);
		var right = new MirBlockId(body.Revision, 2);
		var exit = new MirBlockId(body.Revision, 3);
		var condition = new MirValueId(entry, 0);
		var leftValue = new MirValueId(left, 0);
		var rightValue = new MirValueId(right, 0);
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope,
				[new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true)],
				new MirBranch(origin, condition, Edge(left), Edge(right))),
				new MirBlock(left, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 1)], new MirGoto(origin, Edge(exit))),
				new MirBlock(right, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 2)],
				new MirReturn(origin, new MirValueId(right, 0), [])),
				new MirBlock(exit, body.RootScope, [], new MirReturn(origin, leftValue, []))
			]
		};
		var entryPosition = Position(entry);
		var leftPosition = Position(left);
		var rightPosition = Position(right);
		var exitPosition = Position(exit);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[entryPosition] =
			[
				new MirFlowTransition(leftPosition, Edge(left)),
				new MirFlowTransition(rightPosition, Edge(right))
			],
			[leftPosition] = [new MirFlowTransition(exitPosition, Edge(exit))],
			[rightPosition] = [],
			[exitPosition] = []
		};

		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Contains(condition, result.Before(entryPosition, 1));
		Assert.Contains(leftValue, result.Before(leftPosition, 1));
		Assert.DoesNotContain(rightValue, result.Before(leftPosition, 1));
		Assert.Contains(rightValue, result.Before(rightPosition, 1));
	}

	/// <summary>
	/// A shared cleanup edge keeps separate resumption continuations and
	/// does not merge uses across invocations.
	/// </summary>
	[Fact]
	public void CleanupEdgesKeepInvocationSpecificFacts()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var first = new MirBlockId(body.Revision, 0);
		var second = new MirBlockId(body.Revision, 1);
		var action = new MirBlockId(body.Revision, 2);
		var firstExit = new MirBlockId(body.Revision, 3);
		var secondExit = new MirBlockId(body.Revision, 4);
		var firstValue = new MirValueId(first, 0);
		var secondValue = new MirValueId(second, 0);
		body = body with
		{
			Blocks =
			[
				new MirBlock(first, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 2)], new MirGoto(origin, Edge(action))),
				new MirBlock(second, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 3)], new MirGoto(origin, Edge(action))),
				new MirBlock(action, body.RootScope, [], new MirResumeCleanup(origin, body.RootScope,
				[
					new MirCleanupRoute(first, Edge(firstExit)),
					new MirCleanupRoute(second, Edge(secondExit))
				])),
				new MirBlock(firstExit, body.RootScope, [], new MirReturn(origin, firstValue, [])),
				new MirBlock(secondExit, body.RootScope, [], new MirReturn(origin, secondValue, []))
			]
		};
		var firstAction = new MirFlowPosition(action, new MirCleanupInvocation(first, body.RootScope, null));
		var secondAction = new MirFlowPosition(action, new MirCleanupInvocation(second, body.RootScope, null));
		var firstEnd = Position(firstExit);
		var secondEnd = Position(secondExit);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[Position(first)] = [new MirFlowTransition(firstAction, Edge(action))],
			[Position(second)] = [new MirFlowTransition(secondAction, Edge(action))],
			[firstAction] = [new MirFlowTransition(firstEnd, Edge(firstExit))],
			[secondAction] = [new MirFlowTransition(secondEnd, Edge(secondExit))],
			[firstEnd] = [],
			[secondEnd] = []
		};

		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Equal(firstValue, Assert.Single(result.Incoming[firstAction]));
		Assert.Equal(secondValue, Assert.Single(result.Incoming[secondAction]));
		Assert.DoesNotContain(secondValue, result.Incoming[firstAction]);
	}

	/// <summary>
	/// A loop definition kills the prior value identity before that
	/// definition's inputs are added to the backward state.
	/// </summary>
	[Fact]
	public void LoopDefinitionKillsPriorIterationValue()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var loop = new MirBlockId(body.Revision, 1);
		var loopValue = new MirValueId(loop, 0);
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope, [], new MirGoto(origin, Edge(loop))),
				new MirBlock(loop, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 9)],
				new MirBranch(origin, loopValue, Edge(loop), Edge(loop)))
			]
		};
		var entryPosition = Position(entry);
		var loopPosition = Position(loop);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[entryPosition] = [new MirFlowTransition(loopPosition, Edge(loop))],
			[loopPosition] = [new MirFlowTransition(loopPosition, Edge(loop))]
		};

		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.DoesNotContain(loopValue, result.Incoming[loopPosition]);
		Assert.Contains(loopValue, result.Before(loopPosition, 1));
	}

	/// <summary>
	/// An unreachable component with uses contributes no facts to the
	/// published result.
	/// </summary>
	[Fact]
	public void UnreachableComponentPublishesNoFacts()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var exit = new MirBlockId(body.Revision, 1);
		var unreachable = new MirBlockId(body.Revision, 2);
		var deadValue = new MirValueId(unreachable, 0);
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope, [], new MirGoto(origin, Edge(exit))),
				new MirBlock(exit, body.RootScope, [], new MirReturn(origin, new MirValueId(entry, 0), [])),
				new MirBlock(unreachable, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 1)],
				new MirBranch(origin, deadValue, Edge(unreachable), Edge(unreachable)))
			]
		};
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[Position(entry)] = [new MirFlowTransition(Position(exit), Edge(exit))],
			[Position(exit)] = []
		};

		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.False(result.Incoming.ContainsKey(Position(unreachable)));
		Assert.DoesNotContain(Position(unreachable), result.Facts.Reachability);
		Assert.DoesNotContain(deadValue, result.Incoming.Values.SelectMany(value => value));
	}

	/// <summary>
	/// Cancellation and budget exhaustion return explicit failures and do
	/// not publish a liveness result.
	/// </summary>
	[Fact]
	public void CancellationAndBudgetFailurePublishNothing()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var loop = new MirBlockId(body.Revision, 1);
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope, [], new MirGoto(origin, Edge(loop))),
				new MirBlock(loop, body.RootScope, [], new MirGoto(origin, Edge(loop)))
			]
		};
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[Position(entry)] = [new MirFlowTransition(Position(loop), Edge(loop))],
			[Position(loop)] = [new MirFlowTransition(Position(loop), Edge(loop))]
		};

		Assert.False(MirValueLiveness.TryAnalyze(
			body, transitions, out var budgetResult, out var budgetFailure, limits: new FlowTerminationPolicy(MaxSteps: 1), cancellationToken: TestContext.Current.CancellationToken));
		Assert.Null(budgetResult);
		Assert.Equal(FlowSolveStatus.BudgetExceeded, budgetFailure!.Status);

		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		Assert.False(MirValueLiveness.TryAnalyze(
			body, transitions, out var cancelledResult, out var cancelledFailure, cancellation.Token));
		Assert.Null(cancelledResult);
		Assert.Equal(FlowSolveStatus.Cancelled, cancelledFailure!.Status);
	}

	/// <summary>
	/// Block argument transport binds the predecessor value to the target
	/// parameter rather than treating the parameter as a predecessor use.
	/// </summary>
	[Fact]
	public void BlockArgumentDefinitionSeparatesParameterIdentity()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var target = new MirBlockId(body.Revision, 1);
		var argument = new MirValueId(entry, 0);
		var parameter = new MirValueId(target, 0);
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 4)],
				new MirGoto(origin, Edge(target) with { Arguments = [argument] })),
				new MirBlock(target, body.RootScope,
				[new MirBlockParameter(origin, TypeSymbol.Int.Identity)], new MirReturn(origin, parameter, []))
			]
		};
		var entryPosition = Position(entry);
		var targetPosition = Position(target);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[entryPosition] = [new MirFlowTransition(targetPosition, Edge(target) with { Arguments = [argument] })],
			[targetPosition] = []
		};

		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Empty(result.Incoming[targetPosition]);
		Assert.Contains(argument, result.Before(entryPosition, 1));
		Assert.Contains(parameter, result.Before(targetPosition, 1));
		Assert.DoesNotContain(parameter, result.Before(entryPosition, 1));
	}

	/// <summary>
	/// A reachable self-loop without exit remains published by the SCC solver
	/// and keeps its loop definition's use alive before the definition point.
	/// </summary>
	[Fact]
	public void NonReturningSccRetainsLoopDefinitionReachability()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var loop = new MirBlockId(body.Revision, 1);
		var loopValue = new MirValueId(loop, 0);
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope, [], new MirGoto(origin, Edge(loop))),
				new MirBlock(loop, body.RootScope,
				[new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 9)],
				new MirBranch(origin, loopValue, Edge(loop), Edge(loop)))
			]
		};
		var entryPosition = Position(entry);
		var loopPosition = Position(loop);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[entryPosition] = [new MirFlowTransition(loopPosition, Edge(loop))],
			[loopPosition] = [new MirFlowTransition(loopPosition, Edge(loop))]
		};

		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Contains(entryPosition, result.Facts.Reachability);
		Assert.Contains(loopPosition, result.Facts.Reachability);
		Assert.DoesNotContain(loopValue, result.Incoming[loopPosition]);
		Assert.Contains(loopValue, result.Before(loopPosition, 1));
	}

	private static MirFlowPosition Position(MirBlockId block)
	{
		return new MirFlowPosition(block, null);
	}

	private static MirEdge Edge(MirBlockId target)
	{
		return new MirEdge(target, [], []);
	}

	private MirBody Lower()
	{
		var (_, context) = AnalyzeProject("DefiniteAssignment/ScalarMirBranch.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "Choose");
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		return Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input)).Body;
	}
}
