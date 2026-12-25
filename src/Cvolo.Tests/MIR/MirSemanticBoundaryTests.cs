using Cvolo.Analysis;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

public sealed class MirSemanticBoundaryTests : CompilerTestBase
{
	/// <summary>
	/// A final proof requires an explicit ownership/effect facts supplier
	/// bound to the exact graph revision; a missing or rejecting supplier
	/// cannot authorize the final proof.
	/// </summary>
	[Fact]
	public void FactsSupplierRequiredForFinalProof()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		Assert.Null(MirProof.Issue(graph, prepared.Target, prepared.Effects, prepared.Dispositions, null));
		Assert.Null(MirProof.Issue(graph, prepared.Target, prepared.Effects, prepared.Dispositions, new RejectingSupplier()));
		var supplied = Assert.IsType<MirProof>(MirProof.Issue(graph, prepared.Target, prepared.Effects,
			prepared.Dispositions, MirLocalOwnershipEffectFactsSupplier.Instance));
		Assert.True(supplied.MatchesGraph(graph, prepared.Target, prepared.Effects));
		Assert.Equal(proof.EffectRevision, supplied.EffectRevision);
	}

	/// <summary>
	/// The emitter and module plan consume only the admitted cleanup contract;
	/// altering cleanup effects or the receipt is rejected rather than
	/// overridden by a second decision at emission time.
	/// </summary>
	[Fact]
	public void CleanupPlanCannotBeOverriddenByEmitter()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		Assert.True(MirEffectRevisionBoundary.MatchesCleanupContract(graph, prepared.Effects, proof.EffectRevision));
		var altered = graph with
		{
			CleanupReceipt = graph.CleanupReceipt! with { Effects = [] }
		};
		Assert.False(MirEffectRevisionBoundary.MatchesCleanupContract(altered, prepared.Effects, proof.EffectRevision));
		Assert.False(proof.EffectRevision.Matches(altered));
	}

	/// <summary>
	/// An effect revision mismatch or stale supplied receipt is rejected before
	/// the proof can authorize emission.
	/// </summary>
	[Fact]
	public void EffectRevisionMismatchRejectedBeforeEmission()
	{
		var (prepared, graph, proof) = Inspect("Memory/BoundHeapBody.cvl", "Calculate");
		var staleReceipt = proof.EffectRevision with { Revision = new MirGraphRevision() };
		var staleProof = proof with { EffectRevision = staleReceipt };
		Assert.False(staleProof.MatchesGraph(graph, prepared.Target, prepared.Effects));
		Assert.Null(MirProof.Issue(graph, prepared.Target, prepared.Effects, prepared.Dispositions,
			new StaleReceiptSupplier(staleReceipt)));
	}

	/// <summary>
	/// Retired provisional helpers remain recorded as retired compatibility
	/// entries rather than retained alternate authorities.
	/// </summary>
	[Fact]
	public void RetiredHelperIsNotAlternateAuthority()
	{
		Assert.True(MirRetirementLedger.IsComplete());
		Assert.True(MirRetirementLedger.IsRetired("InferBackingTransfers"));
		Assert.True(MirRetirementLedger.IsRetired("InferPrivateBackingReleases"));
		Assert.False(MirRetirementLedger.IsRetired("MirDropRecipes"));
		Assert.False(MirRetirementLedger.IsRetired("MirScalarBodyEmitter"));
		Assert.Contains(MirRetirementLedger.Entries, entry => entry.Helper == "MirScalarBodyEmitter"
			&& entry.Disposition == MirRetirementDisposition.RetainedMechanism);
	}

	/// <summary>
	/// Retired emitter escape-closure helpers remain recorded as retired
	/// compatibility entries rather than retained alternate authorities.
	/// </summary>
	[Fact]
	public void EscapingHelpersAreTemporaryAdaptersNotAlternateAuthority()
	{
		Assert.True(MirRetirementLedger.IsComplete());
		foreach (var helper in new[]
		{
			"FindEscapingReturnOwners",
			"EscapingReturnOwners",
			"EscapingHeapOwners",
			"CarriesHeapReference"
		})
		{
			Assert.True(MirRetirementLedger.IsRetired(helper));
			var row = Assert.Single(MirRetirementLedger.Entries, entry => entry.Helper == helper);
			Assert.Equal(MirRetirementDisposition.Retired, row.Disposition);
			Assert.Equal(MirRetirementMilestone.LegacySourceRetirement, row.Milestone);
			Assert.True(row.ReplacementRequired);
		}
	}

	/// <summary>
	/// The shared borrowing permission seam is distinct and inactive, and
	/// rejected boundaries cannot be opened by adding source syntax rows.
	/// </summary>
	[Fact]
	public void SharedPolicyRemainsUnactivated()
	{
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		Assert.All(OwnershipPolicyTable.Rows.Where(row => row.Gate == OwnershipPolicyGate.Shared),
			row => Assert.False(row.IsApproved));
		Assert.All(EffectPolicyTable.Rows.Where(row => row.Gate == OwnershipPolicyGate.Shared),
			row => Assert.False(row.IsApproved));
	}

	/// <summary>
	/// All admitted source forms remain accounted for by the typed syntax
	/// coverage manifest and the closed ownership/effect permission tables.
	/// </summary>
	[Fact]
	public void NoNewPublicSourceFormsAccepted()
	{
		Assert.NotEmpty(HirSyntaxCoverageManifest.SyntaxKinds);
		Assert.All(HirSyntaxCoverageManifest.SyntaxKinds, row =>
		{
			Assert.True(Enum.IsDefined(row.Kind));
			Assert.False(string.IsNullOrWhiteSpace(row.MirLowering));
		});
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
	}

	private (PreparedMirProof Prepared, MirBody Graph, MirProof Proof) Inspect(string fixture, string name)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var inspection = new PreparedMirInspection(context);
		var inspected = inspection.Lower(input.Body);
		var graph = Assert.IsType<MirLoweredBody>(inspected.Result).Body;
		var prepared = Assert.IsType<PreparedMirProof>(inspection.FindCheckedProof(graph));
		var proof = Assert.IsType<MirProof>(prepared.Proof);
		return (prepared, graph, proof);
	}

	private sealed class RejectingSupplier : IMirOwnershipEffectFactsSupplier
	{
		public string Authority => "rejecting-supplier";

		public bool TrySupply(MirBody graph, MirCallEffects? effects, out MirEffectRevisionReceipt receipt)
		{
			receipt = default!;
			return false;
		}
	}

	private sealed class StaleReceiptSupplier(MirEffectRevisionReceipt receipt) : IMirOwnershipEffectFactsSupplier
	{
		public string Authority => "stale-supplier";

		public bool TrySupply(MirBody graph, MirCallEffects? effects, out MirEffectRevisionReceipt issued)
		{
			issued = receipt;
			return true;
		}
	}
}
