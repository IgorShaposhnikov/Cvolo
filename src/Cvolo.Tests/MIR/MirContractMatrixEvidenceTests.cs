using System.Reflection;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.Link;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Row-by-row contract matrix evidence ledger for the unified verified
/// pipeline. Future provider and text/scalar seam fixtures are internal
/// readiness evidence only and do not activate any public feature.
/// </summary>
public sealed class MirContractMatrixEvidenceTests
{
	private sealed record MatrixRow(string Row, string Owner, string Contract, string EvidenceType, string TestMethod,
		string Disposition);

	private static readonly MatrixRow[] Rows =
	[
		new("Query.AncestorReuse", "QueryRuntime", "Parent dependency reuse retains exact edges", "QueryRuntimeTests", "ReusedChildRetainsDependencyEdges", "verified"),
		new("Query.ValidationCycle", "QueryRuntime", "Validation-only cycles never become semantic cycles", "QueryRuntimeTests", "ValidationCycleDoesNotBecomeSemanticCycle", "verified"),
		new("Query.FailedReuseCancellation", "QueryRuntime", "Failed or cancelled queries can retry without poisoning", "QueryRuntimeTests", "CancelledAndFaultedQueriesCanRetry", "verified"),
		new("Specialization.Applicability", "QueryAcceptance", "Dynamic dependency replacement drops old invalidation through consumers", "QueryAcceptanceTests", "DynamicDependencyReplacementDropsOldInvalidationThroughConsumer", "verified"),
		new("Specialization.TrustClosure", "QueryAcceptance", "Transitive provider callback and trust changes invalidate closure", "QueryAcceptanceTests", "TransitiveProviderCallbackAndTrustChangesInvalidateClosure", "verified"),
		new("Hir.CatalogCompleteness", "MirCallEffects", "Lowering rechecks the elaborated graph against actual evidence", "MirCallEffectsTests", "LoweringRechecksElaboratedGraphWithActualEvidence", "verified"),
		new("Mir.InstructionInvariants", "MirDestruction", "Invalid owner transfer edges are rejected", "MirDestructionTransactionTests", "InvalidOwnerTransferEdge", "verified"),
		new("Mir.ReplacementExactState", "MirDestruction", "Replacement preserves the staged owner", "MirDestructionTransactionTests", "ReplacementDoesNotLoseStagedOwner", "verified"),
		new("Mir.NonReturningScc", "MirDataflow", "Non-returning SCC retains loop definition reachability", "MirDataflowSccTests", "NonReturningSccRetainsLoopDefinitionReachability", "verified"),
		new("Mir.BackingInstanceIdentity", "MirDataflow", "Block argument definition separates parameter identity", "MirDataflowSccTests", "BlockArgumentDefinitionSeparatesParameterIdentity", "verified"),
		new("Retention.AndEffects", "EffectOutcome", "Outcome-specific effects preserve per-outcome facts", "EffectOutcomeAcceptanceTests", "OutcomeSpecificEffects", "verified"),
		new("FinalLink.ProviderPlan", "RuntimeRequirement", "Hosted omission selects standard allocator and panic independently", "MirRuntimeRequirementTests", "HostedOmissionUsesStandardAllocatorAndPanic", "verified-internal-readiness"),
		new("FinalLink.ProviderResolution", "RuntimeProviderDefinition", "Explicit provider symbol kind and signature resolve from linked definitions", "MirRuntimeRequirementTests", "ExplicitProviderSymbolKindAndSignatureMustResolve", "verified-internal-readiness"),
		new("FinalLink.ProviderConformance", "RuntimeProviderDefinition", "Provider conformance and defaultability are verified", "MirRuntimeRequirementTests", "ProviderConformanceAndDefaultabilityAreVerified", "verified-internal-readiness"),
		new("FinalLink.ProviderVersion", "RuntimeRequirement", "Provider contract revision matches retained demand", "MirRuntimeRequirementTests", "ProviderContractVersionMustMatchRetainedRequirement", "verified-internal-readiness"),
		new("FinalLink.TargetFacts", "RuntimeTargetFacts", "Complete target facts are required for final validation", "MirRuntimeRequirementTests", "CompleteTargetFactsRequiredForFinalRuntimeValidation", "verified-internal-readiness"),
		new("FinalLink.ArtifactKind", "FinalRuntimeInputs", "All final artifact kinds share binding validation", "MirRuntimeRequirementTests", "ArtifactKindSharesFinalBindingValidation", "verified-internal-readiness"),
		new("FinalLink.ConfigurationDeferred", "RuntimePlanResolution", "Tooling validates definitions without resolving final providers", "MirRuntimeRequirementTests", "ToolingDoesNotResolveFinalProvider", "verified-internal-readiness"),
		new("Text.ScalarPlan.Text", "MirAllocationPlan", "UTF-8 character plan decodes each lead byte with actual width", "MirAllocationPanicTextTests", "CharsDecodesUtf8OnceWithActualWidth", "verified-internal-readiness"),
		new("Text.ScalarPlan.Panic", "MirPanicPlan", "Panic aborts without fallthrough", "MirAllocationPanicTextTests", "PanicAbortsWithoutFallthrough", "verified-internal-readiness"),
		new("Text.ScalarPlan.Runtime", "RuntimeRequirement", "Runtime model separates panic-only demand from allocation", "MirAllocationPanicTextTests", "RuntimeRequirementArchitectureSeparatesPanicAndAllocation", "verified-internal-readiness"),
		new("Operation.BoundDemandAndIdentity", "MirCallEffects", "Effect identity mismatch is rejected", "MirCallEffectsTests", "EffectIdentityMismatch", "verified"),
		new("Operation.CompleteInstructionContract", "MirFinalProof", "Final cleanup proof revision is checked", "MirFinalProofRevisionTests", "FinalCleanupProofRevision", "verified"),
		new("Operation.StorageValueOwner", "MirDestruction", "Destroy discharges only the selected owner", "MirDestructionTransactionTests", "DestroyDischargesOnlySelectedOwner", "verified"),
		new("Operation.ReplacingDestroyingTransaction", "MirDestruction", "Replacing callback cannot read the old value", "MirDestructionTransactionTests", "ReplacingCallbackCannotReadOldValue", "verified"),
		new("Operation.OwnerConditionalDisposition", "MirDestruction", "Conditional absence of old owner skips drop", "MirDestructionTransactionTests", "ConditionalNoOldOwnerSkipsDrop", "verified"),
		new("Operation.OutcomeAwareEffects", "EffectOutcome", "Outcome-specific effects are retained", "EffectOutcomeAcceptanceTests", "OutcomeSpecificEffects", "verified"),
		new("Operation.ImplementationBoundTrust", "EffectTrustClosure", "Local body effect change with unchanged signature invalidates proof", "EffectTrustClosureTests", "LocalBodyEffectChangeWithUnchangedSignatureInvalidatesProof", "verified"),
		new("Operation.LivenessRetention", "MirDataflow", "Non-returning kernel loop seeds reachable use", "MirDataflowSccTests", "NonreturningKernelLoopSeedsReachableUse", "verified"),
		new("Operation.CurrentDelegatePrecision", "EffectTrustClosure", "Known non-escaping delegate baseline is preserved", "EffectTrustClosureTests", "KnownNonEscapingDelegateBaselinePreserved", "verified"),
		new("Operation.BackingAllocatorTextReadiness", "RuntimeRequirement", "Runtime requirement architecture separates panic and allocation", "MirAllocationPanicTextTests", "RuntimeRequirementArchitectureSeparatesPanicAndAllocation", "verified-internal-readiness"),
		new("Operation.FinalProofVerification", "MirFinalProof", "Facts supplier is required for final proof", "MirFinalProofRevisionTests", "FactsSupplierRequiredForFinalProof", "verified"),
		new("Final08Gate.ReadinessClosure", "MirContractMatrix", "Gate remains deferred after M6 and requires INC09/10 rerun", "MirContractMatrixEvidenceTests", "FinalInc08GateRemainsDeferredAfterM6", "deferred-readiness")
	];

