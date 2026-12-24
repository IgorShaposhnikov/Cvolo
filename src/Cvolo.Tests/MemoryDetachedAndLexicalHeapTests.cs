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

public sealed class MemoryDetachedAndLexicalHeapTests : MemoryTestBase
{
	[Theory]
	[InlineData("HeapRaii", "100")]
	[InlineData("VerifiedVoidHeapCleanup", "20\n10\n20\n30\n10\n40\n50\n50\n60")]
	[InlineData("VerifiedProtectedHeapCleanup", "30\n20\n40\n10\n1\n30\n20\n40\n10\n2\n60\n70\n50\n4\n60\n70\n50\n3\n90\n80")]
	[InlineData("VerifiedIndexedForeachCleanup", "61\n62\n63\n90\n12\n61\n62\n90\n11\n61\n62\n90\n12\n71\n72\n73\n91\n22\n71\n72\n91\n21\n71\n72\n91\n22")]
	[InlineData("VerifiedStructuralForeachCleanup", "61\n62\n63\n80\n90\n12\n61\n62\n80\n90\n11\n61\n62\n80\n90\n12\n80\n90\n12")]
	[InlineData("ExactStructuralForeachCleanup", "61\n62\n63\n90\n12\n61\n62\n90\n11\n61\n62\n90\n12\n90\n12")]
	[InlineData("PartialStructuralForeachCleanup", "12\n61\n62\n63\n90\n13\n12\n61\n62\n90\n13\n12\n61\n62\n90\n13\n12\n90\n13")]
	[InlineData("HeapFormationEventOrder", "42\n2\n2\n42")]
	[InlineData("BorrowMutable", "100")]
	[InlineData("MoveReassign", "20")]
	[InlineData("DynamicHeapArray", "Buffer 0: 10, Buffer 4: 50, Length: 5")]
	[InlineData("SizeOf", "Int: 4\nDouble: 8\nPoint: 8\nSlice: 16")]
	[InlineData("LayoutOperators", "PairSize: 8\nPairAlign: 4\nBOffset: 4\nLengthOffset: 4\nUnionOffset: 0")]
	[InlineData("AutoDestructor", "Disposing resource handle: 100\nDisposing resource handle: 200\nDone!")]
	public void Execution(string caseName, string expected)
	{
		var fileName = $"Memory/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, "Memory");
		Assert.Equal(0, runCode);
		Assert.Contains(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Detached aggregate and Result return payloads survive destruction
	/// of the independent heap owner on both normal and error returns.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DetachedResultsRetainVerifiedHeapCleanup(string optimization)
	{
		const string name = "VerifiedDetachedResultHeapCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("10\n11\n20\n21\n20\n30", runStdout.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Normal block exit and returning branches release exactly their
	/// active unrelated allocations; a tagged absent result retains none.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void LexicalHeapReturnReleasesUnrelatedOwners(string optimization)
	{
		const string name = "LexicalHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("70\n90\n80\n10\n70\n80\n20\n60\n0", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Generated instance and associated bodies retain their exact selected
	/// symbol, revision and independent backing plan. The ordinary closed
	/// Marker call requires caller evidence again at the emission boundary.
	/// </summary>
	[Fact]
	public void GenericExtensionHeapReturnUsesConcreteVerifiedPlans()
	{
		var (_, context) = AnalyzeProject("Memory/GenericExtensionHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var declarations = context.MonomorphizedExtensionDecls.OfType<FunctionDeclarationSyntax>()
			.Where(declaration => context.GetGeneratedFunctionSymbol(declaration).SafetyTier == Cvolo.Core.AST.Base.SafetyTier.Unbound).ToArray();
		Assert.Equal(4, declarations.Length);
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		foreach (var declaration in declarations)
		{
			var symbol = context.GetGeneratedFunctionSymbol(declaration);
			Assert.True(context.HasInferredHeapReturnPlan(declaration));
			var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(declaration));
			Assert.Equal(context.GetSelectedCallableIdentity(symbol), source.Body.Signature.Callable);
			Assert.Equal(symbol.IsInstanceExtension, source.Body.Receiver.HasValue);
			Assert.True(effects.AppliesTo(source.Body));
			var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
			Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
			Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));
			var selection = Assert.Single(plans[declaration].Returns).Value;
			Assert.Equal("selected", Assert.Single(selection.Backings).Name);
			Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);
		}

		Assert.Equal(4, declarations.Select(declaration => context.GetSelectedCallableIdentity(context.GetGeneratedFunctionSymbol(declaration))).Distinct().Count());
		Assert.Equal(4, declarations.Select(declaration => context.GetHirBody(declaration)!.Revision).Distinct().Count());
	}


	/// <summary>
	/// A descriptor can carry local and external origins without granting
	/// a complete transfer claim across an opaque call. The independent
	/// release projection must also preserve absent tagged outcomes and
	/// unresolved-only exit reservations without claiming a release.
	/// </summary>
	[Theory]
	[InlineData("Mixed", "unrelated")]
	[InlineData("Tagged", "unrelated;unrelated")]
	public void PrivateHeapReleaseSupportsNonowningDescriptors(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueDescriptorHeapCleanup.cvl");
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

		var exposed = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "OnlyExposed");
		Assert.Null(context.GetDirectHeapReturnPlan(exposed));
		var exposedPlan = plans[exposed];
		Assert.Empty(exposedPlan.Returns);
		var terminal = Assert.Single(exposedPlan.PartialTerminalReleases!);
		Assert.Empty(terminal.Value);
		var unresolved = Assert.Single(exposedPlan.PartialTerminalUnresolved!);
		Assert.Same(terminal.Key, unresolved.Key);
		Assert.Equal("selected", Assert.Single(unresolved.Value).Name);
	}


