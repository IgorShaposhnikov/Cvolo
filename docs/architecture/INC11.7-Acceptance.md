# INC 11.7 Acceptance — Places Dataflow Ownership and Effects

## 1. Execution identity and environment

- **Acceptance revision / execution SHA:** `ad5359de3c116e9aa9d438ee33ecb7f9c0a60d85`
- **Branch:** `develop/0.0.21-architecture`
- **Baseline pin:** `d60bfa6e10c628b5e6089d29cb25b63325f41ae0`
- **Platform:** Windows x64; .NET SDK 11.0.101; LLVM/Clang 22.1.8 at `C:\Program Files\LLVM\bin`
- **Host triple:** `x86_64-pc-windows-msvc`; target matrices exercise `i686` and `x86_64`
- **Clean build commands:**
  - `rtk dotnet build src/Cvolo.slnx -c Debug --no-incremental --nologo -v:minimal`
  - `rtk dotnet build src/Cvolo.slnx -c Release --no-incremental --nologo -v:minimal`
- **Seven-project gate command shape:** `rtk dotnet test <project> --no-build --no-restore -c Debug|Release --nologo --logger "console;verbosity=minimal" -- RunConfiguration.TestSessionTimeout=1800000`
- Projects: `Cvolo.Tests.Base`, `Cvolo.Tests.Observability`, `Cvolo.Tests.Std`, `Cvolo.Tests.Packaging`, `Cvolo.Tests.Packages`, `Cvolo.Tests`, `Cvolo.Tests.Tooling`.

### Clean build and seven-project test result

Build and full-gate counts from the final I9 execution. No tests were skipped or weakened to obtain the result.

- Debug clean build: **23 projects, 0 errors, 623 warnings**
- Release clean build: **23 projects, 0 errors, 622 warnings**

| Project | Debug passed / failed / skipped | Release passed / failed / skipped |
| --- | --- | --- |
| `Cvolo.Tests.Base` | 8 / 0 / 0 | 8 / 0 / 0 |
| `Cvolo.Tests.Observability` | 86 / 0 / 0 | 86 / 0 / 0 |
| `Cvolo.Tests.Std` | 11 / 0 / 0 | 11 / 0 / 0 |
| `Cvolo.Tests.Packaging` | 390 / 0 / 0 | 390 / 0 / 0 |
| `Cvolo.Tests.Packages` | 69 / 0 / 0 | 69 / 0 / 0 |
| `Cvolo.Tests` | 5037 / 0 / 0 | 5037 / 0 / 0 |
| `Cvolo.Tests.Tooling` | 1250 / 1 / 0 | 1250 / 1 / 0 |
| **Total** | **6851 / 1 / 0** | **6851 / 1 / 0** |

The single failure in each configuration is the pre-existing wall-clock timing test `LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_Returns_TheAggregateFields` (Debug 8890 ms, Release 5896 ms against the 5000 ms automatic-completion threshold), matching the environment-only timing failure recorded in the INC 11.6 baseline. It is reported explicitly rather than skipped, masked, or weakened; it is not an ownership, effect, or acceptance-assertion failure. All other 6851 executed tests passed with 0 skipped in both configurations.

## 2. Scope, frozen boundaries, and nonactivation

INC 11.7 implements the internal canonical place, ownership/borrow/delegate/retention, effect summary, cleanup transaction, proof-revision, and verification contracts over existing supported Cvolo source syntax. Shared Refvar / shared borrowing remains a closed, inactive policy seam (`SharedPolicySeam.IsActivated == false`, `OwnershipPolicyTable.IsPermitted(SharedBorrow) == false`, `EffectPolicyTable.IsPermitted(SharedBorrowEffect) == false`).

No public package alias grammar, reflection, const or pack generics, CTFE, general theorem proving, New Era feature activation, new public source syntax, Shared refvar activation, runtime locks, reference counting, or garbage collection was added. INC 11.8 owns final unified-pipeline cutover and final retirement of remaining compatibility authorities (legacy source emission/normalization and remaining `Resolved*` compatibility maps).

## 3. Normative closed policy matrix and gate decisions

### 3.1 Operation permission matrix