	[Fact]
	public void EveryContractMatrixRowHasAuthoritativeEvidence()
	{
		Assert.NotEmpty(Rows);
		var assembly = typeof(MirContractMatrixEvidenceTests).Assembly;
		foreach (var row in Rows)
		{
			Assert.False(string.IsNullOrWhiteSpace(row.Row));
			Assert.False(string.IsNullOrWhiteSpace(row.Owner));
			Assert.False(string.IsNullOrWhiteSpace(row.Contract));
			Assert.False(string.IsNullOrWhiteSpace(row.EvidenceType));
			var evidenceType = assembly.GetTypes().FirstOrDefault(type => type.Name == row.EvidenceType);
			Assert.NotNull(evidenceType);
			var method = evidenceType!.GetMethod(row.TestMethod, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
			Assert.NotNull(method);
			Assert.True(method!.GetCustomAttributes<FactAttribute>().Any()
				|| method.GetCustomAttributes<TheoryAttribute>().Any());
		}

		Assert.Contains(Rows, row => row.Row == "FinalLink.ProviderPlan" && row.Disposition == "verified-internal-readiness");
		Assert.Contains(Rows, row => row.Row == "Text.ScalarPlan.Runtime" && row.Disposition == "verified-internal-readiness");
		Assert.Contains(Rows, row => row.Row == "Operation.ImplementationBoundTrust" && row.Disposition == "verified");
		Assert.Equal(Rows.Length, Rows.Select(row => row.Row).Distinct(StringComparer.Ordinal).Count());
	}

	[Fact]
	public void FutureSeamFixturesAreLabeledInternalReadiness()
	{
		var internalTypes = new[]
		{
			typeof(RuntimeRequirement), typeof(FinalRuntimeInputs), typeof(AllocatorSelection), typeof(PanicSelection),
			typeof(RuntimePlanResolver), typeof(RuntimeRequirementCollector), typeof(RuntimeProviderBinding),
			typeof(RuntimeAdapterPlan), typeof(EffectGuaranteeAssumption), typeof(EffectLinkReconciler),
			typeof(EffectBoundaryResolver), typeof(EffectBaselineFacts), typeof(EffectTrustPolicy)
		};
		Assert.All(internalTypes, type =>
		{
			Assert.False(type.IsPublic);
			Assert.False(type.IsNestedPublic);
		});
		var root = FindRepositoryRoot();
		var runtimeTests = string.Join(" ", File.ReadAllText(
			Path.Combine(root, "src", "Cvolo.Tests", "MIR", "MirRuntimeRequirementTests.cs"))
			.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
		Assert.Contains("Internal readiness", runtimeTests, StringComparison.Ordinal);
		Assert.Contains("do not activate any", runtimeTests, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("public allocator", runtimeTests, StringComparison.OrdinalIgnoreCase);
		var matrixTests = string.Join(" ", File.ReadAllText(
			Path.Combine(root, "src", "Cvolo.Tests", "MIR", "MirContractMatrixEvidenceTests.cs"))
			.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
		Assert.Contains("do not activate any public", matrixTests, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void FinalInc08GateRemainsDeferredAfterM6()
	{
		var row = Assert.Single(Rows, candidate => candidate.Row == "Final08Gate.ReadinessClosure");
		Assert.Equal("deferred-readiness", row.Disposition);
		Assert.Contains(Rows, candidate => candidate.Row == "FinalLink.ProviderPlan" && candidate.Disposition == "verified-internal-readiness");
		Assert.Contains(Rows, candidate => candidate.Row == "Text.ScalarPlan.Runtime" && candidate.Disposition == "verified-internal-readiness");
		Assert.False(SharedPolicySeam.IsActivated);
		Assert.False(ThreadAuthorization.CrossThreadAuthorized);
		var root = FindRepositoryRoot();
		var acceptance = Path.GetFullPath(Path.Combine(root, "..", "CvoloIncs", "0.0.21", "inprogress", "INC11.7-Acceptance.md"));
		Assert.True(File.Exists(acceptance));
		Assert.DoesNotContain("final INC08 gate closed", File.ReadAllText(acceptance), StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void TextAndScalarReadinessDoesNotActivatePublicFeature()
	{
		var root = FindRepositoryRoot();
		var productionTypes = typeof(RuntimeRequirement).Assembly.GetExportedTypes();
		Assert.DoesNotContain(productionTypes, type => type.Namespace == typeof(RuntimeRequirement).Namespace);
		Assert.DoesNotContain(productionTypes, type => type.Name.Contains("RuntimeRequirement", StringComparison.Ordinal)
			|| type.Name.Contains("AllocatorSelection", StringComparison.Ordinal)
			|| type.Name.Contains("PanicSelection", StringComparison.Ordinal));
		Assert.False(SharedPolicySeam.IsActivated);
		Assert.True(SharedPolicySeam.IsCrosswalkClosed());
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		var textTests = File.ReadAllText(Path.Combine(root, "src", "Cvolo.Tests", "MIR", "MirAllocationPanicTextTests.cs"));
		Assert.Contains("RuntimeRequirementArchitectureSeparatesPanicAndAllocation", textTests, StringComparison.Ordinal);
	}

	[Fact]
	public void ProviderReadinessDoesNotActivatePublicFeature()
	{
		var row = Assert.Single(Rows, candidate => candidate.Row == "FinalLink.ProviderPlan");
		Assert.Equal("verified-internal-readiness", row.Disposition);
		var publicTypes = typeof(RuntimeRequirement).Assembly.GetExportedTypes();
		Assert.DoesNotContain(publicTypes, type => type.FullName?.Contains("FinalRuntimeInputs", StringComparison.Ordinal) == true);
		Assert.DoesNotContain(publicTypes, type => type.FullName?.Contains("RuntimeProviderBinding", StringComparison.Ordinal) == true);
		Assert.False(EffectTrustPolicy.CanGrantNoAlias(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "provider"));
		Assert.False(EffectTrustPolicy.CanGrantThreadAuthorization(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "provider"));
		Assert.False(EffectTrustPolicy.CanGrantSharedBorrow(EffectTrustAuthority.VerifiedCompilerPackageMetadata, "provider"));
		var root = FindRepositoryRoot();
		var docs = Path.GetFullPath(Path.Combine(root, "..", "CvoloIncs", "0.0.21", "inprogress", "INC11.7-Acceptance.md"));
		Assert.True(File.Exists(docs));
	}

	/// <summary>
	/// Changing the selected adapter or runtime input revision changes the
	/// resolution identity and invalidates old adapter receipts.
	/// </summary>
	[Fact]
	public void RuntimeInputChangeInvalidatesAdapterReceipt()
	{
		var baseline = new RuntimePlanResolution(true, [], [], [], [], false);
		var adapter = new RuntimeAdapterPlan(RuntimeHookFamily.DefaultAllocator,
			"adapter:default-allocator:runtime.allocator.v1", "runtime.allocator.v1", false, false, false);
		var changed = baseline with { Adapters = [adapter] };
		Assert.NotEqual(baseline.Revision, changed.Revision);
		var expectation = new EffectRuntimeProviderExpectation("DefaultAllocator", "runtime.allocator.v1",
			"cvolo_rt_alloc_v1", "abi.v1", 1)
		{
			AdapterIdentity = adapter.AdapterIdentity,
			RuntimeInputRevision = baseline.Revision
		};
		var stale = expectation with { RuntimeInputRevision = changed.Revision };
		Assert.NotEqual(expectation, stale);
	}

	/// <summary>
	/// Provider metadata or verified package trust never grants NoAlias,
	/// thread authorization or shared borrow policy.
	/// </summary>
	[Fact]
	public void ProviderMetadataNeverGrantsNoAliasOrThreadAuthorization()
	{
		foreach (var authority in Enum.GetValues<EffectTrustAuthority>())
		{
			Assert.False(EffectTrustPolicy.CanGrantNoAlias(authority, "runtime.allocator.v1"));
			Assert.False(EffectTrustPolicy.CanGrantThreadAuthorization(authority, "runtime.allocator.v1"));
			Assert.False(EffectTrustPolicy.CanGrantSharedBorrow(authority, "runtime.allocator.v1"));
		}
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			if (Directory.Exists(Path.Combine(current.FullName, "docs"))
				&& Directory.Exists(Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM")))
				return current.FullName;
			current = current.Parent;
		}

		throw new InvalidOperationException("Repository root was not found.");
	}
}
