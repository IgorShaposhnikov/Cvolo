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

	/// <summary>
	/// The production lookup observes empty buckets and reattaches the current symbols.
	/// A later registration is visible even after a cached negative result.
	/// </summary>
	[Fact]
	public void LookupObservesPreviouslyEmptyBucket()
	{
		var context = new BindingContext();
		var resolver = new OverloadResolver(context);
		Assert.False(resolver.HasCandidates("Read"));
		var before = context.SemanticQueries.Statistics;
		Assert.False(resolver.HasCandidates("Read"));
		Assert.True(context.SemanticQueries.Statistics.Hits > before.Hits);

		var first = new FunctionSymbol("Read", TypeSymbol.Int, []);
		context.OverloadedFunctions["Read"] = [first];
		var computations = context.SemanticQueries.Statistics.Computations;
		var candidates = new List<FunctionSymbol>();
		resolver.GatherCandidates("Read", candidates);
		Assert.Same(first, Assert.Single(candidates));
		Assert.True(context.SemanticQueries.Statistics.Computations > computations);

		var replacement = new FunctionSymbol("Read", TypeSymbol.Long, []);
		context.OverloadedFunctions["Read"] = [replacement];
		candidates.Clear();
		resolver.GatherCandidates("Read", candidates);
		Assert.Same(replacement, Assert.Single(candidates));

		context.OverloadedFunctions.Remove("Read");
		Assert.False(resolver.HasCandidates("Read"));
	}

	/// <summary>
	/// Both named and enumerated member lookups observe new and removed buckets.
	/// Replacing a callable in an existing bucket always exposes its current symbol.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void MemberLookupTracksRegistrationAndRemoval(bool associated)
	{
		var context = new BindingContext();
		var owner = TypeSymbol.Int;
		var table = associated ? context.AssociatedFunctions : context.OverloadedFunctions;
		var name = owner.Name + ".QueryMember";
		FunctionSymbol Create()
		{
			return new FunctionSymbol(name, TypeSymbol.Int, associated
				? []
				: [new ParameterSymbol("this", new Cvolo.Analysis.Symbols.Structs.PointerTypeSymbol(owner, false))])
			{
				CallableKind = associated ? CallableKind.Associated : CallableKind.InstanceExtension
			};
		}

		IReadOnlyList<(string MemberName, FunctionSymbol Function)> Lookup(string? member)
		{
			return associated
				? context.GetAssociatedFunctionCandidates(owner, null, member)
				: context.GetExtensionMethodCandidates(owner, null, member);
		}

		Assert.Empty(Lookup("QueryMember"));
		Assert.Empty(Lookup(null));
		var first = Create();
		table[name] = [first];
		Assert.Same(first, Assert.Single(Lookup("QueryMember")).Function);
		Assert.Same(first, Assert.Single(Lookup(null)).Function);

		var replacement = Create();
		table[name] = [replacement];
		Assert.Same(replacement, Assert.Single(Lookup("QueryMember")).Function);
		Assert.Same(replacement, Assert.Single(Lookup(null)).Function);

		table.Remove(name);
		Assert.Empty(Lookup("QueryMember"));
		Assert.Empty(Lookup(null));
	}

	/// <summary>
	/// Replacing an overload with one of the same arity and types but a changed
	/// declaration-bound default must invalidate its lookup evidence.
	/// </summary>
	[Fact]
	public void LookupTracksChangedDefaultWithoutChangingArity()
	{
		var context = new BindingContext();
		var resolver = new OverloadResolver(context);
		FunctionSymbol Create(string value)
		{
			return new FunctionSymbol("Read", TypeSymbol.Int,
				[new ParameterSymbol("value", TypeSymbol.Int, new BoundDefaultArgument(BoundDefaultArgumentKind.Integer, "int", value))]);
		}

		context.OverloadedFunctions["Read"] = [Create("5")];
		var candidates = new List<FunctionSymbol>();
		resolver.GatherCandidates("Read", candidates);
		Assert.Equal("5", Assert.Single(candidates).Parameters[0].DefaultArgument!.Value);
		var before = context.SemanticQueries.GetFamilyStatistics("lookup.overload.visible");

		context.OverloadedFunctions["Read"] = [Create("7")];
		candidates.Clear();
		resolver.GatherCandidates("Read", candidates);
		Assert.Equal("7", Assert.Single(candidates).Parameters[0].DefaultArgument!.Value);
		Assert.True(context.SemanticQueries.GetFamilyStatistics("lookup.overload.visible").Computations > before.Computations);
	}

	/// <summary>
	/// Replacing a member without changing the nonempty bucket must invalidate
	/// its visible-candidate fact, including changed defaults and call contracts.
	/// </summary>
	[Fact]
	public void MemberBucketTracksChangedCallableEvidence()
	{
		var context = new BindingContext();
		var owner = TypeSymbol.Int;
		var name = owner.Name + ".QueryMember";

		FunctionSymbol Create(string value)
		{
			return new FunctionSymbol(name, TypeSymbol.Int, [new ParameterSymbol("value", TypeSymbol.Int,
				new BoundDefaultArgument(BoundDefaultArgumentKind.Integer, "int", value))])
			{
				CallableKind = CallableKind.Associated
			};
		}

		context.AssociatedFunctions[name] = [Create("5")];
		var first = Assert.Single(context.GetAssociatedFunctionCandidates(owner, null, "QueryMember"));
		Assert.Equal("5", first.Function.Parameters[0].DefaultArgument!.Value);
		var before = context.SemanticQueries.GetFamilyStatistics("lookup.member.visible");
		context.AssociatedFunctions[name] = [Create("7")];

		var next = Assert.Single(context.GetAssociatedFunctionCandidates(owner, null, "QueryMember"));
		Assert.Equal("7", next.Function.Parameters[0].DefaultArgument!.Value);
		Assert.True(context.SemanticQueries.GetFamilyStatistics("lookup.member.visible").Computations > before.Computations);
	}
}
