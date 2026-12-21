# INC 11.2 — Semantic Queries and Dependencies acceptance evidence

Authority: INC 11.2 v0.5.0 R3 + ID1 (`11.2 - Semantic Queries and Dependencies.md`); Work Package 11.2 and 11.8 common contracts. This is the I7 closure record for the existing semantic query/session implementation. No future HIR/MIR graph engine, package alias grammar, reflection, or source-emitter/package cutover was added.

## Evidence baseline

- Base commit (I6): `f0912ac263a895c0766abf24ba933faeaaee8078` (`refactor: consolidate tooling resolution gates and audit semantic caches`).
- I7 evidence was collected from that commit plus the new acceptance tests below, one bounded default-fingerprint correction in `src/Cvolo.Analysis/BodyGraphBoundary.cs` (`BoundDefaultArgument` now participates in the body-graph inventory fingerprint instead of being collapsed to a symbol name, so HIR/MIR inventory digests change when an effective default payload changes), and the resolution-environment follow-up fixes: `EmbedLinker` and `EmbeddedMethodPromoter` now enter the declaring unit's explicit environment for embed flattening/promotion (fixing the 7 `EmbedTests` `Value cannot be null (Parameter 'key')` failures caused by relying on retired ambient `CurrentUnit`), and `GlobalsTests.BindingContext_TracksSameShortNameAcrossNamespaces` now enters the explicit `Main.cvl` resolution environment instead of relying on the retired ambient leftover (assertions unchanged). These I7 files are not committed by the I7 run.
- Host: Microsoft Windows 10.0.26200, x64; .NET SDK `11.0.101`; compiler host triple `x86_64-pc-windows-msvc`.
- Native compiler toolchain: `C:\Program Files\LLVM\bin\clang.exe`, `clang version 22.1.8` was present on `PATH` for all full verification runs. The repaired Embed/Globals failures were not clang-related.
- PowerShell required clang on `PATH`: `$env:PATH = 'C:\Program Files\LLVM\bin;' + $env:PATH`.
- `src/Cvolo/Properties/launchSettings.json` and `.folder2md_ignore` remained untouched and unstaged.

## Final build and test evidence

Commands run from `D:\Programming\CvoloLang\Cvolo`:

```powershell
rtk dotnet clean src\Cvolo.slnx -c Release --nologo -v:q
rtk dotnet build src\Cvolo.slnx -c Release --no-restore --nologo -v:q -clp:ErrorsOnly
rtk dotnet build src\Cvolo.slnx --no-restore --nologo -v:q -clp:ErrorsOnly
# Each test project was then run with its configuration and --no-build --no-restore.
```

Clean Release build succeeded: 0 errors, 340 warnings, 11.35 s. Debug build succeeded: 0 errors, 2 warnings, 3.06 s.