| Operation family | Policy gate | Normative basis | Decision | Evidence |
| --- | --- | --- | --- | --- |
| `PlaceStorage` | `G-OWN` | §8 place identity | Approved | `OwnershipPolicyTable`, `PlaceIdentityTests`, `PlaceIdentityAndOverlapAcceptanceTests` |
| `PlaceFieldProjection` | `G-OWN` | §8 logical field identity | Approved | `OwnershipPolicyTable`, `PlaceIdentityAndOverlapAcceptanceTests` |
| `PlaceIndexProjection` | `G-FLOW` | §12 indexed projection | Approved | `OwnershipPolicyTable`, `OwnershipIndexedAcceptanceTests` |
| `HeapOwnerAcquisition` | `G-OWN` | §9 storage/owner/resource identity | Approved | `OwnershipPolicyTable`, `AllocationTraceTests` |
| `OwnerStageMove` | `G-FLOW` | §§9, 34 move/replacement order | Approved | `OwnershipPolicyTable`, `OwnershipMovePathsTests`, `OwnershipRuntimeTraceTests` |
| `OwnerReplacement` | `G-FLOW` | §§9, 34–35 replacement transaction | Approved | `OwnershipPolicyTable`, `CleanupTransactionAcceptanceTests`, `MirDestructionTransactionTests` |
| `OwnerDestruction` | `G-OWN` | §§10, 32.2 exact cleanup | Approved | `OwnershipPolicyTable`, `MirCleanupPlannerTests`, `MirDestructionTransactionTests` |
| `OwnerReturnTransfer` | `G-FLOW` | §11 transfer/return staging | Approved | `OwnershipPolicyTable`, `MirCleanupPlannerTests`, `MemoryTests` |
| `OwnerCallTransfer` | `G-FLOW` | §11 call transfer and effect summary | Approved | `OwnershipPolicyTable`, `MirCallEffectsTests`, `EffectSummaryTests` |
| `OwnerDeferredCleanup` | `G-OWN` | §10 defer/destructor ordering | Approved | `OwnershipPolicyTable`, `CleanupTransactionAcceptanceTests`, `DeferTests` |
| `ConditionalOwnerJoin` | `G-FLOW` | §§8, 32.2 may-join | Approved | `OwnershipPolicyTable`, `PlaceDataflowAcceptanceTests` |
| `BorrowRead` | `G-COPY` | §13 borrow/read capability | Approved | `OwnershipPolicyTable`, `BorrowRetentionAcceptanceTests` |
| `BorrowWrite` | `G-COPY` | §13 exclusive write policy | Approved | `OwnershipPolicyTable`, `BorrowCapabilityTests` |
| `SharedBorrow` | `G-SHARED` | §38 future shared crosswalk | **Blocked / inactive** | `EffectOutcomeAcceptanceTests.SharedPolicySeam`, `NoAliasPolicyTests.SharedPolicySeamDoesNotActivateSourceSyntax`, `PolicyGateTests`, `MirScopeBoundaryTests` |

| Effect family | Policy gate | Decision | Evidence |
| --- | --- | --- | --- |
| `StorageFlow` | `G-FLOW` | Approved | `EffectPolicyTable`, `EffectSummaryTests` |
| `CallEffectsClassification` | `G-FLOW` | Approved | `EffectPolicyTable`, `MirEffectAnalysisAcceptanceTests` |
| `OwnerMoveEffect` | `G-FLOW` | Approved | `EffectPolicyTable`, `EffectOutcomeAcceptanceTests`, `EffectOutcomeTests` |
| `CleanupElaboration` | `G-OWN` | Approved | `EffectPolicyTable`, `CleanupTransactionAcceptanceTests`, `MirFinalProofRevisionTests` |
| `ExitProjection` | `G-FLOW` | Approved | `EffectPolicyTable`, `EffectCompositionTests` |
| `DeferredCleanup` | `G-OWN` | Approved | `EffectPolicyTable`, `CleanupTransactionAcceptanceTests` |
| `DynamicIndexedLiveGuard` | `G-FLOW` | Approved | `EffectPolicyTable`, `OwnershipIndexedAcceptanceTests`, `DynamicIndexedOwnershipTests` |
| `SharedBorrowEffect` | `G-SHARED` | **Blocked / inactive** | `EffectOutcomeAcceptanceTests.SharedPolicySeam`, `NoAliasPolicyTests.SharedPolicySeamDoesNotActivateSourceSyntax`, `MirScopeBoundaryTests` |

### 3.2 D01a and evidence gates

