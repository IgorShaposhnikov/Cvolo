using System.Reflection;
using Cvolo.Analysis.Effects;
using Cvolo.Analysis.MIR;
using Cvolo.Analysis.Ownership;

namespace Cvolo.Tests.MIR;

/// <summary>
/// Final static acceptance guard for the completed place dataflow ownership
/// and effect milestone. It verifies retirement ledger completeness, closed
/// policy tables, disabled shared authority, and production source boundaries.
/// </summary>
public sealed class MirAcceptanceClosureGuardTests
{
	private static readonly string[] EmitterForbiddenSymbols =
	[
		"OwnershipTransferFunction",
		"SelectCompatibilityCleanupOwners",
		"TypeEscapesHeap",
		"HasCompleteHeapCleanup",
		"HasCompleteOrdinaryHeapCleanup",
		"HasCompleteExactHeapCleanup",
		"HasCompletePartialHeapCleanup",
		"skipHeapFree",
		"ResolvedAssignments",
		"ResolvedWholeOwnerMoves",
		"ResolvedConditionalArrayResults",
		"ResolvedOwnedProjectionMoves",
		"ResolvedIsLiveQueries",
		"ResolvedCapturedIndexLoans",
		"ResolvedDynamicMoves",
		"ResolvedReferenceRebinds",
		"ResolvedDeclarationMoves",
		"GetResolvedWholeOwnerMove",
		"GetResolvedOwnedProjectionMove",
		"GetResolvedConditionalArrayResult",
		"GetDirectHeapReturnPlan"
	];

	private static readonly string[] MirForbiddenOwnershipMaps =
	[
		"ResolvedAssignments",
		"ResolvedWholeOwnerMoves",
		"ResolvedConditionalArrayResults",
		"ResolvedOwnedProjectionMoves",
		"ResolvedIsLiveQueries",
		"ResolvedCapturedIndexLoans",
		"ResolvedDynamicMoves",
		"ResolvedReferenceRebinds",
		"ResolvedDeclarationMoves",
		"GetResolvedWholeOwnerMove",
		"GetResolvedOwnedProjectionMove",
		"GetResolvedConditionalArrayResult"
	];

	private static readonly string[] ExcludedFeatureMarkers =
	[
		"PackageAliasSyntax",
		"PackageAliasGrammar",
		"SharedRefvar",
		"SharedRefVar",
		"ReferenceCounted",
		"GarbageCollector",
		"CompileTimeExecut",
		"ConstGeneric",
		"ConstPackGeneric",
		"PackGeneric",
		"ReflectionFeature",
		"ReflectionSyntax",
		"TheoremProver",
		"NewEra",
		"RuntimeLock"
	];

