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

public sealed class MemoryGenericAndExtensionHeapTests : MemoryTestBase
{
	/// <summary>
	/// Concrete generic return plans preserve their canonical identity and
	/// independently select only the acquired backing returned to the caller.
	/// </summary>
	[Fact]
	public void GenericHeapReturnUsesConcreteVerifiedPlans()
	{
		var (_, context) = AnalyzeProject("Memory/GenericHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var declarations = context.MonomorphizedFunctionDecls.Where(declaration => context.GetGeneratedFunctionSymbol(declaration).Name.StartsWith("Build<", StringComparison.Ordinal)).ToArray();
		Assert.Equal(2, declarations.Length);
		var template = context.GenericFunctionTemplates["Build"];
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		foreach (var type in new[] { Cvolo.Analysis.Symbols.Base.TypeSymbol.Int, Cvolo.Analysis.Symbols.Base.TypeSymbol.Long })
		{
			var symbol = context.MonomorphizedFunctions[$"Build<{type.Name}>"];
			var declaration = Assert.Single(declarations, candidate => ReferenceEquals(context.GetGeneratedFunctionSymbol(candidate), symbol));
			Assert.True(context.HasInferredHeapReturnPlan(declaration));
			var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(declaration));
			Assert.Equal(context.GetFunctionSpecializationKey(template, [type]), source.Body.Specialization);
			var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
			Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
			Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));
			var selection = Assert.Single(plans[declaration].Returns).Value;
			Assert.Equal("selected", Assert.Single(selection.Backings).Name);
			Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);
		}
	}


	/// <summary>
	/// An opaque scalar invocation cannot reach private heap backing
	/// before acquisition or through an exact local scalar-only boundary.
	/// Missing target evidence and actual heap exposure remain barriers.
	/// </summary>
	[Theory]
	[InlineData("Before", 1)]
	[InlineData("AfterCompletedScope", 1)]
	[InlineData("WithActiveBacking", 1)]
	[InlineData("WithScalarStackExposure", 2)]
	public void IsolatedOpaqueScalarInvocationAllowsExactTransfer(string functionName, int expectedCalls)
	{
		var (_, context) = AnalyzeProject("Memory/IsolatedOpaqueHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[function];
		var selection = Assert.Single(plan.Returns).Value;
		Assert.Equal("selected", Assert.Single(selection.Backings).Name);
		Assert.Equal("unrelated", Assert.Single(selection.ReleasedBackings!).Name);

		if (functionName == "AfterCompletedScope")
			Assert.Equal("prior", Assert.Single(plan.NormalScopeReleases.Keys).Name);

		var source = Assert.IsType<Cvolo.Analysis.HIR.HirConcreteBody>(context.GetHirBodyResult(function));
		var effects = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context);
		var graph = Assert.IsType<Cvolo.Analysis.MIR.MirLoweredBody>(Cvolo.Analysis.MIR.MirLowerer.Lower(source, effects)).Body;
		var calls = graph.Blocks.SelectMany(block => block.Instructions).OfType<Cvolo.Analysis.MIR.MirInvoke>().ToArray();
		Assert.Equal(expectedCalls, calls.Length);
		Assert.All(calls, call =>
		{
			Assert.False(effects.ProvesBackingPreservingCall(graph, call));
			Assert.Null(effects.WrittenParameters(graph, call));
		});
		Assert.True(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, effects));
		Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph));

		if (functionName is "WithActiveBacking" or "WithScalarStackExposure")
		{
			var missing = Cvolo.Analysis.MIR.MirCallEffects.Analyze(context, context.DeclaredFunctionSymbols.Keys.Where(declaration => declaration.Name != "Observe"));
			Assert.False(Cvolo.Analysis.MIR.MirStructuralVerifier.IsValid(graph, missing));
		}

		foreach (var name in new[] { "WithPreviouslyExposedBacking", "WithBorrowedArgument", "WithExposedStorage" })
		{
			var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
			Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		}
	}


	/// <summary>
	/// Private lexical releases must survive callable lowering without
	/// promoting the opaque return owner to a verified transfer.
	/// </summary>
	[Theory]
	[InlineData("Nested", "iteration;second,first", "", 2)]
	[InlineData("Early", "nested", "nested;", 0)]
	public void PrivateHeapReleasesCoverLexicalExits(string name, string expectedScopes, string expectedReturns, int expectedJumps)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueLexicalHeapCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[original];
		Assert.Same(plan, plans[lowered]);
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expectedReturns, string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));

		var groups = plan.NormalScopeReleases.Values.Select(completion => string.Join(",", completion.ReleasedBackings.Select(owner => owner.Name)))
			.Distinct(StringComparer.Ordinal).OrderBy(group => group, StringComparer.Ordinal);
		Assert.Equal(expectedScopes, string.Join(";", groups));
		Assert.All(plan.NormalScopeReleases.Values, completion => Assert.Empty(completion.UnresolvedBackings));
		Assert.Equal(expectedJumps, plan.DirectJumpReleases.Count);
		Assert.Equal(expectedJumps, plan.PartialDirectJumpUnresolved!.Count);
		Assert.All(plan.PartialDirectJumpUnresolved, pair => Assert.Empty(pair.Value));
		if (expectedJumps != 0)
		{
			Assert.Equal("iteration", Assert.Single(Assert.Single(plan.DirectJumpReleases, pair => pair.Key is ContinueStatementSyntax).Value).Name);
			Assert.Equal("iteration", Assert.Single(Assert.Single(plan.DirectJumpReleases, pair => pair.Key is BreakStatementSyntax).Value).Name);
		}
	}


	/// <summary>
	/// An ordinary extension uses the actual selected callable and
	/// receiver slot. Exact transfer and partial release must both keep
	/// caller storage outside the local allocation obligations.
	/// </summary>
	[Theory]
	[InlineData("Exact", true)]
	[InlineData("Partial", false)]
	[InlineData("Associated", true)]
	public void ExtensionHeapReturnUsesVerifiedLocalBackingPlans(string name, bool exact)
	{
		var (units, context) = AnalyzeProject("Memory/ExtensionHeapReturnCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(units.SelectMany(unit => unit.NamespaceDeclaration?.Members ?? unit.Members)
			.OfType<ExtensionDeclarationSyntax>().SelectMany(extension => extension.Methods), method => method.Name.TrimStart('.') == name);
		var symbol = context.FindDeclaredExtensionSymbol(declaration);
		Assert.NotNull(symbol);
		Assert.Equal(SafetyTier.Unbound, symbol.SafetyTier);
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var selected = plans.Where(pair => pair.Key.Name.TrimStart('.') == name
			&& context.FindDeclaredExtensionSymbol(pair.Key) is not null).ToArray();
		Assert.NotEmpty(selected);
		var plan = selected[0].Value;
		Assert.All(selected, pair => Assert.Same(plan, pair.Value));
		if (exact)
		{
			Assert.Null(plan.PartialTerminalReleases);
			var returned = Assert.Single(plan.Returns).Value;
			Assert.Equal("selected", Assert.Single(returned.Backings).Name);
			Assert.Equal("unrelated", Assert.Single(returned.ReleasedBackings!).Name);
		}
		else
		{
			Assert.Empty(plan.Returns);
			var releases = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
			Assert.Equal("unrelated", Assert.Single(Assert.Single(releases).Value).Name);
		}
	}


	/// <summary>
	/// Only privately used scalar arrays have release evidence. The
	/// opaque element loan and uncertain returned owner stay unselected.
	/// A call-free body must not lose its independent release projection.
	/// </summary>
	[Theory]
	[InlineData("Opaque", "unrelated,unused,accessed")]
	[InlineData("Joined", "values,unrelated")]
	public void PrivateHeapArraysRequireConfinedDescriptorUses(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PrivateScalarArrayCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[original];
		Assert.Same(plan, plans[lowered]);
		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(",", Assert.Single(returns).Value.Select(owner => owner.Name)));
	}


	/// <summary>
	/// Independent value owners do not block a private heap release.
	/// A routed exit retains their order relative to the heap owner,
	/// rather than delaying their destruction until the terminal return.
	/// </summary>
	[Theory]
	[InlineData("Captured", "unrelated")]
	[InlineData("Routed", "unrelated;unrelated")]
	[InlineData("StackOnly", "unrelated;unrelated")]
	[InlineData("ArrayCapture", "unrelated")]
	[InlineData("NestedCapture", "unrelated")]
	[InlineData("TaggedCapture", "unrelated")]
	public void PrivateHeapReleasesPreserveIndependentValueCleanup(string name, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/PartialOpaqueOwnerDeferHeapCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == name);
		Assert.Null(context.GetDirectHeapReturnPlan(original));
		Assert.False(context.HasInferredHeapReturnPlan(original));

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapCleanupPlans();
		var plan = plans[lowered];
		if (name is not ("Routed" or "StackOnly"))
			Assert.Same(plans[original], plan);

		Assert.Empty(plan.Returns);
		var returns = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, IReadOnlyList<VariableDeclarationSyntax>>>(plan.PartialTerminalReleases);
		Assert.Equal(expected, string.Join(";", returns.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Select(owner => owner.Name)))));

		if (name == "Routed")
		{
			var boundary = Assert.Single(plan.RoutedReleases).Value;
			Assert.Equal(new[] { "last", "nested", "first" }, boundary.Owners.Select(owner => owner.Name));
			Assert.Equal("nested", Assert.Single(boundary.ReleasedBackings).Name);
		}
		else if (name == "StackOnly")
		{
			var boundary = Assert.Single(plan.RoutedReleases).Value;
			Assert.Equal(new[] { "last", "first" }, boundary.Owners.Select(owner => owner.Name));
			Assert.Empty(boundary.ReleasedBackings);
		}
		else if (name == "Captured")
		{
			var completion = Assert.Single(plan.NormalScopeReleases);
			Assert.Equal("temporary", completion.Key.Name);
			Assert.Same(completion.Key, Assert.Single(completion.Value.ReleasedBackings));
		}
		else
		{
			Assert.Empty(plan.NormalScopeReleases);
			Assert.Empty(plan.RoutedReleases);
		}
	}


	/// <summary>
	/// An opaque call between a conflicting branch and field store
	/// cannot reuse the exact predecessor suffix proof.
	/// </summary>
	[Fact]
	public void ProjectedStoreAfterConflictingComponentJoinRequiresEvidence()
	{
		var (_, context) = AnalyzeProject("Memory/ProjectedDescriptorHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "DifferentFieldsWithEffect");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}


	/// <summary>
	/// Unequal conditional origins must be inferred independently for
	/// both terminal arms, even when source selection is unavailable.
	/// </summary>
	[Theory]
	[InlineData("Build", "first", "second")]
	[InlineData("BuildMaybe", "first", "")]
	public void MirInfersConditionalHeapReturnsWithoutSourceSelection(string functionName, string thenBacking, string elseBacking)
	{
		var (_, context) = AnalyzeProject("Memory/InferredConditionalHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var selection = Assert.Single(plan).Value;
		Assert.False(selection.SplitPredecessor);
		Assert.Equal(thenBacking, string.Join(",", selection.Backings.Select(owner => owner.Name)));
		Assert.NotNull(selection.ElseBackings);
		Assert.Equal(elseBacking, string.Join(",", selection.ElseBackings!.Select(owner => owner.Name)));
	}


	/// <summary>
	/// A tagged non-owning result carries only its active payload's
	/// backing. Scalar aggregates carry none, but still require
	/// independent non-retention checks before releasing owners.
	/// </summary>
	[Theory]
	[InlineData("Build", "selected;")]
	[InlineData("BuildScalar", "")]
	public void MirInfersTaggedAndIndependentHeapReturns(string functionName, string expected)
	{
		var (_, context) = AnalyzeProject("Memory/InferredTaggedHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal(expected, string.Join(";", plan.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Backings.Select(owner => owner.Name)))));
		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
	}


	/// <summary>
	/// A canonical Result has an independent plan for both explicit outcomes.
	/// An unknown call still prevents exact backing selection.
	/// </summary>
	[Fact]
	public void MirInfersResultHeapReturnsWithoutSourceSelection()
	{
		var (_, context) = AnalyzeProject("Memory/InferredResultHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.Null(HistoricalHeapReturnOracle.TryBind(context, function,
			() => Cvolo.Analysis.MIR.MirCallEffects.Analyze(context)));
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal(2, plan.Count);
		Assert.Equal(";selected", string.Join(";", plan.OrderBy(pair => pair.Key.Span.Start)
			.Select(pair => string.Join(",", pair.Value.Backings.Select(owner => owner.Name)))));
		Assert.All(plan.Values, selection => Assert.Null(selection.ElseBackings));
		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		Assert.False(context.HasInferredHeapReturnPlan(opaque));
	}


	/// <summary>
	/// Shared cleanup bodies retain the checked local releases across all
	/// invocation copies, including the normal and explicit finally routes.
	/// The source identity is independent of the generated declaration.
	/// </summary>
	[Theory]
	[InlineData("RoutedActionHeapCleanup", "Build", "innerResource;outerResource", 2)]
	[InlineData("InferredDeferHeapReturnCleanup", "Build", "innerResource;outerResource", 1)]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "Counted", "actionResource", 1)]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "Stacked", "actionResource;secondResource", 1)]
	[InlineData("InferredTryHeapReturnCleanup", "Build", "cleanup;temporary", 2)]
	public void VerifiedSharedCleanupReleasesSurviveActionCopies(string fixture, string functionName, string expected, int minimumCopies)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plan = context.PrepareVerifiedHeapCleanupPlans()[lowered];
		Assert.Equal(expected, string.Join(";", plan.NormalScopeReleases.Keys.Select(owner => owner.Name).OrderBy(name => name, StringComparer.Ordinal)));
		var declarations = Descendants(lowered.Body!).OfType<VariableDeclarationSyntax>().ToArray();
		foreach (var (identity, completion) in plan.NormalScopeReleases)
		{
			var copies = declarations.Where(declaration => ReferenceEquals(declaration.CleanupOrigin ?? declaration, identity)).ToArray();
			Assert.NotEmpty(copies);
			Assert.Contains(identity, completion.ReleasedBackings);
			if (copies.Any(copy => copy.CleanupOrigin is not null))
			{
				Assert.True(copies.Length >= minimumCopies);
				Assert.All(copies, copy => Assert.Same(identity, copy.CleanupOrigin));
			}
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
	/// A changed terminal owner selection cannot be projected for LLVM even
	/// when the original body has a valid independent MIR publication.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void VerifiedHeapReturnProjectionRejectsChangedTerminalSelection(bool changeRelease)
	{
		var (_, context) = AnalyzeProject("Memory/InferredHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Ambiguous");
		Assert.True(context.HasInferredHeapReturnPlan(function));
		Assert.True(context.PrepareVerifiedHeapReturnPlans().ContainsKey(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		var (returned, selection) = Assert.Single(plan);
		Assert.NotNull(selection.ElseBackings);
		context.DirectHeapReturnPlans[function] = new Dictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>(ReferenceEqualityComparer.Instance)
		{
			[returned] = changeRelease
				? selection with { ReleasedBackings = [], ElseReleasedBackings = [] }
				: selection with { Backings = selection.ElseBackings!, ElseBackings = selection.Backings }
		};

		Assert.False(context.PrepareVerifiedHeapReturnPlans().ContainsKey(function));
	}


	/// <summary>
	/// A tagged aggregate transfers only its active backing references.
	/// None retains no backing obligation, and unrelated owners on both
	/// branches are destroyed in reverse acquisition order.
	/// </summary>
	[Theory]
	[InlineData("NormalScopeHeapReturnCleanup", "-O0", "80\n70\n90\n10\n60\n90\n10")]
	[InlineData("InferredTryHeapReturnCleanup", "-O0", "70\n80\n90\n10\n70\n80\n90\n20")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "-O0", "90\n20\n80\n30\n70\n30")]
	[InlineData("PartialOpaqueDescriptorHeapCleanup", "-O0", "10\n90\n41\n20\n80\n21\n7\n20\n80\n0")]
	[InlineData("DetachedSnapshotHeapCleanup", "-O0", "10\n90\n11\n20\n30\n91\n31")]
	[InlineData("PartialStructuralForeachCleanup", "-O0", "12\n61\n62\n63\n90\n13\n12\n61\n62\n90\n13\n12\n61\n62\n90\n13\n12\n90\n13")]
	[InlineData("DirectCallbackHeapReturnCleanup", "-O0", "90\n10")]
	[InlineData("RoutedOuterOwnerCleanup", "-O0", "80\n70\n60\n90\n10\n80\n70\n60\n90\n10\n40\n50\n60\n40\n50\n60\n90\n20")]
	[InlineData("PartialOpaqueTargetedDeferHeapCleanup", "-O0", "10\n90\n11\n10\n60\n60\n90\n11\n20\n90\n21\n20\n71\n80\n70\n90\n21")]
	[InlineData("PartialOpaqueReceiverHeapCleanup", "-O0", "10\n90\n10\n20\n80\n21\n30\n31\n70\n30")]
	[InlineData("ExtensionHeapReturnCleanup", "-O0", "90\n11\n21\n80\n22\n11\n70\n50")]
	[InlineData("PrivateWholeObjectLoanCleanup", "-O0", "10\n111\n11\n61\n30\n141\n31\n91\n70\n100\n71")]
	[InlineData("PrivateReceiverLoanCleanup", "-O0", "10\n120\n11\n51\n40\n161\n41")]
	[InlineData("PrivateUnionLoanCleanup", "-O0", "10\n110\n11\n40\n30\n120\n31")]
	[InlineData("PrivateDescriptorLoanCleanup", "-O3", "10\n117\n11\n40\n30\n129\n31")]
	[InlineData("PrivateRoutedDispositionCleanup", "-O0", "10\n40\n80\n70\n60\n90\n11\n10\n40\n80\n70\n60\n90\n11")]
	[InlineData("PrivateUnresolvedOnlyCleanup", "-O0", "10\n11")]
	[InlineData("PrivateDescriptorReplacementCleanup", "-O3", "10\n142\n11\n40\n30\n164\n31")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "-O0", "90\n20\n90\n10\n90\n20\n90\n10\n90\n30\n90\n40")]
	[InlineData("LoopInvariantHeapReturnCleanup", "-O0", "90\n10\n70\n70\n70\n90\n10\n80\n80\n90\n10\n60\n60\n10\n60\n20\n10")]
	public void TaggedHeapReturnDischargesUnrelatedOwners(string name, string optimization, string expected)
	{
		var file = $"Memory/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, "Memory");
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}

}

