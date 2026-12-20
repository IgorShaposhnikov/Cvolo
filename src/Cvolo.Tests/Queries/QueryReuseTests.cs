using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Tests.Queries;

public sealed class QueryReuseTests
{
	/// <summary>
	/// A staged producer can change its result while every observed dependency stamp stays
	/// identical. Full-result comparison must reject the stale ancestor value and recompute.
	/// </summary>
	[Fact]
	public void ChangedPreparedResultWithSameDependencyKeysForcesRecompute()
	{
		const string family = "prepared.changed-result";
		var input = new QueryInput<int>("prepared.changed-result.input");
		var definition = new QueryDefinition<string, int>(family, (query, key) =>
		{
			_ = query.Read(input);
			_ = key;
			return query.ReadPrepared<int>();
		}, revisionIndependent: true);
		var original = new QuerySnapshot(new QueryInputs().With(input, 1));
		IReadOnlyList<QueryDependency> reads;
		using (var capture = original.BeginReadCapture())
		{
			original.ObserveBindingInput(input, 1);
			reads = capture.Complete();
		}

		var first = original.GetPreparedResult(definition, "body", 10, QueryResultStatus.Success, reads, TestContext.Current.CancellationToken);
		Assert.Equal(10, first.Value);
		var unchanged = original.ApplyChanges(original.Inputs);
		var reused = unchanged.GetPreparedResult(definition, "body", 10, QueryResultStatus.Success, reads, TestContext.Current.CancellationToken);
		Assert.Equal(10, reused.Value);
		Assert.Equal(1, unchanged.GetFamilyStatistics(family).Reuses);
		Assert.Equal(0, unchanged.GetFamilyStatistics(family).Computations);

		var changed = original.ApplyChanges(original.Inputs);
		var recomputed = changed.GetPreparedResult(definition, "body", 20, QueryResultStatus.Success, reads, TestContext.Current.CancellationToken);
		Assert.Equal(20, recomputed.Value);
		Assert.Equal(QueryResultStatus.Success, recomputed.Status);
		Assert.Equal(0, changed.GetFamilyStatistics(family).Reuses);
		Assert.Equal(1, changed.GetFamilyStatistics(family).Computations);
		Assert.True(changed.Statistics.ValidationMisses >= 1);
		Assert.Equal(10, original.Get(definition, "body", TestContext.Current.CancellationToken));
	}

