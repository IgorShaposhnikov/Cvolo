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

public sealed class MemoryHeapReturnPlanningTests : MemoryTestBase
{
	/// <summary>
	/// Widening a loop header cannot retain a return proof from the
	/// first iteration when the selected slot is read before its reset.
	/// </summary>
	[Fact]
	public void LoopReturnBeforeRebindHasNoExactPlan()
	{
		var (_, context) = AnalyzeProject("Memory/LoopRecoveredHeapReturnCleanup.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "ReadBeforeRebind");
		Assert.Null(context.GetDirectHeapReturnPlan(function));
	}


	/// <summary>
	/// Ordinary lexical defer can retain a staged return without giving
	/// an opaque deferred invocation permission to retain backing.
	/// </summary>
	[Fact]
	public void MirInfersHeapReturnThroughLexicalDefer()
	{
		var (_, context) = AnalyzeProject("Memory/InferredDeferHeapReturnCleanup.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var function = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Build");
		Assert.True(context.HasInferredHeapReturnPlan(function));
		var plan = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(function));
		Assert.Equal("selected", Assert.Single(Assert.Single(plan).Value.Backings).Name);
		var opaque = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Opaque");
		Assert.Null(context.GetDirectHeapReturnPlan(opaque));
		Assert.False(context.HasInferredHeapReturnPlan(opaque));
	}