| Gate | Decision | Evidence and disposition |
| --- | --- | --- |
| `D01a` | **Approved for recorded current-supported operations; legacy blanks remain blocked** | D01a-R1/R2 blanket heap-suppression hazard reproduced and removed (`OwnershipTransferFunction`, `SelectCompatibilityCleanupOwners`, `TypeEscapesHeap`); D01a-R3 destructor receiver/reentrancy authority is action-scoped and tested by `MirDestructionTransactionTests.ReplacingCallbackCannotReadOldValue`, `CleanupAuthorityScopedToAction`, `ReentrantCallbackCannotReadOldValue`; every current operation family is represented in the closed tables. No default allow and no implicit shared permission. |
| `G-OWN` | **Approved** | Closed `OwnershipPolicyTable`, owner/resource lineages, canonical places, cleanup authority, and runtime exact-drop evidence. `Shared` rows excluded. |
| `G-FLOW` | **Approved** | Finite may-join ownership flow, worklist/SCC liveness, move/replacement ordering, and effect outcome partitions. |
| `G-COPY` | **Approved** | Borrow capability, retention/provenance, delegate snapshot/move/ref capture, and no-alias independent proof boundaries. |
| `G-SHARED` | **Blocked / inactive (readiness seam only)** | `SharedPolicySeam` closed and inactive; no source syntax or runtime implementation; future work remains outside 11.7. |

No normative permission/order/capture/conflict row remains open as accepted behavior.

## 4. Domain catalogue: lattice, transfer, join, invalidation

| Domain | Lattice / join | Transfer | Invalidation | Normative clauses | Evidence |
| --- | --- | --- | --- | --- | --- |
| Canonical place identity and overlap | ProvenEqual/ProvenDisjoint/MayOverlap/Unknown classification; structural relation | Field, fixed-index, variant payload, dynamic evaluated index | Unknown alias/provenance incomplete invalidates dependent proof | §§8, 12 | `PlaceIdentityTests`, `PlaceOverlapTests`, `PlaceIdentityAndOverlapAcceptanceTests` |
| Ownership state | May-alternative worlds over canonical place -> availability/owner/resource/storage/variant; union join with structural dedup | Initialize, reinitialize, move, stage replacement, complete replacement, destroy/discharge, active variant refinement | Overlapping storage predicates and non-equivalent dependencies | §§8–9, 34–35 | `OwnershipDomainTestKit`, `OwnershipStateMachineTests`, `OwnershipJoinTests`, `PlaceDataflowAcceptanceTests` |
| Borrow/retention liveness | Backward must-liveness / reachability over CFG with SCC fixed point | Use, receiver use, unknown effect, weak kill, rebind, expiry | Last use, unknown callback/effect, protected outer reference, weak kill keeps alias | §13 | `BorrowLivenessTests`, `BorrowCapabilityTests`, `RetentionGraphTests`, `BorrowRetentionAcceptanceTests` |
| Delegate capture/escape | Frozen safe delegate value/context lattice | Snapshot copy, move capture, ref capture, nested capture, receiver borrow | Escape/store validation rejects environment/borrow escape invalidly | §14 | `DelegateRetentionTests`, `DelegateCaptureEscapeAcceptanceTests` |
| Dynamic indexed ownership | Per-slot availability/candidate state with runtime-check refinement | Fixed/dynamic slot identity, evaluated index capture, strong/weak update, whole-array transport | Index/version change, stale proof, unavailable candidate, out-of-range | §12 | `DynamicIndexedOwnershipTests`, `OwnershipIndexedAcceptanceTests` |
| Effect summary/outcome partition | Per-outcome facts/effects with common-effect intersection; explicit failure/termination partitions | Composition sequence, join of guaranteed facts, callback widening, entry transfers | Callback mutation, unverified trust, unknown outcome, malformed coverage | §§28, 39 | `EffectSummaryTests`, `EffectOutcomeTests`, `EffectCompositionTests`, `EffectOutcomeAcceptanceTests`, `MirEffectAnalysisAcceptanceTests` |
| Cleanup obligations/transaction | Exact owner/allocation obligations per exit edge; action-scoped authority state machine | Stage, begin replacement/destruction, complete old/install new, end, child action | Phase violation, stale proof, reentrant callback old-value access, allocator mismatch | §§32.2, 39, 41.11 | `MirCleanupPlannerTests`, `MirDestructionTransactionTests`, `CleanupTransactionAcceptanceTests`, `MirFinalProofRevisionTests` |
| Final proof revision | Final-fact closure digest bound to graph revision, target, policy, call effects, cleanup facts | Issue proof only from supplier; preserve only with explicit validation | Graph remap/elaboration, fact mutation, wrong target/policy/ABI, ghost proof | §§28, 41.10–41.11 | `MirFinalProofRevisionTests`, `MirEffectRevisionBoundary` |

## 5. M0 hazard reproducers and defect disposition