	private static readonly string[] RequiredScenarioNames =
	[
		"ScopedStorageIdentity", "FieldProjectionPhysicalReorder", "UnionPayloadOverlap",
		"DynamicIndexEvaluatedOnce", "AliasUnknownInvalidatesProof", "ProvenDisjointProjection",
		"ConditionalMoveJoin", "LoopReinitialization", "LoopMovedBackedge", "UnreachablePredecessor",
		"PartialFieldMove", "PartialInitializationExit", "ActiveVariantReplacement",
		"OptionNoneVersusUnavailable", "ResultPayloadTransfer", "DynamicSlotLiveProof",
		"DynamicSlotIndexChange", "DynamicSlotMoveTwice", "DynamicSlotReplacement",
		"DynamicSlotBorrowConflict", "DynamicSlotFalseOutOfRange", "FakeIsLiveExtension",
		"DynamicArrayMetadataAbi", "StaticArrayNoFlag", "DynamicArrayLoopCleanup",
		"ForeachUnavailableElement", "BorrowLastUseReceiver", "BorrowInnerBlock",
		"BorrowJoinAndBackedge", "BorrowUnknownCallEffect", "DelegateSnapshotCopy",
		"DelegateMoveCapture", "DelegateMovedCaptureConsumption", "DelegateRefCapture",
		"DelegateAliasLiveness", "DelegateFinalAliasExpiry", "DelegateNestedCapture",
		"DelegateReceiverBorrow", "DelegateDirectBorrowedBindingCapture",
		"DelegateMutableCapabilityCapture", "DelegateReadonlyAggregateCapture",
		"DelegateLexicalEnvironmentCleanup", "DelegateArgumentEnvironment",
		"DelegateConditionalFormation", "DelegateLoopEnvironment", "DelegateEscapesOwnerBlock",
		"DelegateParameterReturn", "DelegateReferenceParameterExposure",
		"DelegateViewParameterExposure", "DelegateLocalForwarding", "DelegateEscapingRefvarStore",
		"DelegateStaticRefvarStore", "DelegateEscapingProjectedStore",
		"DelegateEscapingAggregateStore", "DelegateAllStaticAggregateStore",
		"DelegateOptionalInactivePayload", "DelegateGenericEscape", "DelegateSafeTier",
		"TwoAllocationsReturnOne", "ErrorBranchResourceCleanup", "DeferAndDestructorEffects",
		"ConditionalDeferRegistration", "CleanupStaleProofRejected", "CleanupWrongOwnerRejected",
		"CleanupMissingOwnerRejected", "BorrowSurvivesInvalidationRejected",
		"NoAliasIndependentProof", "SharedPolicySeam", "StorageReuseDoesNotReviveBorrow",
		"AvailabilityIndependentOfStorageValidity", "PartialAggregateTransfer",
		"DynamicSlotStrongWeakUpdate", "ConditionalOwnerCleanup", "ReplacingCallbackCannotReadOldValue",
		"CleanupAuthorityScopedToAction", "ReplacementDoesNotLoseStagedOwner",
		"NonReturningDestructorHasNoNormalInstall", "OutcomeSpecificEffects",
		"ErrorDoesNotUndoEntryMove", "EffectIdentityMismatch", "UnknownCallbackEffectsConservative",
		"BorrowUseInInfiniteScc", "NoUseInfiniteScc", "WeakKillPreservesPossibleAlias",
		"NestedDelegateContextRetention", "DelegateAggregateAllStaticAndMixed",
		"FinalCleanupProofRevision", "AllocationDischargesExactIdentity",
		"ApprovedFailureEffectsBeforeEdge", "NonReturnEffectsWithoutSuccessor",
		"MixedReturnFailureAndTermination", "MissingOutcomeCannotProveNoReturn",
		"CallbackInvalidatesOutcomeProof", "UnknownCallbackWidensTargets",
		"CallbackChangesAliasBeforeEffect", "OutcomeOwnerTransferNotDuplicated",
		"CompositeProjectionCoverageRequired", "UntrustedOutcomeGuaranteeRejected",
		"LocalResourceOverwrite", "FieldOverwrite", "FieldMove", "ReinitializeMovedField",
		"SiblingMoveReplacement", "LiveSiblingOverwrite", "OldDestinationPreservedWhenRhsErr",
		"PartialArrayFullAndHoles", "BorrowedBackingNeverFreed", "ZeroByteLogicalOwner",
		"DestructorCallbackReentrancy", "NonreturningTermination"
	];

	/// <summary>
	/// Every retirement ledger entry carries a complete owner, disposition,
	/// contract, replacement, and gate assignment, with deferred cutover rows
	/// explicitly marked for replacement.
	/// </summary>
	[Fact]
	public void RetirementLedgerRowsAreCompleteAndCutoverOwned()
	{
		Assert.True(MirRetirementLedger.IsComplete());
		Assert.True(MirRetirementLedger.RetiredAuthoritiesAwaitCutover());
		Assert.NotEmpty(MirRetirementLedger.Entries);
		Assert.All(MirRetirementLedger.Entries, entry =>
		{
			Assert.False(string.IsNullOrWhiteSpace(entry.Helper));
			Assert.False(string.IsNullOrWhiteSpace(entry.Owner));
			Assert.False(string.IsNullOrWhiteSpace(entry.Contract));
			Assert.False(string.IsNullOrWhiteSpace(entry.Replacement));
			Assert.True(Enum.IsDefined(entry.Disposition));
			Assert.True(Enum.IsDefined(entry.Gate));
			Assert.True(Enum.IsDefined(entry.CutoverOwner));
			var deferred = entry.CutoverOwner == MirRetirementCutoverOwner.DeferredCompatibilityCutover;
			Assert.Equal(deferred, entry.ReplacementRequired);
		});
	}

