using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Tests.Ownership;

/// <summary>
/// Acceptance coverage for outcome-partitioned effects and approved transfer
/// guarantees that are not undone by failure branches.
/// </summary>
public sealed class EffectOutcomeAcceptanceTests
{
	private static OwnerIdentity Owner(string id)
	{
		return new OwnerIdentity("Owner", id);
	}

	/// <summary>
	/// An Err result keeps the entry transfer effect and never fabricates a
	/// rollback or duplicate transfer back to the entry owner.
	/// </summary>
	[Fact]
	public void ErrorDoesNotUndoEntryMove()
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
	/// Outcome-specific effects appear only on their exact result variant while
	/// common effects remain in the shared partition.
	/// </summary>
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

	/// <summary>
	/// The shared borrowing policy seam remains closed and inactive; both the
	/// ownership and effect tables explicitly deny shared borrows.
	/// </summary>
	[Fact]
	public void SharedPolicySeam()
	{
		var facts = new PlaceOwnerResourceFacts(EffectTestFixture.Parameter(0, "first"), new OwnerIdentity("Owner", "first"),
			new ResourceIdentity("Resource", "first"), StorageValid: true, Initialized: true, Live: true,
			ReadOnlyCapability: false, ExclusiveAccess: false, MayBeAliased: false, Escaped: false);
		Assert.False(global::Cvolo.Analysis.Effects.SharedPolicySeam.IsActivated);
		Assert.True(global::Cvolo.Analysis.Effects.SharedPolicySeam.IsCrosswalkClosed());
		Assert.All(global::Cvolo.Analysis.Effects.SharedPolicySeam.Crosswalk, row => Assert.False(row.Activated));
		Assert.All(global::Cvolo.Analysis.Effects.SharedPolicySeam.Crosswalk, row => Assert.False(global::Cvolo.Analysis.Effects.SharedPolicySeam.Activated));
		Assert.False(global::Cvolo.Analysis.Effects.SharedPolicySeam.TryAuthorizeSharedBorrow(facts, out var reason));
		Assert.Contains("not activated", reason, StringComparison.OrdinalIgnoreCase);
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
		Assert.False(global::Cvolo.Analysis.Effects.SharedPolicySeam.TryAuthorizeSharedBorrow(new PlaceOwnerResourceFacts(OriginPath.Parameter(0, "value"),
			new OwnerIdentity("Owner", "value"), new ResourceIdentity("Resource", "value"), true, true, true,
			true, true, false, false), out _));
		Assert.False(global::Cvolo.Analysis.Effects.SharedPolicySeam.PolicyImpliesNoAlias(new PlaceOwnerResourceFacts(OriginPath.Parameter(0, "value"),
			new OwnerIdentity("Owner", "value"), new ResourceIdentity("Resource", "value"), true, true, true,
			true, true, false, false)));
	}

	/// <summary>
	/// An unverified summary cannot assert outcome guarantees.
	/// </summary>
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
	}
}
