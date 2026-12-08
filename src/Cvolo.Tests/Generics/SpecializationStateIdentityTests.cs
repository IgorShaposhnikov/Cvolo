using Cvolo.Analysis;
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
}