	/// <summary>
	/// Incoming references do not identify their precise alias target,
	/// but complete external backing evidence must reach the production
	/// cleanup projection. A transported local loan still blocks a full plan.
	/// </summary>
	[Theory]
	[InlineData("Local", "selected", true)]
	[InlineData("Incoming", "", true)]
	[InlineData("Receiver", "selected", true)]
	[InlineData("Mixed", "", false)]
	public void ExternalOpaqueLoansPreserveLocalBackingDispositions(string name, string selected, bool exact)
	{
		var (_, context) = AnalyzeProject("Memory/ExternalOpaqueHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Equal(exact, context.HasInferredHeapReturnPlan(function));

		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		if (exact)
		{
			Assert.Null(plan.PartialTerminalReleases);
			var selection = Assert.Single(plan.Returns).Value;
			Assert.Equal(selected, string.Join(",", selection.Backings.Select(owner => owner.Name)));
			Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);
		}
		else
		{
			Assert.Null(context.GetDirectHeapReturnPlan(function));
			Assert.Empty(plan.Returns);
			var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
			Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);
		}
	}


	/// <summary>
	/// A may-origin join must not suppress independent terminal releases
	/// or manufacture a complete backing selection.
	/// </summary>
	[Fact]
	public void PrivateHeapReleasesDoNotRequireSingletonReturnOrigin()
	{
		var (_, context) = AnalyzeProject("Memory/IndependentHeapReleaseCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Joined");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);
	}


	/// <summary>
	/// A checked empty lexical release is not a missing projection.
	/// The opaque owner remains unresolved, while the independently
	/// verified terminal obligation keeps its own declaration identity.
	/// </summary>
	[Fact]
	public void PrivateEmptyScopeReleaseRetainsCheckedIdentity()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateEmptyScopeReleaseCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var terminal = Assert.Single(plan.PartialTerminalReleases!);
		Assert.Equal("unrelated", Assert.Single(terminal.Value).Name);
		var unresolved = Assert.Single(plan.PartialTerminalUnresolved!);
		Assert.Same(terminal.Key, unresolved.Key);
		Assert.Equal("selected", Assert.Single(unresolved.Value).Name);

		var scope = Assert.Single(plan.NormalScopeReleases);
		Assert.Equal("exposed", scope.Key.Name);
		Assert.Same(scope.Key, Assert.Single(scope.Value.Owners));
		Assert.Empty(scope.Value.ReleasedBackings);
		Assert.Same(scope.Key, Assert.Single(scope.Value.UnresolvedBackings));
	}


	/// <summary>
	/// The previously opaque integer SDK calls now have an independent
	/// non-retention proof. Preserve the original scenarios, including
	/// deferred execution and tagged results, and separately exercise
	/// calls that still lack that proof.
	/// </summary>
	[Theory]
	[InlineData("InferredHeapReturnCleanup", "point", false)]
	[InlineData("InferredDeferHeapReturnCleanup", "selected", true)]
	[InlineData("InferredTaggedHeapReturnCleanup", "", false)]
	[InlineData("InferredResultHeapReturnCleanup", "selected", false)]
	public void VerifiedConsoleAndOpaqueEffectsRemainDistinct(string fixture, string expected, bool prepareExecution)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var verified = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "VerifiedConsole");
		Assert.True(context.HasInferredHeapReturnPlan(verified));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(verified));
		Assert.Equal(expected, string.Join(",", Assert.Single(plan).Value.Backings.Select(owner => owner.Name)));

		var input = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(verified));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(input, effects)).Body;
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		Assert.False(context.HasInferredHeapReturnPlan(opaque));
	}


	/// <summary>
	/// A changed backedge or a changed early exit is not an inductive
	/// exact backing proof, even if another path restores the entry fact.
	/// </summary>
	[Theory]
	[InlineData("ChangedBackedge")]
	[InlineData("ChangedBreak")]
	[InlineData("ChangedContinue")]
	public void LoopWithNonInvariantBackingHasNoExactPlan(string functionName)
	{
		var (_, context) = AnalyzeProject("Memory/LoopInvariantHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}


	/// <summary>
	/// Independent MIR inference precedes source transfer analysis.
	/// Both conditional and finite predecessor replay use verified MIR.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapReturn", "Choose", true)]
	[InlineData("BoundHeapReturn", "ChooseAlias", true)]
	[InlineData("BoundAggregateHeapReturn", "BuildPair", true)]
	[InlineData("BoundAggregateHeapReturn", "BuildAbsent", true)]
	[InlineData("LoopRecoveredHeapReturnCleanup", "Run", true)]
	[InlineData("CalledHeapReturnCleanup", "Choose", true)]
	[InlineData("ReboundHeapReturnCleanup", "Ambiguous", true)]
	[InlineData("ReboundHeapReturnCleanup", "NonAdjacent", true)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "DifferentFields", true)]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "Build", true)]
	[InlineData("BoundAggregateHeapReturn", "BuildDistinct", true)]
	[InlineData("BoundAggregateHeapReturn", "BuildMaybe", true)]
	public void MirInferencePrecedesSourceTransferFallback(string fixture, string functionName, bool inferred)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var source = HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context));
		Assert.NotNull(source);
		var selected = context.GetDirectHeapReturnPlan(function);
		Assert.NotNull(selected);
		Assert.Equal(inferred, context.HasInferredHeapReturnPlan(function));
		Assert.Equal(source!.Count, selected!.Count);
		foreach (var (returned, claim) in source)
		{
			var actual = selected[returned];
			Assert.Equal(claim.Backings.ToArray(), actual.Backings.ToArray());
			Assert.Equal(claim.ElseBackings?.ToArray(), actual.ElseBackings?.ToArray());
			Assert.Equal(claim.SplitPredecessor, actual.SplitPredecessor);
		}
	}


	/// <summary>
	/// The replay adapter preserves the written suffix identities while
	/// MIR independently selects the backing for each predecessor.
	/// </summary>
	[Theory]
	[InlineData("Select", "second", "first", 0)]
	[InlineData("Copy", "second", "first", 2)]
	[InlineData("Project", "first,second", "second", 0)]
	public void MirInfersPredecessorReturnsWithoutSourceSelection(string functionName, string thenBacking, string elseBacking, int copies)
	{
		var (_, context) = AnalyzeProject("Memory/InferredPredecessorHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var selection = Assert.Single(plan).Value;
		Assert.True(selection.SplitPredecessor);
		Assert.Equal(copies, selection.PredecessorCopies);
		Assert.Equal(functionName == "Project" ? 1 : copies, selection.PredecessorStatements.Count);
		Assert.Equal(thenBacking, string.Join(",", selection.Backings.Select(owner => owner.Name)));
		Assert.NotNull(selection.ElseBackings);
		Assert.Equal(elseBacking, string.Join(",", selection.ElseBackings!.Select(owner => owner.Name)));

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
	}


	/// <summary>
	/// Different field origins on the two arms can still transfer the
	/// same backing set. The unrelated resource must drop on either arm.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalHeapReturnTransfersCommonBacking(string optimization)
	{
		const string name = "ConditionalHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n10\n20\n90\n20\n10", output.Replace("\r\n", "\n").Trim());
	}

}