	/// <summary>
	/// Ownership and effect policy tables are closed and the shared borrowing
	/// permission remains disabled; no unresolved permission is approved.
	/// </summary>
	[Fact]
	public void PolicyTablesAreClosedAndSharedRemainsDisabled()
	{
		Assert.True(MirOwnershipPolicyVerifier.IsClosed());
		Assert.True(OwnershipPolicyTable.IsClosed());
		Assert.True(EffectPolicyTable.IsClosed());
		Assert.False(OwnershipPolicyTable.IsPermitted(OwnershipOperationFamily.SharedBorrow));
		Assert.False(EffectPolicyTable.IsPermitted(EffectOperationFamily.SharedBorrowEffect));
		Assert.False(SharedPolicySeam.IsActivated);
		Assert.True(SharedPolicySeam.IsCrosswalkClosed());
		Assert.All(OwnershipPolicyTable.Rows, row => Assert.True(Enum.IsDefined(row.Gate)));
		Assert.All(EffectPolicyTable.Rows, row => Assert.True(Enum.IsDefined(row.Gate)));
	}

	/// <summary>
	/// Production emitter and MIR ownership/effect paths contain no forbidden
	/// legacy authority, and excluded features have no activation hooks.
	/// </summary>
	[Fact]
	public void ProductionSourcesRespectRetirementAndExclusionBoundaries()
	{
		var root = FindRepositoryRoot();
		var emitterRoot = Path.Combine(root, "src", "Cvolo.Emitter.LLVM");
		var emitterFiles = Directory.EnumerateFiles(emitterRoot, "*.cs", SearchOption.AllDirectories).ToArray();
		Assert.NotEmpty(emitterFiles);
		foreach (var file in emitterFiles)
		{
			var source = File.ReadAllText(file);
			foreach (var symbol in EmitterForbiddenSymbols)
			{
				Assert.DoesNotContain(symbol, source, StringComparison.Ordinal);
			}
		}

		var mirRoot = Path.Combine(root, "src", "Cvolo.Analysis", "MIR");
		var ledger = Path.Combine(mirRoot, "Verification", "MirEffectRevisionBoundary.cs");
		var mirFiles = Directory.EnumerateFiles(mirRoot, "*.cs", SearchOption.AllDirectories)
			.Where(file => !string.Equals(file, ledger, StringComparison.OrdinalIgnoreCase))
			.ToArray();
		Assert.NotEmpty(mirFiles);
		foreach (var file in mirFiles)
		{
			var source = File.ReadAllText(file);
			foreach (var symbol in MirForbiddenOwnershipMaps)
			{
				Assert.DoesNotContain(symbol, source, StringComparison.Ordinal);
			}
			Assert.DoesNotContain("new OwnershipAnalyzer", source, StringComparison.Ordinal);
		}

		var sourceRoot = Path.Combine(root, "src");
		var excludedRoots = Directory.EnumerateDirectories(sourceRoot, "Cvolo*", SearchOption.TopDirectoryOnly)
			.Where(directory =>
			{
				var name = Path.GetFileName(directory);
				return !name.Contains("Tests", StringComparison.OrdinalIgnoreCase)
					&& !name.Contains("Benchmarks", StringComparison.OrdinalIgnoreCase);
			})
			.ToArray();
		var excludedFiles = excludedRoots.Where(Directory.Exists)
			.SelectMany(directory => Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
			.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
				&& !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
			.ToArray();
		Assert.NotEmpty(excludedFiles);
		foreach (var file in excludedFiles)
		{
			var source = File.ReadAllText(file);
			foreach (var marker in ExcludedFeatureMarkers)
			{
				Assert.DoesNotContain(marker, source, StringComparison.Ordinal);
			}
		}
	}

	/// <summary>
	/// Every required matrix scenario is backed by an executable test method
	/// in the acceptance test assembly, not merely named in prose.
	/// </summary>
	[Fact]
	public void RequiredScenarioNamesHaveExecutableTests()
	{
		var assembly = typeof(MirAcceptanceClosureGuardTests).Assembly;
		var testMethods = assembly.GetTypes()
			.SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
			.Select(method => method.Name)
			.ToHashSet(StringComparer.Ordinal);
		foreach (var scenario in RequiredScenarioNames)
		{
			Assert.Contains(scenario, testMethods);
		}
	}

	private static string FindRepositoryRoot()
	{
		var current = new DirectoryInfo(AppContext.BaseDirectory);
		while (current is not null)
		{
			var docs = Path.Combine(current.FullName, "docs");
			var emitter = Path.Combine(current.FullName, "src", "Cvolo.Emitter.LLVM");
			if (Directory.Exists(docs) && Directory.Exists(emitter))
			{
				return current.FullName;
			}

			current = current.Parent;
		}

		throw new InvalidOperationException("Cannot locate repository root.");
	}
}