	/// <summary>
	/// The production LLVM adapter consumes an independent projection of
	/// the verified graph, not the source plan instance. Both original
	/// and rebuilt callable containers retain the exact syntax identities.
	/// </summary>
	[Theory]
	[InlineData("BoundHeapReturn", "Choose")]
	[InlineData("BoundHeapReturn", "ChooseAlias")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "RetainSibling")]
	[InlineData("LexicalHeapReturnCleanup", "Absent")]
	[InlineData("CalledHeapReturnCleanup", "Choose")]
	[InlineData("ReboundHeapReturnCleanup", "Ambiguous")]
	[InlineData("ReboundHeapReturnCleanup", "AmbiguousWithElse")]
	[InlineData("ReboundHeapReturnCleanup", "NonAdjacent")]
	[InlineData("MutableDescriptorHeapReturnCleanup", "SelectNullable")]
	[InlineData("ProjectedDescriptorHeapReturnCleanup", "DifferentFields")]
	[InlineData("BoundAggregateHeapReturn", "BuildDistinct")]
	[InlineData("BoundAggregateHeapReturn", "BuildMaybe")]
	[InlineData("ConditionalHeapReturnCleanup", "Build")]
	[InlineData("ConditionalDistinctHeapReturnCleanup", "Build")]
	[InlineData("InferredHeapReturnCleanup", "Choose")]
	[InlineData("InferredHeapReturnCleanup", "Ambiguous")]
	[InlineData("InferredDescriptorHeapReturnCleanup", "BuildPair")]
	[InlineData("InferredDescriptorHeapReturnCleanup", "BuildNullable")]
	[InlineData("InferredDescriptorHeapReturnCleanup", "BuildAbsent")]
	[InlineData("InferredLoopHeapReturnCleanup", "Choose")]
	[InlineData("InferredLoopHeapReturnCleanup", "Run")]
	[InlineData("InferredLoopHeapReturnCleanup", "RunFor")]
	[InlineData("InferredConditionalHeapReturnCleanup", "Build")]
	[InlineData("InferredConditionalHeapReturnCleanup", "BuildMaybe")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "Select")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "Copy")]
	[InlineData("InferredPredecessorHeapReturnCleanup", "Project")]
	[InlineData("InferredTaggedHeapReturnCleanup", "Build")]
	[InlineData("InferredTaggedHeapReturnCleanup", "BuildScalar")]
	[InlineData("InferredResultHeapReturnCleanup", "Build")]
	[InlineData("InferredDeferHeapReturnCleanup", "Build", true)]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "Counted", true)]
	[InlineData("InferredTargetedDeferHeapReturnCleanup", "Stacked", true)]
	[InlineData("InferredTryHeapReturnCleanup", "Build", true)]
	[InlineData("InferredOwnerDeferHeapReturnCleanup", "Build", true)]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "Array", true)]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "Nested", true)]
	[InlineData("InferredAggregateDeferHeapReturnCleanup", "Tagged", true)]
	[InlineData("ExternalHeapReturnCleanup", "Choose")]
	[InlineData("ExternalHeapReturnCleanup", "FromGlobal")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "CopyIncoming")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "CopyGlobal")]
	[InlineData("ExternalDescriptorHeapReturnCleanup", "BuildPair")]
	[InlineData("HeapSliceReturnCleanup", "Object")]
	[InlineData("HeapSliceReturnCleanup", "Incoming")]
	[InlineData("ReceiverHeapReturnCleanup", "Build")]
	[InlineData("ReceiverHeapReturnCleanup", "BuildIncoming")]
	[InlineData("ConsoleHeapReturnCleanup", "Build")]
	[InlineData("ConsoleHeapReturnCleanup", "Incoming")]
	public void VerifiedHeapReturnPlanSurvivesCallableLowering(string fixture, string function, bool prepareExecution = false)
	{
		var (_, context) = AnalyzeProject($"Memory/{fixture}.cvl", prepareExecution);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var original = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == function);
		var source = Assert.IsAssignableFrom<IReadOnlyDictionary<ReturnStatementSyntax, Cvolo.Analysis.Ownership.HeapReturnSelection>>(context.GetDirectHeapReturnPlan(original));
		var rewriter = new ForeachLoweringRewriter(transferCallableBinding: context.TransferLoweredCallableBinding,
			getExecutableTry: context.GetExecutableTry, getExecutableCatchStatements: context.GetExecutableCatchStatements);
		var lowered = Assert.IsType<FunctionDeclarationSyntax>(rewriter.Rewrite(original));
		var plans = context.PrepareVerifiedHeapReturnPlans();
		var verified = plans[lowered];
		Assert.Same(verified, plans[original]);
		Assert.NotSame(source, verified);
		Assert.Equal(source.Count, verified.Count);
		foreach (var (returned, selection) in source)
		{
			var actual = verified[returned];
			Assert.NotSame(selection, actual);
			Assert.Equal(selection.Backings.ToArray(), actual.Backings.ToArray());
			Assert.NotSame(selection.Backings, actual.Backings);
			Assert.NotNull(selection.ReleasedBackings);
			Assert.NotNull(actual.ReleasedBackings);
			Assert.Equal(selection.ReleasedBackings.ToArray(), actual.ReleasedBackings.ToArray());
			Assert.NotSame(selection.ReleasedBackings, actual.ReleasedBackings);
			Assert.DoesNotContain(actual.ReleasedBackings, owner => actual.Backings.Contains(owner));
			Assert.Equal(selection.SplitPredecessor, actual.SplitPredecessor);
			Assert.Equal(selection.PredecessorStatements.ToArray(), actual.PredecessorStatements.ToArray());
			if (selection.ElseBackings is null)
			{
				Assert.Null(actual.ElseBackings);
				Assert.Null(actual.ElseReleasedBackings);
			}
			else
			{
				Assert.NotNull(actual.ElseBackings);
				Assert.NotSame(selection.ElseBackings, actual.ElseBackings);
				Assert.Equal(selection.ElseBackings.ToArray(), actual.ElseBackings!.ToArray());
				Assert.NotNull(selection.ElseReleasedBackings);
				Assert.NotNull(actual.ElseReleasedBackings);
				Assert.Equal(selection.ElseReleasedBackings.ToArray(), actual.ElseReleasedBackings.ToArray());
				Assert.DoesNotContain(actual.ElseReleasedBackings, owner => actual.ElseBackings.Contains(owner));
			}
		}
	}

}

