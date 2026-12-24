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

public sealed class MemoryHeapReleaseOrderTests : MemoryTestBase
{
	/// <summary>
	/// Observe the physical allocation and release identities in the
	/// generated O0 program, independently of destructor output and MIR
	/// projection assertions. Only the test runtime symbols are renamed;
	/// the real CRT allocator still performs every allocation and release.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapLoops", "alloc 1\nfree 1\nalloc 2\nfree 2\nalloc 3\nfree 3\nalloc 4\nfree 4\nalloc 5\nfree 5\nalloc 6\nfree 6\nalloc 7\nfree 7\nalloc 8\nfree 8\nalloc 9\nfree 9\nalloc 10\nfree 10")]
	[InlineData("VerifiedVoidHeapCleanup", "alloc 1\nalloc 2\n20\nfree 2\n10\nfree 1\nalloc 3\nalloc 4\n20\nfree 4\n30\n10\nfree 3\nalloc 5\n40\nfree 5\nalloc 6\n50\nfree 6\nalloc 7\n50\nfree 7\nalloc 8\n60\nfree 8")]
	[InlineData("HeapFormationEventOrder", "alloc 1\n42\n2\nalloc 2\n2\nfree 2\n42\nfree 1")]
	[InlineData("PartialOpaqueLexicalHeapCleanup", "alloc 1\n30\nalloc 2\nalloc 3\n61\nfree 3\n60\nfree 2\n31\nalloc 4\n30\nalloc 5\nalloc 6\n61\nfree 6\n60\nfree 5\nalloc 7\n70\nfree 7\nalloc 8\n70\nfree 8\nalloc 9\n70\nfree 9\n31\nalloc 10\n40\nalloc 11\n80\nfree 11\n41\nalloc 12\n40\nalloc 13\n80\nfree 13\n41")]
	[InlineData("InferredResultHeapReturnCleanup", "alloc 1\nalloc 2\nalloc 3\n90\nfree 3\n80\nfree 2\n10\nalloc 4\nalloc 5\nalloc 6\n90\nfree 6\n80\nfree 5\nfree 4\n0")]
	[InlineData("PartialOpaqueLambdaHeapCleanup", "alloc 1\nalloc 2\n9\n90\nfree 2\n10\nalloc 3\nalloc 4\n19\n80\nfree 4\n20\nalloc 5\nalloc 6\n29\n70\nfree 6\n30\nalloc 7\nalloc 8\n39\n60\nfree 8\n40")]
	[InlineData("NestedHeapScalarCleanup", "alloc 1\nalloc 2\n10\nfree 2\n11\nalloc 3\nalloc 4\n20\n30\nfree 4\n31")]
	[InlineData("PrivateBackingAccessCleanup", "alloc 1\nalloc 2\nalloc 3\n10\nfree 3\n90\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n20\n60\n71\nfree 6\n21\nalloc 7\nalloc 8\nalloc 9\n30\n90\nfree 9\nfree 8\n31\nalloc 10\nalloc 11\nalloc 12\n40\n50\n60\nfree 12\n41\nalloc 13\nalloc 14\n60\n82\nfree 14\n61\nalloc 15\nalloc 16\nalloc 17\n70\n91\n100\nfree 17\n71")]
	[InlineData("PrivateScalarArrayCleanup", "alloc 1\nalloc 2\nalloc 3\nalloc 4\nalloc 5\n40\n10\n63\n90\nfree 5\nfree 4\nfree 2\n11\nalloc 6\nalloc 7\nalloc 8\nalloc 9\nfree 9\n91\nfree 8\n20\nalloc 10\nalloc 11\nalloc 12\nalloc 13\nfree 13\n91\nfree 12\n30")]
	[InlineData("PrivateReturnedLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n110\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n120\nfree 6\n31\nalloc 7\nalloc 8\nalloc 9\nalloc 10\n50\n160\nfree 10\nfree 9\nfree 8\n51\nalloc 11\nalloc 12\nalloc 13\nalloc 14\n50\n170\nfree 14\nfree 13\nfree 12\n51\nalloc 15\nalloc 16\nalloc 17\nalloc 18\n100\n80\n210\nfree 18\n81")]
	[InlineData("PrivateDescriptorLoanCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n117\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n129\nfree 6\n31")]
	[InlineData("PrivateEmptyScopeReleaseCleanup", "alloc 1\nalloc 2\nalloc 3\n40\n10\n90\nfree 2\n11")]
	[InlineData("PrivateConditionalDispositionCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n20\n90\nfree 3\n11\nalloc 4\nalloc 5\nalloc 6\n10\n20\n90\nfree 6\n21")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "alloc 1\nalloc 2\nalloc 3\n10\n120\nfree 3\nfree 2\n11\nalloc 4\nalloc 5\nalloc 6\n40\n30\n132\nfree 6\n31")]
	[InlineData("PrivateUnresolvedOnlyCleanup", "alloc 1\n10\n11")]
	public void HeapReturnReleasesPhysicalBackingExactlyOnce(string name, string expected)
	{
		AssertPhysicalBackingTrace(name, expected, "-O0");
	}


	/// <summary>
	/// Each evaluated reference retains its actual backing after rebind;
	/// the unrelated resource is released on every return.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ReboundHeapReturnReleasesUnrelatedOwners(string optimization)
	{
		const string name = "ReboundHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n20\n90\n10\n90\n20\n90\n20\n90\n10\n90\n20\n90\n10\n90\n20\n90\n10\n90\n20\n90\n10", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// A scalar signature does not prove that an opaque transitive
	/// implementation preserves the backing of an evaluated argument.
	/// </summary>
	[Theory]
	[InlineData("CalledHeapReturnCleanup")]
	[InlineData("CallbackHeapReturnCleanup")]
	[InlineData("ComputedHeapReturnCleanup")]
	public void OpaqueHeapLoanCallHasNoExactTransferPlan(string fixture)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}


	/// <summary>
	/// Terminal release order is the checked reverse lexical order, not
	/// an unordered set or the order of every slot ever emitted.
	/// </summary>
	[Fact]
	public void VerifiedTerminalBackingReleaseOrderIsLexical()
	{
		var (_, context) = AnalyzeProject("Memory/TerminalHeapReleaseOrder.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		var returns = context.PrepareVerifiedHeapCleanupPlans()[function].Returns.OrderBy(pair => pair.Key.Span.Start).ToArray();
		Assert.Equal(2, returns.Length);
		Assert.All(returns, pair => Assert.Equal("selected", Assert.Single(pair.Value.Backings).Name));
		Assert.Equal("nested,last,first", string.Join(",", returns[0].Value.ReleasedBackings!.Select(owner => owner.Name)));
		Assert.Equal("last,first", string.Join(",", returns[1].Value.ReleasedBackings!.Select(owner => owner.Name)));
	}


	/// <summary>
	/// Independent terminal releases are available even when the
	/// exposed return owner has no exact transfer proof.
	/// </summary>
	[Theory]
	[InlineData("Build", "unrelated")]
	[InlineData("Choose", "first;last,first")]
	public void PrivateHeapReleaseDoesNotClaimOpaqueTransfer(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		Assert.False(context.PrepareVerifiedHeapReturnPlans().ContainsKey(function));

		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[function];
		Assert.Empty(plan.Returns);
		var releases = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(";", releases.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));

		var exposed = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Exposed");
		Assert.Null(context.GetDirectHeapReturnPlan(exposed));
		Assert.False(plans.ContainsKey(exposed));
	}


	/// <summary>
	/// The lowered index loop preserves the exact private backing
	/// obligations of the original foreach, including direct jumps.
	/// </summary>
	[Theory]
	[InlineData("Array", 2)]
	[InlineData("Slice", 1)]
	public void PrivateHeapReleasesCoverIndexedForeach(string name, int expectedJumps)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueForeachHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		Assert.Same(plans[original], plan);
		Assert.Empty(plan.Returns);

		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("iteration,root;root", string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));
		var completion = Assert.Single(plan.NormalScopeReleases);
		Assert.Equal("iteration", completion.Key.Name);
		Assert.Same(completion.Key, Assert.Single(completion.Value.ReleasedBackings));
		Assert.Equal(expectedJumps, plan.DirectJumpReleases.Count);
		Assert.All(plan.DirectJumpReleases.Values, owners => Assert.Equal("iteration", Assert.Single(owners).Name));
	}


	/// <summary>
	/// A checked scalar closure context isolated from every heap backing
	/// permits a complete transfer plan even if its effects remain opaque.
	/// </summary>
	[Theory]
	[InlineData("NoCapture")]
	[InlineData("Snapshot")]
	[InlineData("MovedScalar")]
	[InlineData("Borrowed")]
	public void IsolatedOpaqueLambdaContextsUseExactBackingCleanup(string name)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueLambdaHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.True(context.HasInferredHeapReturnPlan(function));

		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Null(plan.PartialTerminalReleases);
		var selection = Assert.Single(plan.Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));
	}


	/// <summary>
	/// Returning an absent descriptor does not prove that preceding
	/// opaque calls failed to retain its local allocations.
	/// </summary>
	[Fact]
	public void OpaqueCallBeforeAbsentReturnHasNoExactPlan()
	{
		var (_, context) = AnalyzeProject("Memory/EmptyHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}


	/// <summary>
	/// The selection is bound to the actual declaration and return
	/// syntax. The source compatibility plan does not authorize
	/// arbitrary aliases or callback-mediated escapes.
	/// </summary>
	[Theory]
	[InlineData("DirectHeapReturnCleanup")]
	[InlineData("AliasHeapReturnCleanup")]
	[InlineData("ProjectedHeapReturnCleanup")]
	[InlineData("MutatedHeapReturnCleanup")]
	[InlineData("CalledHeapReturnCleanup")]
	[InlineData("CallbackHeapReturnCleanup")]
	[InlineData("ComputedHeapReturnCleanup")]
	public void DirectHeapReturnSelectsExactAllocationPerEdge(string name)
	{
		var (_, context) = AnalyzeProject($"Memory/{name}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Choose");
		var plan = context.GetDirectHeapReturnPlan(function);
		Assert.NotNull(plan);
		Assert.Equal(2, plan!.Count);
		Assert.All(plan.Values, selection => Assert.Null(selection.ElseBackings));
		Assert.Equal(new[] { "first", "second" }, plan.Values.SelectMany(selection => selection.Backings).Select(owner => owner.Name).Order().ToArray());
	}


	/// <summary>
	/// The source adapter excludes non-int/bool parameters. The typed
	/// MIR inference has no such scalar syntax restriction, but must
	/// resolve exact predecessor origins independently and still reject
	/// an opaque call.
	/// </summary>
	[Fact]
	public void MirInfersDirectHeapReturnWithoutSourceSelection()
	{
		var (_, context) = AnalyzeProject("Memory/InferredHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Choose");
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		Assert.Equal(2, plan.Count);
		Assert.Equal(new[] { "first", "second" }, plan.Values.Select(selection => Assert.Single(selection.Backings).Name).Order().ToArray());
		var body = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function)).Body;
		Assert.True(Cvolo.Analysis.HIR.HirVerifier.IsValid(body));
		Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(new Cvolo.Analysis.HIR.HirConcreteBody(body)));
		var joined = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Ambiguous");
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, joined,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(joined));
		var joinedPlan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(joined));
		var selection = Assert.Single(joinedPlan).Value;
		Assert.True(selection.SplitPredecessor);
		Assert.Empty(selection.PredecessorStatements);
		Assert.Equal("second", Assert.Single(selection.Backings).Name);
		Assert.NotNull(selection.ElseBackings);
		Assert.Equal("first", Assert.Single(selection.ElseBackings!).Name);

		var rejected = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(rejected));
		Assert.False(context.HasInferredHeapReturnPlan(rejected));
	}


	/// <summary>
	/// Independent inference uses converged loop facts and actual closed
	/// implementations, rather than replaying the source transfer proof.
	/// </summary>
	[Theory]
	[InlineData("Choose", "first;second", true)]
	[InlineData("Run", "first", false)]
	[InlineData("RunFor", "second", false)]
	public void MirInfersHeapReturnsThroughLoopsAndClosedCalls(string functionName, string expected, bool needsEffects)
	{
		var (_, context) = AnalyzeProject("Memory/InferredLoopHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var selections = plan.OrderBy(pair => pair.Key.Span.Start).Select(pair => string.Join(",", pair.Value.Backings.Select(owner => owner.Name)));
		Assert.Equal(expected, string.Join(";", selections));

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects));
		if (needsEffects)
		{
			Assert.IsType<Cvolo.Analysis.MIR.MirUnavailableBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source));
			var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(candidate => candidate.Name != "Update"));
			Assert.IsType<Cvolo.Analysis.MIR.MirUnavailableBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, missing));
		}

		foreach (var name in new[] { "AmbiguousLoop", "Opaque" })
		{
			var rejected = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
			Assert.Null(context.GetDirectHeapReturnPlan(rejected));
		}
	}


	/// <summary>
	/// Actual LLVM exits release iteration-local owners and preserve the
	/// inferred result backing at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void InferredLoopHeapReturnReleasesUnrelatedOwners(string optimization)
	{
		const string name = "InferredLoopHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n10\n90\n20\n90\n10\n70\n70\n90\n10\n80\n80\n90\n20", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// The inner owner's backing is discharged before the outer action,
	/// independently of the final return or loop jump edge.
	/// </summary>
	[Theory]
	[InlineData("Build", 1)]
	[InlineData("Run", 2)]
	public void VerifiedRoutedCleanupReleasesBeforeNextAction(string functionName, int count)
	{
		var (_, context) = AnalyzeProject("Memory/RoutedOuterOwnerCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Equal(count, plan.RoutedReleases.Count);
		foreach (var (site, boundary) in plan.RoutedReleases)
		{
			Assert.Equal("nested", Assert.Single(boundary.ReleasedBackings).Name);
			Assert.Equal(functionName == "Build" ? 1 : 0, site.Ordinal);
			Assert.Contains(Descendants(lowered.Body!), node => node is BlockStatementSyntax block && block.CleanupExit == site);
		}

		if (functionName == "Run")
		{
			Assert.Equal(2, plan.DirectJumpReleases.Count);
			Assert.All(plan.DirectJumpReleases.Values, releases => Assert.Equal("iteration", Assert.Single(releases).Name));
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


	[Theory]
	[InlineData("MoveFail", "Use of moved variable 'r1'")]
	[InlineData("BorrowFail", "Cannot borrow 'p' because an incompatible borrow is already active")]
	[InlineData("DanglingFail", "Cannot return reference to local variable 'p'")]
	[InlineData("HeapSliceDirectReturnFail", "reference 'values' targets local variable 'values' (dangling reference)")]
	[InlineData("HeapSliceAliasReturnFail", "Cannot return reference to local variable 'copied'")]
	[InlineData("MoveHeapArrayFail", "Use of moved variable 'buffer'")]
	public void SafetyRejections(string caseName, string expectedError)
	{
		var fileName = $"Memory/{caseName}.cvl";
		var (exitCode, _, stderr) = RunCompiler(fileName);

		// Assert that compilation correctly fails
		Assert.Equal(1, exitCode);

		// Assert that the exact security error is printed
		Assert.Contains(expectedError, stderr);
	}

}