| Test project | Debug result | Release result |
|---|---|---|
| `Cvolo.Tests.Base` | 8 passed, 0 failed, 0 skipped | 8 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Observability` | 86 passed, 0 failed, 0 skipped | 86 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Std` | 11 passed, 0 failed, 0 skipped | 11 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Packaging` | 361 passed, 0 failed, 0 skipped | 361 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Packages` | 69 passed, 0 failed, 0 skipped | 69 passed, 0 failed, 0 skipped |
| `Cvolo.Tests` | 4285 passed, 0 failed, 0 skipped | 4285 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Tooling` | 1215 passed, 1 failed, 0 skipped | 1215 passed, 1 failed, 0 skipped |

Remaining observed failure (semantic suites otherwise green):

- `Cvolo.Tests.Tooling.LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_ReturnsTheAggregateFields` exceeds its timing assertion (`Completion took 5236ms` in the Release run). The Debug full run needed a temporary `TestSessionTimeout` override of 600000 ms to complete because the timing test plus full suite exceeded the checked-in 120000 ms session timeout; the completed Debug run reported `10363ms` for the timing test. No assertion was weakened.

The 7 `EmbedTests` and `GlobalsTests` failures seen in the earlier I7 run were confirmed as genuine resolution-environment regressions from the prior `6b028445` refactor, not clang issues, and are fixed as described above; both Debug and Release `Cvolo.Tests` now report 4285 passed, 0 failed.

New acceptance tests added in I7:

- `src/Cvolo.Tests/Queries/QueryAcceptanceTests.cs` (4): diamond exact edges and once-per-revision work; consumer-visible dynamic dependency replacement; same-name key isolation across snapshots; transitive provider/callback/trust closure invalidation.
- `src/Cvolo.Tests.Tooling/SemanticAcceptanceTests.cs` (9): real call-graph diamond; real dynamic call replacement; alias retargeting; extension removal/restoration; default-metadata HIR update; declaration-shape layout/HIR update; package target-layout parity with counters/events; legal/illegal cycle diagnostics; demand-order-stable HIR/diagnostics.
- `src/Cvolo.Tests.Packaging/PackageProducerSwapAcceptanceTests.cs` (5): real archive producer replacement and consumer execution; compilation-session default HIR/MIR inventory update; compilation-session declaration-shape HIR/MIR update; real archive shape/layout metadata parity; deterministic session closure/stage outputs across demand order.

## Measured work, reuse, and retained memory

`Cvolo.Tests.Tooling.SemanticQueryMeasurementTests.MeasureWorkspaceRevisionWorkAndRetention` passed in Release. Its reported 6-revision/16-function workspace evidence:

```text
Warm: revisions=6, live_revisions=6, elapsed_ms=189,696, allocated_bytes=112068424, retained_heap_delta_bytes=7185312, query_retained_bytes=522836, computations=106, reuses=897, hits=1353, entries=991, evictions=0, layout_computations=2, layout_reuses=10
Cold: revisions=6, live_revisions=6, elapsed_ms=217,935, allocated_bytes=108512184, retained_heap_delta_bytes=7592768, query_retained_bytes=522836, computations=1003, reuses=0, hits=690, entries=991, evictions=0, layout_computations=12, layout_reuses=0
Uncached: revisions=6, live_revisions=6, elapsed_ms=159,665, allocated_bytes=110262880, retained_heap_delta_bytes=5247760, query_retained_bytes=768, computations=1717, reuses=0, hits=36, entries=0, evictions=1717, layout_computations=12, layout_reuses=0
disabled-observer/Warm: revisions=6, live_revisions=6, elapsed_ms=249,282, allocated_bytes=112037464, retained_heap_delta_bytes=7178944, query_retained_bytes=522836, computations=106, reuses=897, hits=1353, entries=991, evictions=0, layout_computations=2, layout_reuses=10
disabled-observer/Cold: revisions=6, live_revisions=6, elapsed_ms=214,184, allocated_bytes=108512568, retained_heap_delta_bytes=7592384, query_retained_bytes=522836, computations=1003, reuses=0, hits=690, entries=991, evictions=0, layout_computations=12, layout_reuses=0
disabled-observer/Uncached: revisions=6, live_revisions=6, elapsed_ms=186,161, allocated_bytes=110263264, retained_heap_delta_bytes=5247424, query_retained_bytes=768, computations=1717, reuses=0, hits=36, entries=0, evictions=1717, layout_computations=12, layout_reuses=0
```

The measurement test also asserts Warm layout reuse > 0, Cold/Uncached reuse = 0, Uncached retained entries = 0, and equal work evidence with disabled observation. No arbitrary performance threshold is imposed.

## Acceptance matrix — §8 Q1–Q8

| ID | Required behavior | Named evidence |
|---|---|---|
| Q1 | Typed key equality, duplicate concurrent demand, deterministic publication, cached/deduped errors | `QueryRuntimeTests.FamiliesHaveDistinctIdentity`, `ConcurrentDemandPublishesOnce`, `CompleteErrorReusesWhenDiagnosticOriginsAreStable`, `QueryAcceptanceTests.DiamondDependenciesPublishExactEdgesAndOneComputationPerRevision`; `QueryReuseTests` full-result/remap checks; `CompilationSessionReuseTests.CompilationSessionReusesModuleClosureResultAndEmitsObservabilityEvents`. |
| Q2 | Overload add/remove, missing symbol becoming present, visibility/import/default/package changes invalidating negative dependencies | `SnapshotTests.OverloadAdditionAndRemovalChangesUneditedCaller`, `MissingImportedTypeBecomesAvailableAndDisappears`, `DefaultEditChangesUneditedCallerAcrossCacheModes`, `DefaultMetadataChangeUpdatesCallerHirAndReuseEvents`; `CompletionTests.CompletionTracksImportedVisibilityAcrossSnapshots`; `SemanticAcceptanceTests.AliasTargetEditInvalidatesCallerResolutionAndHir`, `ExtensionRemovalAndRestorationInvalidatesCallerBinding`; `TypeFactsQueryTests.ResolutionEnvironmentTracksNegativeLookupAndPolicyIdentity`. |
| Q3 | Actual body edit reuses unaffected layout; field/target edit recomputes correct plans; warm/cold/uncached parity | `TypeLayoutViewTests.BodyEditReusesPhysicalLayoutAndFieldEditRecomputes`, `WorkspaceLayoutAgreesAcrossCacheModes`, `TargetEditChangesLayoutWithoutChangingPreviousRevision`, `DeclarationShapeEditUpdatesLayoutAndDependentBodyGraph`; `SemanticAcceptanceTests.DeclarationShapeEditUpdatesLayoutGraphAndHirEvents`, `PackageTargetLayoutParityAndTargetEditIsolationWithCountersAndEvents`; `SnapshotTests.CompleteBodyBindingReusesUnaffectedBodiesAndTracksBodyEdits`. |
| Q4 | Old/new snapshots concurrent isolation; cancellation during nested query; fault retry; no partial result/poison | `ConcurrencyTests.IndependentSnapshotsUseDistinctResolutionGates`, `ConcurrentOldAndNewSnapshotsKeepCompletionAndLayoutIsolated`, `ConcurrentSnapshotsWithDifferentTargetsKeepLayoutStateIsolated`; `QueryRuntimeTests.CancellationDuringNestedDemandDoesNotPublishIncompleteResults`, `CancelledAndFaultedQueriesCanRetry`, `CancellationDuringReuseOrAfterPublicationDoesNotReportSuccess`, `BudgetExhaustionDoesNotPoisonSnapshot`; `TypeFactsQueryTests.CancellationDuringStorageConstantReuseAbandonsRoot`. |
| Q5 | Legal pointer/finite recursion; illegal alias/layout/constant cycles with useful chain; bounded expansion | `SemanticAcceptanceTests.LegalPointerAndGenericCyclesBindWhileIllegalCyclesReportDiagnostics` (pointer recursion, finite generic recursion, `CVL1201` alias chain, `CVL4181` by-value chain); `TypeLayoutServiceTests.DeclaredPointerRecursion_HasConcretePointerLayout`, `InlineLayoutCycle_IsRejectedAsInvalidLayout`; `TypeFactsQueryTests.CyclicStorageConstantIsInvalidAndCanBeRepaired`, `LayoutConstantQueryBudgetReturnsResourceLimit`. |
| Q6 | Dependency replacement, diamond graph, unchanged output/remapping, recovery after prior error, deterministic order | `QueryAcceptanceTests.DiamondDependenciesPublishExactEdgesAndOneComputationPerRevision`, `DynamicDependencyReplacementDropsOldInvalidationThroughConsumer`; `QueryRuntimeTests.BindingInputChangesInvalidateOnlyAffectedQueries`, `DynamicDependencyReplacementRemovesOldReverseEdges`, `FailedReuseDiscardsValidatedHistoricalEdges`, `CollidingKeysRemainDistinctAcrossDemandOrders`; `SemanticAcceptanceTests.DiamondCallGraphUpdatesUneditedRootAndPreservesUnrelatedReuse`, `DynamicCallReplacementStopsOldTargetInvalidation`, `DocumentHirAndDiagnosticsAreStableAcrossDemandOrder`; `PackageProducerSwapAcceptanceTests.SessionOutputsStayDeterministicAcrossDemandOrder`. |
| Q7 | Real tooling reuse without native LLVM dependency; neutral observation; no process-wide lock required for correctness | `SemanticAcceptanceTests` managed snapshots (no native build); `SemanticQueryMeasurementTests` disabled-observer parity; `QueryRuntimeTests.QueryObserverFailureIsNeutral`, `ObserverNeutralityThroughConsumer`, `SemanticQueryObservabilityReportsFamilyWorkAndCatalogFields`; `ConcurrencyTests.IndependentSnapshotsUseDistinctResolutionGates`; `ConsumerLedgerTests` and `ConsumerTests.ToolingAssemblyReferencesNoEmitterOrLlmAssembly`. |
| Q8 | Inventory proves authoritative consumers share one lifecycle; no fake Ready/fallback; measured overhead/reuse | `CompilationSessionReuseTests.CompilationSessionReusesModuleClosureResultAndEmitsObservabilityEvents`, `CompilationSessionBinderPublishesCompleteBodyGraphAcrossStages`; `PackageProducerSwapAcceptanceTests.CompilationSessionDefaultChangeUpdatesHirMirAndProofDigests`, `CompilationSessionDeclarationShapeChangeUpdatesPublishedOutputs`; `SemanticQueryReuseEmitsResultAndObservabilityEvent`; consumer matrix in `INC11.2-Consumer-Cache-Audit.md`; measured work/retention above. |

## §20.4 concrete migration slices (Q1–Q5)

| Slice | Current evidence |
|---|---|
| Q1 target/declaration/layout | `TypeLayoutViewTests.BodyEditReusesPhysicalLayoutAndFieldEditRecomputes`, `TargetEditChangesLayoutWithoutChangingPreviousRevision`; `SemanticAcceptanceTests.PackageTargetLayoutParityAndTargetEditIsolationWithCountersAndEvents` (package metadata plans match tooling layouts for wide/narrow targets, target edit changes body target/ABI/graph revisions, old snapshot remains isolated); `PackageProducerSwapAcceptanceTests.RealArchiveMetadataTracksDeclarationShapeAndLayoutParity`. |
| Q2 resolution/lookup/import/visibility/alias/overload candidate sets | `OverloadNegativeDependency` tests; `MissingImportedTypeBecomesAvailableAndDisappears`; `CompletionTracksImportedVisibilityAcrossSnapshots`; `ResolutionEnvironmentSeparatesNamespacesAndImports`, `ResolutionEnvironmentTracksNegativeLookupAndPolicyIdentity`; `SemanticAcceptanceTests.AliasTargetEditInvalidatesCallerResolutionAndHir`, `ExtensionRemovalAndRestorationInvalidatesCallerBinding`. |
| Q3 copy/defaultability/representability facts | Existing `TypePredicate` consumers and ABI/defaultability suites in `Cvolo.Tests` and `Cvolo.Tests.Packaging` (full suite results above); migration boundary unchanged: no new 11.3 feature scope added. |
| Q4 typed constants, generic signature/evidence, effective defaults | `TypeFactsQueryTests.StorageConstantTracksLayoutChanges`, `LayoutConstantDistinguishesZeroInvalidAndDependent`, `NativeLayoutConstantTracksTargetChanges`, `DefinitionNoAliasTracksImplementationWithoutChangingSignature`; `SnapshotTests.DefaultMetadataChangeUpdatesCallerHirAndReuseEvents` (HIR `HirDefault` 5→7); `SemanticAcceptanceTests.DefaultMetadataChangeUpdatesCallerHirAndReuseEvents`; `PackageProducerSwapAcceptanceTests.ReplacementProducerArchiveChangesDefaultForInstalledConsumer`, `CompilationSessionDefaultChangeUpdatesHirMirAndProofDigests`. |
| Q5 bound body/normalized graph/analysis/verified graph/effect/ABI contracts | `CompilationSessionReuseTests.CompilationSessionBinderPublishesCompleteBodyGraphAcrossStages`; `SnapshotTests.TransitiveBodyEditInvalidatesCallerEffectRevision`; `SemanticAcceptanceTests.PackageTargetLayoutParityAndTargetEditIsolationWithCountersAndEvents`; `PackageProducerSwapAcceptanceTests.CompilationSessionDefaultChangeUpdatesHirMirAndProofDigests`, `CompilationSessionDeclarationShapeChangeUpdatesPublishedOutputs`; bounded no-alias authority and 11.5–11.8 handoff below. |

## §15 scenario matrix

| Scenario | Evidence |
|---|---|
| DiamondDependencies | `QueryAcceptanceTests.DiamondDependenciesPublishExactEdgesAndOneComputationPerRevision` (exact direct edges, one computation per family/revision, reuse/computed events); `SemanticAcceptanceTests.DiamondCallGraphUpdatesUneditedRootAndPreservesUnrelatedReuse` (real consumer transitive effect revisions and unrelated reuse). |
| DynamicDependencyReplacement | Runtime consumer test above; `SemanticAcceptanceTests.DynamicCallReplacementStopsOldTargetInvalidation` (old callee edit no longer changes new caller revision; old snapshot unchanged). |
| FailedLookupBecomesAvailable | `SnapshotTests.MissingImportedTypeBecomesAvailableAndDisappears` (negative `lookup.type.nominal`, add/remove type, diagnostics clear/restore all modes). |
| OverloadNegativeDependency | `SnapshotTests.OverloadAdditionAndRemovalChangesUneditedCaller` (default materialization, HIR conversion, removal/reuse/restore); `TypeFactsQueryTests.ResolutionEnvironmentTracksNegativeLookupAndPolicyIdentity`; packaging parity via real archive tests. |
| ImportChangesEvidence / visibility / alias / extension | `MissingImportedTypeBecomesAvailableAndDisappears`, `CompletionTracksImportedVisibilityAcrossSnapshots`, `ResolutionEnvironmentSeparatesNamespacesAndImports`, `SemanticAcceptanceTests.AliasTargetEditInvalidatesCallerResolutionAndHir`, `ExtensionRemovalAndRestorationInvalidatesCallerBinding`. |
| CancellationDuringNestedDemand | `QueryRuntimeTests.CancellationDuringNestedDemandDoesNotPublishIncompleteResults`, `CancelledAndFaultedQueriesCanRetry`, `CancellationDuringReuseOrAfterPublicationDoesNotReportSuccess`; `TypeFactsQueryTests.CancellationDuringStorageConstantReuseAbandonsRoot`. |
| SemanticErrorVsInternalFault | `QueryRuntimeTests.CancelledAndFaultedQueriesCanRetry`, `CompleteErrorReusesWhenDiagnosticOriginsAreStable`, `SemanticErrorsAndDiagnosticTransactions`; `QuerySessionContractTests.SessionRevisionChangesInvalidateManagedQueries`. |
| SameNumericIdDifferentSnapshots | `QueryAcceptanceTests.SameNamedKeysAcrossSnapshotsRemainIsolated` (same typed key/name isolated across snapshots); `ConcurrencyTests` old/new snapshot isolation; `SemanticAcceptanceTests.PackageTargetLayoutParityAndTargetEditIsolationWithCountersAndEvents` (same project/document identity values stay isolated across target revisions). |
| ConcurrentSnapshots | `ConcurrencyTests.ConcurrentOldAndNewSnapshotsKeepCompletionAndLayoutIsolated` (`OldScope`/`NewScope`, x64/i686), `ConcurrentSnapshotsWithDifferentTargetsKeepLayoutStateIsolated`, `IndependentSnapshotsUseDistinctResolutionGates`. |
| InvalidatedDefaultMetadata | `SemanticAcceptanceTests.DefaultMetadataChangeUpdatesCallerHirAndReuseEvents` (HIR default 5→7, reuse/computed events); `PackageProducerSwapAcceptanceTests.CompilationSessionDefaultChangeUpdatesHirMirAndProofDigests` (graph/default digest, HIR/MIR inventory changes, reuse/computed events); `ReplacementProducerArchiveChangesDefaultForInstalledConsumer` (real archive swap changes compiled consumer output 6→8). |
| BodyEditKeepsLayout | `TypeLayoutViewTests.BodyEditReusesPhysicalLayoutAndFieldEditRecomputes`, `WorkspaceLayoutAgreesAcrossCacheModes`; `SnapshotTests.CompleteBodyBindingReusesUnaffectedBodiesAndTracksBodyEdits` (Warm/Cold/Uncached). |
| DeclarationShapeEdit | `TypeLayoutViewTests.DeclarationShapeEditUpdatesLayoutAndDependentBodyGraph`; `SemanticAcceptanceTests.DeclarationShapeEditUpdatesLayoutGraphAndHirEvents`; `PackageProducerSwapAcceptanceTests.CompilationSessionDeclarationShapeChangeUpdatesPublishedOutputs`, `RealArchiveMetadataTracksDeclarationShapeAndLayoutParity`. |
| TargetEdit | `TypeLayoutViewTests.TargetEditChangesLayoutWithoutChangingPreviousRevision`, `TargetEditChangesCompleteBodyRevisionWithoutMutatingPreviousSnapshot`, `ImportedLayoutPlanFollowsTargetSelection`; `SemanticAcceptanceTests.PackageTargetLayoutParityAndTargetEditIsolationWithCountersAndEvents`; `TargetSpecificLayoutIntegrationTests.PackedLayouts_AreTargetSpecific_AndHostSliceExecutesWithProducerFieldOrder`. |
| LegalAndIllegalCycles | `SemanticAcceptanceTests.LegalPointerAndGenericCyclesBindWhileIllegalCyclesReportDiagnostics`; `TypeFactsQueryTests.CyclicStorageConstantIsInvalidAndCanBeRepaired`; `TypeLayoutServiceTests.InlineLayoutCycle_IsRejectedAsInvalidLayout`, `ConcreteLayout_RejectsInlineRecursionAndOverflow`. |
| ObserverFailureIsNeutral | `QueryRuntimeTests.QueryObserverFailureIsNeutral`, `ObserverNeutralityThroughConsumer`; `SemanticQueryMeasurementTests` disabled-observer parity. |
| CacheEvictionAndRecompute | `QueryRuntimeTests.CacheEvictionAndRecompute`, `CacheModesPreserveQueryMeaning` (Theory 0/1/2); `QuerySessionContractTests.LivePinsDeferEvictionAndDisposalUntilConsumersRelease`, `ReleasingPinsEvictsOnlyAfterLastConsumerLeaves`, `RetainedByteBudgetEvictsCompleteGraphSafely`; `SemanticQueryMeasurementTests` eviction/entry counters. |
| RejectedProbeDiagnostics | `QueryRuntimeTests.RejectedProbeDiagnosticsRemainLocal` (local probe diagnostics not leaked; final forwarded diagnostic retained); negative candidate/overload coverage in `OverloadAdditionAndRemovalChangesUneditedCaller` and `ResolutionEnvironmentTracksNegativeLookupAndPolicyIdentity`. |
| DeterministicDemandOrder | `QueryRuntimeTests.CollidingKeysRemainDistinctAcrossDemandOrders`; `SemanticAcceptanceTests.DocumentHirAndDiagnosticsAreStableAcrossDemandOrder`; `PackageProducerSwapAcceptanceTests.SessionOutputsStayDeterministicAcrossDemandOrder` (closure/body demands reversed, equal results/inventories). |

## §16.1 independent query regression oracles

1. **Leaf/Parent edge preservation and layer propagation.** `QueryRuntimeTests.ReusedChildRetainsDependencyEdges`; `QueryAcceptanceTests.DiamondDependenciesPublishExactEdgesAndOneComputationPerRevision` asserts exact `root→left/right`, `left/right→leaf`, `leaf→input` edges, one computation per revision, and computed/reuse observer events. Layer chain is covered by `TypeFactsQueryTests.LayoutConstantDistinguishesZeroInvalidAndDependent`, `StorageConstantTracksLayoutChanges`, `NativeLayoutConstantTracksTargetChanges`, `SnapshotTests.CompleteBodyBindingReusesUnaffectedBodiesAndTracksBodyEdits`, and `CompilationSessionBinderPublishesCompleteBodyGraphAcrossStages`; negative candidate evidence is in `OverloadAdditionAndRemovalChangesUneditedCaller`, `MissingImportedTypeBecomesAvailableAndDisappears`, and `ResolutionEnvironmentTracksNegativeLookupAndPolicyIdentity`.
2. **Validation-cycle unwinding versus real cycle.** `QueryRuntimeTests.ValidationCycleDoesNotBecomeSemanticCycle` (both demand orders), `AncestorValidationDoesNotExecuteSnapshotLocalDependency`, `HistoricalChildWithMissingInputDoesNotPoisonFreshEvaluation`, `FailedReuseDiscardsValidatedHistoricalEdges`; genuine cycle via `TypeLayoutServiceTests.InlineLayoutCycle_IsRejectedAsInvalidLayout` and `SemanticAcceptanceTests.LegalPointerAndGenericCyclesBindWhileIllegalCyclesReportDiagnostics`.
3. **Failed reuse after two remapped dependencies.** `QueryRuntimeTests.FailedReuseDiscardsValidatedHistoricalEdges` and `AncestorValidationDoesNotExecuteSnapshotLocalDependency`; abandoned diagnostic locality is covered by `RejectedProbeDiagnosticsRemainLocal`.
4. **Cancellation and changed environments.** Cancellation inside validation, fresh evaluation, and around publication: `QueryRuntimeTests.CancellationDuringNestedDemandDoesNotPublishIncompleteResults`, `CancellationDuringReuseOrAfterPublicationDoesNotReportSuccess`, `TypeFactsQueryTests.CancellationDuringStorageConstantReuseAbandonsRoot`; remapping/diagnostic origins: `QueryReuseTests`; source spans: `SnapshotTests.ReturnContractDiagnosticTracksEditedBody`, `ReturnContractDiagnosticReusesWhenOriginsAreStable`; changed imports/extensions/defaults/provider: `AliasTargetEditInvalidatesCallerResolutionAndHir`, `ExtensionRemovalAndRestorationInvalidatesCallerBinding`, `DefaultMetadataChangeUpdatesCallerHirAndReuseEvents`, `PackageReplacementChangesEffectiveDefaultAcrossCacheModes`, and `QueryAcceptanceTests.TransitiveProviderCallbackAndTrustChangesInvalidateClosure`.
5. **Concurrent old/new snapshots, disposal, observer neutrality.** `ConcurrencyTests.ConcurrentOldAndNewSnapshotsKeepCompletionAndLayoutIsolated`, `ConcurrentSnapshotsWithDifferentTargetsKeepLayoutStateIsolated`, `IndependentSnapshotsUseDistinctResolutionGates`; `QuerySessionContractTests.LivePinsDeferEvictionAndDisposalUntilConsumersRelease`; `QueryRuntimeTests.QueryObserverFailureIsNeutral`, `ObserverNeutralityThroughConsumer`; `SemanticQueryMeasurementTests` disabled-observer parity.

## §19 transitive boundary dependencies

- `QueryAcceptanceTests.TransitiveProviderCallbackAndTrustChangesInvalidateClosure` exercises an A→B→C closure with explicit provider revision, selected callback, and trust inputs: unrelated input changes reuse B/C with reuse events; provider/callback/trust changes recompute the closure with computed events; old snapshot values remain unchanged.
- `SnapshotTests.TransitiveBodyEditInvalidatesCallerEffectRevision` proves a same-signature leaf body change invalidates caller effect revisions through the real workspace.
- `TypeFactsQueryTests.DefinitionNoAliasTracksImplementationWithoutChangingSignature` proves the existing bounded `effect.noalias.definition` consumer invalidates on implementation, target, and producer changes and does not fabricate a guarantee for unsupported/unknown bodies.
- Existing cancellation/old-snapshot/listener tests above remain part of §19 preservation. The full interprocedural effect/ownership receipt solver and future trust/provider graph semantics are not implemented here; ownership/effects exact revision receipts remain assigned to INC11.7 (explicit boundary below).

## §20.5 tests and package/tooling parity

- Runtime unit/property evidence: `QueryRuntimeTests`, `QueryReuseTests`, `QuerySessionContractTests`, `TypeFactsQueryTests`, `QueryAcceptanceTests` cover one computation per typed key/revision, independent keys, error reuse, cancellation/retry, validation versus real cycles, refused remap, hash-collision orders, observer neutrality, and reuse/computation events.
- Real two-version Tooling projects: `SnapshotTests` (body-only layout reuse, default edit, overload add/remove, missing import recovery, package replacement across modes), `TypeLayoutViewTests` (layout/target/imported plans), `SemanticAcceptanceTests` (call diamond, dynamic replacement, alias/extension, metadata/shape/target, cycles, deterministic HIR).
- Real package producer swaps: `DefaultFunctionParameterPackageTests.PackedProducerDefaults_AreSerializedAndUsableByAnInstalledConsumer`, `TargetSpecificLayoutIntegrationTests.PackedLayouts_AreTargetSpecific_AndHostSliceExecutesWithProducerFieldOrder`, and `PackageProducerSwapAcceptanceTests.ReplacementProducerArchiveChangesDefaultForInstalledConsumer` (real archive replacement installed and consumed; output changes 6→8), plus `RealArchiveMetadataTracksDeclarationShapeAndLayoutParity`.
- Reuse assertions pair correct results with `semantic.query.completed` reuse/computed events in `QueryAcceptanceTests`, `SemanticAcceptanceTests`, `CompilationSessionReuseTests`, `SnapshotTests.SemanticQueryReuseEmitsResultAndObservabilityEvent`, and `TypeLayoutViewTests`/`SemanticQueryMeasurementTests` where applicable.
- Measured overhead/work and retained bytes are recorded above. `Cvolo.Tests.Observability` (86), `Cvolo.Tests.Base` (8), and `Cvolo.Tests.Std` (11) were executed in both configurations.

## INC 11.5–11.8 handoff boundaries

- **11.5 — HIR body/result production and identity:** The acceptance tests consume existing `GetHirBodyResult`/HIR dump and inventory outputs; the complete canonical HIR body publication/remap contract for arbitrary bodies and migration of remaining HIR identity paths belong to 11.5. Existing local-only/recovery body paths remain explicit boundaries.
- **11.6 — MIR lowering, analysis, verification final authority:** `CompilationSession` lower/analyze/verify stage results and `MirDigest`/`ProofDigest` evidence are read as currently published; final MIR authority, downstream graph/proof migration, and normalization cuts remain with 11.6. No new MIR solver or graph engine was added here.
- **11.7 — ownership/effects exact revision receipts:** Transitive effect evidence here covers the existing bounded `effect.noalias.definition` authority plus runtime query-closure provider/callback/trust evidence. Full interprocedural transitive effect/ownership graph receipts, synthetic effect-summary serialization, and expanded provider/trust selection remain with 11.7.
- **11.8 — final integration, cutover, and retirement closure:** No package alias grammar, reflection, public effect-summary schema, source-emitter/package cutover, or broad cache-retirement rewrite was introduced. The consumer cache ledger and orchestration cutover/retirement closure remain with 11.8; this acceptance record closes only I7 evidence for the existing 11.2 scope and its named handoff gates.
