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

	/// <summary>
	/// The actual while fixture has a continue on its first success, a
	/// break on its second success and a separate checked-error break.
	/// Every transfer runs the same finally body before reaching the
	/// loop test or exit, without staging an unrelated value.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void LoopExitRunsFinallyBeforeItsActualDestination(bool checkedSuccess)
	{
		var (hir, graph) = Lower("Finally/BoundResultCleanupOnExit.cvl", "Iterate");
		var loop = Assert.Single(hir.Operations.OfType<HirWhile>());
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var test = Assert.Single(graph.Blocks, block => block.Terminator is MirBranch candidate && candidate.Origin == loop.Origin);
		var branch = Assert.IsType<MirBranch>(test.Terminator);
		var exit = branch.WhenFalse.Target;
		var action = Assert.Single(graph.CleanupActions);
		Assert.Equal(attempt.Finally!.Id, action.Scope);
		var cleanup = graph.Blocks[action.Entry.Ordinal];
		var resume = Assert.IsType<MirResumeCleanup>(cleanup.Terminator);
		Assert.Equal(3, resume.Routes.Length);
		Assert.All(resume.Routes, route => Assert.Null(Assert.IsType<MirEnterCleanup>(graph.Blocks[route.Invocation.Ordinal].Terminator).Staged));
		var destinations = resume.Routes.Select(route => Assert.IsType<MirGoto>(graph.Blocks[route.Continuation.Target.Ordinal].Terminator).Edge).ToArray();
		Assert.Single(destinations, edge => edge.Target == test.Id);
		Assert.Equal(2, destinations.Count(edge => edge.Target == exit));
		Assert.All(destinations, edge => Assert.Contains(loop.Body.Id, edge.ExitedScopes));
		Assert.Contains(cleanup.Instructions, instruction => instruction is MirGlobalAddress);

		var path = checkedSuccess ? Trace(graph, [true, true], [true, true, true, false])
			: Trace(graph, [false], [true]);
		Assert.Equal(checkedSuccess ? 2 : 1, path.Cleanups.Count);
		Assert.All(path.Cleanups, item => Assert.Equal(action.Scope, item.Enter.Action));
	}

	/// <summary>
	/// Each loop activation registers and discharges its own defer.
	/// Continue reaches the increment only after finally and defer;
	/// break leaves the initializer scope without running the increment.
	/// </summary>
	[Fact]
	public void ForIterationRunsItsCleanupBeforeContinueAndBreak()
	{
		var (hir, graph) = Lower("Finally/BoundMirLoopCleanup.cvl", "Iterate");
		var loop = Assert.Single(hir.Operations.OfType<HirFor>());
		Assert.DoesNotContain(loop.Body.Statements.Select(hir.GetOperation), operation => operation is HirBlock block && block.Body.Statements.IsEmpty);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var increment = Assert.Single(graph.Blocks, block => block.Scope == loop.InitializerScope
			&& block.Instructions.OfType<MirStore>().Any(store => store.Origin == hir.GetOperation(loop.Increment).Origin));
		var path = Trace(graph, [true, true], [true, true, true, false]);
		Assert.Equal(new[] { attempt.Finally!.Id, defer.Action.Id, attempt.Finally.Id, defer.Action.Id },
			path.Cleanups.Select(item => item.Enter.Action));
		var deferred = graph.Blocks[Assert.Single(graph.CleanupActions, action => action.Scope == defer.Action.Id).Entry.Ordinal];
		var resume = Assert.IsType<MirResumeCleanup>(deferred.Terminator);
		var edges = resume.Routes.Select(route => Assert.IsType<MirGoto>(graph.Blocks[route.Continuation.Target.Ordinal].Terminator).Edge).ToArray();
		var next = Assert.Single(edges, edge => edge.Target == increment.Id);
		Assert.Contains(loop.Body.Id, next.ExitedScopes);
		Assert.DoesNotContain(loop.InitializerScope, next.ExitedScopes);
		Assert.All(edges.Where(edge => edge.Target != increment.Id), edge => Assert.Contains(loop.InitializerScope, edge.ExitedScopes));
	}

	/// <summary>
	/// A continue bypassing an activated defer is invalid even if the
	/// corresponding scope edge is otherwise well formed. The activation
	/// verifier follows the real resume route, not all possible continuations.
	/// </summary>
	[Fact]
	public void RejectsSkippedIterationDefer()
	{
		var (hir, graph) = Lower("Finally/BoundMirLoopCleanup.cvl", "Iterate");
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var plan = Assert.Single(graph.CleanupActions, action => action.Scope == defer.Action.Id);
		var resume = Assert.IsType<MirResumeCleanup>(graph.Blocks[plan.Entry.Ordinal].Terminator);
		var route = Assert.Single(resume.Routes, candidate =>
			Assert.IsType<MirGoto>(graph.Blocks[candidate.Continuation.Target.Ordinal].Terminator).Edge.Target
				== graph.Blocks.Single(block => block.Scope == Assert.Single(hir.Operations.OfType<HirFor>()).InitializerScope
					&& block.Instructions.OfType<MirStore>().Any()).Id);
		var invocation = graph.Blocks[route.Invocation.Ordinal];
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var jump = Assert.IsType<MirGoto>(graph.Blocks[route.Continuation.Target.Ordinal].Terminator);
		var edge = MirScopeTransitions.Between(scopes, invocation.Scope, graph.Blocks[jump.Edge.Target.Ordinal].Scope, jump.Edge.Target);
		invocation = invocation with { Terminator = new MirGoto(invocation.Terminator.Origin, edge) };
		graph = graph with { Blocks = graph.Blocks.SetItem(invocation.Id.Ordinal, invocation) };
		Assert.False(MirCleanupActivationVerifier.IsValid(graph, scopes));
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// Bypassing finally on a normal catch exit cannot be repaired by
	/// discharging an unrelated outer defer or by the eventual return.
	/// </summary>
	[Fact]
	public void RejectsSkippedFinallyAtControlScopeExit()
	{
		var (hir, graph) = Lower(ReturnCleanup, "Compute");
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var action = Assert.Single(graph.CleanupActions, candidate => candidate.Scope == attempt.Finally!.Id);
		var activation = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirFinallyActivate>().Any());
		Assert.Equal(attempt.ControlScope, activation.Scope);
		Assert.Equal(action.Scope, Assert.Single(activation.Instructions.OfType<MirFinallyActivate>()).Action);
		Assert.Equal(attempt.ControlScope, graph.Scopes.Single(scope => scope.Id == action.Scope).Parent);
		var resume = Assert.IsType<MirResumeCleanup>(graph.Blocks[action.Entry.Ordinal].Terminator);
		var handler = Assert.Single(attempt.Catches);
		var route = Assert.Single(resume.Routes, candidate => graph.Blocks[candidate.Invocation.Ordinal].Scope == handler.Body.Id
			&& Assert.IsType<MirEnterCleanup>(graph.Blocks[candidate.Invocation.Ordinal].Terminator).Staged is null);
		var invocation = graph.Blocks[route.Invocation.Ordinal];
		var continuation = graph.Blocks[route.Continuation.Target.Ordinal];
		var next = Assert.IsType<MirGoto>(continuation.Terminator).Edge;
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var bypass = MirScopeTransitions.Between(scopes, invocation.Scope, graph.Blocks[next.Target.Ordinal].Scope, next.Target);
		Assert.Contains(attempt.ControlScope, bypass.ExitedScopes);
		invocation = invocation with { Terminator = new MirGoto(invocation.Terminator.Origin, bypass) };
		graph = graph with { Blocks = graph.Blocks.SetItem(invocation.Id.Ordinal, invocation) };
		Assert.False(MirCleanupActivationVerifier.IsValid(graph, scopes));
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// The native baseline checks exact order and repeated activation
	/// independently of the MIR graph inspection.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ForCleanupPreservesNativeExecution(string optimization)
	{
		const string file = "Finally/BoundMirLoopCleanup.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("BoundMirLoopCleanup", "Finally");
		Assert.Equal(0, runCode);
	}

	/// <summary>
	/// Registration inside a child scope does not discharge an enclosing
	/// action at child exit. Within each owner, actions retain LIFO order.
	/// </summary>
	[Theory]
	[InlineData("BoundDeferTargets", "Targeted", new[] { 1, 2, 3 })]
	[InlineData("BoundMirTargetedCleanup", "Targeted", new[] { 1, 2, 3, 4, 5 })]
	[InlineData("BoundMirTargetedCleanup", "TargetedBreak", new[] { 1, 2, 4, 5 })]
	public void TargetedDeferRunsAtItsSelectedOwner(string file, string function, int[] expected)
	{
		var (hir, graph) = Lower($"Defer/{file}.cvl", function);
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>(), candidate => candidate.IsTargeted);
		var registerBlock = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirDeferRegister>()
			.Any(register => register.Registration == defer.Id));
		Assert.NotEqual(defer.Scope, registerBlock.Scope);
		Assert.Equal(defer.Scope, graph.Scopes.Single(scope => scope.Id == defer.Action.Id).Parent);

		var path = Trace(graph, [], []);
		Assert.Single(path.Cleanups, item => item.Enter.Action == defer.Action.Id);
		Assert.Equal(expected, path.Calls.Select(item => (int)Assert.IsType<MirIntegerConstant>(
			Instruction(graph, Assert.Single(item.Call.Arguments))).Value));
	}

	/// <summary>
	/// A targeted outer action cannot run before an active inner action
	/// when the invocation edge exits the inner scope.
	/// </summary>
	[Fact]
	public void RejectsTargetedCleanupBeforeInnerDefer()
	{
		var (hir, graph) = Lower("Defer/BoundMirTargetedCleanup.cvl", "Targeted");
		var target = Assert.Single(hir.Operations.OfType<HirDefer>(), defer => defer.IsTargeted);
		var plan = Assert.Single(graph.CleanupActions, action => action.Scope == target.Action.Id);
		var path = Trace(graph, [], []);
		var inner = path.Cleanups[0].Block;
		Assert.NotEqual(target.Action.Id, path.Cleanups[0].Enter.Action);
		var scopes = graph.Scopes.ToDictionary(scope => scope.Id);
		var edge = MirScopeTransitions.Between(scopes, inner.Scope, plan.Scope, plan.Entry);
		inner = inner with { Terminator = new MirEnterCleanup(inner.Terminator.Origin, plan.Scope, edge, null) };
		graph = graph with { Blocks = graph.Blocks.SetItem(inner.Id.Ordinal, inner) };
		Assert.False(MirCleanupActivationVerifier.IsValid(graph, scopes));
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// The independent native execution oracle preserves exact targeted
	/// and ordinary cleanup order for fallthrough and labeled break.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void TargetedCleanupPreservesNativeExecution(string optimization)
	{
		const string file = "Defer/BoundMirTargetedCleanup.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundMirTargetedCleanup", "Defer");
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n3\n4\n5\n1\n2\n4\n5", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Conditional and repeated registrations drain their actual owner
	/// activation; each successful invocation returns to the same check.
	/// </summary>
	[Theory]
	[InlineData("Conditional")]
	[InlineData("Repeated")]
	public void CountedTargetedDeferUsesExplicitDrain(string function)
	{
		var (hir, graph) = Lower("Defer/BoundCountedTargetedDefer.cvl", function);
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var action = Assert.Single(graph.CleanupActions);
		Assert.True(action.IsCounted);
		var check = Assert.Single(graph.Blocks, block => block.Terminator is MirDeferPending);
		var pending = Assert.IsType<MirDeferPending>(check.Terminator);
		Assert.Equal(defer.Scope, check.Scope);
		Assert.Equal(action.Scope, pending.Action);
		var invocation = Assert.IsType<MirEnterCleanup>(graph.Blocks[pending.Pending.Target.Ordinal].Terminator);
		Assert.Equal(new MirValueId(check.Id, 0), invocation.Staged);
		var resume = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>());
		var continuation = graph.Blocks[Assert.Single(resume.Routes).Continuation.Target.Ordinal];
		Assert.Equal(check.Id, Assert.IsType<MirGoto>(continuation.Terminator).Edge.Target);
		Assert.Equal(new MirValueId(continuation.Id, 0), Assert.Single(Assert.IsType<MirGoto>(continuation.Terminator).Edge.Arguments));
		Assert.IsType<MirBlockParameter>(graph.Blocks[pending.Empty.Target.Ordinal].Instructions[0]);
	}

	/// <summary>
	/// A return before the registration in source order still drains prior
	/// iterations. Both return paths use the same selected action identity.
	/// </summary>
	[Fact]
	public void EarlierExitDrainsPriorTargetedRegistrations()
	{
		var (_, graph) = Lower("Defer/BoundCountedTargetedDefer.cvl", "ExitBeforeRegistration");
		var action = Assert.Single(graph.CleanupActions);
		var checks = graph.Blocks.Select(block => block.Terminator).OfType<MirDeferPending>().ToArray();
		Assert.Equal(2, checks.Length);
		Assert.All(checks, check => Assert.Equal(action.Scope, check.Action));
	}

	/// <summary>
	/// A dynamic action cannot be invoked without its own pending test.
	/// </summary>
	[Fact]
	public void RejectsCountedCleanupWithoutPendingCheck()
	{
		var (_, graph) = Lower("Defer/BoundCountedTargetedDefer.cvl", "Repeated");
		var check = Assert.Single(graph.Blocks, block => block.Terminator is MirDeferPending);
		var pending = Assert.IsType<MirDeferPending>(check.Terminator);
		check = check with { Terminator = new MirGoto(check.Terminator.Origin, pending.Pending) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(check.Id.Ordinal, check) }));
	}

	/// <summary>
	/// Both exit routes dispatch on the same owner's actual top action.
	/// Every arm returns to its own dispatch, carrying the staged result.
	/// </summary>
	[Fact]
	public void StackedTargetedDefersShareOneDispatchPerExit()
	{
		var (hir, graph) = Lower("Defer/BoundStackedTargetedDefer.cvl", "Interleaved");
		var defers = hir.Operations.OfType<HirDefer>().ToArray();
		Assert.Equal(2, defers.Length);
		var owner = defers[0].Scope;
		Assert.All(defers, defer => Assert.Equal(owner, defer.Scope));
		Assert.Equal(2, graph.CleanupActions.Length);
		Assert.All(graph.CleanupActions, action =>
		{
			Assert.True(action.IsStacked);
			Assert.False(action.IsCounted);
		});
		var checks = graph.Blocks.Where(block => block.Terminator is MirDeferDispatch).ToArray();
		Assert.Equal(2, checks.Length);
		foreach (var check in checks)
		{
			var dispatch = Assert.IsType<MirDeferDispatch>(check.Terminator);
			Assert.Equal(owner, dispatch.Owner);
			Assert.Equal(2, dispatch.Arms.Length);
			Assert.All(defers, defer => Assert.Single(dispatch.Arms, arm => arm.Action == defer.Action.Id));
			foreach (var arm in dispatch.Arms)
			{
				var invocation = Assert.IsType<MirEnterCleanup>(graph.Blocks[arm.Edge.Target.Ordinal].Terminator);
				Assert.Equal(arm.Action, invocation.Action);
				Assert.Equal(new MirValueId(check.Id, 0), invocation.Staged);
				var resume = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(), item => item.Action == arm.Action);
				var route = Assert.Single(resume.Routes, item => item.Invocation == arm.Edge.Target);
				var continuation = graph.Blocks[route.Continuation.Target.Ordinal];
				var repeat = Assert.IsType<MirGoto>(continuation.Terminator);
				Assert.Equal(check.Id, repeat.Edge.Target);
				Assert.Equal(new MirValueId(continuation.Id, 0), Assert.Single(repeat.Edge.Arguments));
			}

			Assert.IsType<MirBlockParameter>(graph.Blocks[dispatch.Empty.Target.Ordinal].Instructions[0]);
		}
	}

	/// <summary>
	/// A dynamic dispatch must cover exactly its owner's registered actions
	/// and cannot invoke a different action from the selected arm.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RejectsMalformedStackedDeferDispatch(bool wrongAction)
	{
		var (_, graph) = Lower("Defer/BoundStackedTargetedDefer.cvl", "Interleaved");
		var check = graph.Blocks.First(block => block.Terminator is MirDeferDispatch);
		var dispatch = Assert.IsType<MirDeferDispatch>(check.Terminator);
		var arms = wrongAction
			? dispatch.Arms.SetItem(0, dispatch.Arms[0] with { Edge = dispatch.Arms[1].Edge })
			: dispatch.Arms.RemoveAt(0);
		check = check with { Terminator = dispatch with { Arms = arms } };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(check.Id.Ordinal, check) }));
	}

	/// <summary>
	/// Local and directly targeted registrations must participate in the
	/// same stack as targeted registrations from a repeating child scope.
	/// </summary>
	[Theory]
	[InlineData("Mixed", 3)]
	[InlineData("ExitByBreak", 2)]
	public void StackedDeferIncludesEveryOwnerSite(string function, int count)
	{
		var (hir, graph) = Lower("Defer/BoundStackedTargetedDefer.cvl", function);
		var defers = hir.Operations.OfType<HirDefer>().ToArray();
		Assert.Equal(count, defers.Length);
		Assert.Equal(count, graph.CleanupActions.Length);
		Assert.All(graph.CleanupActions, action => Assert.True(action.IsStacked));
		var checks = graph.Blocks.Select(block => block.Terminator).OfType<MirDeferDispatch>().ToArray();
		Assert.NotEmpty(checks);
		Assert.All(checks, check =>
		{
			Assert.Equal(count, check.Arms.Length);
			Assert.All(defers, defer => Assert.Single(check.Arms, arm => arm.Action == defer.Action.Id));
		});
	}

	/// <summary>
	/// The copied values are bound at registration and the shared action
	/// addresses its invocation snapshot rather than the registering local.
	/// </summary>
	[Fact]
	public void ScalarDeferCapturesUseInvocationStorage()
	{
		var (hir, graph) = Lower("Defer/BoundScalarDeferSnapshots.cvl", "Run");
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirDeferRegister>().Any());
		var register = Assert.Single(block.Instructions.OfType<MirDeferRegister>());
		Assert.Equal(2, defer.Captures.Length);
		Assert.Equal(defer.Captures.ToArray(), register.Snapshots.Select(snapshot => snapshot.Local).ToArray());
		foreach (var snapshot in register.Snapshots)
		{
			Assert.Equal(block.Id, snapshot.Value.Block);
			var read = Assert.IsType<MirRead>(Instruction(graph, snapshot.Value));
			var address = Assert.IsType<MirLocalAddress>(graph.Blocks[read.Place.Block.Ordinal].Instructions[read.Place.Ordinal]);
			Assert.Equal(snapshot.Local, address.Local);
		}

		var captures = graph.Blocks.SelectMany(candidate => candidate.Instructions.OfType<MirDeferCaptureAddress>()).ToArray();
		Assert.Equal(2, captures.Length);
		Assert.All(captures, capture =>
		{
			Assert.Equal(defer.Action.Id, capture.Action);
			Assert.Contains(capture.Local, defer.Captures);
			Assert.False(capture.IsWritable);
		});
	}

	/// <summary>
	/// An activation must contain every declared scalar snapshot, with
	/// the actual value of its own source local, and its action must not
	/// use the old lexical address instead of the invocation storage.
	/// </summary>
	[Theory]
	[InlineData("missing")]
	[InlineData("swapped")]
	[InlineData("lexical-address")]
	public void RejectsMalformedDeferSnapshots(string kind)
	{
		var (_, graph) = Lower("Defer/BoundScalarDeferSnapshots.cvl", "Run");
		if (kind == "lexical-address")
		{
			var block = graph.Blocks.First(candidate => candidate.Instructions.OfType<MirDeferCaptureAddress>().Any());
			var address = block.Instructions.OfType<MirDeferCaptureAddress>().First();
			var replacement = new MirLocalAddress(address.Origin, address.Type, false, address.Local);
			block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(address), replacement) };
			graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		}
		else
		{
			var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirDeferRegister>().Any());
			var register = Assert.Single(block.Instructions.OfType<MirDeferRegister>());
			var snapshots = kind == "missing" ? register.Snapshots.RemoveAt(0)
				: register.Snapshots.SetItem(0, register.Snapshots[0] with { Value = register.Snapshots[1].Value });
			block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(register), register with { Snapshots = snapshots }) };
			graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		}

		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// Cross-scope snapshot operands are established at registration and
	/// read through the matching dynamic invocation, even for a sole site.
	/// </summary>
	[Theory]
	[InlineData("Run", 2)]
	[InlineData("Single", 1)]
	public void TargetedDeferSnapshotsUseOwnerStack(string function, int sites)
	{
		var (hir, graph) = Lower("Defer/BoundTargetedDeferSnapshots.cvl", function);
		var defers = hir.Operations.OfType<HirDefer>().ToArray();
		Assert.Equal(sites, defers.Length);
		Assert.All(graph.CleanupActions, action =>
		{
			Assert.True(action.IsStacked);
			Assert.False(action.IsCounted);
		});
		var dispatches = graph.Blocks.Select(block => block.Terminator).OfType<MirDeferDispatch>().ToArray();
		Assert.NotEmpty(dispatches);
		Assert.All(dispatches, dispatch => Assert.Equal(sites, dispatch.Arms.Length));
		foreach (var defer in defers)
		{
			var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirDeferRegister>()
				.Any(register => register.Action == defer.Action.Id));
			var registration = Assert.Single(block.Instructions.OfType<MirDeferRegister>(), register => register.Action == defer.Action.Id);
			Assert.NotEqual(defer.Scope, block.Scope);
			Assert.NotEmpty(registration.Snapshots);
			Assert.Equal(defer.Captures.ToArray(), registration.Snapshots.Select(snapshot => snapshot.Local).ToArray());
			Assert.All(registration.Snapshots, snapshot =>
			{
				Assert.Equal(block.Id, snapshot.Value.Block);
				Assert.Contains(graph.Blocks.SelectMany(candidate => candidate.Instructions.OfType<MirDeferCaptureAddress>()),
					address => address.Action == defer.Action.Id && address.Local == snapshot.Local);
			});
		}
	}

	/// <summary>
	/// Each owning snapshot transfers into the stack and is extracted into
	/// a distinct cleanup-local storage obligation on the matching action.
	/// </summary>
	[Fact]
	public void TargetedDeferOwnersTransferIntoActionStorage()
	{
		var (hir, graph) = Lower("Defer/BoundTargetedDeferOwners.cvl", "Run");
		var defers = hir.Operations.OfType<HirDefer>().ToArray();
		Assert.Equal(2, defers.Length);
		foreach (var defer in defers)
		{
			var capture = Assert.Single(defer.OwnerCaptures);
			Assert.NotEqual(capture.Source, capture.Destination);
			Assert.Equal(capture.Destination, Assert.Single(defer.Action.OwnedCleanup));
			var register = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDeferRegister>()),
				candidate => candidate.Action == defer.Action.Id);
			var snapshot = Assert.Single(register.Snapshots);
			Assert.Equal(capture.Source, snapshot.Local);
			Assert.Equal(capture.Destination, snapshot.Destination);
			Assert.IsType<MirStageMove>(Instruction(graph, snapshot.Value));
			var action = Assert.Single(graph.CleanupActions, candidate => candidate.Scope == defer.Action.Id);
			var entry = graph.Blocks[action.Entry.Ordinal];
			Assert.Equal(capture.Destination, Assert.IsType<MirStorageBegin>(entry.Instructions[0]).Local);
			Assert.Equal(capture.Source, Assert.IsType<MirTakeDeferOwner>(entry.Instructions[1]).Source);
			Assert.Equal(capture.Destination, Assert.IsType<MirInitialize>(entry.Instructions[2]).Local);
			Assert.Contains(graph.ExitCleanup.Values.SelectMany(obligations => obligations), obligation => obligation.Local == capture.Destination);
		}
	}

	/// <summary>
	/// The owning payload must be extracted exactly once by its own action
	/// and installed into its distinct invocation local.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RejectsMalformedDeferOwnerExtraction(bool wrongSource)
	{
		var (_, graph) = Lower("Defer/BoundTargetedDeferOwners.cvl", "Run");
		var entry = graph.Blocks[graph.CleanupActions[0].Entry.Ordinal];
		var take = Assert.IsType<MirTakeDeferOwner>(entry.Instructions[1]);
		var other = Assert.IsType<MirTakeDeferOwner>(graph.Blocks[graph.CleanupActions[1].Entry.Ordinal].Instructions[1]);
		MirInstruction replacement = wrongSource ? take with { Source = other.Source } : new MirStorageBegin(take.Origin, other.Source);
		entry = entry with { Instructions = entry.Instructions.SetItem(1, replacement) };
		graph = graph with { Blocks = graph.Blocks.SetItem(entry.Id.Ordinal, entry) };
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// Registration must transport its own owner to the matching action's
	/// local storage, rather than another action's slot or a scalar snapshot.
	/// </summary>
	[Theory]
	[InlineData("missing")]
	[InlineData("foreign-destination")]
	[InlineData("foreign-value")]
	[InlineData("scalar")]
	public void RejectsMalformedDeferOwnerRegistration(string kind)
	{
		var (_, graph) = Lower("Defer/BoundTargetedDeferOwners.cvl", "Run");
		var registrations = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDeferRegister>()).ToArray();
		Assert.Equal(2, registrations.Length);
		var register = registrations[0];
		var snapshot = Assert.Single(register.Snapshots);
		var other = Assert.Single(registrations[1].Snapshots);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(register));
		var snapshots = kind switch
		{
			"missing" => register.Snapshots.RemoveAt(0),
			"foreign-destination" => register.Snapshots.SetItem(0, snapshot with { Destination = other.Destination }),
			"foreign-value" => register.Snapshots.SetItem(0, snapshot with { Value = other.Value }),
			"scalar" => register.Snapshots.SetItem(0, snapshot with { Destination = null }),
			_ => throw new ArgumentOutOfRangeException(nameof(kind))
		};
		var replacement = register with { Snapshots = snapshots };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(register), replacement) };
		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// The logical array state is transported with its payload at
	/// registration and restored into the distinct action owner.
	/// </summary>
	[Fact]
	public void TargetedDeferArrayCarriesLogicalSlotState()
	{
		var (hir, graph) = Lower("Defer/BoundTargetedDeferArrays.cvl", "Run");
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var owner = Assert.Single(defer.OwnerCaptures);
		var register = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDeferRegister>()));
		var snapshot = Assert.Single(register.Snapshots);
		var move = Assert.IsType<MirStageMove>(Instruction(graph, snapshot.Value));
		Assert.NotNull(move.ArrayState);
		Assert.Equal(3, move.ArrayState!.Extent);
		Assert.Equal(owner.Destination, snapshot.Destination);
		var action = Assert.Single(graph.CleanupActions);
		Assert.IsType<MirTakeDeferOwner>(graph.Blocks[action.Entry.Ordinal].Instructions[1]);
		var block = graph.Blocks[snapshot.Value.Block.Ordinal];
		block = block with { Instructions = block.Instructions.SetItem(snapshot.Value.Ordinal, move with { ArrayState = null }) };
		graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// A tagged owner uses a whole-value move with its frozen logical shape.
	/// The extracted payload is not a new variant chosen by the cleanup.
	/// </summary>
	[Fact]
	public void TargetedDeferPreservesTaggedOwnerShape()
	{
		var (hir, graph) = Lower("Defer/BoundTargetedDeferTagged.cvl", "Run");
		var defers = hir.Operations.OfType<HirDefer>().ToArray();
		Assert.Equal(3, defers.Length);
		var shapes = new HashSet<Type>();
		foreach (var defer in defers)
		{
			var capture = Assert.Single(defer.OwnerCaptures);
			var type = hir.Locals[capture.Source.Ordinal].Type;
			shapes.Add(hir.StorageShapes[type].GetType());
			var register = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirDeferRegister>()),
				candidate => candidate.Action == defer.Action.Id);
			var snapshot = Assert.Single(register.Snapshots);
			Assert.Equal(capture.Destination, snapshot.Destination);
			var move = Assert.IsType<MirStageMove>(Instruction(graph, snapshot.Value));
			Assert.Equal(type, move.Type);
			Assert.Null(move.ArrayState);
			var entry = graph.Blocks[Assert.Single(graph.CleanupActions, action => action.Scope == defer.Action.Id).Entry.Ordinal];
			var take = Assert.IsType<MirTakeDeferOwner>(entry.Instructions[1]);
			Assert.Equal(type, take.Type);
			Assert.Contains(graph.DropRecipes[type], step => step.Kind == MirDropStepKind.SelectActiveVariant);
		}

		Assert.Contains(typeof(HirUnionShape), shapes);
		Assert.Contains(typeof(HirOptionShape), shapes);
		Assert.Contains(typeof(HirResultShape), shapes);
	}

	/// <summary>
	/// Registration and extraction must agree on the complete recursive
	/// field-state domain; malformed masks cannot be accepted.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void TargetedDeferCarriesNestedFieldState(bool corruptRegistration)
	{
		var (hir, graph) = Lower("Defer/BoundTargetedDeferNestedFields.cvl", "Run");
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		var capture = Assert.Single(defer.OwnerCaptures);
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirDeferRegister>().Any());
		var register = Assert.Single(block.Instructions.OfType<MirDeferRegister>());
		var snapshot = Assert.Single(register.Snapshots);
		Assert.Equal(capture.Destination, snapshot.Destination);
		Assert.Equal(4, snapshot.FieldStateCount);
		var entry = graph.Blocks[Assert.Single(graph.CleanupActions).Entry.Ordinal];
		var take = Assert.IsType<MirTakeDeferOwner>(entry.Instructions[1]);
		Assert.Equal(snapshot.FieldStateCount, take.FieldStateCount);
		if (corruptRegistration)
		{
			var replacement = register with { Snapshots = [snapshot with { FieldStateCount = 0 }] };
			block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(register), replacement) };
			graph = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) };
		}
		else
		{
			entry = entry with { Instructions = entry.Instructions.SetItem(1, take with { FieldStateCount = 3 }) };
			graph = graph with { Blocks = graph.Blocks.SetItem(entry.Id.Ordinal, entry) };
		}

		Assert.False(MirStructuralVerifier.IsValid(graph));
	}

	/// <summary>
	/// Checked errors leave the success region without draining registrations
	/// owned by an enclosing label. That owner's drain covers all sites,
	/// including the ones reached only on success or in the error handler.
	/// </summary>
	[Theory]
	[InlineData("Counted", 1)]
	[InlineData("Stacked", 4)]
	public void CheckedErrorPreservesTargetedDeferActivation(string function, int count)
	{
		var (hir, graph) = Lower("Finally/BoundResultTargetedDefers.cvl", function);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		var outer = Assert.Single(hir.Operations.OfType<HirBlock>(), block => block.IsBreakTarget);
		var targeted = hir.Operations.OfType<HirDefer>().Where(defer => defer.Scope == outer.Body.Id).ToArray();
		Assert.Equal(count, targeted.Length);

		var step = Assert.Single(hir.Operations.OfType<HirTryStep>());
		var local = Assert.Single(hir.Operations.OfType<HirDefer>(), defer => defer.Scope == attempt.Body.Id);
		Assert.Equal(local.Id, Assert.Single(step.ErrorDefers));
		var branch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>());
		var error = graph.Blocks[branch.Err.Target.Ordinal];
		var cleanup = Assert.IsType<MirEnterCleanup>(error.Terminator);
		Assert.Equal(local.Action.Id, cleanup.Action);
		Assert.NotNull(cleanup.Staged);

		if (count == 1)
		{
			var check = Assert.Single(graph.Blocks, block => block.Terminator is MirDeferPending);
			Assert.Equal(outer.Body.Id, check.Scope);
			var pending = Assert.IsType<MirDeferPending>(check.Terminator);
			Assert.Equal(targeted[0].Action.Id, pending.Action);
			Assert.Null(Assert.IsType<MirEnterCleanup>(graph.Blocks[pending.Pending.Target.Ordinal].Terminator).Staged);
		}
		else
		{
			var check = Assert.Single(graph.Blocks, block => block.Terminator is MirDeferDispatch);
			Assert.Equal(outer.Body.Id, check.Scope);
			var dispatch = Assert.IsType<MirDeferDispatch>(check.Terminator);
			Assert.Equal(outer.Body.Id, dispatch.Owner);
			Assert.Equal(count, dispatch.Arms.Length);
			foreach (var defer in targeted)
			{
				var arm = Assert.Single(dispatch.Arms, candidate => candidate.Action == defer.Action.Id);
				Assert.Null(Assert.IsType<MirEnterCleanup>(graph.Blocks[arm.Edge.Target.Ordinal].Terminator).Staged);
			}
		}
	}

	/// <summary>
	/// A proven endless cleanup has no normal resume or staged-value
	/// reload. A conditional registration still has its empty drain edge.
	/// </summary>
	[Theory]
	[InlineData("EndlessDefer", false)]
	[InlineData("EndlessFinally", false)]
	[InlineData("ConditionalEndlessDefer", true)]
	public void NonreturningCleanupHasNoResume(string name, bool conditional)
	{
		var (hir, graph) = Lower("Finally/BoundNonreturningCleanup.cvl", name);
		var action = Assert.Single(graph.CleanupActions);
		var loop = Assert.Single(hir.Operations.OfType<HirWhile>());
		var invokes = graph.Blocks.Select(block => block.Terminator).OfType<MirEnterCleanup>().ToArray();
		Assert.NotEmpty(invokes);
		Assert.All(invokes, invocation => Assert.Equal(action.Scope, invocation.Action));
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>());
		Assert.Empty(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirCleanupValue>());
		Assert.DoesNotContain(graph.Blocks, block => block.Terminator is MirBranch branch && branch.Origin == loop.Origin);
		Assert.Equal(conditional ? 1 : 0, graph.Blocks.Count(block => block.Terminator is MirReturn));
		Assert.Equal(conditional, action.IsCounted);
	}

	/// <summary>
	/// Registration is executable even when its action has no reachable
	/// invocation. Structural checking retains its local storage without
	/// adding a cleanup edge or a fictitious callable return.
	/// </summary>
	[Theory]
	[InlineData("DormantBehindEndlessDefer", 2, 1)]
	[InlineData("DormantInEndlessLoop", 1, 0)]
	public void UninvokedCleanupRemainsDetached(string name, int actions, int invocations)
	{
		var (hir, graph) = Lower("Finally/BoundNonreturningCleanup.cvl", name);
		Assert.Equal(actions, hir.Operations.OfType<HirDefer>().Count());
		Assert.Equal(actions, graph.CleanupActions.Length);
		var entries = graph.Blocks.Select(block => block.Terminator).OfType<MirEnterCleanup>().ToArray();
		Assert.Equal(invocations, entries.Length);
		var dormant = Assert.Single(graph.CleanupActions, action => entries.All(entry => entry.Action != action.Scope));
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(graph));
		Assert.False(flow.IsReachable(dormant.Entry));
		Assert.Empty(flow.Predecessors(dormant.Entry));
		var resume = Assert.Single(graph.Blocks, block => block.Terminator is MirResumeCleanup completion && completion.Action == dormant.Scope);
		Assert.Empty(Assert.IsType<MirResumeCleanup>(resume.Terminator).Routes);
		Assert.False(flow.IsReachable(resume.Id));
		Assert.Equal(actions, graph.Blocks.SelectMany(block => block.Instructions).OfType<MirDeferRegister>().Count());
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());

		var entryBlock = graph.Blocks[graph.Entry.Ordinal];
		var invalid = entryBlock with { Terminator = new MirGoto(entryBlock.Terminator.Origin, new MirEdge(dormant.Entry, [], [])) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(entryBlock.Id.Ordinal, invalid) }));
	}

	/// <summary>
	/// A detached finally may name storage visible at its activation,
	/// without manufacturing a CFG predecessor or a cleanup obligation.
	/// </summary>
	[Fact]
	public void DetachedFinallyRetainsLexicalStorage()
	{
		var (hir, graph) = Lower("Finally/BoundNonreturningCleanup.cvl", "DormantFinally");
		var action = Assert.Single(graph.CleanupActions);
		var declaration = Assert.Single(hir.Operations.OfType<HirDeclaration>());
		var flow = Assert.IsType<MirControlFlow>(MirControlFlow.Create(graph));
		var activation = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirFinallyActivate>().Any());
		var storage = Assert.Single(graph.Blocks, block => block.Instructions.OfType<MirStorageBegin>().Any(begin => begin.Local == declaration.Local));
		var use = Assert.Single(graph.Blocks, block => block.Scope == action.Scope && block.Instructions.OfType<MirLocalAddress>().Any(address => address.Local == declaration.Local));
		Assert.True(flow.Dominates(storage.Id, activation.Id));
		Assert.False(flow.Dominates(storage.Id, use.Id));
		Assert.False(flow.IsReachable(use.Id));
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirEnterCleanup>());
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
	}

	/// <summary>
	/// A checked failure blocked by a nonreturning exit action still
	/// evaluates its call and Err payload but never enters its handler.
	/// An earlier failure of the same nominal type retains its handler.
	/// </summary>
	[Theory]
	[InlineData("BlockedCheckedError", 1, 0)]
	[InlineData("EarlierCheckedError", 2, 1)]
	public void CheckedDispatchRequiresCompletingExitActions(string name, int steps, int handlers)
	{
		var (hir, graph) = Lower("Finally/BoundNonreturningCleanup.cvl", name);
		var attempt = Assert.Single(hir.Operations.OfType<HirTry>());
		Assert.Equal(steps, hir.Operations.OfType<HirTryStep>().Count());
		Assert.Equal(handlers, attempt.Catches.Length);
		Assert.Equal(handlers, attempt.ErrorAlternatives.Length);
		var action = Assert.Single(hir.Operations.OfType<HirDefer>());
		var checkedBranches = graph.Blocks.Select(block => block.Terminator).OfType<MirResultBranch>().ToArray();
		Assert.Equal(steps, checkedBranches.Length);
		var last = checkedBranches[^1];
		var failure = graph.Blocks[last.Err.Target.Ordinal];
		Assert.Single(failure.Instructions.OfType<MirResultPayload>());
		Assert.Equal(action.Action.Id, Assert.IsType<MirEnterCleanup>(failure.Terminator).Action);
		Assert.DoesNotContain(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(),
			resume => resume.Action == action.Action.Id);
		Assert.Equal(handlers, graph.Blocks.Count(block => block.Terminator is MirReturn));
		Assert.Equal(handlers, graph.Blocks.Count(block => block.Scope == attempt.ControlScope
			&& block.Instructions.FirstOrDefault() is MirBlockParameter));
	}

	/// <summary>
	/// A nonreturning finally prevents the normal try exit, even when
	/// every success or handler body would otherwise complete normally.
	/// </summary>
	[Fact]
	public void NonreturningFinallyOmitsFollowingStorage()
	{
		var (hir, graph) = Lower("Finally/BoundNonreturningCleanup.cvl", "EndlessFinallyWithSuffix");
		Assert.Single(hir.Operations.OfType<HirTry>());
		Assert.Empty(hir.Operations.OfType<HirDeclaration>());
		Assert.Empty(graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStorageBegin>());
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>());
	}

	/// <summary>
	/// Ordinary fallthrough executes registered cleanup before leaving
	/// a block. A nonreturning action prevents storage after that block
	/// or after a conditional whose two arms cannot complete.
	/// </summary>
	[Theory]
	[InlineData("EndlessBlockExit", 0)]
	[InlineData("EndlessConditionalExit", 0)]
	[InlineData("EndlessForCleanup", 1)]
	[InlineData("BlockedLabeledBreak", 0)]
	[InlineData("BlockedLoopBreak", 0)]
	[InlineData("BlockedForBreak", 1)]
	[InlineData("BlockedSwitchBreak", 0)]
	[InlineData("DirectTargetedBreak", 0)]
	public void NonreturningScopeExitOmitsFollowingStorage(string name, int locals)
	{
		var (hir, graph) = Lower("Finally/BoundNonreturningCleanup.cvl", name);
		var defer = Assert.Single(hir.Operations.OfType<HirDefer>());
		Assert.Single(graph.CleanupActions);
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirEnterCleanup>(), enter => enter.Action == defer.Action.Id);
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>());
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Equal(locals, hir.Locals.Count(local => !local.IsParameter));
		Assert.Equal(locals, graph.Blocks.SelectMany(block => block.Instructions).OfType<MirStorageBegin>().Count());
	}

	/// <summary>
	/// A break before registration keeps its real continuation; a later
	/// break or continue with a proven nonreturning cleanup cannot resume.
	/// </summary>
	[Theory]
	[InlineData("EarlierLoopBreak")]
	[InlineData("BlockedContinue")]
	public void NonreturningJumpPreservesOtherExits(string name)
	{
		var (hir, graph) = Lower("Finally/BoundNonreturningCleanup.cvl", name);
		var action = Assert.Single(graph.CleanupActions);
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirEnterCleanup>(), enter => enter.Action == action.Scope);
		Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>());
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		Assert.Single(hir.Operations.OfType<HirWhile>(), loop => loop.Body.Id != Assert.IsType<HirWhile>(
			hir.GetOperation(Assert.Single(hir.Operations.OfType<HirDefer>()).Action.Statements[0])).Body.Id);
	}

	/// <summary>
	/// A variable targeted activation still has an empty drain path.
	/// Each nonreturning action has no resume, independently of other
	/// actions in the same ordered stack.
	/// </summary>
	[Theory]
	[InlineData("CountedContinue", false)]
	[InlineData("StackedNonreturningExit", true)]
	public void DynamicNonreturningCleanupRetainsEmptyDrain(string name, bool stacked)
	{
		var (hir, graph) = Lower("Finally/BoundNonreturningCleanup.cvl", name);
		var endless = Assert.Single(hir.Operations.OfType<HirDefer>(), defer => defer.Action.Statements
			.Any(id => hir.GetOperation(id) is HirWhile));
		var action = Assert.Single(graph.CleanupActions, candidate => candidate.Scope == endless.Action.Id);
		Assert.Equal(stacked, action.IsStacked);
		Assert.Equal(!stacked, action.IsCounted);
		Assert.DoesNotContain(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>(), resume => resume.Action == action.Scope);
		Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirReturn>());
		if (stacked)
		{
			var dispatch = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirDeferDispatch>());
			Assert.Equal(2, dispatch.Arms.Length);
			Assert.Contains(dispatch.Arms, arm => arm.Action == action.Scope);
			Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>());
		}
		else
		{
			var pending = Assert.Single(graph.Blocks.Select(block => block.Terminator).OfType<MirDeferPending>());
			Assert.Equal(action.Scope, pending.Action);
			Assert.Empty(graph.Blocks.Select(block => block.Terminator).OfType<MirResumeCleanup>());
		}
	}

	[Fact]
	public void StaleCleanupReceiptRejected()
	{
		var (_, graph) = Lower("Finally/BoundMirCleanupReturn.cvl", "Compute");
		Assert.NotNull(graph.CleanupReceipt);
		var stale = graph with
		{
			CleanupReceipt = graph.CleanupReceipt! with { ElaboratedRevision = new MirGraphRevision() }
		};
		Assert.False(MirStructuralVerifier.IsValid(stale));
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

	[Fact]
	public void ZeroByteOwnerDischargesWithoutProviderCall()
	{
		var sentinel = new AllocationObligation(new AllocationObligationId("allocation:sentinel"),
			new OwnerObligationId("owner:sentinel"), Cvolo.Analysis.Symbols.Base.TypeSymbol.Int.Identity,
			MirAllocationProvider.Sentinel, null, 0, 0, 0);
		Assert.True(sentinel.IsValid());
		Assert.False(sentinel.RequiresProviderCall);
	}

	private static MirInstruction Instruction(MirBody graph, MirValueId id)
	{
		Assert.Same(graph.Revision, id.Block.Revision);
		return graph.Blocks[id.Block.Ordinal].Instructions[id.Ordinal];
	}
}
