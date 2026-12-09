using Cvolo.Analysis;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Queries;

public sealed class GlobalLookupQueryTests
{
	/// <summary>
	/// Global lookup records negative evidence and attaches the current symbol
	/// even when a previously selected spelling is reused across revisions.
	/// </summary>
	[Fact]
	public void GlobalLookupTracksRegistrationRemovalAndReplacement()
	{
		var context = new BindingContext();
		Assert.Null(context.ResolveGlobalReference("value", out var ambiguous));
		Assert.Null(ambiguous);

		var first = new VariableSymbol("value", TypeSymbol.Int, false);
		context.GlobalsByShortName["value"] = [first];
		Assert.Same(first, context.ResolveGlobalReference("value", out ambiguous));
		Assert.Null(ambiguous);

		var next = new BindingContext(context.SemanticQueries.ApplyChanges(new Cvolo.Analysis.Queries.QueryInputs()));
		var replacement = new VariableSymbol("value", TypeSymbol.Long, false);
		next.GlobalsByShortName["value"] = [replacement];
		Assert.Same(replacement, next.ResolveGlobalReference("value", out ambiguous));
		Assert.Null(ambiguous);
		Assert.True(next.SemanticQueries.GetFamilyStatistics("lookup.global.visible").Reuses > 0);

		next.GlobalsByQualifiedName["value"] = first;
		Assert.Same(first, next.ResolveGlobalReference("value", out ambiguous));
		next.GlobalsByQualifiedName.Remove("value");
		next.GlobalsByShortName.Remove("value");
		Assert.Null(next.ResolveGlobalReference("value", out ambiguous));
		Assert.Null(ambiguous);
		Assert.Same(first, context.ResolveGlobalReference("value", out _));
	}

	/// <summary>
	/// Qualified lookup observes absent and competing paths and returns the
	/// current universe's symbol after validated ancestor reuse.
	/// </summary>
	[Fact]
	public void QualifiedGlobalLookupTracksCompetingPathsAcrossRevisions()
	{
		var context = new BindingContext { CurrentNamespace = "Local" };
		Assert.Null(context.ResolveQualifiedGlobal("Native", "value"));

		var first = new VariableSymbol("value", TypeSymbol.Int, false) { DeclaringNamespace = "Native" };
		context.GlobalsByQualifiedName["Native.value"] = first;
		Assert.Same(first, context.ResolveQualifiedGlobal("Native", "value"));

		var next = new BindingContext(context.SemanticQueries.ApplyChanges(new Cvolo.Analysis.Queries.QueryInputs())) { CurrentNamespace = "Local" };
		var replacement = new VariableSymbol("value", TypeSymbol.Long, false) { DeclaringNamespace = "Native" };
		next.GlobalsByQualifiedName["Native.value"] = replacement;
		Assert.Same(replacement, next.ResolveQualifiedGlobal("Native", "value"));
		Assert.True(next.SemanticQueries.GetFamilyStatistics("lookup.global.qualified").Reuses > 0);

		var competing = new VariableSymbol("value", TypeSymbol.Int, false) { DeclaringNamespace = "Local.Native" };
		next.GlobalsByQualifiedName["Local.Native.value"] = competing;
		Assert.Null(next.ResolveQualifiedGlobal("Native", "value"));
		next.GlobalsByQualifiedName.Remove("Native.value");
		Assert.Same(competing, next.ResolveQualifiedGlobal("Native", "value"));
		next.GlobalsByQualifiedName.Remove("Local.Native.value");
		Assert.Null(next.ResolveQualifiedGlobal("Native", "value"));
		Assert.Same(first, context.ResolveQualifiedGlobal("Native", "value"));
	}
}
