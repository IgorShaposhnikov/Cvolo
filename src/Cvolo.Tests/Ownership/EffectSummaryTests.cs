using Cvolo.Analysis.Effects;
using Xunit;

namespace Cvolo.Tests.Ownership;

public sealed class EffectSummaryTests
{
	[Fact]
	public void OutcomeSpecificEffects()
	{
		var context = EffectTestFixture.Context();
		var okWrite = new Write(OriginSet.Of(EffectTestFixture.Parameter(1, "okTarget")));
		var errWrite = new Write(OriginSet.Of(EffectTestFixture.Parameter(2, "errTarget")));
		var commonWrite = new Write(OriginSet.Of(EffectTestFixture.Parameter(0, "commonTarget")));
		var summary = EffectTestFixture.Summary(
			[
				new(OutcomeKey.ResultVariant("Ok"), EffectTestFixture.Facts(EffectSet.Of(okWrite))),
				new(OutcomeKey.ResultVariant("Err"), EffectTestFixture.Facts(EffectSet.Of(errWrite)))
			], context, mayEffects: EffectSet.Of(commonWrite));

		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
		Assert.Contains(commonWrite, result.Partition.CommonMayEffects.Effects);
		Assert.DoesNotContain(okWrite, result.Partition.CommonMayEffects.Effects);
		Assert.DoesNotContain(errWrite, result.Partition.CommonMayEffects.Effects);
		var ok = Assert.Single(result.Partition.OrdinaryReturns, outcome => outcome.Key.Descriptor == "Ok");
		var err = Assert.Single(result.Partition.OrdinaryReturns, outcome => outcome.Key.Descriptor == "Err");
		Assert.Contains(okWrite, ok.EffectiveMayEffects.Effects);
		Assert.Contains(commonWrite, ok.EffectiveMayEffects.Effects);
		Assert.DoesNotContain(errWrite, ok.EffectiveMayEffects.Effects);
		Assert.Contains(errWrite, err.EffectiveMayEffects.Effects);
		Assert.DoesNotContain(okWrite, err.EffectiveMayEffects.Effects);
	}

	[Fact]
	public void CompositeProjectionCoverageRequired()
	{
		var context = EffectTestFixture.Context();
		var complete = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(returnValue: EffectTestFixture.Composite()))], context);
		var valid = EffectAnalyzer.Analyze(complete, context);
		Assert.True(valid.IsValid, string.Join(Environment.NewLine, valid.Errors));

		var partial = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(
				returnValue: EffectTestFixture.Composite(ProjectionCoverage.Partial)))], context);
		var rejected = EffectAnalyzer.Analyze(partial, context);
		Assert.False(rejected.IsValid);
		Assert.Contains(rejected.Errors, error => error.Contains("coverage", StringComparison.OrdinalIgnoreCase));

		var unknown = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(
				returnValue: EffectTestFixture.Composite(unknownRegion: true)))], context);
		var unknownRejected = EffectAnalyzer.Analyze(unknown, context);
		Assert.False(unknownRejected.IsValid);
		Assert.Contains(unknownRejected.Errors, error => error.Contains("coverage", StringComparison.OrdinalIgnoreCase)
			|| error.Contains("unknown", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void UntrustedOutcomeGuaranteeRejected()
	{
		var context = EffectTestFixture.Context();
		var postcondition = EffectTestFixture.PostconditionFact("Ready", EffectTestFixture.Parameter(0));
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(postconditions: [postcondition]))], context);
		var untrusted = summary with
		{
			Trust = summary.Trust with
			{
				Authority = EffectTrustAuthority.Unverified
			}
		};
		var result = EffectAnalyzer.Analyze(untrusted, context);
		Assert.False(result.IsValid);
		Assert.Contains(result.Errors, error => error.Contains("trust", StringComparison.OrdinalIgnoreCase)
			|| error.Contains("unverified", StringComparison.OrdinalIgnoreCase));

		var unsafeContract = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(postconditions: [postcondition]))], context,
			authority: EffectTrustAuthority.ExplicitUnsafeContract);
		var asserted = EffectAnalyzer.Analyze(unsafeContract, context);
		Assert.False(asserted.IsValid);
		Assert.Contains(asserted.Errors, error => error.Contains("explicit unsafe", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void EffectIdentityMismatch()
	{
		var context = EffectTestFixture.Context();
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context);
		var otherContext = EffectTestFixture.Context(EffectTestFixture.Subject(implementation: "OtherLibrary.OtherCallable"));
		var mismatched = EffectAnalyzer.Analyze(summary, otherContext);
		Assert.False(mismatched.IsValid);
		Assert.Contains(mismatched.Errors, error => error.Contains("subject", StringComparison.OrdinalIgnoreCase)
			&& error.Contains("expected implementation", StringComparison.OrdinalIgnoreCase));
	}
}
