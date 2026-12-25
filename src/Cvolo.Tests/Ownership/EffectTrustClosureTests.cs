using System.Collections.Immutable;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.MIR;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Verifies implementation-bound effect subjects, transitive dependency
/// closure edges, cyclic proof validation, and conservative baseline limits.
/// </summary>
public sealed class EffectTrustClosureTests
{
	[Fact]
	public void EffectSubjectIncludesActualImplementationRevisionAndSignature()
	{
		var context = EffectTestFixture.Context();
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context);
		var record = Record(summary);
		Assert.True(MirCallEffects.TryBindPackageSummary(record, context, out var evidence));
		Assert.Equal("TestLibrary.Callable", evidence.Subject.ImplementationId);
		Assert.Equal("revision-1", evidence.Subject.Revision);
		Assert.Equal("int(int)", evidence.Subject.EffectiveSignature);

		var changedRevision = EffectTestFixture.Context(EffectTestFixture.Subject(revision: "revision-2"));
		Assert.False(MirCallEffects.TryBindPackageSummary(record, changedRevision, out _));
		var changedSignature = EffectTestFixture.Context(EffectTestFixture.Subject(signature: "long(int)"));
		Assert.False(MirCallEffects.TryBindPackageSummary(record, changedSignature, out _));
	}

	[Fact]
	public void TransitiveDependencyClosureRequiresAllBindings()
	{
		var transitive = new EffectDependencyRecord("Transitive", "1.0.0", EffectTestFixture.DigestA,
			EffectTestFixture.DigestB, EffectTestFixture.TargetTriple, EffectTestFixture.PointerBytes,
			"transitive-1", EffectTrustEvidence.CurrentSchemaRevision);
		var dependency = EffectTestFixture.Dependency("Dependency", "1.0.0");
		var missingEdge = new EffectDependencyEdge("Dependency.guarantee", "Transitive@1.0.0",
			transitive.ClosureKey, "preserve:parameter0");
		var incomplete = EffectTrustClosure.Validate(EffectTestFixture.Subject(),
			[dependency with { DependencyEdges = [missingEdge] }]);
		Assert.False(incomplete.IsValid);

		var completeDependency = dependency with { DependencyEdges = [missingEdge] };
		var rootEdge = new EffectDependencyEdge("TestLibrary.Callable.guarantee", "Dependency@1.0.0",
			completeDependency.ImplementationRevision, "transitive-effects");
		var complete = EffectTrustClosure.Validate(EffectTestFixture.Subject(),
			[completeDependency, transitive], [rootEdge]);
		Assert.True(complete.IsValid, string.Join(Environment.NewLine, complete.Errors));
	}

	[Fact]
	public void RecursiveDependencyRequiresClosedProof()
	{
		var first = new EffectDependencyRecord("First", "1.0.0", EffectTestFixture.DigestA,
			EffectTestFixture.DigestB, EffectTestFixture.TargetTriple, EffectTestFixture.PointerBytes,
			"first-1", EffectTrustEvidence.CurrentSchemaRevision);
		var second = new EffectDependencyRecord("Second", "1.0.0", EffectTestFixture.DigestA,
			EffectTestFixture.DigestB, EffectTestFixture.TargetTriple, EffectTestFixture.PointerBytes,
			"second-1", EffectTrustEvidence.CurrentSchemaRevision);
		var closedFirst = first with
		{
			DependencyEdges = [new EffectDependencyEdge("First.guarantee", "Second@1.0.0", second.ImplementationRevision, "required")],
		};
		var closedSecond = second with
		{
			DependencyEdges = [new EffectDependencyEdge("Second.guarantee", "First@1.0.0", first.ImplementationRevision, "required")],
		};
		var closed = EffectTrustClosure.Validate(EffectTestFixture.Subject(), [closedFirst, closedSecond],
			[new EffectDependencyEdge("TestLibrary.Callable.guarantee", "First@1.0.0", closedFirst.ImplementationRevision, "root")]);
		Assert.True(closed.IsValid, string.Join(Environment.NewLine, closed.Errors));

		var openSecond = closedSecond with
		{
			DependencyEdges = [new EffectDependencyEdge("Second.guarantee", "First@1.0.0", string.Empty, "required")],
		};
		var open = EffectTrustClosure.Validate(EffectTestFixture.Subject(), [closedFirst, openSecond],
			[new EffectDependencyEdge("TestLibrary.Callable.guarantee", "First@1.0.0", closedFirst.ImplementationRevision, "root")]);
		Assert.False(open.IsValid);
	}

	[Fact]
	public void IdenticalHashWithDifferentResolvedDependencyRejected()
	{
		var resolved = new EffectDependencyRecord("Transitive", "1.0.0", EffectTestFixture.DigestA,
			EffectTestFixture.DigestB, EffectTestFixture.TargetTriple, EffectTestFixture.PointerBytes,
			"transitive-1", EffectTrustEvidence.CurrentSchemaRevision);
		var baseDependency = EffectTestFixture.Dependency("Dependency", "1.0.0");
		var left = baseDependency with
		{
			DependencyEdges = [new EffectDependencyEdge("Dependency.guarantee", "Transitive@1.0.0",
				resolved.ImplementationRevision, "required")],
		};
		var right = baseDependency with
		{
			DependencyEdges = [new EffectDependencyEdge("Dependency.guarantee", "Transitive@1.0.0",
				"transitive-2", "required")],
		};
		Assert.Equal(left.ArchiveFingerprint, right.ArchiveFingerprint);
		Assert.Equal(left.BitcodeFingerprint, right.BitcodeFingerprint);
		Assert.NotEqual(left.ClosureKey, right.ClosureKey);

		var context = EffectTestFixture.Context(dependencies: [left]);
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context);
		var record = Record(summary, [right]);
		Assert.False(MirCallEffects.TryBindPackageSummary(record, context, out _));
	}

	[Fact]
	public void ConservativeBaselineDoesNotGrantUnprovedGuarantee()
	{
		var context = EffectTestFixture.Context();
		var summary = MirCallEffects.CreateConservativeExternalSummary(
			context.ExpectedSubject, context, EffectTrustAuthority.ApprovedLanguageBoundary);
		Assert.True(summary.MayEffects.ContainsUnknown);
		Assert.False(summary.OutcomeCoverage.IsExhaustive);
		Assert.All(summary.Outcomes.Values, facts =>
		{
			Assert.Empty(facts.GuaranteedPostconditions);
			Assert.Empty(facts.OwnerTransfers.Transfers);
		});
		var conservative = MirCallEffects.ValidateEffectSummary(summary, context, requireExactCoverage: false);
		Assert.True(conservative.IsValid, string.Join(Environment.NewLine, conservative.Errors));
		Assert.False(conservative.Partition.ProvesNoReturn);
		Assert.False(MirCallEffects.ValidateEffectSummary(summary, context).IsValid);
	}

	private static PackageEffectSummaryTrustRecord Record(EffectSummary summary,
		ImmutableArray<EffectDependencyRecord>? dependencies = null,
		ImmutableArray<EffectDependencyEdge>? rootEdges = null)
	{
		return new PackageEffectSummaryTrustRecord(
			summary.Trust.RecordVersion,
			summary.Subject.ImplementationId,
			summary.Subject.Revision,
			summary.Subject.EffectiveSignature,
			summary.Trust.Artifact,
			summary.Trust.AbiRevision,
			summary.Trust.EffectSchemaRevision,
			summary.Trust.SemanticPolicyRevision,
			summary.Trust.Authority.ToString(),
			summary.Trust.ProofDigest,
			summary.OutcomeCoverage.IsExhaustive,
			summary.Outcomes.Keys.Select(key => key.ToString()).ToImmutableArray(),
			dependencies ?? summary.Trust.Dependencies.ToImmutableArray())
		{
			RootEdges = rootEdges ?? [],
		};
	}
}
