using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols.Collections;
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

	/// <summary>
	/// A cached member selection never retains the old payload type. Missing
	/// fields and changes to member order are evaluated from current evidence.
	/// </summary>
	[Fact]
	public void MemberSelectionTracksCurrentInventoryAndPayload()
	{
		var first = new QuerySnapshot(new QueryInputs());
		var original = new StructTypeSymbol("Value", [new StructFieldSymbol("A", TypeSymbol.Int)]);
		Assert.Same(TypeSymbol.Int, BodyFlowTypeQueries.GetMemberType(first, original, "A"));
		Assert.Null(BodyFlowTypeQueries.GetMemberType(first, original, "B"));

		var next = first.ApplyChanges(new QueryInputs());
		var replacement = new StructTypeSymbol("Value", [new StructFieldSymbol("A", TypeSymbol.Long)]);
		Assert.Same(TypeSymbol.Long, BodyFlowTypeQueries.GetMemberType(next, replacement, "A"));
		Assert.Null(BodyFlowTypeQueries.GetMemberType(next, replacement, "B"));
		Assert.Equal(2L, next.GetFamilyStatistics("body.flow.member-index").Reuses);

		replacement.PopulateFields([new StructFieldSymbol("B", TypeSymbol.Int), new StructFieldSymbol("A", TypeSymbol.Long)]);
		Assert.Same(TypeSymbol.Int, BodyFlowTypeQueries.GetMemberType(next, replacement, "B"));
		Assert.Same(TypeSymbol.Long, BodyFlowTypeQueries.GetMemberType(next, replacement, "A"));
		Assert.Null(BodyFlowTypeQueries.GetMemberType(first, original, "B"));
	}

	/// <summary>
	/// Tagged union queries distinguish raw union policy and reattach the
	/// current union rather than carrying a previous revision's declaration.
	/// </summary>
	[Fact]
	public void TaggedUnionTracksCurrentPolicy()
	{
		var first = new QuerySnapshot(new QueryInputs());
		var original = new UnionTypeSymbol("Choice", [new UnionFieldSymbol("A", TypeSymbol.Int, false)]);
		Assert.Same(original, BodyFlowTypeQueries.GetTaggedUnion(first, original));

		var next = first.ApplyChanges(new QueryInputs());
		var replacement = new UnionTypeSymbol("Choice", [new UnionFieldSymbol("A", TypeSymbol.Long, false)]);
		Assert.Same(replacement, BodyFlowTypeQueries.GetTaggedUnion(next, replacement));
		Assert.Equal(1L, next.GetFamilyStatistics("body.flow.tagged-union").Reuses);
		Assert.Same(TypeSymbol.Long, BodyFlowTypeQueries.GetMemberType(next, replacement, "A"));

		replacement.IsUnsafe = true;
		Assert.Null(BodyFlowTypeQueries.GetTaggedUnion(next, replacement));
		Assert.Same(original, BodyFlowTypeQueries.GetTaggedUnion(first, original));
	}

	/// <summary>
	/// Field projection reuse preserves current child types and observes added
	/// fields. An empty structure is not implicitly assigned by this rule.
	/// </summary>
	[Fact]
	public void AggregateFieldCoverageUsesCurrentChildTypes()
	{
		var first = new QuerySnapshot(new QueryInputs());
		var original = new StructTypeSymbol("Value", [new StructFieldSymbol("A", TypeSymbol.Int)]);
		Assert.True(BodyFlowTypeQueries.AreStructFieldsAssigned(first, original,
			(step, type) => step == ProjectionStep.Field("A") && type == TypeSymbol.Int));

		var next = first.ApplyChanges(new QueryInputs());
		var replacement = new StructTypeSymbol("Value", [new StructFieldSymbol("A", TypeSymbol.Long)]);
		Assert.True(BodyFlowTypeQueries.AreStructFieldsAssigned(next, replacement,
			(step, type) => step == ProjectionStep.Field("A") && type == TypeSymbol.Long));
		Assert.Equal(1L, next.GetFamilyStatistics("body.flow.aggregate-fields").Reuses);

		replacement.PopulateFields([new StructFieldSymbol("A", TypeSymbol.Long), new StructFieldSymbol("B", TypeSymbol.Int)]);
		Assert.False(BodyFlowTypeQueries.AreStructFieldsAssigned(next, replacement, (step, _) => step.Name == "A"));
		Assert.True(BodyFlowTypeQueries.AreStructFieldsAssigned(next, replacement, (_, _) => true));
		replacement.PopulateFields([]);
		Assert.False(BodyFlowTypeQueries.AreStructFieldsAssigned(next, replacement, (_, _) => true));
		Assert.True(BodyFlowTypeQueries.AreStructFieldsAssigned(first, original, (_, _) => true));
	}

	/// <summary>
	/// Array coverage retains the empty-array rule, current element type,
	/// projection order and short-circuit behavior.
	/// </summary>
	[Theory]
	[InlineData(0, 0, false)]
	[InlineData(2, 2, true)]
	[InlineData(3, 1, false)]
	public void ArrayCoverageUsesCurrentExtent(int extent, int assigned, bool expected)
	{
		var array = new ArrayTypeSymbol(TypeSymbol.Long, extent);
		var visited = 0;
		var result = BodyFlowTypeQueries.AreArrayElementsAssigned(array, (step, type) =>
		{
			Assert.Same(TypeSymbol.Long, type);
			Assert.Equal(ProjectionStep.FixedIndex(visited), step);
			visited++;
			return step.Index < assigned;
		});

		Assert.Equal(expected, result);
		Assert.Equal(Math.Min(extent, assigned + 1), visited);
	}
}
