using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Cvolo.Analysis;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Queries;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Tests.Queries;

public sealed partial class QuerySessionContractTests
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
		var packageKey = new QueryInput<CompilationPackageInput>(CompilationSession.PackageKeyName(packages[0], 0));
		Assert.True(session.CapturedInputs.TryRead(packageKey, out _));
		Assert.True(session.CapturedInputs.TryRead(CompilationSession.TargetKey, out _));
		Assert.True(session.CapturedInputs.TryRead(CompilationSession.ModuleClosureKey, out var originalClosure));
		Assert.True(session.CapturedInputs.TryRead(CompilationSession.SourceKeysKey, out var originalSourceKeys));
		Assert.True(session.CapturedInputs.TryRead(CompilationSession.PackageKeysKey, out var originalPackageKeys));
		var packageKeyNames = (ImmutableArray<string>)originalPackageKeys.Value!;
		var sourceKeyNames = (ImmutableArray<string>)originalSourceKeys.Value!;
		Assert.Contains(CompilationSession.PackageKeyName(packages[0], 0), packageKeyNames);
		Assert.Equal(sources.Length, sourceKeyNames.Length);
		Assert.Contains(sourceKeyNames, key => key.StartsWith($"{CompilationSession.SourceKey.Name}:", StringComparison.Ordinal));
		Assert.True(session.CapturedInputs.TryRead(new QueryInput<object?>("custom.contract"), out var capturedAdditional));
		Assert.Equal("v1", capturedAdditional.Value);

		var firstKey = CompilationSession.SourceInputKey(sources[0].ArtifactPath);
		var secondKey = CompilationSession.SourceInputKey(sources[1].ArtifactPath);
		var changed = CompilationSession.Create(target, [sources[0], sources[1] with { Source = "int main() { return 1; }" }],
			packages, policy, previous: session,
			additionalInputs: new Dictionary<string, object?> { ["custom.contract"] = "v1" });
		Assert.NotSame(session.Snapshot, changed.Snapshot);
		Assert.True(session.CapturedInputs.TryRead(firstKey, out var oldFirst));
		Assert.True(changed.CapturedInputs.TryRead(firstKey, out var newFirst));
		Assert.Same(oldFirst.Stamp, newFirst.Stamp);
		Assert.True(session.CapturedInputs.TryRead(secondKey, out var oldSecond));
		Assert.True(changed.CapturedInputs.TryRead(secondKey, out var newSecond));
		Assert.NotSame(oldSecond.Stamp, newSecond.Stamp);
		Assert.True(changed.CapturedInputs.TryRead(CompilationSession.ModuleClosureKey, out var changedClosure));
		Assert.NotEqual(originalClosure.Value, changedClosure.Value);
		Assert.NotSame(originalClosure.Stamp, changedClosure.Stamp);
		Assert.True(changed.CapturedInputs.TryRead(CompilationSession.PolicyKey, out var unchangedPolicy));
		Assert.Same(capturedPolicy.Stamp, unchangedPolicy.Stamp);
		Assert.True(changed.CapturedInputs.TryRead(CompilationSession.TargetKey, out var unchangedTarget));
		Assert.True(session.CapturedInputs.TryRead(CompilationSession.TargetKey, out var originalTarget));
		Assert.Same(originalTarget.Stamp, unchangedTarget.Stamp);
		Assert.True(changed.CapturedInputs.TryRead(packageKey, out var unchangedPackage));
		Assert.True(session.CapturedInputs.TryRead(packageKey, out var originalPackage));
		Assert.Same(originalPackage.Stamp, unchangedPackage.Stamp);
		Assert.True(changed.CapturedInputs.TryRead(new QueryInput<object?>("custom.contract"), out var unchangedAdditional));
		Assert.Same(capturedAdditional.Stamp, unchangedAdditional.Stamp);
		Assert.Same(originalSourceKeys.Stamp, changed.CapturedInputs.Read(CompilationSession.SourceKeysKey).Stamp);
		changed.Dispose();

		using var reordered = CompilationSession.Create(target, [sources[1], sources[0]], packages, policy, previous: session);
		Assert.True(reordered.CapturedInputs.TryRead(firstKey, out var reorderedFirst));
		Assert.True(reordered.CapturedInputs.TryRead(secondKey, out var reorderedSecond));
		Assert.Same(oldFirst.Stamp, reorderedFirst.Stamp);
		Assert.Same(oldSecond.Stamp, reorderedSecond.Stamp);
		Assert.True(session.CapturedInputs.TryRead(CompilationSession.ModuleClosureKey, out var orderedClosure));
		Assert.NotEqual(orderedClosure.Value, reordered.CapturedInputs.Read(CompilationSession.ModuleClosureKey).Value);
	}

	[Fact]
	public void SessionRevisionChangesInvalidateManagedQueries()
	{
		var target = TargetContext.Create("x86_64-pc-linux-gnu", IntPtr.Size);
		var policy = new CompilationSessionPolicy(true, false, ["base"], ["system"]);
		var sources = new[]
		{
			new CompilationSourceInput("a.cvl", "a.cvl", "int A() { return 1; }", SourceOrigin.Project),
		};
		var packages = new[]
		{
			new CompilationPackageInput("sdk", "Acme", "1.0.0", "fingerprint-1", "api.cvl", "public int Value() { return 1; }", "{}"),
		};
		var domainProbe = new QueryDefinition<int, string>("session.domain.probe", (query, key) =>
		{
			_ = query.Read(CompilationSession.ModuleClosureKey);
			_ = query.Read(CompilationSession.PolicyKey);
			_ = query.Read(CompilationSession.SourceKeysKey);
			foreach (var packageKey in query.Read(CompilationSession.PackageKeysKey))
			{
				_ = query.Read(new QueryInput<CompilationPackageInput>(packageKey));
			}

			return query.Read(CompilationSession.TargetKey).Triple;
		}, revisionIndependent: true);
		using var original = CompilationSession.Create(target, sources, packages, policy);
		var originalSnapshot = original.Snapshot;
		Assert.Equal(target.Triple, originalSnapshot.Get(domainProbe, 0, TestContext.Current.CancellationToken));
		var originalComputations = originalSnapshot.Statistics.Computations;

		using var same = CompilationSession.Create(target, sources, packages, policy, previous: original);
		var sameSnapshot = same.Snapshot;
		Assert.Equal(target.Triple, sameSnapshot.Get(domainProbe, 0, TestContext.Current.CancellationToken));
		var sameFamily = sameSnapshot.GetFamilyStatistics("session.domain.probe");
		Assert.Equal(0, sameFamily.Computations);
		Assert.Equal(1, sameFamily.Reuses);

		var changedTarget = TargetContext.Create("aarch64-unknown-linux-gnu", 8);
		using var targetChanged = CompilationSession.Create(changedTarget, sources, packages, policy, previous: original);
		Assert.Equal(changedTarget.Triple, targetChanged.Snapshot.Get(domainProbe, 0, TestContext.Current.CancellationToken));
		Assert.True(targetChanged.Snapshot.GetFamilyStatistics("session.domain.probe").Computations > 0);

		using var sourceChanged = CompilationSession.Create(target, [sources[0] with { Source = "int A() { return 2; }" }], packages, policy, previous: original);
		Assert.Equal(target.Triple, sourceChanged.Snapshot.Get(domainProbe, 0, TestContext.Current.CancellationToken));
		Assert.True(sourceChanged.Snapshot.GetFamilyStatistics("session.domain.probe").Computations > 0);

		using var packageChanged = CompilationSession.Create(target, sources,
			[packages[0] with { ArtifactFingerprint = "fingerprint-2" }], policy, previous: original);
		Assert.Equal(target.Triple, packageChanged.Snapshot.Get(domainProbe, 0, TestContext.Current.CancellationToken));
		Assert.True(packageChanged.Snapshot.GetFamilyStatistics("session.domain.probe").Computations > 0);

		var changedPolicy = new CompilationSessionPolicy(true, true, ["base"], ["system"]);
		using var policyChanged = CompilationSession.Create(target, sources, packages, changedPolicy, previous: original);
		Assert.Equal(target.Triple, policyChanged.Snapshot.Get(domainProbe, 0, TestContext.Current.CancellationToken));
		Assert.True(policyChanged.Snapshot.GetFamilyStatistics("session.domain.probe").Computations > 0);
		Assert.True(originalComputations >= 1);
	}

	[Fact]
	public void StandaloneEntryPointsUseExplicitInputDomain()
	{
		var binder = new Binder();
		foreach (var key in new object[]
		{
			CompilationSession.TargetKey,
			CompilationSession.PolicyKey,
			CompilationSession.SourceKeysKey,
			CompilationSession.PackageKeysKey,
			CompilationSession.ModuleClosureKey,
		})
		{
			Assert.True(binder.Context.SemanticQueries.Inputs.TryRead(key, out _));
		}

		var context = new BindingContext();
		Assert.True(context.SemanticQueries.Inputs.TryRead(CompilationSession.TargetKey, out _));

		var target = TargetContext.Create("x86_64-pc-linux-gnu", 8);
		var layout = new TypeLayoutService(target);
		Assert.True(layout.SemanticQueries.Inputs.TryRead(CompilationSession.TargetKey, out var layoutTarget));
		var targetValue = Assert.IsType<CompilationTargetInput>(layoutTarget.Value);
		Assert.Equal(target.Triple, targetValue.Triple);
	}

	[Fact]
	public void ProductionSourcesNeverConstructAnEmptyInputSnapshot()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
		{
			directory = directory.Parent;
		}

		Assert.NotNull(directory);
		var sourceRoot = Path.Combine(directory!.FullName, "src");
		var pattern = EmptySnapshotConstruction;
		var offenders = new List<string>();
		foreach (var file in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
		{
			var relative = Path.GetRelativePath(sourceRoot, file);
			var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (segments.Any(segment => segment.StartsWith("Cvolo.Tests", StringComparison.Ordinal) || string.Equals(segment, "Tests", StringComparison.Ordinal)))
			{
				continue;
			}

			if (pattern.IsMatch(File.ReadAllText(file)))
			{
				offenders.Add(relative);
			}
		}

		Assert.Empty(offenders);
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

	/// <summary>
	/// A live pin defers bounded eviction and snapshot-owner graph release until the consumer
	/// releases every lease. Releasing is idempotent, new pins are rejected after disposal,
	/// and an unpinned disposed snapshot still recomputes transparently.
	/// </summary>
	[Fact]
	public void LivePinsDeferEvictionAndDisposalUntilConsumersRelease()
	{
		var query = new QueryDefinition<int, int>("pinned", (_, _) => 7);
		var snapshot = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(MaxRetainedEntries: 0));
		var first = snapshot.Pin();
		var second = snapshot.Pin();
		Assert.True(snapshot.IsPinned);
		Assert.Equal(7, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		Assert.Equal(1, snapshot.Statistics.Entries);
		Assert.Equal(0, snapshot.Statistics.Evictions);

		snapshot.Dispose();
		Assert.True(snapshot.IsDisposed);
		first.Dispose();
		Assert.True(snapshot.IsPinned);
		Assert.Equal(1, snapshot.Statistics.Entries);
		Assert.Equal(0, snapshot.Statistics.ReleasedEntries);
		Assert.Throws<ObjectDisposedException>(() => snapshot.Pin());

		second.Dispose();
		second.Dispose();
		Assert.False(snapshot.IsPinned);
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.Equal(1, snapshot.Statistics.ReleasedEntries);
		Assert.Equal(7, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
	}

	[Fact]
	public void ReleasingPinsEvictsOnlyAfterLastConsumerLeaves()
	{
		var query = new QueryDefinition<int, int>("pin-budget", (_, _) => 3);
		var snapshot = new QuerySnapshot(new QueryInputs(), limits: new QueryLimits(MaxRetainedEntries: 0));
		var first = snapshot.Pin();
		var second = snapshot.Pin();
		Assert.Equal(3, snapshot.Get(query, 0, TestContext.Current.CancellationToken));
		first.Dispose();
		Assert.Equal(1, snapshot.Statistics.Entries);
		Assert.Equal(0, snapshot.Statistics.Evictions);

		second.Dispose();
		Assert.Equal(0, snapshot.Statistics.Entries);
		Assert.Equal(1, snapshot.Statistics.Evictions);
		Assert.Equal(0, snapshot.Statistics.ReleasedEntries);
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
				var contract = fieldType.GetProperty("ReuseContract")!.GetValue(definition);
				Assert.NotNull(contract);
				var diagnosticsRevisionIndependent = (bool)fieldType.GetProperty("DiagnosticsRevisionIndependent")!.GetValue(definition)!;
				if (diagnosticsRevisionIndependent)
				{
					Assert.NotNull(contract.GetType().GetProperty("RemapDiagnostic")!.GetValue(contract));
				}
			}
		}

		Assert.True(families > 20);
	}

	[GeneratedRegex(@"new\s+QuerySnapshot\s*\(\s*new\s+QueryInputs\s*\(")]
	private static partial Regex EmptySnapshotConstruction { get; }
}


