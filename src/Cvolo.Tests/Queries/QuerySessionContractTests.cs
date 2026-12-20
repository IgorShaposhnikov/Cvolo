using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;
using Cvolo.Core.Layout;

namespace Cvolo.Tests.Queries;

public sealed class QuerySessionContractTests
{
	[Fact]
	public void ExplicitSessionCapturesEveryManagedInputDimension()
	{
		var target = TargetContext.Create("x86_64-pc-linux-gnu", IntPtr.Size);
		var policy = new CompilationSessionPolicy(true, false, ["base"], ["system"]);
		var sources = new[]
		{
			new CompilationSourceInput("a.cvl", "a.cvl", "int Add() { return 1; }", SourceOrigin.Project),
			new CompilationSourceInput("b.cvl", "b.cvl", "int main() { return 0; }", SourceOrigin.Project),
		};
		var packages = new[]
		{
			new CompilationPackageInput("sdk", "Acme", "1.0.0", "fingerprint", "api.cvl", "public int Value() { return 2; }", "{}"),
		};
		using var session = CompilationSession.Create(target, sources, packages, policy,
			additionalInputs: new Dictionary<string, object?> { ["custom.contract"] = "v1" });
		Assert.Equal(target.Triple, session.Target.Triple);
		Assert.Equal(2, session.SourceCount);
		Assert.Equal(1, session.PackageCount);
		Assert.True(session.CapturedInputs.TryRead(CompilationSession.PolicyKey, out var capturedPolicy));
		Assert.Equal(policy, capturedPolicy.Value);
		Assert.True(session.CapturedInputs.TryRead(new QueryInput<CompilationPackageInput>($"{CompilationSession.PackageKey.Name}:0"), out _));

		var changed = CompilationSession.Create(target, [sources[0], sources[1] with { Source = "int main() { return 1; }" }],
			packages, policy, previous: session);
		Assert.NotSame(session.Snapshot, changed.Snapshot);
		Assert.True(session.CapturedInputs.TryRead(new QueryInput<CompilationSourceInput>($"{CompilationSession.SourceKey.Name}:0"), out var oldFirst));
		Assert.True(changed.CapturedInputs.TryRead(new QueryInput<CompilationSourceInput>($"{CompilationSession.SourceKey.Name}:0"), out var newFirst));
		Assert.Same(oldFirst.Stamp, newFirst.Stamp);
		Assert.True(session.CapturedInputs.TryRead(new QueryInput<CompilationSourceInput>($"{CompilationSession.SourceKey.Name}:1"), out var oldSecond));
		Assert.True(changed.CapturedInputs.TryRead(new QueryInput<CompilationSourceInput>($"{CompilationSession.SourceKey.Name}:1"), out var newSecond));
		Assert.NotSame(oldSecond.Stamp, newSecond.Stamp);
		changed.Dispose();
	}

	[Fact]
	public void DisposingSnapshotReleasesRetainedEntriesWithoutCorruptingPublishedValue()
	{
		var query = new QueryDefinition<int, int>("dispose", (_, _) => 7);
		var snapshot = new QuerySnapshot(new QueryInputs());
		Assert.Equal(7, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, snapshot.Statistics.Entries);
		snapshot.Dispose();
		Assert.True(snapshot.IsDisposed);
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.True(snapshot.Statistics.ReleasedEntries >= 1);
		Assert.Equal(7, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
	}

	[Fact]
	public void RetainedByteBudgetEvictsCompleteGraphSafely()
	{
		var query = new QueryDefinition<int, int>("budget", (_, _) => 3);
		var snapshot = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(MaxRetainedEntries: 100, MaxRetainedBytes: 0));
		Assert.Equal(3, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.True(snapshot.Statistics.Evictions >= 1);
		Assert.Equal(3, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, snapshot.Statistics.Computations);
	}

	[Fact]
	public void ReuseContractValidationRejectionForcesFreshComputation()
	{
		var input = new QueryInput<int>("value");
		var computes = 0;
		var query = new QueryDefinition<int, int>("validated", (context, _) =>
		{
			computes++;
			return context.Read(input) + 1;
		}, revisionIndependent: true, reuseContract: new QueryReuseContract(Validate: (_, _) => false));
		var inputs = new QueryInputs().With(input, 4);
		var first = new QuerySnapshot(inputs);
		Assert.Equal(5, first.Get(query, 0, TestContext.Current.CancellationToken));
		var second = first.ApplyChanges(inputs);
		Assert.Equal(5, second.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, computes);
		Assert.Equal(0, second.Statistics.Reuses);
		Assert.True(second.Statistics.ValidationMisses >= 1);
	}

	[Fact]
	public void ReuseContractAcceptsImmutableValueAndRejectsAmbiguousRemap()
	{
		var input = new QueryInput<int>("value");
		var acceptedComputes = 0;
		var accepted = new QueryDefinition<int, int>("accepted", (context, _) =>
		{
			acceptedComputes++;
			return context.Read(input) * 2;
		}, revisionIndependent: true, reuseContract: new QueryReuseContract(Validate: (_, _) => true));
		var inputs = new QueryInputs().With(input, 6);
		var first = new QuerySnapshot(inputs);
		Assert.Equal(12, first.Get(accepted, 0, TestContext.Current.CancellationToken));
		var second = first.ApplyChanges(inputs);
		Assert.Equal(12, second.Get(accepted, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, acceptedComputes);
		Assert.Equal(1, second.Statistics.Reuses);

		var rejectedComputes = 0;
		var rejected = new QueryDefinition<int, int>("rejected", (context, _) =>
		{
			rejectedComputes++;
			return context.Read(input);
		}, revisionIndependent: true, reuseContract: new QueryReuseContract(Validate: (_, _) => throw new QueryReuseRejectedException("ambiguous")));
		var third = second.ApplyChanges(inputs);
		Assert.Equal(6, third.Get(rejected, 0, TestContext.Current.CancellationToken));
		var fourth = third.ApplyChanges(inputs);
		Assert.Equal(6, fourth.Get(rejected, 0, TestContext.Current.CancellationToken));
		Assert.Equal(2, rejectedComputes);
	}

	[Fact]
	public void EveryRevisionIndependentFamilyDeclaresAReuseContract()
	{
		var families = 0;
		foreach (var type in typeof(BindingContext).Assembly.GetTypes())
		{
			foreach (var field in type.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
			{
				var fieldType = field.FieldType;
				if (!fieldType.IsGenericType || fieldType.GetGenericTypeDefinition() != typeof(QueryDefinition<,>))
					continue;

				var definition = field.GetValue(null);
				Assert.NotNull(definition);
				if (!(bool)fieldType.GetProperty("RevisionIndependent")!.GetValue(definition)!)
					continue;

				families++;
				Assert.NotNull(fieldType.GetProperty("ReuseContract")!.GetValue(definition));
			}
		}

		Assert.True(families > 20);
	}
}


