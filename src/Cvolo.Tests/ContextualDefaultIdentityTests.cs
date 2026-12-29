using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ContextualDefaultIdentityTests : CompilerTestBase
{
	[Fact]
	public void MonomorphizationLifecycle_DistinguishesStates()
	{
		// The bound callable owns its state. Only a Ready specialization is usable.
		var context = new Cvolo.Analysis.BindingContext();
		var symbol = new Cvolo.Analysis.Symbols.FunctionSymbol("Make<Point>", TypeSymbol.Int, []);
		Assert.False(context.IsMonomorphizationReady("Make<Point>"));

		context.SetMonomorphizationState(symbol, Cvolo.Analysis.MonomorphizationState.Pending);
		Assert.False(context.IsMonomorphizationReady("Make<Point>"));

		context.SetMonomorphizationState(symbol, Cvolo.Analysis.MonomorphizationState.Rejected);
		Assert.False(context.IsMonomorphizationReady("Make<Point>"));

		context.SetMonomorphizationState(symbol, Cvolo.Analysis.MonomorphizationState.Ready);
		Assert.True(context.IsMonomorphizationReady("Make<Point>"));
	}


	[Fact]
	public void OptionSpellingWithoutCanonicalIdentity_DoesNotAuthorizeDefault()
	{
		// Internal seam: source-level duplicate-type checks would mask this identity test.
		// A freshly fabricated symbol has no canonical declaration or import authority.
		var impostor = new UnionTypeSymbol("Option<int>",
		[
			new UnionFieldSymbol("None", TypeSymbol.Void, true),
			new UnionFieldSymbol("Some", TypeSymbol.Int, false)
		]);
		var plan = new DefaultabilityAnalyzer().GetDefaultPlan(
			impostor, GeneralFormationContext.Instance, SafetyTier.Safe, cancellation: TestContext.Current.CancellationToken);

		Assert.False(plan.IsEligible);
	}
}

