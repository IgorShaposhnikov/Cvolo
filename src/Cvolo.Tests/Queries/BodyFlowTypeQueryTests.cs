using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Tests.Queries;

public sealed class BodyFlowTypeQueryTests
{
	/// <summary>
	/// An added enum variant changes coverage even when the declaration spelling
	/// and switch cases remain unchanged. The old snapshot stays coherent.
	/// </summary>
	[Fact]
	public void SwitchCoverageTracksVariantInventoryAndFlags()
	{
		var first = new QuerySnapshot(new QueryInputs());
		var original = new EnumTypeSymbol("Choice", [new("A", 0)], TypeSymbol.Int);
		Assert.True(BodyFlowTypeQueries.IsExhaustive(first, original, ["A"]));

		var next = first.ApplyChanges(new QueryInputs());
		var replacement = new EnumTypeSymbol("Choice", [new("A", 0)], TypeSymbol.Int);
		Assert.True(BodyFlowTypeQueries.IsExhaustive(next, replacement, ["A"]));
		Assert.Equal(1L, next.GetFamilyStatistics("body.flow.switch-exhaustiveness").Reuses);

		var expanded = new EnumTypeSymbol("Choice", [new("A", 0), new("B", 1)], TypeSymbol.Int);
		Assert.False(BodyFlowTypeQueries.IsExhaustive(next, expanded, ["A"]));
		Assert.True(BodyFlowTypeQueries.IsExhaustive(next, expanded, ["A", "B"]));
		expanded.IsFlags = true;
		Assert.False(BodyFlowTypeQueries.IsExhaustive(next, expanded, ["A", "B"]));
		Assert.True(BodyFlowTypeQueries.IsExhaustive(first, original, ["A"]));
	}
}
