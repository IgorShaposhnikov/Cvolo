using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;
using Cvolo.Tests.Ownership;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Acceptance coverage for MIR call-effect analysis and independent no-alias
/// evidence consumed by the final verifier.
/// </summary>
public sealed class MirEffectAnalysisAcceptanceTests : CompilerTestBase
{
	/// <summary>
	/// A definition-proved no-alias relation is independent of parameter
	/// spelling and is accepted by the call-effect summary boundary.
	/// </summary>
	[Fact]
	public void MirCallEffectsProduceIndependentNoAliasProof()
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
	}

	/// <summary>
	/// An opaque external call remains conservative and never proves no return
	/// or binds an unverified package summary.
	/// </summary>
	[Fact]
	public void MirConservativeExternalCallPreservesUnknownEffects()
	{
		var context = EffectTestFixture.Context();
		var external = MirCallEffects.CreateConservativeExternalSummary(context.ExpectedSubject, context);
		Assert.True(external.MayEffects.ContainsUnknown);
		var validation = EffectAnalyzer.Analyze(external, context, requireExactCoverage: false);
		Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
		Assert.False(validation.Partition.ProvesNoReturn);
		Assert.False(MirCallEffects.TryBindPackageSummary(null, context, out _));
	}

	/// <summary>
	/// A callback that may mutate aliases invalidates a no-alias guarantee
	/// before the guaranteed postcondition is published.
	/// </summary>
	[Fact]
	public void MirCallbackInvalidatesNoAliasGuarantee()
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
	}

	[Fact]
	public void MirConservativeExternalBoundaryCannotGrantNoAliasOrThreadPolicy()
	{
		var context = EffectTestFixture.Context();
		var resolution = EffectBoundaryResolver.ResolveBoundaryContract(null, context, preciseRequested: true);
		Assert.True(resolution.Accepted);
		Assert.True(resolution.UsedConservativeBaseline);
		Assert.False(resolution.IsPrecise);
		Assert.True(resolution.Summary!.MayEffects.ContainsUnknown);
		Assert.Equal(ThreadAuthorizationOutcome.NotEstablished, resolution.Summary.ThreadAuthorization.Outcome);
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.ApprovedLanguageBoundary, resolution.Summary.Trust.ProofDigest));
		Assert.False(EffectTrustPolicy.CanGrantThreadAuthorization(EffectTrustAuthority.ApprovedLanguageBoundary, resolution.Summary.Trust.ProofDigest));
		Assert.False(EffectTrustPolicy.CanGrantSharedBorrow(EffectTrustAuthority.ApprovedLanguageBoundary, resolution.Summary.Trust.ProofDigest));
		Assert.Contains("preserve-parameter:0:frozen-non-escaping-delegate", resolution.BaselineGuarantees);
	}
}