| Hazard / defect | Reproducer | Disposition |
| --- | --- | --- |
| Blanket heap cleanup suppression and source ownership transfer hint (`OwnershipTransferFunction`, `SelectCompatibilityCleanupOwners`, `TypeEscapesHeap`) | I1 hazard tests and legacy-source guard tests | Removed from production emitter; source guards enforce absence (`OwnershipRetirementTests`, `MirAcceptanceClosureGuardTests`). |
| Missing final proof facts supplier | `MirFinalProofRevisionTests.FactsSupplierRequiredForFinalProof` | Proof issuance requires revision-bound supplier; no fallback to legacy syntax maps. |
| Stale cleanup/ownership/effect facts after elaboration | `CleanupInsertionInvalidatesOldProof`, `PostElaborationOwnershipReanalysisExists`, `PostElaborationEffectReanalysisExists`, `CleanupStaleProofRejected` | Fresh revision closure required; stale proof rejected. |
| Reentrant callback read of old value while replacing | `MirDestructionTransactionTests.ReplacingCallbackCannotReadOldValue`, `ReentrantCallbackCannotReadOldValue` | Cleanup authority is action-scoped; old-value callback access rejected. |
| Shared-refvar policy leak into current source/runtime | `EffectOutcomeAcceptanceTests.SharedPolicySeam`, `NoAliasPolicyTests.SharedPolicySeamDoesNotActivateSourceSyntax`, `PolicyGateTests`, `MirScopeBoundaryTests` | Gate remains closed/inactive; no source or runtime activation. |
| Unbound heap factory released returned heap graph during cleanup | `UnboundSandboxTests.Increment7_RingBufferFactory_Runs`, `UnsafeSandboxTests.Increment8_DestructiveCastOnHeapHandle_Compile_And_Run` | Replaced blanket unbound heap-cleanup suppression with owner-scoped escape closure in `FunctionEmitter`; only heap owners reachable from the returned reference graph transfer to the caller. |
| Reference reassignment through a heap-bearing type wrote through the referent | `UnboundSandboxTests.Increment7_RingBufferFactory_Runs` | Restored reference rebind classification for heap-bearing reference targets using `FunctionCodegenContext.CarriesHeapReference`; old removed helper remains absent. |

## 6. Scenario matrices

### 6.1 §18 and §41.11 place/dataflow/ownership/borrow/delegate/dynamic/cleanup matrix

