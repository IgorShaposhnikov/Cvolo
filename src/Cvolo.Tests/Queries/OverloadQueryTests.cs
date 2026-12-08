using Cvolo.Analysis;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Tests.Queries;

public sealed class OverloadQueryTests
{
	/// <summary>
	/// A previously missing or weaker overload cannot survive a change to the candidate set.
	/// Selection must return the current symbol, not a retained symbol from a prior call.
	/// </summary>
	[Fact]
	public void CandidateChangesInvalidateNegativeAndPositiveSelection()
	{
		var context = new BindingContext();
		var resolver = new OverloadResolver(context);
		var arguments = new[] { TypeSymbol.Int };
		Assert.Null(resolver.SelectBestCandidate([], arguments, 1, null, out var ambiguous));
		Assert.False(ambiguous);

		var wide = new FunctionSymbol("ReadLong", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Long)]);
		Assert.Same(wide, resolver.SelectBestCandidate([wide], arguments, 1, null, out ambiguous));
		Assert.False(ambiguous);

		var exact = new FunctionSymbol("ReadInt", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)]);
		Assert.Same(exact, resolver.SelectBestCandidate([wide, exact], arguments, 1, null, out ambiguous));
		Assert.False(ambiguous);

		var replacement = new FunctionSymbol("ReadInt", TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int)]);
		var before = context.SemanticQueries.Statistics;
		Assert.Same(replacement, resolver.SelectBestCandidate([wide, replacement], arguments, 1, null, out ambiguous));
		Assert.False(ambiguous);
		Assert.True(context.SemanticQueries.Statistics.Hits > before.Hits);

		Assert.Null(resolver.SelectBestCandidate([exact, replacement], arguments, 1, null, out ambiguous));
		Assert.True(ambiguous);
	}
}