	/// <summary>
	/// An ambiguous or unavailable cross-universe remap is a reuse miss rather than a
	/// stale handle leak; both explicit rejection forms force a fresh computation.
	/// </summary>
	[Fact]
	public void CrossUniverseRemapFailureForcesFreshComputation()
	{
		var computes = 0;
		var definition = new QueryDefinition<int, string>("cross-universe.unmapped", (_, _) =>
		{
			computes++;
			return "value";
		}, revisionIndependent: true, reuseContract: new QueryReuseContract(Remap: (_, _) => null));
		var first = new QuerySnapshot(new QueryInputs());
		Assert.Equal("value", first.Get(definition, 0, TestContext.Current.CancellationToken));
		var second = first.ApplyChanges(new QueryInputs());
		Assert.Equal("value", second.Get(definition, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, computes);
		Assert.Equal(0, second.GetFamilyStatistics("cross-universe.unmapped").Reuses);
		Assert.Equal(1, second.GetFamilyStatistics("cross-universe.unmapped").Computations);
		Assert.True(second.Statistics.ValidationMisses >= 1);

		var ambiguousComputes = 0;
		var ambiguous = new QueryDefinition<int, string>("cross-universe.ambiguous", (_, _) =>
		{
			ambiguousComputes++;
			return "value";
		}, revisionIndependent: true,
			reuseContract: new QueryReuseContract(Remap: (_, _) => throw new QueryReuseRejectedException("ambiguous identity mapping")));
		var third = second.ApplyChanges(new QueryInputs());
		Assert.Equal("value", third.Get(ambiguous, 0, TestContext.Current.CancellationToken));
		var fourth = third.ApplyChanges(new QueryInputs());
		Assert.Equal("value", fourth.Get(ambiguous, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, ambiguousComputes);
		Assert.Equal(0, fourth.GetFamilyStatistics("cross-universe.ambiguous").Reuses);
		Assert.Equal(1, fourth.GetFamilyStatistics("cross-universe.ambiguous").Computations);
	}

	/// <summary>
	/// Even when two distinct results deliberately produce the same structural hash,
	/// evidence acceptance must fall through to complete value comparison.
	/// </summary>
	[Fact]
	public void DeliberateResultHashCollisionRequiresFullComparison()
	{
		const long leftValue = 0x1_0000_0000L;
		const long rightValue = 1L;
		var left = new CollidingValue(leftValue);
		var right = new CollidingValue(rightValue);
		Assert.Equal(0, left.GetHashCode());
		Assert.Equal(0, right.GetHashCode());
		Assert.NotEqual(leftValue, rightValue);
		Assert.Equal(QueryValueComparer.GetHashCode(left), QueryValueComparer.GetHashCode(right));
		Assert.False(QueryValueComparer.ValuesEqual(left, right));

		var evidence = QueryResultEvidence.Create(left);
		Assert.True(evidence.Matches(new CollidingValue(leftValue)));
		Assert.False(evidence.Matches(right));
	}

	/// <summary>
	/// Results that retain source origins, query handles or nested origin objects cannot be
	/// reused as immutable values and force fresh computation on every revision.
	/// </summary>
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void LeakedSessionHandlesAndOriginsRejectReuse(int shape)
	{
		var definition = new QueryDefinition<int, object>("leaked.result", (_, _) => shape switch
		{
			0 => new TextSpan(1, 1),
			1 => new QueryInput<int>("leaked.handle"),
			_ => new object[] { new TextSpan(1, 1) },
		}, revisionIndependent: true);
		var first = new QuerySnapshot(new QueryInputs());
		Assert.NotNull(first.Get(definition, 0, TestContext.Current.CancellationToken));
		var second = first.ApplyChanges(new QueryInputs());
		Assert.NotNull(second.Get(definition, 0, TestContext.Current.CancellationToken));
		Assert.Equal(0, second.GetFamilyStatistics("leaked.result").Reuses);
		Assert.Equal(1, second.GetFamilyStatistics("leaked.result").Computations);
		Assert.True(second.Statistics.ValidationMisses >= 1);
	}

	/// <summary>
	/// A diagnostic-bearing family remaps cached source origins to the current snapshot.
	/// If the current origin mapping is unavailable, reuse is rejected and the diagnostic is
	/// recomputed in the current universe.
	/// </summary>
	[Fact]
	public void DiagnosticsOriginsAreRemappedOrReuseIsRejected()
	{
		const string family = "diagnostic.remap";
		var file = new QueryInput<string>("diagnostic.remap.file");
		var origin = new QueryInput<TextSpan>("diagnostic.remap.origin");
		var contract = new QueryReuseContract(RemapDiagnostic: (snapshot, _, diagnostic) =>
		{
			if (!snapshot.Inputs.TryRead(file, out var fileEntry) || !snapshot.Inputs.TryRead(origin, out var originEntry))
				return null;

			return diagnostic with
			{
				FilePath = (string)fileEntry.Value!,
				Span = (TextSpan)originEntry.Value!,
			};
		});
		var reports = 0;
		var definition = new QueryDefinition<int, bool>(family, (query, _) =>
		{
			reports++;
			query.Report(new QueryDiagnostic("old.cvl", new TextSpan(1, 2), "CVL1200", "Moved diagnostic.", DiagnosticSeverity.Error));
			query.SetStatus(QueryResultStatus.SemanticError);
			return false;
		}, revisionIndependent: true, diagnosticsRevisionIndependent: true, reuseContract: contract);
		var inputs = new QueryInputs().With(file, "old.cvl").With(origin, new TextSpan(1, 2));
		var first = new QuerySnapshot(inputs);
		var firstResult = first.GetResult(definition, 0, TestContext.Current.CancellationToken);
		Assert.Equal(QueryResultStatus.SemanticError, firstResult.Status);
		Assert.Equal("old.cvl", Assert.Single(firstResult.Diagnostics).FilePath);

		var movedInputs = inputs.With(file, "new.cvl").With(origin, new TextSpan(10, 4));
		var second = first.ApplyChanges(movedInputs);
		var moved = second.GetResult(definition, 0, TestContext.Current.CancellationToken);
		Assert.Equal(QueryResultStatus.SemanticError, moved.Status);
		var movedDiagnostic = Assert.Single(moved.Diagnostics);
		Assert.Equal("new.cvl", movedDiagnostic.FilePath);
		Assert.Equal(new TextSpan(10, 4), movedDiagnostic.Span);
		Assert.Equal("CVL1200", movedDiagnostic.Id);
		Assert.Equal(1, second.GetFamilyStatistics(family).Reuses);
		Assert.Equal(0, second.GetFamilyStatistics(family).Computations);
		Assert.Equal(1, reports);

		var missing = first.ApplyChanges(new QueryInputs());
		var fallback = missing.GetResult(definition, 0, TestContext.Current.CancellationToken);
		Assert.Equal(QueryResultStatus.SemanticError, fallback.Status);
		Assert.Equal("old.cvl", Assert.Single(fallback.Diagnostics).FilePath);
		Assert.Equal(0, missing.GetFamilyStatistics(family).Reuses);
		Assert.Equal(1, missing.GetFamilyStatistics(family).Computations);
		Assert.True(missing.Statistics.ValidationMisses >= 1);
		Assert.Equal(2, reports);
	}

	/// <summary>
	/// Full-result equality covers values elementwise, status and every diagnostic. Evidence
	/// compares complete values rather than collection or reference identity.
	/// </summary>
	[Fact]
	public void FullResultEqualityComparesValueStatusAndDiagnostics()
	{
		var firstValue = new[] { 1, 2 };
		var equalValue = new[] { 1, 2 };
		var differentValue = new[] { 1, 3 };
		Assert.True(QueryValueComparer.ValuesEqual(firstValue, equalValue));
		Assert.False(QueryValueComparer.ValuesEqual(firstValue, differentValue));

		var diagnostic = new QueryDiagnostic("A.cvl", new TextSpan(1, 2), "CVL1200", "Message.", DiagnosticSeverity.Error);
		var movedDiagnostic = diagnostic with { FilePath = "B.cvl" };
		Assert.True(QueryResultEquality.AreEqual(firstValue, QueryResultStatus.Success, Array.Empty<QueryDiagnostic>(),
			equalValue, QueryResultStatus.Success, Array.Empty<QueryDiagnostic>()));
		Assert.False(QueryResultEquality.AreEqual(firstValue, QueryResultStatus.Success, Array.Empty<QueryDiagnostic>(),
			equalValue, QueryResultStatus.SemanticError, Array.Empty<QueryDiagnostic>()));
		Assert.False(QueryResultEquality.AreEqual(firstValue, QueryResultStatus.Success, [diagnostic],
			equalValue, QueryResultStatus.Success, [movedDiagnostic]));
		Assert.True(QueryResultEquality.AreEqual(firstValue, QueryResultStatus.Success, [diagnostic],
			equalValue, QueryResultStatus.Success, [diagnostic with { }]));

		var evidence = QueryResultEvidence.Create(firstValue);
		Assert.True(evidence.Matches(equalValue));
		Assert.False(evidence.Matches(differentValue));
	}

	private sealed class CollidingValue(long value)
	{
		public long Value { get; } = value;

		public override bool Equals(object? obj)
		{
			return obj is CollidingValue;
		}

		public override int GetHashCode()
		{
			return 0;
		}
	}
}
