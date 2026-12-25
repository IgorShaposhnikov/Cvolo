using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;
using Xunit;

namespace Cvolo.Tests.Ownership;

public sealed class NoAliasPolicyTests : CompilerTestBase
{
	private static PlaceOwnerResourceFacts Facts(bool readOnly = false, bool exclusive = false, bool mayAlias = false, bool escaped = false)
	{
		return new PlaceOwnerResourceFacts(EffectTestFixture.Parameter(0, "first"), new OwnerIdentity("Owner", "first"),
			new ResourceIdentity("Resource", "first"), StorageValid: true, Initialized: true, Live: true,
			ReadOnlyCapability: readOnly, ExclusiveAccess: exclusive, MayBeAliased: mayAlias, Escaped: escaped);
	}

	[Fact]
	public void NoAliasIndependentProof()
	{
		var (_, context) = AnalyzeProject("Attributes/NoAliasMirAccessPaths.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "SetConditional");
		var body = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration)).Body;
		var effects = MirCallEffects.Analyze(context);
		var proof = effects.ProveDefinitionNoAliasEvidence(body);
		Assert.NotNull(proof);
		Assert.Equal(NoAliasProofSource.DefinitionProof, proof!.Source);
		Assert.True(proof.IndependentProof);
		var relation = NoAliasPolicy.Classify(OriginSet.Of(EffectTestFixture.Parameter(0, "first")),
			OriginSet.Of(EffectTestFixture.Parameter(1, "second")));
		Assert.True(relation.IsProvenIndependent);
		Assert.True(NoAliasPolicy.CanEmitInferredAttribute(proof, Facts()));
	}

	[Fact]
	public void NoAliasProvenRelationAccepted()
	{
		var (_, context) = AnalyzeProject("Attributes/NoAliasMirAccessPaths.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var selected = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "SetConditional").Value;
		var plans = context.AbiPlans.GetDefinitionNoAlias(selected, null);
		var evidence = Assert.Single(plans);
		Assert.Equal(NoAliasEvidence.ProvenDefinition, evidence.Evidence);
		Assert.True(selected.GetNoAliasEvidence(selected.Parameters[evidence.Index - 1]).HasFlag(NoAliasEvidence.ProvenDefinition));
		Assert.True(NoAliasPolicy.CanEmitInferredAttribute(new NoAliasProofEvidence(NoAliasProofSource.DefinitionProof,
			evidence.Index, EffectTestFixture.Parameter(evidence.Index, "target"), "verified-definition", true, "proven"),
			Facts()));
	}

	[Fact]
	public void NoAliasUnknownRelationOmitted()
	{
		var (_, context) = AnalyzeProject("Attributes/NoAliasMirAccessPaths.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var opaque = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "CallOpaque").Value;
		Assert.Empty(context.AbiPlans.GetDefinitionNoAlias(opaque, null));
		var unknown = NoAliasPolicy.Classify(OriginSet.Unknown, OriginSet.Of(EffectTestFixture.Parameter(0, "target")));
		Assert.Equal(NoAliasRelationKind.Unknown, unknown.Kind);
		Assert.False(unknown.IsProvenIndependent);
		Assert.False(NoAliasPolicy.CanEmitInferredAttribute(null, Facts()));
	}

	[Fact]
	public void NoAliasExplicitAssertionViolationWarns()
	{
		var (exitCode, ir, stderr) = RunCompiler("Attributes/NoAliasProvenViolation.cvl", "--llvm", "--emit-ir", "-O0");
		Assert.Equal(0, exitCode);
		Assert.Contains("CVL1016", stderr, StringComparison.Ordinal);
		Assert.Contains("noalias", ir, StringComparison.Ordinal);
	}

	[Fact]
	public void NoAliasExplicitAssertionDoesNotRejectLegalUnsafeCall()
	{
		var (exitCode, ir, stderr) = RunCompiler("Attributes/NoAliasUnsafeDisjointArgs.cvl", "--llvm", "--emit-ir", "-O0");
		Assert.Equal(0, exitCode);
		Assert.NotNull(ir);
		Assert.NotNull(stderr);
		Assert.Contains("noalias", ir, StringComparison.Ordinal);
	}

	[Fact]
	public void NoAliasCallbackAliasInvalidatesProof()
	{
		var context = EffectTestFixture.Context();
		var subject = EffectTestFixture.Parameter(0, "callbackTarget");
		var callback = new CallbackEffectContract(subject, OriginSet.Of(subject),
			EffectSet.Of(new Write(OriginSet.Of(subject))), false, false, true);
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(
				postconditions: [EffectTestFixture.PostconditionFact("NoAliasTarget", subject)]))],
			context, callbacks: [callback]);
		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.False(result.IsValid);
		Assert.Contains(result.Errors, error => error.Contains("callback", StringComparison.OrdinalIgnoreCase));
		Assert.False(NoAliasPolicy.CanEmitInferredAttribute(new NoAliasProofEvidence(NoAliasProofSource.DefinitionProof,
			0, subject, "would-be-proof", true, "invalidated"), Facts(mayAlias: true)));
	}

	[Fact]
	public void NoAliasForeignCallRemainsConservative()
	{
		var (_, context) = AnalyzeProject("Attributes/NoAliasMirAccessPaths.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var opaque = Assert.Single(context.DeclaredFunctionSymbols, pair => pair.Key.Name == "CallOpaque").Value;
		Assert.Empty(context.AbiPlans.GetDefinitionNoAlias(opaque, null));
		var trustContext = EffectTestFixture.Context();
		var external = MirCallEffects.CreateConservativeExternalSummary(trustContext.ExpectedSubject, trustContext);
		Assert.True(external.MayEffects.ContainsUnknown);
		var validation = EffectAnalyzer.Analyze(external, trustContext, requireExactCoverage: false);
		Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
		Assert.False(validation.Partition.ProvesNoReturn);
		Assert.False(MirCallEffects.TryBindPackageSummary(null, trustContext, out _));
	}

	[Fact]
	public void NoAliasParameterMustTargetRelation()
	{
		var parameter = OriginSet.Of(EffectTestFixture.Parameter(0, "first"));
		var overlapping = NoAliasPolicy.RequireParameterTargetRelation(parameter, parameter);
		Assert.Equal(NoAliasRelationKind.Overlapping, overlapping.Kind);
		Assert.False(overlapping.IsProvenIndependent);
		var disjoint = NoAliasPolicy.RequireParameterTargetRelation(parameter,
			OriginSet.Of(EffectTestFixture.Parameter(1, "second")));
		Assert.Equal(NoAliasRelationKind.Disjoint, disjoint.Kind);
		Assert.True(disjoint.IsProvenIndependent);
		Assert.Equal(NoAliasRelationKind.Unknown,
			NoAliasPolicy.RequireParameterTargetRelation(OriginSet.Unknown, parameter).Kind);
	}

	[Fact]
	public void ReadonlyOrExclusivePolicyDoesNotImplyNoAlias()
	{
		var facts = Facts(readOnly: true, exclusive: true);
		Assert.True(facts.ReadOnlyCapability);
		Assert.True(facts.ExclusiveAccess);
		Assert.False(NoAliasPolicy.InferFromPolicy(facts));
		Assert.False(NoAliasPolicy.CanEmitInferredAttribute(null, facts));
		Assert.False(SharedPolicySeam.PolicyImpliesNoAlias(facts));
		Assert.False(NoAliasPolicy.CanEmitInferredAttribute(NoAliasPolicy.ExplicitAssertion("first"), facts));
	}

	[Fact]
	public void SharedPolicySeamDoesNotActivateSourceSyntax()
	{
		Assert.False(SharedPolicySeam.IsActivated);
		Assert.True(SharedPolicySeam.IsCrosswalkClosed());
		Assert.All(SharedPolicySeam.Crosswalk, row => Assert.False(row.Activated));
		Assert.All(SharedPolicySeam.Crosswalk, row => Assert.False(SharedPolicySeam.Activated));
		Assert.False(SharedPolicySeam.TryAuthorizeSharedBorrow(Facts(), out var reason));
		Assert.Contains("not activated", reason, StringComparison.OrdinalIgnoreCase);
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
	}

	[Fact]
	public void ThreadAuthorizationNotEstablished()
	{
		var requirements = ThreadAuthorization.Analyze(ThreadOperationContext.CrossThreadAccess,
			ThreadEffectAuthority.ReadOnlyBorrow, ThreadRegionVisibility.SharedRegion, retainsBeyondInvocation: true);
		Assert.Equal(ThreadAuthorizationOutcome.NotEstablished, requirements.Outcome);
		Assert.True(requirements.RequiresAuthorization);
		Assert.False(requirements.IsEstablished);
		Assert.False(ThreadAuthorization.IsPermitted(requirements));
		Assert.False(ThreadAuthorization.CrossThreadAuthorized);
		Assert.False(ThreadAuthorization.IsThreadAuthorizationThreadSafe);
		var local = ThreadAuthorization.CurrentRequirements(ThreadOperationContext.LocalOperation,
			ThreadEffectAuthority.LocalVerified, ThreadRegionVisibility.LocalScope, false);
		Assert.Equal(ThreadAuthorizationOutcome.NotEstablished, local.Outcome);
		Assert.False(ThreadAuthorization.IsPermitted(local));
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "metadata"));
		Assert.False(EffectTrustPolicy.CanGrantThreadAuthorization(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "metadata"));
		Assert.False(EffectTrustPolicy.CanGrantSharedBorrow(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "metadata"));
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.ApprovedLanguageBoundary, "provider"));
	}
}
