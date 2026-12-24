using Cvolo.Analysis.Effects;
using Xunit;

namespace Cvolo.Tests.Ownership;

public sealed class EffectOutcomeTests
{
	private static OwnerIdentity Owner(string id)
	{
		return new OwnerIdentity("Owner", id);
	}

	[Fact]
	public void ErrDoesNotUndoEntryMove()
	{
		var context = EffectTestFixture.Context();
		var entryMove = new Move(Owner("entry-resource"), DestinationRole.Parameter);
		var summary = EffectTestFixture.Summary(
			[
				new(OutcomeKey.ResultVariant("Ok"), EffectTestFixture.Facts()),
				new(OutcomeKey.ResultVariant("Err"), EffectTestFixture.Facts())
			], context, entryTransfers: EffectSet.Of(entryMove));

		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
		var err = Assert.Single(result.Partition.OrdinaryReturns, outcome => outcome.Key.Descriptor == "Err");
		Assert.Contains(entryMove, err.EffectiveMayEffects.Effects);
		Assert.True(err.Facts.OwnerTransfers.Transfers.IsEmpty);
		Assert.False(err.Facts.RestoresEntryTransfer);
		Assert.Equal(2, result.Partition.OrdinaryReturns.Length);
	}

	/// <summary>
	/// An Err result keeps the entry transfer effect and never fabricates a
	/// rollback or duplicate transfer back to the entry owner.
	/// </summary>
	[Fact]
	public void ErrorDoesNotUndoEntryMove()
	{
		ErrDoesNotUndoEntryMove();
	}

	[Fact]
	public void ApprovedFailureEffectsBeforeEdge()
	{
		var context = EffectTestFixture.Context();
		var guardWrite = new Write(OriginSet.Of(EffectTestFixture.Parameter(0, "guardState")));
		var summary = EffectTestFixture.Summary(
			[
				new(OutcomeKey.NormalReturn, EffectTestFixture.Facts()),
				new(OutcomeKey.ApprovedFailure("guard"), EffectTestFixture.Facts(additional: EffectSet.Of(guardWrite),
					failureEdge: "edge:guard"))
			], context, termination: new EffectTerminationContract(TerminationKind.Branches, false, true));

		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
		var failure = Assert.Single(result.Partition.FailureEdges);
		Assert.Equal("edge:guard", failure.Facts.ApprovedFailureEdge);
		Assert.Contains(guardWrite, failure.EffectiveMayEffects.Effects);
		Assert.True(failure.GuaranteesValid);
		Assert.Single(result.Partition.OrdinaryReturns);
		Assert.False(result.Partition.ProvesNoReturn);
	}

	[Fact]
	public void NonReturnEffectsWithoutSuccessor()
	{
		var context = EffectTestFixture.Context();
		var cleanupWrite = new Write(OriginSet.Of(EffectTestFixture.Parameter(0, "cleanup")));
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NonReturn("panic"), EffectTestFixture.Facts(additional: EffectSet.Of(cleanupWrite)))],
			context, termination: new EffectTerminationContract(TerminationKind.Traps, true, false));

		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
		Assert.True(result.Partition.ProvesNoReturn);
		Assert.Empty(result.Partition.OrdinaryReturns);
		Assert.Empty(result.Partition.FailureEdges);
		var termination = Assert.Single(result.Partition.TerminationRecords);
		Assert.True(termination.ContinuationSuppressed);
		Assert.Contains(cleanupWrite, termination.EffectiveMayEffects.Effects);
	}

	[Fact]
	public void MixedReturnFailureAndTermination()
	{
		var context = EffectTestFixture.Context();
		var summary = EffectTestFixture.Summary(
			[
				new(OutcomeKey.NormalReturn, EffectTestFixture.Facts()),
				new(OutcomeKey.ApprovedFailure("guard"), EffectTestFixture.Facts(failureEdge: "edge:guard")),
				new(OutcomeKey.NonReturn("panic"), EffectTestFixture.Facts())
			], context, termination: new EffectTerminationContract(TerminationKind.Branches, true, true));

		var result = EffectAnalyzer.Analyze(summary, context);
		Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
		Assert.Single(result.Partition.OrdinaryReturns);
		Assert.Single(result.Partition.FailureEdges);
		Assert.Single(result.Partition.TerminationRecords);
		Assert.False(result.Partition.ProvesNoReturn);
	}

	[Fact]
	public void MissingOutcomeCannotProveNoReturn()
	{
		var context = EffectTestFixture.Context();
		var summary = EffectTestFixture.Summary(
			[new(OutcomeKey.NonReturn("panic"), EffectTestFixture.Facts())], context,
			coverage: EffectOutcomeCoverage.Partial(OutcomeKey.NormalReturn),
			termination: new EffectTerminationContract(TerminationKind.Traps, true, false));

		var conservative = EffectAnalyzer.Analyze(summary, context, requireExactCoverage: false);
		Assert.True(conservative.IsValid, string.Join(Environment.NewLine, conservative.Errors));
		Assert.True(conservative.Partition.HasUncoveredOutcomes);
		Assert.False(conservative.Partition.ProvesNoReturn);
		Assert.Empty(conservative.Partition.OrdinaryReturns);
		Assert.Single(conservative.Partition.TerminationRecords);

		var precise = EffectAnalyzer.Analyze(summary, context, requireExactCoverage: true);
		Assert.False(precise.IsValid);
		Assert.Contains(precise.Errors, error => error.Contains("coverage", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void OutcomeOwnerTransferNotDuplicated()
	{
		var context = EffectTestFixture.Context();
		var owner = Owner("entry-resource");
		var duplicated = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(
				transfers: [new OwnerTransfer(new TransferIdentity("T1"), owner, null)]))],
			context, entryTransfers: EffectSet.Of(new Move(owner, DestinationRole.Parameter)));
		var rejected = EffectAnalyzer.Analyze(duplicated, context);
		Assert.False(rejected.IsValid);
		Assert.Contains(rejected.Errors, error => error.Contains("duplicates an entry owner transfer", StringComparison.OrdinalIgnoreCase));

		var distinct = EffectTestFixture.Summary(
			[new(OutcomeKey.NormalReturn, EffectTestFixture.Facts(
				transfers: [new OwnerTransfer(new TransferIdentity("T2"), Owner("another-owner"), null)]))],
			context, entryTransfers: EffectSet.Of(new Move(owner, DestinationRole.Parameter)));
		var accepted = EffectAnalyzer.Analyze(distinct, context);
		Assert.True(accepted.IsValid, string.Join(Environment.NewLine, accepted.Errors));
	}
}