| Scenario | Primary fixture/test evidence |
| --- | --- |
| `ScopedStorageIdentity` | `PlaceIdentityAndOverlapAcceptanceTests` / `PlaceOverlapTests` |
| `FieldProjectionPhysicalReorder` | `PlaceIdentityAndOverlapAcceptanceTests` / `PlaceOverlapTests` |
| `UnionPayloadOverlap` | `PlaceIdentityAndOverlapAcceptanceTests` / `PlaceOverlapTests` |
| `DynamicIndexEvaluatedOnce` | `OwnershipIndexedAcceptanceTests` / `DynamicIndexedOwnershipTests` |
| `AliasUnknownInvalidatesProof` | `PlaceIdentityAndOverlapAcceptanceTests` / `PlaceOverlapTests` |
| `ProvenDisjointProjection` | `PlaceIdentityAndOverlapAcceptanceTests` / `PlaceOverlapTests` |
| `ConditionalMoveJoin` | `PlaceDataflowAcceptanceTests` / `OwnershipJoinTests` |
| `LoopReinitialization` | `OwnershipJoinTests` |
| `LoopMovedBackedge` | `OwnershipJoinTests` |
| `UnreachablePredecessor` | `PlaceDataflowAcceptanceTests` / `OwnershipJoinTests` |
| `PartialFieldMove` | `OwnershipStateMachineTests` |
| `PartialInitializationExit` | `PlaceDataflowAcceptanceTests` / `OwnershipJoinTests` / `MirCleanupPlannerTests` |
| `ActiveVariantReplacement` | `PlaceDataflowAcceptanceTests` / `OwnershipJoinTests` |
| `OptionNoneVersusUnavailable` | `PlaceDataflowAcceptanceTests` / `OwnershipJoinTests` / `MirCleanupPlannerTests` |
| `ResultPayloadTransfer` | `OwnershipJoinTests` / `MirCleanupPlannerTests` |
| `DynamicSlotLiveProof` | `DynamicIndexedOwnershipTests` |
| `DynamicSlotIndexChange` | `DynamicIndexedOwnershipTests` |
| `DynamicSlotMoveTwice` | `OwnershipIndexedAcceptanceTests` / `DynamicIndexedOwnershipTests` |
| `DynamicSlotReplacement` | `OwnershipIndexedAcceptanceTests` / `DynamicIndexedOwnershipTests` |
| `DynamicSlotBorrowConflict` | `DynamicIndexedOwnershipTests` |
| `DynamicSlotFalseOutOfRange` | `OwnershipIndexedAcceptanceTests` / `DynamicIndexedOwnershipTests` |
| `FakeIsLiveExtension` | `DynamicIndexedOwnershipTests` |
| `DynamicArrayMetadataAbi` | `DynamicIndexedOwnershipTests` |
| `StaticArrayNoFlag` | `OwnershipIndexedAcceptanceTests` / `DynamicIndexedOwnershipTests` |
| `DynamicArrayLoopCleanup` | `DynamicIndexedOwnershipTests` |
| `ForeachUnavailableElement` | `DynamicIndexedOwnershipTests` |
| `BorrowLastUseReceiver` | `BorrowRetentionAcceptanceTests` / `BorrowLivenessTests` |
| `BorrowInnerBlock` | `BorrowLivenessTests` |
| `BorrowJoinAndBackedge` | `BorrowLivenessTests` |
| `BorrowUnknownCallEffect` | `BorrowLivenessTests` |
| `DelegateSnapshotCopy` | `DelegateCaptureEscapeAcceptanceTests` / `DelegateRetentionTests` |
| `DelegateMoveCapture` | `DelegateCaptureEscapeAcceptanceTests` / `DelegateRetentionTests` |
| `DelegateMovedCaptureConsumption` | `DelegateRetentionTests` |
| `DelegateRefCapture` | `DelegateCaptureEscapeAcceptanceTests` / `DelegateRetentionTests` |
| `DelegateAliasLiveness` | `DelegateRetentionTests` / `BorrowLivenessTests` |
| `DelegateFinalAliasExpiry` | `DelegateCaptureEscapeAcceptanceTests` / `DelegateRetentionTests` |
| `DelegateNestedCapture` | `DelegateRetentionTests` |
| `DelegateReceiverBorrow` | `DelegateCaptureEscapeAcceptanceTests` / `DelegateRetentionTests` |
| `DelegateDirectBorrowedBindingCapture` | `DelegateRetentionTests` |
| `DelegateMutableCapabilityCapture` | `DelegateRetentionTests` |
| `DelegateReadonlyAggregateCapture` | `DelegateRetentionTests` |
| `DelegateLexicalEnvironmentCleanup` | `DelegateRetentionTests` |
| `DelegateArgumentEnvironment` | `DelegateRetentionTests` |
| `DelegateConditionalFormation` | `DelegateRetentionTests` |
| `DelegateLoopEnvironment` | `DelegateRetentionTests` |
| `DelegateEscapesOwnerBlock` | `DelegateRetentionTests` |
| `DelegateParameterReturn` | `DelegateRetentionTests` |
| `DelegateReferenceParameterExposure` | `DelegateRetentionTests` |
| `DelegateViewParameterExposure` | `DelegateRetentionTests` |
| `DelegateLocalForwarding` | `DelegateRetentionTests` |
| `DelegateEscapingRefvarStore` | `DelegateRetentionTests` |
| `DelegateStaticRefvarStore` | `DelegateRetentionTests` |
| `DelegateEscapingProjectedStore` | `DelegateRetentionTests` |
| `DelegateEscapingAggregateStore` | `DelegateRetentionTests` |
| `DelegateAllStaticAggregateStore` | `DelegateRetentionTests` |
| `DelegateOptionalInactivePayload` | `DelegateRetentionTests` |
| `DelegateGenericEscape` | `DelegateRetentionTests` |
| `DelegateSafeTier` | `DelegateRetentionTests` |
| `TwoAllocationsReturnOne` | `MirCleanupPlannerTests` |
| `ErrorBranchResourceCleanup` | `MirCleanupPlannerTests` |
| `DeferAndDestructorEffects` | `CleanupTransactionAcceptanceTests` / `MirCleanupPlannerTests` |
| `ConditionalDeferRegistration` | `CleanupTransactionAcceptanceTests` / `MirCleanupPlannerTests` |
| `CleanupStaleProofRejected` | `CleanupTransactionAcceptanceTests` |
| `CleanupWrongOwnerRejected` | `MirCleanupPlannerTests` / `MirDestructionTransactionTests` |
| `CleanupMissingOwnerRejected` | `MirCleanupPlannerTests` |
| `BorrowSurvivesInvalidationRejected` | `MirCleanupPlannerTests` / `BorrowCapabilityTests` |
| `NoAliasIndependentProof` | `NoAliasPolicyTests` / `MirEffectAnalysisAcceptanceTests` |
| `SharedPolicySeam` | `EffectOutcomeAcceptanceTests` / `NoAliasPolicyTests` / `MirAcceptanceClosureGuardTests` |

