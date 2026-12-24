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

public sealed class HeapBackingTransferPlanTests : MemoryTestBase
{
	/// <summary>
	/// The production foreach adapter rebuilds callable containers even without
	/// a foreach loop. The actual return edges and acquired owner declarations
	/// must retain their exact checked plan, including an empty transfer on None.
	/// </summary>
	[Theory]
	[InlineData("DirectHeapReturnCleanup", "Choose", 2)]
	[InlineData("AliasHeapReturnCleanup", "Choose", 2)]
	[InlineData("ProjectedHeapReturnCleanup", "Choose", 2)]
	[InlineData("ProjectedHeapReturnCleanup", "ChooseAlias", 2)]
	[InlineData("MutatedHeapReturnCleanup", "Choose", 2)]
	[InlineData("CalledHeapReturnCleanup", "Choose", 2)]
	[InlineData("CallbackHeapReturnCleanup", "Choose", 2)]
	[InlineData("ComputedHeapReturnCleanup", "Choose", 2)]
	[InlineData("EmptyHeapReturnCleanup", "Build", 2)]
	[InlineData("EmptyHeapReturnCleanup", "Absent", 1)]
	[InlineData("LexicalHeapReturnCleanup", "Choose", 2)]
	[InlineData("LexicalHeapReturnCleanup", "Absent", 1)]
	[InlineData("DefaultHeapReturnCleanup", "Build", 2)]
	[InlineData("DefaultHeapReturnCleanup", "Absent", 1)]
	[InlineData("ReboundHeapReturnCleanup", "Choose", 2)]
	[InlineData("ReboundHeapReturnCleanup", "Join", 1)]
	[InlineData("ReboundHeapReturnCleanup", "Snapshot", 1)]
	[InlineData("ReboundHeapReturnCleanup", "Ambiguous", 1)]
	[InlineData("ReboundHeapReturnCleanup", "AmbiguousWithElse", 1)]
	[InlineData("ReboundHeapReturnCleanup", "NonAdjacent", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Replace", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Snapshot", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Join", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "Select", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "SelectNullable", 1)]
	[InlineData("MutableDescriptorHeapReturnCleanup", "ClearNullable", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "ReplaceBoth", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "RetainSibling", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "Snapshot", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "Select", 1)]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "DifferentFields", 1)]
	[InlineData("LoopInvariantHeapReturnCleanup", "Run", 1)]
	[InlineData("LoopInvariantHeapReturnCleanup", "RunDescriptor", 1)]
	[InlineData("LoopInvariantHeapReturnCleanup", "ReturnInside", 2)]
	[InlineData("ForInvariantHeapReturnCleanup", "Run", 1)]
	[InlineData("ForInvariantHeapReturnCleanup", "ReturnInitializer", 2)]
	[InlineData("ForInvariantHeapReturnCleanup", "Nested", 1)]
	[InlineData("LoopRecoveredHeapReturnCleanup", "Run", 1)]
	[InlineData("LoopRecoveredHeapReturnCleanup", "RunDescriptor", 1)]
	[InlineData("LoopRecoveredHeapReturnCleanup", "RunEarly", 2)]
	[InlineData("AggregateHeapReturnCleanup", "Build", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildPair", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildOptional", 2)]
	[InlineData("BoundAggregateHeapReturn", "BuildNullable", 2)]
	[InlineData("BoundAggregateHeapReturn", "BuildAbsent", 1)]
	[InlineData("NullableHeapReturnCleanup", "Build", 2)]
	[InlineData("NullableHeapReturnCleanup", "Absent", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildLocalPair", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildLocalNullable", 2)]
	[InlineData("BoundAggregateHeapReturn", "BuildLocalAbsent", 1)]
	[InlineData("LocalAggregateHeapReturnCleanup", "Build", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildConditional", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildConditionalNullable", 1)]
	[InlineData("ConditionalHeapReturnCleanup", "Build", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildDistinct", 1)]
	[InlineData("BoundAggregateHeapReturn", "BuildMaybe", 1)]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "Build", 1)]
	public void PostBindingLoweringPreservesBackingTransferPlan(string name, string functionName, int returnCount)
	{
		var (_, context) = AnalyzeProject($"Memory/{name}.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == functionName);
		var plan = context.GetDirectHeapReturnPlan(original);
		Assert.NotNull(plan);

		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		Assert.NotSame(original, lowered);
		Assert.Same(plan, context.GetDirectHeapReturnPlan(lowered));

		var nodes = Descendants(lowered.Body).ToArray();
		var returns = nodes.OfType<ReturnStatementSyntax>().ToArray();
		Assert.Equal(returnCount, returns.Length);
		Assert.Equal(returnCount, plan!.Count);
		foreach (var returned in returns)
		{
			Assert.True(plan.TryGetValue(returned, out var owners));
			Assert.NotNull(owners);
			foreach (var owner in owners!.Backings.Concat(owners.ElseBackings ?? []))
			{
				Assert.Contains(nodes, candidate => ReferenceEquals(candidate, owner));
			}

			if (functionName is "Ambiguous" or "AmbiguousWithElse" or "NonAdjacent")
			{
				Assert.True(owners.SplitPredecessor);
				Assert.Equal(functionName == "NonAdjacent" ? 2 : 0, owners.PredecessorCopies);
				Assert.Equal("second", Assert.Single(owners.Backings).Name);
				Assert.Equal("first", Assert.Single(owners.ElseBackings!).Name);
			}

			if (name == "MutableDescriptorHeapReturnCleanup" && functionName is "Select" or "SelectNullable")
			{
				Assert.True(owners.SplitPredecessor);
				Assert.Equal("second", Assert.Single(owners.Backings).Name);
				Assert.NotNull(owners.ElseBackings);
				if (functionName == "SelectNullable")
					Assert.Empty(owners.ElseBackings!);
				else
					Assert.Equal("first", Assert.Single(owners.ElseBackings!).Name);
			}

			if (functionName == "DifferentFields")
			{
				Assert.True(owners.SplitPredecessor);
				Assert.Equal(0, owners.PredecessorCopies);
				Assert.IsType<ExpressionStatementSyntax>(Assert.Single(owners.PredecessorStatements));
				Assert.Equal(new[] { "first", "second" }, owners.Backings.Select(owner => owner.Name));
				Assert.Equal("second", Assert.Single(owners.ElseBackings!).Name);
			}

			if (functionName is "BuildDistinct" or "BuildMaybe" || name == "ConditionalDistinctHeapReturnCleanup")
			{
				Assert.Single(owners.Backings);
				Assert.NotNull(owners.ElseBackings);
				Assert.Equal(functionName == "BuildMaybe" || name == "ConditionalDistinctHeapReturnCleanup" ? 0 : 1, owners.ElseBackings!.Count);
			}
		}

		if (functionName is "BuildOptional" or "BuildNullable" or "BuildAbsent" or "Absent" or "BuildLocalNullable" or "BuildLocalAbsent"
			|| name is "NullableHeapReturnCleanup" or "DefaultHeapReturnCleanup" || functionName == "ClearNullable")
			Assert.Single(plan.Values, owners => owners.Backings.Count == 0 && owners.ElseBackings is null);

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

}
