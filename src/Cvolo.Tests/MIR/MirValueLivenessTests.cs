using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirValueLivenessTests : CompilerTestBase
{
	/// <summary>
	/// A nonreturning SCC seeds its actual use even without any exit.
	/// The definition kills the value before the entry; an unreachable
	/// component contributes no fact.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void NonreturningComponentUsesOnlyReachableOperands(bool used)
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var header = new MirBlockId(body.Revision, 1);
		var loop = new MirBlockId(body.Revision, 2);
		var unreachable = new MirBlockId(body.Revision, 3);
		var value = new MirValueId(entry, 0);
		var dead = new MirValueId(entry, 1);
		var entryEdge = Edge(header);
		var loopEdge = Edge(loop);
		var backedge = Edge(header);

		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope, [new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, true),
					new MirBooleanConstant(origin, TypeSymbol.Bool.Identity, false)], new MirGoto(origin, entryEdge)),
				new MirBlock(header, body.RootScope, [], new MirGoto(origin, loopEdge)),
				new MirBlock(loop, body.RootScope, [], used ? new MirBranch(origin, value, backedge, backedge) : new MirGoto(origin, backedge)),
				new MirBlock(unreachable, body.RootScope, [], new MirBranch(origin, dead, Edge(unreachable), Edge(unreachable)))
			]
		};

		var first = new MirFlowPosition(entry, null);
		var second = new MirFlowPosition(header, null);
		var third = new MirFlowPosition(loop, null);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[first] = [new MirFlowTransition(second, entryEdge)],
			[second] = [new MirFlowTransition(third, loopEdge)],
			[third] = [new MirFlowTransition(second, backedge)]
		};
		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Same(body.Revision, result.Revision);
		Assert.Empty(result.Incoming[first]);
		Assert.Equal(used, result.Incoming[second].Contains(value));
		Assert.Equal(used, result.Incoming[third].Contains(value));
		Assert.Equal(used, result.Before(first, 1).Contains(value));
		Assert.DoesNotContain(dead, result.Before(first, 2));
		Assert.False(result.Incoming.ContainsKey(new MirFlowPosition(unreachable, null)));
	}

	/// <summary>
	/// Block argument transport uses the predecessor value, not the
	/// target parameter identity before its definition.
	/// </summary>
	[Fact]
	public void BlockArgumentsKillTargetParameterIdentity()
	{
		var body = Lower();
		var origin = body.Blocks[0].Terminator.Origin;
		var entry = new MirBlockId(body.Revision, 0);
		var exit = new MirBlockId(body.Revision, 1);
		var source = new MirValueId(entry, 0);
		var parameter = new MirValueId(exit, 0);
		var edge = Edge(exit) with { Arguments = [source] };
		body = body with
		{
			Entry = entry,
			Blocks =
			[
				new MirBlock(entry, body.RootScope, [new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 1)], new MirGoto(origin, edge)),
				new MirBlock(exit, body.RootScope, [new MirBlockParameter(origin, TypeSymbol.Int.Identity)], new MirReturn(origin, parameter, []))
			]
		};
		var first = new MirFlowPosition(entry, null);
		var second = new MirFlowPosition(exit, null);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[first] = [new MirFlowTransition(second, edge)],
			[second] = []
		};
		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);
		Assert.Contains(source, result.Before(first, 1));
		Assert.DoesNotContain(parameter, result.Before(first, 1));
		Assert.Empty(result.Incoming[second]);
		Assert.Contains(parameter, result.Before(second, 1));
	}

	/// <summary>
	/// Each invocation of a shared cleanup follows only its own resume
	/// continuation; values needed by the other route must not leak.
	/// </summary>
	[Fact]
	public void SharedCleanupRetainsInvocationSpecificUses()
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
		var firstEdge = Edge(firstExit);
		var secondEdge = Edge(secondExit);

		body = body with
		{
			Blocks =
			[
				new MirBlock(first, body.RootScope, [new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 1)], new MirGoto(origin, Edge(action))),
				new MirBlock(second, body.RootScope, [new MirIntegerConstant(origin, TypeSymbol.Int.Identity, 2)], new MirGoto(origin, Edge(action))),
				new MirBlock(action, body.RootScope, [], new MirResumeCleanup(origin, body.RootScope,
					[new MirCleanupRoute(first, firstEdge), new MirCleanupRoute(second, secondEdge)])),
				new MirBlock(firstExit, body.RootScope, [], new MirReturn(origin, firstValue, [])),
				new MirBlock(secondExit, body.RootScope, [], new MirReturn(origin, secondValue, []))
			]
		};
		var firstAction = new MirFlowPosition(action, new MirCleanupInvocation(first, body.RootScope, null));
		var secondAction = new MirFlowPosition(action, new MirCleanupInvocation(second, body.RootScope, null));
		var firstContinuation = new MirFlowPosition(firstExit, null);
		var secondContinuation = new MirFlowPosition(secondExit, null);
		var transitions = new Dictionary<MirFlowPosition, List<MirFlowTransition>>
		{
			[new MirFlowPosition(first, null)] = [new MirFlowTransition(firstAction, Edge(action))],
			[new MirFlowPosition(second, null)] = [new MirFlowTransition(secondAction, Edge(action))],
			[firstAction] = [new MirFlowTransition(firstContinuation, firstEdge)],
			[secondAction] = [new MirFlowTransition(secondContinuation, secondEdge)],
			[firstContinuation] = [],
			[secondContinuation] = []
		};
		var result = MirValueLiveness.Analyze(body, transitions, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Equal(firstValue, Assert.Single(result.Incoming[firstAction]));
		Assert.Equal(secondValue, Assert.Single(result.Incoming[secondAction]));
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