### 6.2 §32.2 focused ownership/dynamic/delegate/effect/cleanup matrix

| Scenario | Primary fixture/test evidence |
| --- | --- |
| `StorageReuseDoesNotReviveBorrow` | `BorrowRetentionAcceptanceTests` |
| `AvailabilityIndependentOfStorageValidity` | `BorrowRetentionAcceptanceTests` |
| `PartialAggregateTransfer` | `MirCleanupPlannerTests` / `OwnershipLegalityMatrixTests` |
| `DynamicSlotStrongWeakUpdate` | `DynamicIndexedOwnershipTests` |
| `ConditionalOwnerCleanup` | `CleanupTransactionAcceptanceTests` / `MirCleanupPlannerTests` |
| `ReplacingCallbackCannotReadOldValue` | `MirDestructionTransactionTests` |
| `CleanupAuthorityScopedToAction` | `MirDestructionTransactionTests` |
| `ReplacementDoesNotLoseStagedOwner` | `MirDestructionTransactionTests` |
| `NonReturningDestructorHasNoNormalInstall` | `MirCleanupPlannerTests` / `MirDestructionTransactionTests` |
| `OutcomeSpecificEffects` | `EffectOutcomeAcceptanceTests` / `EffectSummaryTests` |
| `ErrorDoesNotUndoEntryMove` | `EffectOutcomeAcceptanceTests` / `EffectOutcomeTests` |
| `EffectIdentityMismatch` | `EffectSummaryTests` |
| `UnknownCallbackEffectsConservative` | `EffectCompositionTests` |
| `BorrowUseInInfiniteScc` | `BorrowLivenessTests` |
| `NoUseInfiniteScc` | `BorrowLivenessTests` |
| `WeakKillPreservesPossibleAlias` | `BorrowLivenessTests` |
| `NestedDelegateContextRetention` | `DelegateRetentionTests` |
| `DelegateAggregateAllStaticAndMixed` | `DelegateRetentionTests` |
| `FinalCleanupProofRevision` | `MirFinalProofRevisionTests` |
| `AllocationDischargesExactIdentity` | `MirCleanupPlannerTests` / `AllocationTraceTests` |

### 6.3 §39 composite outcome matrix

| Scenario | Primary fixture/test evidence |
| --- | --- |
| `ApprovedFailureEffectsBeforeEdge` | `EffectOutcomeTests` |
| `NonReturnEffectsWithoutSuccessor` | `EffectOutcomeTests` |
| `MixedReturnFailureAndTermination` | `EffectOutcomeTests` |
| `MissingOutcomeCannotProveNoReturn` | `EffectOutcomeTests` |
| `CallbackInvalidatesOutcomeProof` | `EffectCompositionTests` / `DelegateRetentionTests` |
| `UnknownCallbackWidensTargets` | `EffectCompositionTests` / `DelegateRetentionTests` |
| `CallbackChangesAliasBeforeEffect` | `EffectCompositionTests` / `DelegateRetentionTests` |
| `OutcomeOwnerTransferNotDuplicated` | `EffectOutcomeTests` |
| `CompositeProjectionCoverageRequired` | `EffectSummaryTests` |
| `UntrustedOutcomeGuaranteeRejected` | `EffectOutcomeAcceptanceTests` / `EffectSummaryTests` |

## 7. O0/O3 native runtime trace and allocator evidence

Exact native compilation and execution traces use real fixtures and binaries at both `-O0` and `-O3` unless an allocation probe applies at baseline. Existing paired suites cover `LocalResourceOverwrite`, `FieldOverwrite`, `FieldMove`, `ReinitializeMovedField`, `SiblingMoveReplacement`, `LiveSiblingOverwrite`, `PartialFieldMove`, `PartialInitializationExit`, `ActiveVariantReplacement`, `OptionNoneVersusUnavailable`, `ResultPayloadTransfer`, `DynamicIndexEvaluatedOnce`, all `DynamicSlot...` cases, all `Delegate...` capture/escape cases, `TwoAllocationsReturnOne`, `ErrorBranchResourceCleanup`, `DeferAndDestructorEffects`, `ConditionalDeferRegistration`, `CleanupStaleProofRejected`, `CleanupWrongOwnerRejected`, `CleanupMissingOwnerRejected`, `BorrowSurvivesInvalidationRejected`, and every other §18/§41.11 source fixture in `OwnershipMovePathsTests`, `MemoryTests`, `DeferTests`, `FinallyTests`, `TryCatchTests`, `Union*`, `Optional*`, and `Native*`.

