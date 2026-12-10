using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.Generics;

/// <summary>
/// Ensures that specialization body states belong to the bound callable rather
/// than its linkage spelling, and that actual generated bodies retain their symbols.
/// </summary>
public sealed class SpecializationStateIdentityTests : CompilerTestBase
{
	/// <summary>
	/// A rejected callable must not inherit the readiness of another callable merely
	/// because their emitted names coincide. A name-only compatibility query cannot
	/// uniquely identify either state in this fault-injection scenario.
	/// </summary>
	[Fact]
	public void EqualLinkageNamesDoNotShareBodyState()
	{
		var context = new BindingContext();
		var first = new FunctionSymbol("Shared.Read<int>", TypeSymbol.Int, []);
		var second = new FunctionSymbol(first.Name, TypeSymbol.Int, []);

		context.SetMonomorphizationState(first, MonomorphizationState.Ready);
		Assert.Equal(MonomorphizationState.Absent, context.GetMonomorphizationState(second));

		context.SetMonomorphizationState(second, MonomorphizationState.Rejected);
		Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(first));
		Assert.Equal(MonomorphizationState.Rejected, context.GetMonomorphizationState(second));
		Assert.False(context.IsMonomorphizationReady(first.Name));
		Assert.False(context.MonomorphizationStates.ContainsKey(first.Name));
	}

	/// <summary>
	/// Explicitly and alias-instantiated calls share the same validated symbol
	/// retained by the generated declaration, not an independently reconstructed
	/// name-keyed record.
	/// </summary>
	[Fact]
	public void GeneratedFreeFunctionsRetainTheirValidatedSymbols()
	{
		var (_, context) = AnalyzeProject("Generics/QualifiedSpecializationIdentity");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		foreach (var name in new[] { "Alpha.Read<int>", "Beta.Read<int>" })
		{
			var declaration = Assert.Single(context.MonomorphizedFunctionDecls.Where(decl => decl.Name == name));
			var symbol = context.GetGeneratedFunctionSymbol(declaration);

			Assert.Same(context.MonomorphizedFunctions[name], symbol);
			Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(symbol));
		}
	}

	/// <summary>
	/// A recursive caller may observe a provisional signature, but a state query
	/// must observe the later completion or rejection rather than its prior answer.
	/// </summary>
	[Theory]
	[InlineData(MonomorphizationState.Ready)]
	[InlineData(MonomorphizationState.Rejected)]
	public void SpecializationStateQueryTracksCompletion(MonomorphizationState finalState)
	{
		var context = new BindingContext();
		var symbol = new FunctionSymbol("Query.Read<int>", TypeSymbol.Int, []);
		Assert.Equal(MonomorphizationState.Absent, context.GetMonomorphizationState(symbol));

		context.SetMonomorphizationState(symbol, MonomorphizationState.Pending);
		Assert.Equal(MonomorphizationState.Pending, context.GetMonomorphizationState(symbol));
		var before = context.SemanticQueries.GetFamilyStatistics("specialization.state");
		Assert.Equal(MonomorphizationState.Pending, context.GetMonomorphizationState(symbol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("specialization.state").Hits > before.Hits);

		context.SetMonomorphizationState(symbol, finalState);
		Assert.Equal(finalState, context.GetMonomorphizationState(symbol));
		Assert.True(context.SemanticQueries.GetFamilyStatistics("specialization.state").Computations > before.Computations);
		Assert.Equal(finalState == MonomorphizationState.Ready, context.IsMonomorphizationReady(symbol.Name));
	}
	/// <summary>
	/// Deferred method bodies must preserve the originating demand chain, including
	/// recursive calls that each produce a new concrete generic argument.
	/// </summary>
	[Fact]
	public void ExpandingDeferredMethodDemandIsBounded()
	{
		var (_, context) = AnalyzeProject("Generics/Templates/ExpandingDeferredMethodDemandFail.cvl");
		Assert.Contains(context.Diagnostics.Diagnostics, diagnostic => diagnostic.Id == Cvolo.Core.Diagnostics.DiagnosticIds.GenericSpecializationBudgetExceeded);
		var expanding = context.MonomorphizationStates.Where(entry => entry.Key.StartsWith("Box.Expand<", StringComparison.Ordinal)).ToArray();
		Assert.NotEmpty(expanding);
		Assert.All(expanding, entry => Assert.Equal(MonomorphizationState.Rejected, entry.Value));
		Assert.Equal(MonomorphizationState.Rejected, context.MonomorphizationStates["InvokeExpand<int>"]);
		Assert.Equal(MonomorphizationState.Ready, context.MonomorphizationStates["Identity<int>"]);
		Assert.DoesNotContain(context.MonomorphizationStates.Values, state => state == MonomorphizationState.Pending);

		foreach (var declaration in context.MonomorphizedFunctionDecls.Cast<Cvolo.Core.AST.Base.SyntaxNode>().Concat(context.MonomorphizedExtensionDecls))
		{
			var symbol = context.GetGeneratedFunctionSymbol(declaration);
			if (context.GetMonomorphizationState(symbol) != MonomorphizationState.Rejected)
				continue;

			Assert.Null(context.GetHirBody(declaration));
			var rejected = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declaration));
			Assert.Equal(HirUnavailableBodyKind.RejectedSpecialization, rejected.Kind);
		}
	}

	/// <summary>
	/// Finite mutual recursion between deferred method bodies needs one instance
	/// per concrete signature and does not inherit rejection from unrelated demands.
	/// </summary>
	[Fact]
	public void FiniteDeferredRecursionRetainsReadyInstances()
	{
		const string file = "Generics/Templates/FiniteDeferredRecursion.cvl";
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		foreach (var name in new[] { "Box.Even<int>", "Box.Odd<int>" })
		{
			var symbol = context.MonomorphizedFunctions[name];
			Assert.Equal(MonomorphizationState.Ready, context.GetMonomorphizationState(symbol));
			Assert.Single(context.MonomorphizedExtensionDecls.Where(declaration => ReferenceEquals(context.GetGeneratedFunctionSymbol(declaration), symbol)));
		}
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FiniteDeferredRecursionExecutes(string optimization)
	{
		const string file = "Generics/Templates/FiniteDeferredRecursion.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, _) = ExecuteBinary("FiniteDeferredRecursion", "Generics/Templates");
		Assert.Equal(0, runCode);
	}

}
