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

public sealed class MemoryHeapBackingAndPrivateReleaseTests : MemoryTestBase
{
	/// <summary>
	/// An ordinary heap receiver must pass the allocation address rather
	/// than its pointer slot, independently of reference-return inference.
	/// The same extension also accepts stack storage and reference aliases.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void HeapReceiverUsesAllocationAddress(string optimization)
	{
		const string name = "HeapReceiverAddress";
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (runCode, runStdout) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal("31\n42\n53\n31\n42\n53\n90", runStdout.Replace("\r\n", "\n").Trim());
	}


	/// <summary>
	/// Optimized emission preserves the exact observable destructor and
	/// value trace for two live owners returned through alternative paths,
	/// detached Result payloads, and nested ownership. Allocation pairs
	/// whose addresses do not escape are legally elided by the optimizer;
	/// the baseline route retains the exact physical allocator trace.
	/// </summary>
	[Theory]
	[InlineData("DirectHeapReturnCleanup", "-O3", "90\n10\n90\n20")]
	[InlineData("VerifiedDetachedResultHeapCleanup", "-O3", "10\n11\n20\n21\n20\n30")]
	[InlineData("InferredResultHeapReturnCleanup", "-O3", "90\n80\n10\n90\n80\n0")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "-O3", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("NestedHeapScalarCleanup", "-O3", "10\n11\n20\n30\n31")]
	public void OptimizedHeapReturnPreservesObservableTrace(string name, string optimization, string expected)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}



	/// <summary>
	/// Heap return selection can consume closed scalar closure and
	/// readonly receiver effects without extending their escape rights.
	/// The exact owner survives while the unrelated owner is released.
	/// </summary>
	[Theory]
	[InlineData("NoCapture")]
	[InlineData("Snapshot")]
	[InlineData("MovedScalar")]
	[InlineData("BoundReceiver")]
	public void DirectCapturedCallbackUsesVerifiedBackingCleanup(string functionName)
	{
		var (_, context) = AnalyzeProject("Memory/CapturedCallbackHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var selection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[function].Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal(functionName == "BoundReceiver" ? "receiver,unrelated" : "unrelated", string.Join(",", selection.ReleasedBackings!.Select(owner => owner.Name)));

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirDelegateInvoke>());
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));

		foreach (var name in new[] { "Opaque", "Borrowed" })
		{
			var isolated = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
			Assert.True(context.HasInferredHeapReturnPlan(isolated));
			var isolatedSelection = Assert.Single(context.PrepareVerifiedHeapCleanupPlans()[isolated].Returns).Value;
			Assert.Equal("selected", Assert.Single(isolatedSelection.Backings).Name);
			Assert.Empty(isolatedSelection.ReleasedBackings!);
		}
	}


	/// <summary>
	/// Each selected error exits with the active acquisition prefix.
	/// An exposed nested reservation is unresolved on both error edges,
	/// while independent resources retain their exact release order.
	/// </summary>
	[Fact]
	public void PrivateErrorDispositionsRetainUnresolvedOwner()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateErrorDispositionCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Empty(plan.Returns);
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.Equal(2, plan.PartialDirectJumpUnresolved!.Count);
		var exposed = Assert.Single(plan.PartialDirectJumpUnresolved.First().Value);
		Assert.Equal("exposed", exposed.Name);
		Assert.All(plan.DirectJumpReleases.Keys, syntax =>
		{
			Assert.True(context.IsSelectedResultErrorExit(Assert.IsType<BreakStatementSyntax>(syntax)));
			Assert.Same(exposed, Assert.Single(plan.PartialDirectJumpUnresolved[syntax]));
		});
		var groups = plan.DirectJumpReleases.Values.Select(owners => string.Join(",", owners.Select(owner => owner.Name)))
			.OrderBy(group => group, StringComparer.Ordinal);
		Assert.Equal(new[] { "later,temporary", "temporary" }, groups);
		Assert.All(plan.PartialTerminalUnresolved!.Values, owners => Assert.Equal("selected", Assert.Single(owners).Name));
	}


	/// <summary>
	/// Opaque local receiver and bound-method targets authorize only
	/// independent releases, not a complete returned-backing selection.
	/// </summary>
	[Theory]
	[InlineData("ReadOnly")]
	[InlineData("Mutable")]
	[InlineData("Bound")]
	public void PrivateHeapReleasesUseSelectedOpaqueReceivers(string name)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueReceiverHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));

		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal("unrelated", Assert.Single(Assert.Single(returns).Value).Name);
	}


	/// <summary>
	/// A closed instance call must account for the actual receiver loan
	/// and the declared argument loans. An opaque receiver use remains
	/// a barrier even when other uses of the same slot are checked.
	/// </summary>
	[Theory]
	[InlineData("Confined", "unrelated,source,independent")]
	[InlineData("Mixed", "unrelated,independent")]
	public void PrivateReceiverLoansRequireConfinedUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateReceiverLoanCleanup.cvl");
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
	/// A closed single-loan descriptor and its copy preserve the same
	/// backing dependency. An opaque use of the extracted reference
	/// prevents release of the original backing.
	/// </summary>
	[Theory]
	[InlineData("PrivateDescriptorLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateDescriptorLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateNestedFieldReborrowCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNestedDescriptorLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateScalarDescriptorStoreCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateMultiDescriptorLoanCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateDescriptorReplacementCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateDescriptorReplacementCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "Confined", "unrelated,second,independent")]
	[InlineData("PrivateProjectedDescriptorStoreCleanup", "Mixed", "unrelated,independent")]
	[InlineData("PrivateNullableLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateNullableLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateUnionLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateUnionLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateResultLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateResultLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateAggregateOptionLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateReturnedLoanCleanup", "Confined", "unrelated,independent")]
	[InlineData("PrivateReturnedLoanCleanup", "Mixed", "unrelated")]
	[InlineData("PrivateReturnedLoanCleanup", "ConfinedAlternatives", "unrelated,second,independent")]
	[InlineData("PrivateReturnedLoanCleanup", "MixedAlternatives", "unrelated")]
	public void PrivateDescriptorCopiesRequireConfinedUses(string fixture, string name, string expected)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
		Assert.False(context.HasInferredHeapReturnPlan(function));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		Assert.True(plans.TryGetValue(function, out var plan), $"No verified cleanup plan for {name}; see DescriptorBackingReleaseHasIndependentVerifiedGraph.");
		Assert.Empty(plan!.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		var terminal = Assert.Single(returns);
		Assert.Equal(expected, string.Join(",", terminal.Value.Select(owner => owner.Name)));
		var unresolved = Assert.Single(plan.PartialTerminalUnresolved!);
		Assert.Same(terminal.Key, unresolved.Key);
		var expectedUnresolved = name switch
		{
			"Mixed" => "exposed,selected",
			"MixedAlternatives" => "second,exposed,selected",
			_ => "selected"
		};
		Assert.Equal(expectedUnresolved, string.Join(",", unresolved.Value.Select(owner => owner.Name)));
		Assert.All(unresolved.Value, owner => Assert.Contains(owner, function.Body!.GetChildren()));
		Assert.Empty(terminal.Value.Intersect(unresolved.Value, ReferenceEqualityComparer.Instance));
		if (fixture == "PrivateReturnedLoanCleanup")
			Assert.True(plan.IsCompletePartialCleanup);
	}


	/// <summary>
	/// The intermediate return boundary retains the exposed reservation
	/// regardless of whether it has an independent backing release.
	/// </summary>
	[Theory]
	[InlineData("PrivateRoutedDispositionCleanup", true)]
	[InlineData("PrivateUnresolvedRoutedCleanup", false)]
	public void PrivateRoutedDispositionsRetainUnresolvedOwner(string name, bool releasesNestedOwner)
	{
		var (_, context) = AnalyzeProject($"Memory/{name}.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Empty(plan.Returns);
		var boundary = Assert.Single(plan.RoutedReleases).Value;
		if (releasesNestedOwner)
		{
			Assert.Equal("nested", Assert.Single(boundary.ReleasedBackings).Name);
			Assert.Same(Assert.Single(boundary.Owners), Assert.Single(boundary.ReleasedBackings));
		}
		else
		{
			Assert.Empty(boundary.ReleasedBackings);
			Assert.Empty(boundary.Owners);
		}

		var unresolved = Assert.Single(boundary.UnresolvedBackings);
		Assert.Equal("exposed", unresolved.Name);
		var scope = plan.NormalScopeReleases[unresolved];
		Assert.Same(unresolved, Assert.Single(scope.UnresolvedBackings));
		if (releasesNestedOwner)
			Assert.Equal("nested", Assert.Single(scope.ReleasedBackings).Name);
		else
			Assert.Empty(scope.ReleasedBackings);

		Assert.All(plan.PartialTerminalUnresolved!.Values, owners => Assert.Equal("selected", Assert.Single(owners).Name));
	}


	/// <summary>
	/// Both direct loop transfers carry the same exact unresolved and
	/// released declarations, without transferring either loop owner.
	/// </summary>
	[Fact]
	public void PrivateJumpDispositionsRetainUnresolvedOwner()
	{
		var (_, context) = AnalyzeProject("Memory/PrivateJumpDispositionCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		Assert.Empty(plan.Returns);
		Assert.Equal(2, plan.DirectJumpReleases.Count);
		Assert.Equal(2, plan.PartialDirectJumpUnresolved!.Count);
		Assert.Contains(plan.DirectJumpReleases.Keys, jump => jump is ContinueStatementSyntax);
		Assert.Contains(plan.DirectJumpReleases.Keys, jump => jump is BreakStatementSyntax);
		var first = Assert.Single(plan.DirectJumpReleases.First().Value);
		var unknown = Assert.Single(plan.PartialDirectJumpUnresolved.First().Value);
		Assert.Equal("iteration", first.Name);
		Assert.Equal("exposed", unknown.Name);
		Assert.All(plan.DirectJumpReleases, pair =>
		{
			Assert.Same(first, Assert.Single(pair.Value));
			Assert.Same(unknown, Assert.Single(plan.PartialDirectJumpUnresolved[pair.Key]));
		});
		Assert.Equal("unrelated", Assert.Single(Assert.Single(plan.PartialTerminalReleases!).Value).Name);
		Assert.Equal("selected", Assert.Single(Assert.Single(plan.PartialTerminalUnresolved!).Value).Name);
	}


	/// <summary>
	/// A named continue cannot transfer a changed backing fact to an
	/// outer header, and a backing-changing increment is not scalar control.
	/// </summary>
	[Theory]
	[InlineData("ChangedNamedContinue")]
	[InlineData("ChangedIncrement")]
	public void ForWithNonInvariantBackingHasNoExactPlan(string functionName)
	{
		var (_, context) = AnalyzeProject("Memory/ForInvariantHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}


	/// <summary>
	/// Component origins and an absent nullable payload independently
	/// determine the inferred backing set without the source adapter.
	/// </summary>
	[Theory]
	[InlineData("BuildPair", "first,second")]
	[InlineData("BuildNullable", "first;")]
	[InlineData("BuildAbsent", "")]
	public void MirInfersDescriptorHeapReturnsWithoutSourceSelection(string functionName, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/InferredDescriptorHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var selections = plan.OrderBy(pair => pair.Key.Span.Start).Select(pair => string.Join(",", pair.Value.Backings.Select(owner => owner.Name)));
		Assert.Equal(expected, string.Join(";", selections));
		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source));
	}

}

