using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirCleanupTests : CompilerTestBase
{
	private const string ErrorDefers = "Finally/BoundResultErrorDefers.cvl";
	private const string ReturnCleanup = "Finally/BoundMirCleanupReturn.cvl";

	/// <summary>
	/// The actual checked failure route executes only actions registered
	/// before that step. A normal path executes every registration, in LIFO
	/// order. Each source action has one graph body across all exits.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	public void CheckedErrorDischargesOnlyActivatedDefers(int activeCount)
	{
		var (hir, graph) = Lower(ErrorDefers, "Run");
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var defers = attempt.Body.Statements.Select(hir.GetOperation).OfType<HirDefer>().ToArray();
		Assert.Equal(3, defers.Length);

		var registrations = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDeferRegister>()).ToArray();
		Assert.Equal(defers.Length, registrations.Length);
		foreach (var defer in defers)
		{
			var registered = Assert.Single(registrations, registration => registration.Registration == defer.Id);
			Assert.Equal(defer.Action.Id, registered.Action);
			Assert.Equal(defer.Captures.ToArray(), registered.Captures.ToArray());
			Assert.Single(graph.CleanupActions, action => action.Scope == defer.Action.Id);
		}

		var choices = activeCount switch
		{
			1 => new[] { false },
			2 => new[] { true, false },
			_ => new[] { true, true }
		};
		var path = Trace(graph, choices, []);
		var expected = defers.Take(activeCount).Reverse().Select(defer => defer.Action.Id).Append(attempt.Finally!.Id);
		Assert.Equal(expected, path.Cleanups.Select(item => item.Enter.Action));

		foreach (var invocation in path.Cleanups.Take(activeCount))
		{
			if (activeCount < defers.Length)
				Assert.NotNull(invocation.Enter.Staged);
			else
				Assert.Null(invocation.Enter.Staged);
		}

		Assert.Null(path.Cleanups[^1].Enter.Staged);
		Assert.Equal(activeCount < defers.Length ? 2 : 1, path.Calls.Count(call =>
			call.Block.Scope == attempt.Finally!.Id || call.Block.Scope == Assert.Single(attempt.Catches).Body.Id));
		Assert.Null(path.Return.Value);
	}

	/// <summary>
	/// A return expression is read before finally and defer. The very same
	/// staged value travels through both action continuations. The normal
	/// error handler path enters finally with no fabricated return value.
	/// </summary>
	[Fact]
	public void ReturnAndNormalContinuationShareFinallyAndDefer()
	{
		var (hir, graph) = Lower(ReturnCleanup, "Compute");
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var expected = new[] { attempt.Finally!.Id, defer.Action.Id };

		var success = Trace(graph, [true], []);
		Assert.Equal(expected, success.Cleanups.Select(item => item.Enter.Action));
		var finallyEntry = success.Cleanups[0];
		var staged = finallyEntry.Enter.Staged!.Value;
		Assert.IsType<MirRead>(Instruction(graph, staged));
		Assert.Equal(finallyEntry.Block.Id, staged.Block);

		var deferEntry = success.Cleanups[1];
		var afterFinally = Assert.IsType<MirCleanupValue>(Instruction(graph, deferEntry.Enter.Staged!.Value));
		Assert.Equal(finallyEntry.Block.Id, afterFinally.Invocation);
		var afterDefer = Assert.IsType<MirCleanupValue>(Instruction(graph, success.Return.Value!.Value));
		Assert.Equal(deferEntry.Block.Id, afterDefer.Invocation);

		var failure = Trace(graph, [false], [true]);
		Assert.Equal(expected, failure.Cleanups.Select(item => item.Enter.Action));
		Assert.Null(failure.Cleanups[0].Enter.Staged);
		Assert.IsType<MirRead>(Instruction(graph, failure.Cleanups[1].Enter.Staged!.Value));
		Assert.IsType<MirCleanupValue>(Instruction(graph, failure.Return.Value!.Value));

		foreach (var action in graph.CleanupActions)
		{
			var entry = graph.Blocks[action.Entry.Ordinal];
			Assert.Single(entry.Instructions.OfType<MirInvoke>());
			var resume = Assert.IsType<MirResumeCleanup>(entry.Terminator);
			Assert.True(resume.Routes.Length >= 2);
		}
	}

	/// <summary>
	/// Cleanup routes are revision-local, have exactly one matching resume,
	/// and deliver the actual staged type. A missing defer registration
	/// cannot be treated as a harmless no-op.
	/// </summary>
	[Theory]
	[InlineData("missing-route")]
	[InlineData("stale-route")]
	[InlineData("wrong-stage-type")]
	[InlineData("missing-registration")]
	public void RejectsMalformedCleanupRoutes(string fault)
	{
		var (hir, graph) = Lower(ReturnCleanup, "Compute");
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var action = Assert.Single(graph.CleanupActions, candidate => candidate.Scope == attempt.Finally!.Id);
		var block = graph.Blocks[action.Entry.Ordinal];
		var resume = Assert.IsType<MirResumeCleanup>(block.Terminator);
		var stagedRoute = Assert.Single(resume.Routes, route => Assert.IsType<MirEnterCleanup>(
			graph.Blocks[route.Invocation.Ordinal].Terminator).Staged is not null);

		switch (fault)
		{
			case "missing-route":
				block = block with { Terminator = resume with { Routes = resume.Routes.Remove(stagedRoute) } };
				break;

			case "stale-route":
			{
				var stale = new MirBlockId(new MirGraphRevision(), stagedRoute.Invocation.Ordinal);
				block = block with { Terminator = resume with { Routes = resume.Routes.SetItem(resume.Routes.IndexOf(stagedRoute), stagedRoute with { Invocation = stale }) } };
				break;
			}

			case "wrong-stage-type":
			{
				var target = graph.Blocks[stagedRoute.Continuation.Target.Ordinal];
				var value = Assert.IsType<MirCleanupValue>(target.Instructions[0]);
				target = target with { Instructions = target.Instructions.SetItem(0, value with { Type = TypeSymbol.Bool.Identity }) };
				graph = graph with { Blocks = graph.Blocks.SetItem(target.Id.Ordinal, target) };
				break;
			}

			case "missing-registration":
			{
				var registration = graph.Blocks.SelectMany(candidate => candidate.Instructions.OfType<MirDeferRegister>()).Single();
				var registrationBlock = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(registration));
				registrationBlock = registrationBlock with
				{
					Instructions = registrationBlock.Instructions.SetItem(registrationBlock.Instructions.IndexOf(registration),
						new MirIntegerConstant(registration.Origin, TypeSymbol.Int.Identity, 0))
				};
				graph = graph with { Blocks = graph.Blocks.SetItem(registrationBlock.Id.Ordinal, registrationBlock) };
				break;
			}

			default:
				throw new ArgumentOutOfRangeException(nameof(fault));
		}

		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// The same source fixture provides an independent legacy execution
	/// oracle until the verified native MIR cutover.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ReturnCleanupPreservesNativeExecution(string optimization)
	{
		var (exitCode, stdout, stderr) = RunCompiler(ReturnCleanup, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, ReturnCleanup);
		var (runCode, _) = ExecuteBinary("BoundMirCleanupReturn", "Finally");
		Assert.Equal(0, runCode);
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string name)
	{
		var (_, context) = AnalyzeProject(file, prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}

	private sealed record PathTrace(List<(MirBlock Block, MirEnterCleanup Enter)> Cleanups,
		List<(MirBlock Block, MirInvoke Call)> Calls, MirReturn Return);

	/// <summary>
	/// Walks only the chosen graph edges, including exact cleanup routes.
	/// Branch decisions are supplied by the test; this is not an interpreter
	/// of arithmetic, storage, calls or source semantics.
	/// </summary>
	private static PathTrace Trace(MirBody graph, bool[] checkedResults, bool[] conditions)
	{
		var results = new Queue<bool>(checkedResults);
		var predicates = new Queue<bool>(conditions);
		var active = new Stack<MirBlockId>();
		var cleanups = new List<(MirBlock Block, MirEnterCleanup Enter)>();
		var calls = new List<(MirBlock Block, MirInvoke Call)>();
		var current = graph.Entry;
		for (var step = 0; step < graph.Blocks.Length * 4; step++)
		{
			var block = graph.Blocks[current.Ordinal];
			calls.AddRange(block.Instructions.OfType<MirInvoke>().Select(call => (block, call)));
			switch (block.Terminator)
			{
				case MirGoto jump:
					current = jump.Edge.Target;
					break;

				case MirResultBranch branch:
					current = results.Dequeue() ? branch.Ok.Target : branch.Err.Target;
					break;

				case MirBranch branch:
					current = predicates.Dequeue() ? branch.WhenTrue.Target : branch.WhenFalse.Target;
					break;

				case MirEnterCleanup enter:
					active.Push(block.Id);
					cleanups.Add((block, enter));
					current = enter.Entry.Target;
					break;

				case MirResumeCleanup resume:
					var route = active.Pop();
					current = Assert.Single(resume.Routes, candidate => candidate.Invocation == route).Continuation.Target;
					break;

				case MirReturn returned:
					Assert.Empty(active);
					Assert.Empty(results);
					Assert.Empty(predicates);
					return new PathTrace(cleanups, calls, returned);

				default:
					throw new InvalidOperationException("Unexpected terminator in scalar cleanup trace.");
			}
		}

		throw new InvalidOperationException("Cleanup trace did not reach a return.");
	}

	private static MirInstruction Instruction(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
