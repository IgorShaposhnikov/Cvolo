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

public sealed class MemoryDirectHeapAndCallbackTests : MemoryTestBase
{
	/// <summary>
	/// The two return edges select different backing owners. Every
	/// unrelated heap object is destroyed on both paths.
	/// </summary>
	[Theory]
	[InlineData("DirectHeapReturnCleanup", "-O0")]
	[InlineData("DirectHeapReturnCleanup", "-O3")]
	[InlineData("AliasHeapReturnCleanup", "-O0")]
	[InlineData("AliasHeapReturnCleanup", "-O3")]
	[InlineData("ProjectedHeapReturnCleanup", "-O0")]
	[InlineData("ProjectedHeapReturnCleanup", "-O3")]
	[InlineData("MutatedHeapReturnCleanup", "-O0")]
	[InlineData("MutatedHeapReturnCleanup", "-O3")]
	[InlineData("CalledHeapReturnCleanup", "-O0")]
	[InlineData("CalledHeapReturnCleanup", "-O3")]
	[InlineData("CallbackHeapReturnCleanup", "-O0")]
	[InlineData("CallbackHeapReturnCleanup", "-O3")]
	[InlineData("ComputedHeapReturnCleanup", "-O0")]
	[InlineData("ComputedHeapReturnCleanup", "-O3")]
	[InlineData("InferredHeapReturnCleanup", "-O0")]
	[InlineData("InferredHeapReturnCleanup", "-O3")]
	public void DirectHeapReturnDischargesUnrelatedOwners(string name, string optimization)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n10\n90\n20", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// A directly invoked closed callback needs its exact forwarding
	/// target and caller-local descriptor evidence, not just its type.
	/// </summary>
	[Fact]
	public void DirectCallbackBackingTransferRequiresVerifiedTarget()
	{
		var (_, context) = AnalyzeProject("Memory/DirectCallbackHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var selection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[function].Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirDelegateInvoke>());
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "Increment"));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.True(context.HasInferredHeapReturnPlan(opaque));
		var opaqueSelection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[opaque].Returns).Value;
		Assert.Equal("selected", Assert.Single(opaqueSelection.Backings).Name);
		Assert.Empty(opaqueSelection.ReleasedBackings!);

		var opaqueSource = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(opaque));
		var opaqueGraph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(opaqueSource, effects)).Body;
		Assert.Single(opaqueGraph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirDelegateInvoke>());
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(opaqueGraph, effects));
		var missingOpaque = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "Observe"));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(opaqueGraph, missingOpaque));
	}


	/// <summary>
	/// A detached aggregate argument and result carry no local backing.
	/// This permits exact or independent release evidence, but the
	/// actual heap loan and missing callable evidence remain barriers.
	/// </summary>
	[Theory]
	[InlineData("DetachedSnapshotHeapCleanup", "Exact", true)]
	[InlineData("DetachedSnapshotHeapCleanup", "Partial", false)]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "Exact", true)]
	[InlineData("NestedDetachedSnapshotHeapCleanup", "Partial", false)]
	[InlineData("NestedHeapScalarCleanup", "Exact", true)]
	[InlineData("NestedHeapScalarCleanup", "Partial", false)]
	public void OpaqueDetachedSnapshotsPreserveIndependentBacking(string fixture, string name, bool exact)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == name);
		Assert.Equal(exact, context.HasInferredHeapReturnPlan(declaration));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[declaration];
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(function => function.Name != "Observe"));

		if (exact)
		{
			var selection = Assert.Single(plan.Returns).Value;
			Assert.Equal("selected", Assert.Single(selection.Backings).Name);
			Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);
			var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(declaration));
			var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
			var call = Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>());
			Assert.False(effects.ProvesBackingPreservingCall(graph, call));
			Assert.Null(effects.WrittenParameters(graph, call));
			Assert.True(Cvolo.Analysis.MIR.MirCallEffects.IsDetachedSnapshot(graph, Assert.Single(graph.Signature.Parameters)));
			Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));
			return;
		}

		Assert.Empty(plan.Returns);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(plan.PartialTerminalReleases!).Value).Name);
		Assert.Equal("selected", Assert.Single(Assert.Single(plan.PartialTerminalUnresolved!).Value).Name);
		var callable = context.DeclaredFunctionSymbols[declaration];
		var unit = callable.DeclaringUnit!;
		context.CurrentUnit = unit;
		context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
		var builder = new Cvolo.Analysis.HIR.ScalarHirBuilder(context, context.FileContexts[unit].FilePath,
			ownershipReady: true, inferBackingTransfers: true);
		var provisional = builder.Build(declaration, callable);
		Assert.True(provisional is not null, builder.CaptureFailure);
		Assert.Null(Cvolo.Analysis.MIR.MirLowerer.InferBackingTransfers(Cvolo.Analysis.MIR.MirLegacyInferenceOptIn.Explicit, provisional!.Body, effects));
		Assert.NotNull(Cvolo.Analysis.MIR.MirLowerer.InferPrivateBackingReleases(Cvolo.Analysis.MIR.MirLegacyInferenceOptIn.Explicit, provisional.Body, effects));
		Assert.Null(Cvolo.Analysis.MIR.MirLowerer.InferPrivateBackingReleases(Cvolo.Analysis.MIR.MirLegacyInferenceOptIn.Explicit, provisional.Body, missing));
	}


	/// <summary>
	/// Each dynamic action releases only its own acquired private backing.
	/// The staged opaque reference is not a complete transfer receipt.
	/// </summary>
	[Theory]
	[InlineData("Counted", "actionResource")]
	[InlineData("Stacked", "actionResource;secondResource")]
	public void PrivateHeapReleasesCoverDynamicCleanupActions(string name, string expectedScopes)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueTargetedDeferHeapCleanup.cvl", prepareExecution: true);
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
		Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);
		var scopes = plan.NormalScopeReleases.Keys.Select(owner => owner.Name).OrderBy(owner => owner, StringComparer.Ordinal);
		Assert.Equal(expectedScopes, string.Join(";", scopes));
		Assert.All(plan.NormalScopeReleases, pair =>
		{
			Assert.Same(pair.Key, Assert.Single(pair.Value.Owners));
			Assert.Same(pair.Key, Assert.Single(pair.Value.ReleasedBackings));
		});
	}


	/// <summary>
	/// Local callback identity can authorize independent releases even
	/// when the target has opaque effects. Unknown targets cannot.
	/// </summary>
	[Theory]
	[InlineData("Closed")]
	[InlineData("Snapshot")]
	[InlineData("Opaque")]
	public void PrivateHeapReleasesRequireLocalCallbackIdentity(string name)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueCallbackHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));

		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);

		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Unknown");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		Assert.False(plans.ContainsKey(opaque));
	}


	/// <summary>
	/// Structural iteration uses either closed receiver effects or a
	/// selected detached iterator's isolation from every heap backing.
	/// </summary>
	[Theory]
	[InlineData("Exact", true, "root", 2)]
	[InlineData("Partial", false, "iteration,root;root", 1)]
	[InlineData("Opaque", true, "root", 0)]
	public void HeapReleasesUseSelectedStructuralIteratorEffects(string name, bool exact, string expectedReturns, int expectedJumps)
	{
		var (_, context) = AnalyzeProject("Memory/IndependentHeapReleaseCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		if (exact)
		{
			var callable = context.DeclaredFunctionSymbols[original];
			var unit = callable.DeclaringUnit!;
			context.CurrentUnit = unit;
			context.CurrentNamespace = unit.NamespaceDeclaration?.Name;
			var builder = new Cvolo.Analysis.HIR.ScalarHirBuilder(context, context.FileContexts[unit].FilePath,
				ownershipReady: true, inferBackingTransfers: true);
			var provisional = builder.Build(original, callable);
			Assert.True(provisional is not null, builder.CaptureFailure);
			Assert.Empty(provisional!.Body.Operations.OfType<Cvolo.Analysis.HIR.HirCall>());
			Assert.Contains(provisional.Body.Operations, operation => operation is Cvolo.Analysis.HIR.HirForeach { Selection.Enumerator: not null });
		}

		Assert.Equal(exact, context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		Assert.Same(plans[original], plan);
		if (exact)
		{
			Assert.Null(plan.PartialTerminalReleases);
			var returned = Assert.Single(plan.Returns).Value;
			Assert.Equal("selected", Assert.Single(returned.Backings).Name);
			Assert.Equal(expectedReturns, Assert.Single(returned.ReleasedBackings!).Name);
		}
		else
		{
			Assert.Empty(plan.Returns);
			var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
			Assert.Equal(expectedReturns, string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
				.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));
		}

		var completion = Assert.Single(plan.NormalScopeReleases);
		Assert.Equal("iteration", completion.Key.Name);
		Assert.Same(completion.Key, Assert.Single(completion.Value.ReleasedBackings));
		Assert.Equal(expectedJumps, plan.DirectJumpReleases.Count);
		Assert.All(plan.DirectJumpReleases.Values, owners => Assert.Equal("iteration", Assert.Single(owners).Name));

		if (!exact)
			Assert.Null(context.GetDirectHeapReturnPlan(original));
	}


	/// <summary>
	/// Direct scalar access, non-retaining receivers and confined field
	/// loans preserve backing isolation. Any opaque loan of the same
	/// owner disqualifies it without suppressing independent releases.
	/// </summary>
	[Theory]
	[InlineData("Accessed", "unused,independent")]
	[InlineData("Borrowed", "independent")]
	[InlineData("Receiver", "independent,exposed")]
	[InlineData("OpaqueReceiver", "independent")]
	[InlineData("ConfinedLoan", "independent")]
	[InlineData("ConfinedAndOpaque", "independent")]
	public void PrivateHeapReleasesDistinguishAccessFromExposure(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateBackingAccessCleanup.cvl");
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
	/// Scalar payload access through an exact loan must not publish the
	/// backing. A later opaque use of the same loan excludes that owner.
	/// </summary>
	[Theory]
	[InlineData("Confined", "unrelated,independent")]
	[InlineData("Mixed", "independent")]
	public void PrivateScalarLoanAccessRequiresConfinedUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateScalarLoanAccessCleanup.cvl");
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
	/// A scalar field reborrow inherits its parent's backing dependency.
	/// A checked use permits independent release; an opaque use of the
	/// projected reference must exclude the original owner.
	/// </summary>
	[Theory]
	[InlineData("Confined", "unrelated,independent")]
	[InlineData("Mixed", "unrelated")]
	public void PrivateFieldReborrowsRequireConfinedUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateFieldReborrowCleanup.cvl");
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
	/// A partial plan with no release is evidence about an active
	/// unresolved owner, not a complete transfer plan.
	/// </summary>
	[Fact]
	public void PrivateUnresolvedOnlyExitPublishesEmptyReleaseSet()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateUnresolvedOnlyCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var terminal = Assert.Single(plan.PartialTerminalReleases!);
		Assert.Empty(terminal.Value);
		var unresolved = Assert.Single(plan.PartialTerminalUnresolved!);
		Assert.Same(terminal.Key, unresolved.Key);
		Assert.Equal("selected", Assert.Single(unresolved.Value).Name);
		Assert.Empty(plan.DirectJumpReleases);
		Assert.Empty(plan.NormalScopeReleases);
		Assert.Empty(plan.RoutedReleases);
	}


	/// <summary>
	/// A selected scalar local read in a closed helper does not expose
	/// the unrelated heap owner passed to it through a confined field loan.
	/// </summary>
	[Fact]
	public void ScalarReferenceLocalReadPreservesIndependentHeapRelease()
	{
		var (_, context) = AnalyzeProject("Memory/ScalarReferenceLocalCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Acquire");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("independent", Assert.Single(Assert.Single(returns).Value).Name);
	}


	/// <summary>
	/// A verified SDK integer console call transports a scalar, not the
	/// backing of the reference from which the scalar was obtained.
	/// This does not establish general memory purity or permit the same
	/// selected call without its checked definition evidence.
	/// </summary>
	[Theory]
	[InlineData("Build", "selected", 2)]
	[InlineData("Incoming", "", 1)]
	public void VerifiedScalarConsoleCallsPreserveBacking(string functionName, string expected, int callCount)
	{
		var (_, context) = AnalyzeProject("Memory/ConsoleHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal(expected, string.Join(",", Assert.Single(plan).Value.Backings.Select(owner => owner.Name)));

		var input = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(input, effects)).Body;
		var calls = graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>().ToArray();
		Assert.Equal(callCount, calls.Length);
		var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, [function]);
		Assert.All(calls, call =>
		{
			Assert.True(effects.ProvesScalarConsoleCall(graph, call));
			Assert.False(effects.ProvesBackingPreservingCall(graph, call));
			Assert.Null(effects.WrittenParameters(graph, call));
			Assert.False(missing.ProvesScalarConsoleCall(graph, call));
		});

		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));
		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
	}


	/// <summary>
	/// Inferred composite and empty transfers release independent owners
	/// through the actual LLVM pipeline at both optimization levels.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void InferredDescriptorHeapReturnReleasesUnrelatedOwners(string optimization)
	{
		const string name = "InferredDescriptorHeapReturnCleanup";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n30\n90\n10\n90\n0\n90\n0", output.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Forming a reference-bearing aggregate transfers all distinct
	/// selected backing objects and frees an unrelated resource.
	/// </summary>
	[Theory]
	[InlineData("AggregateHeapReturnCleanup", "-O0")]
	[InlineData("AggregateHeapReturnCleanup", "-O3")]
	[InlineData("LocalAggregateHeapReturnCleanup", "-O0")]
	[InlineData("LocalAggregateHeapReturnCleanup", "-O3")]
	public void AggregateHeapReturnDischargesUnrelatedOwners(string name, string optimization)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("90\n30", output.Replace("\r\n", "\n").Trim());
	}

}