| Trace scenario | Harness | Exact expected observable result |
| --- | --- | --- |
| `OldDestinationPreservedWhenRhsErr` | `OwnershipRuntimeTraceTests` on `Memory/BoundCheckedOwnerTransfer.cvl` at `-O0` and `-O3` | `10\n20\n30\n7\n50\n10\n30\n40\n50\n10\n1\n20\n30\n50\n8\n10\n30\n40\n50\n1` |
| `PartialArrayFullAndHoles` | `OwnershipRuntimeTraceTests` on `DynamicIndex_PartialWholeArrayTransfer.cvl` and `FixedArray_PartialInit_ScopeExit_DropsOnlyLive.cvl` at `-O0` and `-O3` | `drop=1\ndrop=2\ndrop=3` and `end\ndrop=1` |
| `ZeroByteLogicalOwner` | `OwnershipRuntimeTraceTests` on `ZeroSizedArrayState.cvl` at `-O0` and `-O3` | `size=0\ndrop\ndrop\nknown\ndrop\nq0=0 q1=1\ndrop\ntransfer\ndrop\nend` |
| `DestructorCallbackReentrancy` | `OwnershipRuntimeTraceTests` on `CallbackDestructorChildCleanup.cvl` at `-O0` and `-O3` | `12\n99\n1\n2\n22\n3\n4\n32\n99\n5\n6\n42\n99\n7\n8` |
| `NonreturningTermination` | `OwnershipRuntimeTraceTests` on `DestructorTrapChildCleanup.cvl` input `0`/`1` at `-O0` and `-O3` | Fatal path exits nonzero without `11`, `12`, or `99`; normal path prints `100\n11\n12\n99` |
| `BorrowedBackingNeverFreed` | `AllocationTraceTests` allocator probe on `Memory/BorrowedBackingNeverFreed.cvl` (`malloc`/`free` renamed to `CvoloTestAlloc`/`CvoloTestFree`) | `alloc 1\n42\nfree 1` (borrower performs no premature free; original owner releases exact identity once) |
| Heap owner identity release | `AllocationTraceTests` allocator probe on `Memory/BoundHeapDestructor.cvl` | `alloc 1\n42\nfree 1\n42` |

Allocator/sanitizer scope: the guarded allocator probe is the supported sanitizer-equivalent evidence in this environment; absence of probe failures is not a general soundness proof.

## 8. Effect summary, proof, and receipt revision closure

`EffectSummary` records outcome-keyed facts/effects, common effects, explicit failure edges, termination records, callbacks, trust authority, and composite projection coverage. `EffectAnalyzer` partitions ordinary returns, failure edges, and nonreturning records; invalid/untrusted/partial/unknown-outcome summaries are rejected. `MirCallEffects` supplies verified call closures and conservative external summaries.

Final proof issuance requires `MirLocalOwnershipEffectFactsSupplier`; `MirEffectRevisionReceipt` binds the final-fact closure digest to exact graph revision, target triple, pointer bytes, policy revision, cleanup facts, owner obligations, and feasible outcomes. Any graph remap, cleanup/effect re-elaboration, mutated fact, wrong policy/target, missing obligation, ghost structural flag, or unknown outcome invalidates the old proof or receipt and requires a fresh revision-bound closure.

## 9. Retirement ledger and INC 11.8 handoff

### Retired or pending-cutover authorities (owned by INC 11.8 cutover)

The complete migration ledger, including owner, contract, replacement, and gate for every row, is recorded in `docs/architecture/INC11.7-LegacyAuthorityMigration.md` and enforced by `MirRetirementLedger`.

- `InferBackingTransfers`, `InferPrivateBackingReleases`
- `ResolvedFormattingOperations`, `ResolvedFormatterInterpolations`
- `ResolvedBinaryExpressions`, `ResolvedScalarUnaryExpressions`, `ResolvedCoalesceExpressions`, `ResolvedOptionalChains`
- `OwnershipAnalyzer`, `OwnershipPass`, `FlowAnalysisPass`, `DefiniteAssignmentAnalyzer`, `SafetyPass`

