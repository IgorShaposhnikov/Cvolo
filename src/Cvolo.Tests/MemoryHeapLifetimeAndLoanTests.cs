using System.Diagnostics;
using System.Text.RegularExpressions;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Statements;
using Cvolo.Emitter.LLVM;
using Cvolo.Emitter.LLVM.Codegen;
using Cvolo.Emitter.LLVM.Codegen.Emitters;
using Cvolo.Syntax.Rewriters;
using Cvolo.Tests.Core;
using LLVMSharp.Interop;
using CompilerHarness = Cvolo.Tests.Shared.CompilerHarness;
using NativeToolchain = Cvolo.Tests.Shared.NativeToolchain;
using TestCases = Cvolo.Tests.Shared.TestCases;

namespace Cvolo.Tests;

public sealed class MemoryHeapLifetimeAndLoanTests : MemoryTestBase
{
	/// <summary>
	/// Heap backing is freed on actual loop exits rather than retained
	/// until function return or freed again by a later cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void HeapLoopLifetime(string optimization)
	{
		const string name = "BoundHeapLoops";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
	}


	/// <summary>
	/// An opaque call may mutate a disjoint scalar stack slot without
	/// acquiring access to private heap owners. Actual heap exposure
	/// or missing target evidence must not authorize their disposition.
	/// </summary>
	[Fact]
	public void OpaqueScalarStackLoanDoesNotExposePrivateBackings()
	{
		var (_, context) = AnalyzeProject("Memory/DisjointOpaqueHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var selection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[function].Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>());
		Assert.False(effects.ProvesBackingPreservingCall(graph, call));
		Assert.Null(effects.WrittenParameters(graph, call));
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "ObserveScalar"));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));

		foreach (var name in new[] { "HeapLoan", "PreviouslyExposedHeap" })
		{
			var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
			Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		}
	}


	/// <summary>
	/// Partial cleanup must use the source cleanup splice and preserve
	/// the order of actions without publishing an opaque return owner.
	/// </summary>
	[Theory]
	[InlineData("Deferred", "root;root", "innerAction;nested;outerAction")]
	[InlineData("Protected", "root;root", "cleanup;temporary")]
	public void PrivateHeapReleasesCoverProtectedExits(string name, string expectedReturns, string expectedScopes)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueProtectedHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expectedReturns, string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));
		var scopes = plan.NormalScopeReleases.Keys.Select(owner => owner.Name).OrderBy(owner => owner, StringComparer.Ordinal);
		Assert.Equal(expectedScopes, string.Join(";", scopes));

		if (name == "Deferred")
		{
			var boundary = Assert.Single(plan.RoutedReleases).Value;
			Assert.Equal("nested", Assert.Single(boundary.ReleasedBackings).Name);
			Assert.Equal(boundary.Owners.ToArray(), boundary.ReleasedBackings.ToArray());
			Assert.Empty(boundary.UnresolvedBackings);
		}
	}


	/// <summary>
	/// Checked Err cleanup is projected to the exact generated exit of
	/// each selected call, including different acquisition prefixes.
	/// </summary>
	[Fact]
	public void PrivateHeapReleasesFollowSelectedErrorExits()
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueProtectedHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "BeforeError");
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Empty(plan.Returns);
		Assert.NotNull(plan.PartialTerminalReleases);
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.All(plan.DirectJumpReleases.Keys, syntax => Assert.True(context.IsSelectedResultErrorExit(Assert.IsType<BreakStatementSyntax>(syntax))));
		var groups = plan.DirectJumpReleases.Values.Select(owners => string.Join(",", owners.Select(owner => owner.Name)))
			.OrderBy(group => group, StringComparer.Ordinal);
		Assert.Equal(new[] { "later,temporary", "temporary" }, groups);
		Assert.Equal(plan.DirectJumpReleases.Count, plan.PartialDirectJumpUnresolved!.Count);
		Assert.All(plan.DirectJumpReleases.Keys, syntax => Assert.Empty(plan.PartialDirectJumpUnresolved[syntax]));
	}


	/// <summary>
	/// Whole-object loans must have the same complete checked use set as
	/// scalar field loans. A private single-initializer reference slot can
	/// forward the loan, but an opaque use disqualifies the entire chain.
	/// </summary>
	[Theory]
	[InlineData("Direct", "unrelated,independent")]
	[InlineData("Mixed", "unrelated,stored,independent")]
	[InlineData("StoredOpaque", "unrelated,independent")]
	public void PrivateWholeObjectLoansRequireConfinedUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateWholeObjectLoanCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}


	/// <summary>
	/// A private slot with direct rebinds may transport confined loans
	/// across backedges. Ordinary predecessor paths select the reaching
	/// writes without admitting either branch's opaque reference use.
	/// </summary>
	[Theory]
	[InlineData("Confined", "unrelated,second,first")]
	[InlineData("Opaque", "unrelated,independent,first")]
	[InlineData("CrossBlockOpaque", "unrelated,independent,first")]
	[InlineData("BranchOpaque", "unrelated,independent")]
	public void PrivateReboundLoansRequireAllUsesConfined(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateReboundLoanCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}


	/// <summary>
	/// The closed definition graph includes actual receiver effects and
	/// local or incoming loans. Missing or opaque definition evidence
	/// must not authorize the same backing transfer.
	/// </summary>
	[Theory]
	[InlineData("Build", "selected")]
	[InlineData("BuildIncoming", "")]
	public void VerifiedReceiverAndIndependentLoanCallsPreserveBacking(string functionName, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/ReceiverHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var callable = context.DeclaredFunctionSymbols[function];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var builder = new Cvolo.Analysis.HIR.ScalarHirBuilder(context, context.FileContexts[unit].FilePath,
			ownershipReady: true, inferBackingTransfers: true);
		var provisional = builder.Build(function, callable);
		Assert.True(provisional is not null, $"Provisional HIR capture failed for {functionName}: {builder.CaptureFailure ?? "No body was formed."}");
		var source = provisional!.Body;
		var receiverCalls = source.Operations.OfType<Cvolo.Analysis.HIR.HirCall>().Where(call => call.ReceiverPlace.HasValue).ToArray();
		Assert.NotEmpty(receiverCalls);
		Assert.All(receiverCalls, call =>
		{
			var place = Assert.IsType<Cvolo.Analysis.HIR.HirLocalPlace>(source.GetOperation(call.ReceiverPlace!.Value));
			Assert.True(source.Locals[place.Local.Ordinal].IsHeapAllocated);
			var copy = new Cvolo.Analysis.HIR.HirLoad(call.Id, call.Origin, place.Type, place.Id);
			Assert.False(Cvolo.Analysis.HIR.HirVerifier.IsValid(source with
			{
				Operations = source.Operations.SetItem(call.Id.Ordinal, copy)
			}, inferBackingTransfers: true));
		});

		var inferred = Cvolo.Analysis.MIR.MirLowerer.InferBackingTransfers(Cvolo.Analysis.MIR.MirLegacyInferenceOptIn.Explicit, source, out var failure, effects);
		Assert.True(inferred.HasValue, failure);
		Assert.True(context.HasInferredHeapReturnPlan(function), $"Verified backing inference was not published for {functionName}.");
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal(expected, string.Join(",", Assert.Single(plan).Value.Backings.Select(owner => owner.Name)));

		var input = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(input, effects)).Body;
		var calls = graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>().ToArray();
		Assert.Contains(calls, call => call.Receiver.HasValue);
		Assert.Contains(calls, call => call.Receiver is null);
		Assert.All(calls, call => Assert.True(effects.ProvesBackingPreservingCall(graph, call)));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
	}


	/// <summary>
	/// A call between the branch and return is outside the pure copy
	/// suffix contract. Never transfer both possible owners as a fallback.
	/// </summary>
	[Fact]
	public void ConflictingRebindWithOpaqueSuffixDoesNotProduceExactTransfer()
	{
		var (_, context) = AnalyzeProject("Memory/ReboundHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "NonAdjacentWithEffect");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}


	/// <summary>
	/// Migration gate for every ordinary function admitted by the old
	/// transfer analyzer in the existing positive fixture corpus. Check
	/// actual declaration identities and both terminal sets, not only
	/// the presence of a compatibility plan. A common backing set may
	/// use either a single exit or two equivalent terminal alternatives.
	/// </summary>
	[Theory]
	[InlineData("AggregateHeapReturnCleanup")]
	[InlineData("AliasHeapReturnCleanup")]
	[InlineData("BoundAggregateHeapReturn")]
	[InlineData("BoundHeapReturn")]
	[InlineData("CallbackHeapReturnCleanup")]
	[InlineData("CalledHeapReturnCleanup")]
	[InlineData("ComputedHeapReturnCleanup")]
	[InlineData("ConditionalDistinctHeapReturnCleanup")]
	[InlineData("ConditionalHeapReturnCleanup")]
	[InlineData("DefaultHeapReturnCleanup")]
	[InlineData("DirectHeapReturnCleanup")]
	[InlineData("EmptyHeapReturnCleanup")]
	[InlineData("ForInvariantHeapReturnCleanup")]
	[InlineData("LexicalHeapReturnCleanup")]
	[InlineData("LocalAggregateHeapReturnCleanup")]
	[InlineData("LoopInvariantHeapReturnCleanup")]
	[InlineData("LoopRecoveredHeapReturnCleanup")]
	[InlineData("MutableDescriptorHeapReturnCleanup")]
	[InlineData("MutatedHeapReturnCleanup")]
	[InlineData("NullableHeapReturnCleanup")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup")]
	[InlineData("ProjectedHeapReturnCleanup")]
	[InlineData("ReboundHeapReturnCleanup")]
	[InlineData("TaggedHeapReturnCleanup")]
	public void LegacyHeapTransferFixtureHasIndependentMirSelection(string fixture)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		Cvolo.Analysis.MIR.MirCallEffects? effects = null;
		var admitted = 0;
		var gaps = new List<string>();
		foreach (var function in context.DeclaredFunctionSymbols.Keys)
		{
			var source = HistoricalHeapReturnOracle.TryBind(context, function,
				() => effects ??= Cvolo.Analysis.MIR.MirCallEffects.Analyze(context));
			if (source is null)
				continue;

			admitted++;
			var selected = context.GetDirectHeapReturnPlan(function);
			if (!context.HasInferredHeapReturnPlan(function) || selected is null)
			{
				gaps.Add(function.Name);
				continue;
			}

			Assert.Equal(source.Count, selected.Count);
			foreach (var (returned, claim) in source)
			{
				var actual = selected[returned];
				Assert.Equal(claim.Backings.ToArray(), actual.Backings.ToArray());
				Assert.Equal((claim.ElseBackings ?? claim.Backings).ToArray(), (actual.ElseBackings ?? actual.Backings).ToArray());
			}
		}

		Assert.True(admitted > 0, $"No compatibility selection was exercised in {fixture}.");
		Assert.True(gaps.Count == 0, $"AST-only transfer selections in {fixture}: {string.Join(", ", gaps)}");
	}


	/// <summary>
	/// Direct loop jumps carry their own checked backing releases. A
	/// continue preserves the selected loop initializer, while a break
	/// also releases it, including when crossing an inner loop.
	/// </summary>
	[Theory]
	[InlineData("LoopInvariantHeapReturnCleanup", "Run", "iteration", "iteration")]
	[InlineData("ForInvariantHeapReturnCleanup", "Run", "iteration", "iteration,initializer")]
	[InlineData("ForInvariantHeapReturnCleanup", "Nested", "innerIteration,innerInitializer,outerIteration", "innerIteration,innerInitializer,outerIteration,outerInitializer")]
	public void VerifiedDirectJumpReleasesSurviveCallableLowering(string fixture, string functionName, string continued, string broken)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[original];
		Assert.Same(plan, plans[lowered]);
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.Equal(continued, string.Join(",", Assert.Single(plan.DirectJumpReleases, pair => pair.Key is ContinueStatementSyntax).Value.Select(owner => owner.Name)));
		Assert.Equal(broken, string.Join(",", Assert.Single(plan.DirectJumpReleases, pair => pair.Key is BreakStatementSyntax).Value.Select(owner => owner.Name)));
		Assert.All(plan.DirectJumpReleases.Keys, jump => Assert.Contains(jump, Descendants(lowered.Body!)));

		static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
		{
			yield return node;
			foreach (var child in node.GetChildren())
			{
				foreach (var descendant in Descendants(child))
				{
					yield return descendant;
				}
			}
		}
	}


	/// <summary>
	/// Normal block exit, loop backedge and condition exhaustion project
	/// the exact acquired declarations, not the rebuilt source containers.
	/// Terminal-only owners must not acquire a normal completion plan.
	/// </summary>
	[Theory]
	[InlineData("LexicalHeapReturnCleanup", "Choose", "temporary")]
	[InlineData("NormalScopeHeapReturnCleanup", "Choose", "elseOwner;second,first")]
	[InlineData("LoopInvariantHeapReturnCleanup", "Run", "iteration")]
	[InlineData("ForInvariantHeapReturnCleanup", "Run", "initializer;iteration")]
	[InlineData("ForInvariantHeapReturnCleanup", "ReturnInitializer", "iteration;selected")]
	public void VerifiedNormalScopeReleasesSurviveCallableLowering(string fixture, string functionName, string expected)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[original];
		Assert.Same(plan, plans[lowered]);
		var groups = plan.NormalScopeReleases.Values.Select(completion => string.Join(",", completion.ReleasedBackings.Select(owner => owner.Name)))
			.Distinct(StringComparer.Ordinal).OrderBy(group => group, StringComparer.Ordinal);
		Assert.Equal(expected, string.Join(";", groups));
		foreach (var (owner, completion) in plan.NormalScopeReleases)
		{
			Assert.Contains(owner, completion.Owners);
			Assert.Equal(completion.Owners.ToArray(), completion.ReleasedBackings.ToArray());
			Assert.All(completion.Owners, declaration => Assert.Same(completion, plan.NormalScopeReleases[declaration]));
			Assert.Contains(owner, Descendants(lowered.Body!));
		}

		static IEnumerable<SyntaxNode> Descendants(SyntaxNode node)
		{
			yield return node;
			foreach (var child in node.GetChildren())
			{
				foreach (var descendant in Descendants(child))
				{
					yield return descendant;
				}
			}
		}
	}


	/// <summary>
	/// Heap resource destruction happens once on ordinary scope exit.
	/// The object's fields remain accessible until that invocation.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void HeapDestructorExecutesBeforeBackingRelease(string optimization)
	{
		const string name = "BoundHeapDestructor";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("42\n42", output.Replace("\r\n", "\n").Trim());
	}


	[Fact]
	public void E2E_Qualified_Namespace_Call_Should_Resolve_And_Execute()
	{
		// 1. Compile the entire namespace directory
		var fileName = "Modular/ConsoleNamespace";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		// 2. Execute the output binary (takes the folder name 'ConsoleNamespace')
		var (runCode, runStdout) = ExecuteBinary("ConsoleNamespace", "Modular/ConsoleNamespace");
		Assert.Equal(0, runCode);
		Assert.Contains("Value: 123", runStdout);
	}
}

