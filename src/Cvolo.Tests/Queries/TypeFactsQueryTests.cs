using Cvolo.Analysis;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;

namespace Cvolo.Tests.Queries;

public sealed class TypeFactsQueryTests
{
	/// <summary>
	/// Changing a stored member to a reference changes ownership without demanding layout.
	/// </summary>
	[Fact]
	public void CopyPermissionTracksChangedFields()
	{
		var context = new BindingContext();
		var type = new StructTypeSymbol("Value", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		Assert.False(context.Classification.IsResourceMove(type));
		var before = context.SemanticQueries.Statistics;
		Assert.False(context.Classification.IsResourceMove(type));
		Assert.True(context.SemanticQueries.Statistics.Hits > before.Hits);

		type.PopulateFields([new StructFieldSymbol("Field", new PointerTypeSymbol(TypeSymbol.Int, isMutable: false))]);
		Assert.True(context.Classification.IsResourceMove(type));
		Assert.Equal(CopyKind.ResourceMove, context.Classification.Classify(type));
	}

	/// <summary>
	/// Reused defaultability facts are reattached to current symbols and formation contexts.
	/// </summary>
	[Fact]
	public void DefaultabilityReusesFactsWithoutRetainingSymbols()
	{
		var inputs = new QueryInputs();
		var first = new QuerySnapshot(inputs);
		var oldType = new StructTypeSymbol("Value", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		var oldPlan = new DefaultabilityAnalyzer(first).GetDefaultPlan(oldType, GeneralFormationContext.Instance, SafetyTier.Unsafe);
		Assert.True(oldPlan.IsEligible);

		var second = first.ApplyChanges(inputs);
		var type = new StructTypeSymbol("Value", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		var formation = new EmbeddedFormationContext("current");
		var analyzer = new DefaultabilityAnalyzer(second);
		var plan = analyzer.GetDefaultPlan(type, formation, SafetyTier.Unsafe);
		Assert.True(plan.IsEligible);
		Assert.Same(type, plan.Type);
		Assert.Same(formation, plan.Context);
		Assert.True(second.Statistics.Reuses > 0);

		type.HasDestructor = true;
		Assert.False(analyzer.GetDefaultPlan(type, formation, SafetyTier.Unsafe).IsEligible);
		type.HasDestructor = false;
		var imported = analyzer.GetDefaultPlan(type, formation, SafetyTier.Unsafe, _ => true);
		Assert.Equal(DefaultabilityState.Unverified, imported.State);
	}

	/// <summary>
	/// Storage changes affect size classification without changing ownership permission.
	/// </summary>
	[Fact]
	public void ClassificationTracksPhysicalStorageChanges()
	{
		var context = new BindingContext();
		var type = new StructTypeSymbol("Value", [new StructFieldSymbol("Field", TypeSymbol.Int)]);
		Assert.Equal(CopyKind.TrivialCopy, context.Classification.Classify(type, out var size));
		Assert.Equal(4L, size);

		type.PopulateFields([
			new StructFieldSymbol("A", TypeSymbol.Long),
			new StructFieldSymbol("B", TypeSymbol.Long),
			new StructFieldSymbol("C", TypeSymbol.Long)]);
		Assert.Equal(CopyKind.LargeCopy, context.Classification.Classify(type, out size));
		Assert.Equal(24L, size);
		Assert.False(context.Classification.IsResourceMove(type));
	}

	/// <summary>
	/// A negative nominal lookup is invalidated when a declaration appears. Cached
	/// selection indices always resolve against the currently registered type symbol.
	/// </summary>
	[Fact]
	public void NominalLookupTracksRegistrationAndReplacement()
	{
		var context = new BindingContext();
		Assert.Null(context.ResolveType("QueryNominal"));
		var first = new StructTypeSymbol("QueryNominal", []);
		context.StructTypes["QueryNominal"] = first;
		Assert.Same(first, context.ResolveType("QueryNominal"));

		var replacement = new StructTypeSymbol("QueryNominal", []);
		context.StructTypes["QueryNominal"] = replacement;
		Assert.Same(replacement, context.ResolveType("QueryNominal"));

		context.StructTypes.Remove("QueryNominal");
		Assert.Null(context.ResolveType("QueryNominal"));
	}
}