Each row carries a complete contract, replacement authority, gate, and `DeferredCompatibilityCutover` ownership with `ReplacementRequired = true`; legacy source-emitter symbols and `Resolved*` ownership reads are absent from production ownership/effect paths.

### Emitter escape-closure handoff correction

The current checkout still contains emitter-scoped escape and heap-owner closure helpers in `FunctionEmitter`, `StatementEmitter`, `CleanupEmitter`, `FunctionCodegenContext`, and `ExpressionEmitter`: `FindEscapingReturnOwners`, `EscapingReturnOwners`, `EscapingHeapOwners`, and `CarriesHeapReference`. These helpers are not silently retired and are not retained engine authority; the INC 11.8 retirement inventory records them as explicit `AdapterTemporary` rows with a concrete legacy-source retirement milestone, live consumers, and remaining call sites. They must be removed or replaced during the INC 11.8 I3/I4 cutover and cannot supply final cleanup or escape authority.

The trace suites `OwnershipRuntimeTraceTests` and `AllocationTraceTests` currently rely solely on the legacy default route. They must exercise the verified MIR pipeline before final acceptance and cutover; the INC 11.8 audit checklist records this requirement in I3, I4, and I9. This handoff correction does not claim INC 11.8 completion.

### Retained engine mechanisms in 11.7

- `MirCallEffects` (Effects)
- `MirDropRecipes` (Cleanup)
- `MirCleanupElaboration` (Cleanup)
- `MirScalarModulePlan` (Cutover)
- `MirScalarBodyEmitter` (Emission)

### Explicitly deferred to INC 11.8

INC 11.8 owns final integration and cutover of the unified pipeline and final retirement of remaining compatibility authorities (legacy source emission, syntax normalization, and remaining `Resolved*` compatibility maps). INC 11.7 does not activate Shared refvar or shared borrowing semantics, does not add package alias grammar, reflection, const/pack generics, CTFE, general theorem proving, New Era features, new public source syntax, runtime locks, reference counting, or garbage collection.

## 10. Regression reconciliation

The final gate runs all seven projects in Debug and Release with the LLVM toolchain on `PATH` and `RunConfiguration.TestSessionTimeout=1800000`; exact per-project passed/failed/skipped counts are recorded in section 1 after execution. Environment-only timing behavior from prior baselines is reported separately and never masked or weakened.

Cross-suite verification exposed real regressions that were fixed at the ownership boundary rather than hidden:
- The initial full Debug run exposed two real cross-suite regressions in unbound sandbox behavior (`UnboundSandboxTests.Increment7_RingBufferFactory_Runs` and `UnsafeSandboxTests.Increment8_DestructiveCastOnHeapHandle_Compile_And_Run`). Root cause: removing legacy blanket transfer suppression left unbound factories releasing returned heap backing, and removed heap-bearing reference rebind classification. Fixed with per-return escaping-owner transfer through `FunctionEmitter`, `StatementEmitter`, and `CleanupEmitter`, reference-rebind classification in `ExpressionEmitter` using `CarriesHeapReference`, and escape tracking in `FunctionCodegenContext`; no forbidden helpers were restored.
- The first escape closure was too broad and skipped cleanup of unrelated owners on split heap-return paths (`MemoryTests.HeapReturnReleasesPhysicalBackingExactlyOnce`: `DirectHeapReturnCleanup`, `InferredResultHeapReturnCleanup`, `InferredTryHeapReturnCleanup`, `NullableHeapReturnCleanup`). Fixed by limiting preservation to per-return escaping owners and disabling the global escape skip for explicit return cleanup, restoring every exact allocation/free sequence. The targeted sandbox plus heap-return check passed 59/59 tests.
- The full Debug gate then exposed 16 Tooling `SnapshotTests` failures where `GetBodyFlowAnalysis` returned null after diagnostic recovery withdrew concrete HIR publication. Fixed in `BindingContext.BodyAnalysis.cs` so completed flow diagnostics remain available for withdrawn or unavailable bodies while instance matching is still enforced whenever a concrete HIR body is published. The targeted closed-body-flow check passed 22/22 tests, and the subsequent full gates show no remaining `SnapshotTests` failure.
- The sole failure remaining in each configuration is the pre-existing wall-clock timing test `LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_Returns_TheAggregateFields` (Debug 8890 ms, Release 5896 ms against 5000 ms). It is recorded explicitly as an environment-only failure, matching the INC 11.6 baseline, and was not skipped or weakened.
