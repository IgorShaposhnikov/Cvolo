using Cvolo.Analysis;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Verifies the split between structural graph checks and semantic proof
/// checks, including exact revision and body-instance receipt binding.
/// </summary>
public sealed class MirSemanticVerifierTests : CompilerTestBase
{
	/// <summary>
	/// A graph with missing exit cleanup is structurally well formed yet
	/// must fail the semantic layer and the combined gate.
	/// </summary>
	[Fact]
	public void StructuralLayerSeparatesSemanticCleanupRejection()
	{
		var graph = Lower("OwnershipMovePaths/BoundExitStorageCleanup.cvl", "Calculate");
		var site = graph.ExitCleanup.Keys.First();
		var missing = graph with { ExitCleanup = graph.ExitCleanup.Remove(site) };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(missing));
		Assert.False(MirSemanticVerifier.IsValid(missing));
		Assert.False(MirStructuralVerifier.IsValid(missing));
	}

	/// <summary>
	/// A call result that disagrees with the selected signature is rejected
	/// by the structural grammar layer before symbolic analysis runs.
	/// </summary>
	[Fact]
	public void StructuralLayerRejectsMismatchedCallResultType()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedTransfer.cvl", "Calculate");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirInvoke>().Any());
		var call = block.Instructions.OfType<MirInvoke>().First();
		var wrongType = call.Type.Equals(graph.Signature.ReturnType)
			? Cvolo.Analysis.Symbols.Base.TypeSymbol.Int.Identity
			: graph.Signature.ReturnType;
		var invalid = call with { Type = wrongType };
		var changed = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(call), invalid) };
		var malformed = graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, changed) };

		Assert.False(MirStructuralVerifier.IsStructurallyValid(malformed));
		Assert.False(MirSemanticVerifier.IsValid(malformed));
	}

	/// <summary>
	/// Verification receipts bind the exact graph revision, body instance
	/// and cleanup elaboration; altered evidence cannot match a body.
	/// </summary>
	[Fact]
	public void ProofRejectsStaleRevisionAndBodyInstance()
	{
		var inspection = Inspect("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate", out var graph);
		var prepared = Assert.IsType<PreparedMirProof>(inspection.FindCheckedProof(graph));
		var proof = Assert.IsType<MirProof>(prepared.Proof);

		Assert.True(proof.MatchesGraph(graph, prepared.Target, prepared.Effects));
		var staleReceipt = proof with { Receipt = proof.Receipt with { Revision = new MirGraphRevision() } };
		Assert.False(staleReceipt.MatchesGraph(graph, prepared.Target, prepared.Effects));
		var staleSource = graph.BodyInstanceId!.Source with { Ordinal = graph.BodyInstanceId.Source.Ordinal + 1 };
		var staleInstance = new MirBodyInstanceId(staleSource, new MirGraphRevision());
		var staleBodyReceipt = proof with
		{
			Receipt = proof.Receipt with { BodyInstance = staleInstance }
		};
		Assert.False(staleBodyReceipt.MatchesGraph(graph, prepared.Target, prepared.Effects));
		var remapped = graph with { Revision = new MirGraphRevision() };
		Assert.False(proof.MatchesGraph(remapped, prepared.Target, prepared.Effects));
		Assert.Null(inspection.FindCheckedProof(graph with { }));
	}

	/// <summary>
	/// The cleanup elaboration receipt is revision scoped: a stale or altered
	/// receipt passes the structural layer but is rejected semantically.
	/// </summary>
	[Fact]
	public void StaleCleanupElaborationReceiptRejectedBySemanticLayer()
	{
		var graph = Lower("OwnershipMovePaths/BoundOwnedReplacement.cvl", "Calculate");
		var stale = graph with { CleanupReceipt = graph.CleanupReceipt! with { ElaboratedRevision = new MirGraphRevision() } };

		Assert.True(MirStructuralVerifier.IsStructurallyValid(stale));
		Assert.False(MirSemanticVerifier.IsValid(stale));
		Assert.False(MirStructuralVerifier.IsValid(stale));
	}

	/// <summary>
	/// A pre-elaboration graph has no final cleanup receipt and therefore
	/// cannot be accepted as an executable verified body.
	/// </summary>
	[Fact]
	public void PreElaborationGraphRejectedAsExecutable()
	{
		var graph = Lower("DefiniteAssignment/ScalarMirBranch.cvl", "Choose");
		var preElaboration = graph with { GraphState = MirGraphState.StructurallyValid, CleanupReceipt = null };

		Assert.False(MirSemanticVerifier.IsValid(preElaboration));
		Assert.False(MirStructuralVerifier.IsValid(preElaboration));
	}

	private MirBody Lower(string fixture, string name)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		return Assert.IsType<MirLoweredBody>(result).Body;
	}

	private PreparedMirInspection Inspect(string fixture, string name, out MirBody graph)
	{
		var (_, context) = AnalyzeProject(fixture, prepareExecution: true);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == name);
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var inspection = new PreparedMirInspection(context);
		var inspected = inspection.Lower(input.Body);
		graph = Assert.IsType<MirLoweredBody>(inspected.Result).Body;
		return inspection;
	}
}
