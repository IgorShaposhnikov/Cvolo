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
}
