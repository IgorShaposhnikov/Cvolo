using Cvolo.Analysis.Effects;
using Xunit;

namespace Cvolo.Tests.Ownership;

public sealed class EffectCompositionTests
{
	[Fact]
	public void CallbackInvalidatesOutcomeProof()
	{
		var context = EffectTestFixture.Context();
		var dependency = new DependencyIdentity("ready");
		var subject = EffectTestFixture.Parameter(0, "target");
		var callback = new CallbackEffectContract(subject, OriginSet.Of(subject),
			EffectSet.Of(new Invalidate(DependencySet.Of(dependency))), false, false, true);
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(
				postconditions: [EffectTestFixture.PostconditionFact("Ready", subject, dependency)]))],
			context, callbacks: [callback]);

		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.False(result.IsValid);
		Assert.Contains(result.Errors, error => error.Contains("invalidated", StringComparison.OrdinalIgnoreCase)
			&& error.Contains("Ready", StringComparison.Ordinal));
	}

	[Fact]
	public void UnknownCallbackWidensTargets()
	{
		var context = EffectTestFixture.Context();
		var subject = EffectTestFixture.Parameter(0, "target");
		var callback = new CallbackEffectContract(null, OriginSet.Of(subject), EffectSet.Empty, true, false, true);
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context, callbacks: [callback]);

		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
		Assert.True(result.Partition.AliasWidened);
		var outcome = Assert.Single(result.Partition.OrdinaryReturns);
		var unknown = Assert.Single(outcome.EffectiveMayEffects.Effects.OfType<Unknown>(), effect =>
			effect.ConservativeAccessibleOrigins.Contains(subject));
		Assert.NotNull(unknown);
	}

	[Fact]
	public void UnknownCallbackEffectsConservative()
	{
		var context = EffectTestFixture.Context();
		var subject = EffectTestFixture.Parameter(0, "capture");
		var callback = new CallbackEffectContract(null, OriginSet.Of(subject), EffectSet.Empty, true, true, false);
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context, callbacks: [callback],
			callbackComplete: false);

		var result = EffectAnalyzer.Analyze(summary, context, requireExactCoverage: false);
		Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
		Assert.True(result.Partition.AliasWidened);
		var outcome = Assert.Single(result.Partition.OrdinaryReturns);
		Assert.True(outcome.EffectiveMayEffects.ContainsUnknown);
		Assert.False(outcome.EffectiveMayEffects.IsEmpty);
	}

	[Fact]
	public void CallbackChangesAliasBeforeEffect()
	{
		var context = EffectTestFixture.Context();
		var subject = EffectTestFixture.Parameter(0, "target");
		var callback = new CallbackEffectContract(subject, OriginSet.Of(subject),
			EffectSet.Of(new Write(OriginSet.Of(subject))), false, false, true);
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(
				postconditions: [EffectTestFixture.PostconditionFact("TargetStable", subject)]))],
			context, callbacks: [callback]);

		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.False(result.IsValid);
		Assert.Contains(result.Errors, error => error.Contains("callback", StringComparison.OrdinalIgnoreCase)
			&& error.Contains("TargetStable", StringComparison.Ordinal));
	}

	[Fact]
	public void TwoRelativeParametersAliasingSameTarget()
	{
		var first = RelativeOrigin.ParameterRoot(0, "first");
		var second = RelativeOrigin.ParameterRoot(1, "second");
		var actual = OriginPath.Fresh(0, "callerStorage");
		var map = EffectSubstitutionMap.FromBindings(
		[
			new(first, OriginSet.Of(actual)),
			new(second, OriginSet.Of(actual))
		]);
		Assert.True(map.Aliases(first, second));
		var read = new Read(OriginSet.Of(OriginPath.RootOnly(first)));
		var write = new Write(OriginSet.Of(OriginPath.RootOnly(second)));
		var instantiatedRead = Assert.IsType<Read>(EffectSubstitution.Instantiate(read, map));
		var instantiatedWrite = Assert.IsType<Write>(EffectSubstitution.Instantiate(write, map));
		Assert.Equal(OriginSet.Of(actual), instantiatedRead.Places);
		Assert.Equal(instantiatedRead.Places, instantiatedWrite.Places);
	}

	[Fact]
	public void SequentialCompositionAfterTransfer()
	{
		var context = EffectTestFixture.Context();
		var owner = new OwnerIdentity("Owner", "transferred");
		var firstWrite = new Write(OriginSet.Of(EffectTestFixture.Parameter(0, "firstTarget")));
		var secondWrite = new Write(OriginSet.Of(EffectTestFixture.Parameter(1, "secondTarget")));
		var secondAdditional = new Write(OriginSet.Of(EffectTestFixture.Parameter(2, "secondOutcome")));
		var first = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts())], context,
			mayEffects: EffectSet.Of(firstWrite), entryTransfers: EffectSet.Of(new Move(owner, DestinationRole.Parameter)));
		var second = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(EffectSet.Of(secondAdditional)))], context,
			mayEffects: EffectSet.Of(secondWrite));
		var sequence = EffectComposition.Sequence(first, second);
		Assert.Contains(firstWrite, sequence.MayEffects.Effects);
		Assert.Contains(secondWrite, sequence.MayEffects.Effects);
		Assert.Contains(sequence.EntryTransfers.Effects.OfType<Move>(), move => move.SourceOwners.Contains(owner));
		var outcome = Assert.Single(sequence.Outcomes).Value;
		Assert.Contains(secondAdditional, outcome.AdditionalMayEffects.Effects);

		var nonReturning = EffectTestFixture.Summary(
			[new(OutcomeKey.NonReturn("panic"), EffectTestFixture.Facts())], context,
			termination: new EffectTerminationContract(TerminationKind.Traps, true, false));
		var terminated = EffectComposition.Sequence(nonReturning, second);
		Assert.DoesNotContain(terminated.Outcomes.Keys, key => key.Kind == EffectOutcomeKind.NormalReturn);
		Assert.Contains(terminated.Outcomes.Keys, key => key.Kind == EffectOutcomeKind.NonReturn);
	}

	[Fact]
	public void JoinRetainsOnlyProvenOutcomeFacts()
	{
		var context = EffectTestFixture.Context();
		var subject = EffectTestFixture.Parameter(0, "target");
		var common = EffectTestFixture.PostconditionFact("Common", subject);
		var single = EffectTestFixture.PostconditionFact("SinglePath", subject);
		var writeA = new Write(OriginSet.Of(EffectTestFixture.Parameter(1, "a")));
		var writeB = new Write(OriginSet.Of(EffectTestFixture.Parameter(2, "b")));
		var branchA = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(EffectSet.Of(writeA), [common, single]))],
			context, mayEffects: EffectSet.Of(writeA));
		var branchB = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(EffectSet.Of(writeB), [common]))],
			context, mayEffects: EffectSet.Of(writeB));

		var joined = EffectComposition.Join([branchA, branchB]);
		Assert.Contains(writeA, joined.MayEffects.Effects);
		Assert.Contains(writeB, joined.MayEffects.Effects);
		var outcome = Assert.Single(joined.Outcomes).Value;
		Assert.Contains(common, outcome.GuaranteedPostconditions);
		Assert.DoesNotContain(single, outcome.GuaranteedPostconditions);
		Assert.Contains(writeA, outcome.AdditionalMayEffects.Effects);
		Assert.Contains(writeB, outcome.AdditionalMayEffects.Effects);
	}
}
