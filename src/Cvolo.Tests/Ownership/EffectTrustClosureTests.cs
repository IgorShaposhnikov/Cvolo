using System.Collections.Immutable;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;
using Xunit;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Verifies implementation-bound effect subjects, transitive dependency
/// closure edges, cyclic proof validation, and conservative baseline limits.
/// </summary>
public sealed class EffectTrustClosureTests : CompilerTestBase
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
	public void LocalBodyEffectChangeWithUnchangedSignatureInvalidatesProof()
	{
		var implementation = EffectImplementationIdentity.LocalVerifiedBody("TestLibrary.Callable", "revision-1",
			"deps-1", EffectTestFixture.TargetTriple + "/" + EffectTestFixture.PointerBytes, "abi-rev:2");
		var subject = EffectTestFixture.Subject() with
		{
			Implementation = implementation,
			TargetKey = EffectTestFixture.TargetTriple + "/" + EffectTestFixture.PointerBytes,
			AbiPlanIdentity = "abi-rev:" + EffectTestFixture.AbiRevision,
			SemanticPolicyRevision = EffectTestFixture.PolicyRevision,
			EffectSchemaRevision = EffectTrustEvidence.CurrentSchemaRevision,
			TrustAuthorityIdentity = EffectTrustAuthority.LocalVerifiedBody.ToString(),
		};
		var context = EffectTestFixture.Context(subject);
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context);
		var precise = EffectBoundaryResolver.ResolveBoundaryContract(summary, context, preciseRequested: true, permitConservativeBaseline: false);
		Assert.True(precise.Accepted, string.Join("; ", precise.Errors));
		Assert.True(precise.IsPrecise);
		Assert.Equal(summary.Subject.EffectiveSignature, EffectTestFixture.Subject().EffectiveSignature);

		var changedImplementation = EffectImplementationIdentity.LocalVerifiedBody("TestLibrary.Callable", "revision-2",
			"deps-2", EffectTestFixture.TargetTriple + "/" + EffectTestFixture.PointerBytes, "abi-rev:2");
		var changedSubject = subject with { Revision = "revision-2", Implementation = changedImplementation };
		var changedContext = EffectTestFixture.Context(changedSubject);
		var stale = EffectBoundaryResolver.ResolveBoundaryContract(summary, changedContext, preciseRequested: true, permitConservativeBaseline: false);
		Assert.False(stale.Accepted);
		var baseline = EffectBoundaryResolver.ResolveBoundaryContract(summary, changedContext, preciseRequested: true);
		Assert.True(baseline.Accepted);
		Assert.True(baseline.UsedConservativeBaseline);
		Assert.False(baseline.IsPrecise);
		var keys = EffectBoundaryResolver.BuildDependencyKeys(summary, context);
		Assert.NotEqual(keys.Single(key => key.Scope == "subject").Revision, changedSubject.Revision);
	}

	[Fact]
	public void ImportedArtifactAAndBSameSignatureCannotReuseSummary()
	{
		var artifactA = EffectTestFixture.Artifact("ProducerA", "1.0.0", EffectTestFixture.DigestA, EffectTestFixture.DigestB);
		var artifactB = EffectTestFixture.Artifact("ProducerB", "1.0.0", EffectTestFixture.DigestA, EffectTestFixture.DigestB);
		var subject = EffectTestFixture.Subject() with
		{
			Implementation = EffectImplementationIdentity.ImportedArtifact("TestLibrary.Callable", "revision-1",
				"ProducerA", "x86_64-slice", "TestLibrary.Callable", EffectTestFixture.DigestB,
				EffectTestFixture.TargetTriple + "/" + EffectTestFixture.PointerBytes, "abi-rev:2"),
			TargetKey = EffectTestFixture.TargetTriple + "/" + EffectTestFixture.PointerBytes,
			AbiPlanIdentity = "abi-rev:" + EffectTestFixture.AbiRevision,
			SemanticPolicyRevision = EffectTestFixture.PolicyRevision,
			EffectSchemaRevision = EffectTrustEvidence.CurrentSchemaRevision,
			TrustAuthorityIdentity = EffectTrustAuthority.VerifiedCompilerPackageMetadata.ToString(),
		};
		var contextA = EffectTestFixture.Context(subject, artifactA);
		var summaryA = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], contextA,
			authority: EffectTrustAuthority.VerifiedCompilerPackageMetadata);
		var recordA = Record(summaryA);
		Assert.True(MirCallEffects.TryBindPackageSummary(recordA, contextA, out _));
		var contextB = EffectTestFixture.Context(subject, artifactB);
		Assert.False(MirCallEffects.TryBindPackageSummary(recordA, contextB, out _));
		var resolved = EffectBoundaryResolver.ResolveBoundaryContract(summaryA, contextB, preciseRequested: true, permitConservativeBaseline: false);
		Assert.False(resolved.Accepted);
		Assert.NotEqual(contextA.ExpectedArtifact.ArchiveFingerprint, contextB.ExpectedArtifact.PackageId);
	}

	[Fact]
	public void WrongTargetOrSchemaCannotProducePreciseProof()
	{
		var context = EffectTestFixture.Context();
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context);
		var wrongTarget = EffectTestFixture.Context() with { TargetTriple = "aarch64-unknown-linux-gnu" };
		var targetResult = EffectBoundaryResolver.ResolveBoundaryContract(summary, wrongTarget, preciseRequested: true, permitConservativeBaseline: false);
		Assert.False(targetResult.Accepted);
		var wrongSchema = context with { SemanticPolicyRevision = "effect.policy.v2" };
		var schemaResult = EffectBoundaryResolver.ResolveBoundaryContract(summary, wrongSchema, preciseRequested: true, permitConservativeBaseline: false);
		Assert.False(schemaResult.Accepted);
		var record = Record(summary) with { EffectSchemaRevision = 999 };
		Assert.False(record.IsClosed);
	}

	[Fact]
	public void CorrectDigestWithUntrustedSummaryRejected()
	{
		var context = EffectTestFixture.Context();
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context,
			authority: EffectTrustAuthority.ExplicitUnsafeContract);
		var result = EffectBoundaryResolver.ResolveBoundaryContract(summary, context, preciseRequested: true, permitConservativeBaseline: false);
		Assert.False(result.Accepted);
		Assert.Contains(result.Errors, error => error.Contains("authority", StringComparison.OrdinalIgnoreCase));
		var record = Record(summary) with { TrustAuthority = EffectTrustAuthority.Unverified.ToString() };
		Assert.False(record.IsClosed);
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "package"));
		Assert.False(EffectTrustPolicy.CanGrantThreadAuthorization(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "package"));
		Assert.False(EffectTrustPolicy.CanGrantSharedBorrow(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "package"));
	}

	[Fact]
	public void UnknownIndirectCallbackRemainsConservative()
	{
		var context = EffectTestFixture.Context();
		var unknownCallback = new CallbackEffectContract(null, OriginSet.Unknown, EffectSet.Of(new Unknown(OriginSet.Unknown)), true, false, false);
		var summary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context,
			callbacks: [unknownCallback], callbackComplete: false);
		var result = EffectBoundaryResolver.ResolveBoundaryContract(summary, context, preciseRequested: true);
		Assert.True(result.Accepted);
		Assert.True(result.UsedConservativeBaseline);
		Assert.False(result.IsPrecise);
		Assert.True(result.Summary!.MayEffects.ContainsUnknown);
		Assert.Equal(ThreadAuthorizationOutcome.NotEstablished, result.Summary.ThreadAuthorization.Outcome);
		Assert.All(result.Summary.Outcomes.Values, facts => Assert.Empty(facts.GuaranteedPostconditions));
		Assert.All(result.Summary.Outcomes.Values, facts => Assert.Empty(facts.RetentionDependencies.Dependencies));
	}

	[Fact]
	public void KnownNonEscapingDelegateBaselinePreserved()
	{
		var context = EffectTestFixture.Context();
		var result = EffectBoundaryResolver.ResolveBoundaryContract(null, context, preciseRequested: true);
		Assert.True(result.Accepted);
		Assert.True(result.UsedConservativeBaseline);
		Assert.False(result.IsPrecise);
		Assert.Contains("preserve-parameter:0:frozen-non-escaping-delegate", result.BaselineGuarantees);
		Assert.False(EffectBaselineFacts.Current.GrantsNoAlias);
		Assert.False(EffectBaselineFacts.Current.GrantsThreadAuthorization);
		Assert.False(EffectBaselineFacts.Current.GrantsSharedBorrow);
		Assert.All(result.Summary!.Outcomes.Values, facts => Assert.Empty(facts.GuaranteedPostconditions));
		Assert.All(result.Summary.Outcomes.Values, facts => Assert.Empty(facts.RetentionDependencies.Dependencies));
		var rejected = EffectBoundaryResolver.ResolveBoundaryContract(null, context, preciseRequested: true, permitConservativeBaseline: false);
		Assert.False(rejected.Accepted);
	}

	[Fact]
	public void FinalLinkReplacementRecomputesOrRejectsProof()
	{
		var dependency = EffectTestFixture.Dependency("Dependency", "1.0.0", "dep-revision-1");
		var replacement = EffectTestFixture.Dependency("Dependency", "1.0.0", "dep-revision-2");
		var assumption = new EffectGuaranteeAssumption("TestLibrary.Callable.guarantee", "TestLibrary.Callable@revision-1",
			[new EffectDependencyEdge("TestLibrary.Callable.guarantee", "Dependency@1.0.0", dependency.ClosureKey, "transitive-effects")],
			[dependency], []);
		var valid = EffectLinkReconciler.Reconcile([assumption], [dependency], []);
		Assert.True(valid.IsValid, string.Join(Environment.NewLine, valid.Errors));
		Assert.Equal(["TestLibrary.Callable.guarantee"], valid.PreservedGuarantees);

		var replaced = EffectLinkReconciler.Reconcile([assumption], [replacement], []);
		Assert.False(replaced.IsValid);
		Assert.Equal(["TestLibrary.Callable.guarantee"], replaced.InvalidatedGuarantees);
		Assert.NotEqual(dependency.ClosureKey, replacement.ClosureKey);

		var recomputed = assumption with
		{
			Edges = [new EffectDependencyEdge("TestLibrary.Callable.guarantee", "Dependency@1.0.0", replacement.ClosureKey, "transitive-effects")],
			RequiredDependencies = [replacement],
		};
		var revalidated = EffectLinkReconciler.Reconcile([recomputed], [replacement], []);
		Assert.True(revalidated.IsValid, string.Join(Environment.NewLine, revalidated.Errors));
		Assert.Equal(["TestLibrary.Callable.guarantee"], revalidated.PreservedGuarantees);
	}

	[Fact]
	public void PostCleanupInvalidGraphRejectedBeforeEmission()
	{
		var (graph, effects, target) = LowerWithEffects("DefiniteAssignment/BoundCallEffects.cvl", "Calculate");
		var invalid = graph with { GraphState = MirGraphState.StructurallyValid };
		Assert.False(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(invalid, effects, target, out _));
		Assert.False(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(graph with { GraphState = MirGraphState.Analyzed }, effects, target, out _));
		Assert.True(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(graph, effects, target, out var receipt));
		Assert.True(receipt.Matches(graph));
		Assert.False(MirEffectRevisionBoundary.MatchesCleanupContract(invalid, effects, receipt));
	}

	[Fact]
	public void ProofFromWrongGraphSnapshotRejectedBeforeEmission()
	{
		var (graph, effects, target) = LowerWithEffects("DefiniteAssignment/BoundCallEffects.cvl", "Calculate");
		Assert.True(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(graph, effects, target, out var receipt));
		var (otherGraph, _, _) = LowerWithEffects("DefiniteAssignment/BoundCallEffects.cvl", "Calculate");
		Assert.NotSame(graph.Revision, otherGraph.Revision);
		Assert.False(receipt.Matches(otherGraph));
		Assert.False(MirEffectRevisionBoundary.MatchesCleanupContract(otherGraph, effects, receipt));
		Assert.False(MirLocalOwnershipEffectFactsSupplier.Instance.TrySupply(otherGraph with { GraphState = MirGraphState.Built }, effects, target, out _));
	}

	[Fact]
	public void TransitiveDependencyClosureIncludesAllBindings()
	{
		var transitive = new EffectDependencyRecord("Transitive", "1.0.0", EffectTestFixture.DigestA,
			EffectTestFixture.DigestB, EffectTestFixture.TargetTriple, EffectTestFixture.PointerBytes,
			"transitive-1", EffectTrustEvidence.CurrentSchemaRevision);
		var dependency = EffectTestFixture.Dependency("Dependency", "1.0.0") with
		{
			DependencyEdges = [new EffectDependencyEdge("Dependency.guarantee", "Transitive@1.0.0", transitive.ImplementationRevision, "required")],
		};
		var missing = EffectTrustClosure.Validate(EffectTestFixture.Subject(), [dependency]);
		Assert.False(missing.IsValid);
		var complete = EffectTrustClosure.Validate(EffectTestFixture.Subject(), [dependency, transitive],
			[new EffectDependencyEdge("TestLibrary.Callable.guarantee", "Dependency@1.0.0", dependency.ImplementationRevision, "root")]);
		Assert.True(complete.IsValid, string.Join(Environment.NewLine, complete.Errors));
		var assumptions = new EffectGuaranteeAssumption("TestLibrary.Callable.guarantee", "TestLibrary.Callable@revision-1",
			[new EffectDependencyEdge("TestLibrary.Callable.guarantee", "Dependency@1.0.0", dependency.ClosureKey, "root")],
			[dependency, transitive], []);
		var reconciled = EffectLinkReconciler.Reconcile([assumptions], [dependency, transitive], []);
		Assert.True(reconciled.IsValid, string.Join(Environment.NewLine, reconciled.Errors));
		var missingTransitive = EffectLinkReconciler.Reconcile([assumptions], [dependency], []);
		Assert.False(missingTransitive.IsValid);
	}

	[Fact]
	public void RecursiveDependencyWithoutClosedProofRejected()
	{
		var recursive = new EffectDependencyRecord("Recursive", "1.0.0", EffectTestFixture.DigestA,
			EffectTestFixture.DigestB, EffectTestFixture.TargetTriple, EffectTestFixture.PointerBytes,
			"recursive-1", EffectTrustEvidence.CurrentSchemaRevision) with
		{
			DependencyEdges = [new EffectDependencyEdge("Recursive.guarantee", "Recursive@1.0.0", "wrong-binding", "required")],
		};
		var invalid = EffectTrustClosure.Validate(EffectTestFixture.Subject(), [recursive],
			[new EffectDependencyEdge("TestLibrary.Callable.guarantee", "Recursive@1.0.0", recursive.ImplementationRevision, "root")]);
		Assert.False(invalid.IsValid);
		var components = EffectTrustClosure.ComputeStronglyConnectedComponents(EffectTestFixture.Subject(), [recursive],
			[new EffectDependencyEdge("TestLibrary.Callable.guarantee", "Recursive@1.0.0", recursive.ImplementationRevision, "root")]);
		Assert.Contains(components, component => component.Contains("Recursive@1.0.0"));
	}

	[Fact]
	public void SubstitutedRuntimeProviderInvalidatesDependentGuarantee()
	{
		var provider = new EffectRuntimeProviderExpectation("DefaultAllocator", "standard.allocator", "runtime.allocator.v1",
			"fn(runtime.allocator.v1,usize)->ptr", 1);
		var assumption = new EffectGuaranteeAssumption("TestLibrary.Callable.guarantee", "TestLibrary.Callable@revision-1",
			[], [], [provider]);
		var preserved = EffectLinkReconciler.Reconcile([assumption], [], [provider]);
		Assert.True(preserved.IsValid, string.Join(Environment.NewLine, preserved.Errors));
		var substituted = provider with { ProviderIdentity = "custom.allocator" };
		var invalidated = EffectLinkReconciler.Reconcile([assumption], [], [substituted]);
		Assert.False(invalidated.IsValid);
		Assert.Equal(["TestLibrary.Callable.guarantee"], invalidated.InvalidatedGuarantees);
	}

	[Fact]
	public void ChangedIndirectTargetSetWidensEffects()
	{
		var context = EffectTestFixture.Context();
		var parameter = EffectTestFixture.Parameter(0, "callback");
		var known = new CallbackEffectContract(OriginPath.Parameter(0, "callback"), OriginSet.Of(parameter),
			EffectSet.Of(new Read(OriginSet.Of(parameter))), false, false, true);
		var unknown = new CallbackEffectContract(null, OriginSet.Unknown,
			EffectSet.Of(new Unknown(OriginSet.Unknown)), true, false, false);
		var knownSummary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context,
			callbacks: [known], inputs: [new EffectInput("callback", RelativeOrigin.ParameterRoot(0, "callback"), "value", CapabilityKind.Call, "delegate")]);
		var unknownSummary = EffectTestFixture.Summary([new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context,
			callbacks: [unknown], callbackComplete: false);
		var knownKeys = EffectBoundaryResolver.BuildDependencyKeys(knownSummary, context);
		var unknownKeys = EffectBoundaryResolver.BuildDependencyKeys(unknownSummary, context);
		Assert.NotEqual(knownKeys.Single(key => key.Scope == "indirect-targets").Identity,
			unknownKeys.Single(key => key.Scope == "indirect-targets").Identity);
		var resolution = EffectBoundaryResolver.ResolveBoundaryContract(unknownSummary, context, preciseRequested: true);
		Assert.True(resolution.UsedConservativeBaseline);
		Assert.True(resolution.Summary!.MayEffects.ContainsUnknown);
	}

	[Fact]
	public void UnrelatedDependencyChangePreservesIndependentGuarantee()
	{
		var first = EffectTestFixture.Dependency("First", "1.0.0", "first-1");
		var second = EffectTestFixture.Dependency("Second", "1.0.0", "second-1");
		var secondChanged = second with { ImplementationRevision = "second-2" };
		var firstAssumption = new EffectGuaranteeAssumption("G1", "A@1",
			[new EffectDependencyEdge("G1", "First@1.0.0", first.ClosureKey, "required")], [first], []);
		var secondAssumption = new EffectGuaranteeAssumption("G2", "B@1",
			[new EffectDependencyEdge("G2", "Second@1.0.0", second.ClosureKey, "required")], [second], []);
		var independent = EffectLinkReconciler.Reconcile([firstAssumption], [first, secondChanged], []);
		Assert.True(independent.IsValid, string.Join(Environment.NewLine, independent.Errors));
		Assert.Equal(["G1"], independent.PreservedGuarantees);
		var combined = EffectLinkReconciler.Reconcile([firstAssumption, secondAssumption], [first, secondChanged], []);
		Assert.False(combined.IsValid);
		Assert.Contains("G1", combined.PreservedGuarantees);
		Assert.Equal(["G2"], combined.InvalidatedGuarantees);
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

	private (MirBody Graph, MirCallEffects Effects, TargetContext Target) LowerWithEffects(string file, string function)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var lowered = Assert.IsType<MirLoweredBody>(MirLowerer.Lower(input));
		var effects = MirCallEffects.Analyze(context);
		var target = TargetContext.CreateLayoutProbe("host", Math.Max(1, lowered.Body.NativeIntegerBits / 8), null);
		return (lowered.Body, effects, target);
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
			ImplementationKind = summary.Subject.Implementation?.Kind,
			ImplementationBinding = summary.Subject.Implementation?.ImplementationBinding,
			ImplementationDigest = summary.Subject.Implementation?.Digest,
			ImplementationArtifactIdentity = summary.Subject.Implementation?.ArtifactIdentity,
			SpecializationIdentity = summary.Subject.SpecializationIdentity,
			AbiPlanIdentity = summary.Subject.AbiPlanIdentity,
			TrustAuthorityIdentity = summary.Subject.TrustAuthorityIdentity,
		};
	}
}
