# INC 11.7 — Places, Dataflow, Ownership and Effects I1 Acceptance Record

This record closes only step **I1** — baseline hygiene, scope freeze, hazard reproduction, evidence/permission gates, and the retirement/exclusion boundary — for the typed place/ownership/effect architecture. It records live repository and executed test evidence. It does not claim I2–I9, final product cutover, or final retirement of compatibility routes; those remain open or handed to INC 11.8 as stated below.

## Baseline and execution context

- Historical audit pin: `d60bfa6e10c628b5e6089d29cb25b63325f41ae0` on branch `develop/0.0.21-architecture`.
- I1-R1 commit: `258a1c1e801dac40c68205783c67bfe5f7b015a4` — `feat: complete semantic lowering and MIR acceptance closure`. Verified file set with `git diff-tree --no-commit-id --name-status -r HEAD`:
  - `A docs/architecture/INC11.6-Acceptance.md`
  - `M src/Cvolo.Analysis/PreparedMirInspection.cs`
  - `M src/Cvolo.Tests/MIR/LoweringTraceTests.cs`
  - `A src/Cvolo.Tests/MIR/MirAcceptanceMatrixTests.cs`
  - `A src/Cvolo.Tests/MIR/MirNamedAcceptanceTests.cs`
- Post-commit hygiene: `src/Cvolo/Properties/launchSettings.json` remained untouched/unmodified; `.folder2md_ignore` remained untracked/untouched outside the commit.
- Platform: Windows x64, .NET 11 test target; LLVM native trace tests use the repository `NativeToolchain.FindClang()` path and the traced `Memory/Fixtures/backing_trace.c` allocator probe.
- Build verification: `rtk dotnet build src/Cvolo.Tests/Cvolo.Tests.csproj --no-restore` — 14 projects built, 0 errors, 353 warnings (remaining baseline warnings). No Release-wide gate was claimed for this I1 step.
- The pre-existing draft checkpoint `INC11.7-Implementation-Checkpoint.md` is retained as background evidence only, not as approval authority for this record.

## I1-R2 — M0 blanket heap-suppression hazard reproduction and fix

### Baseline hazard inventory

- `FunctionEmitter.CreateFunctionContext` derived `FunctionCodegenContext.OwnershipTransferFunction` from `SafetyTier.Unbound` plus `cleanup.TypeEscapesHeap(returnType)`; this is a function/tier/return-type hint, not per-owner transfer evidence.
- `FunctionCodegenContext.SelectCompatibilityCleanupOwners` suppressed every `HeapAllocatedVars` candidate whenever `OwnershipTransferFunction` or `HasCompleteHeapCleanup` was set.
- `FunctionEmitter.EmitBody` also cleared `OwnershipTransferFunction` as a workaround after selected plan projection.
- `TypeEscapesHeap`, `StatementEmitter` compatibility call sites, `CleanupEmitter` live/activation/array-owner flags, and `MemoryEmitter` paths were inspected. The `skipHeapFree`-equivalent semantic suppression at the function-level was `SelectCompatibilityCleanupOwners`; `CleanupEmitter` keeps only per-owner activation/discharge flags and no function-level transfer suppression.
- Existing unit test `MemoryTests.UnprojectedCleanupCannotAddVerifiedHeapReleases` reproduced the reachable defect: `OwnershipTransferFunction = true` without a complete verified heap plan removed the unrelated live heap owner from selection.

### Fix and regression guards

- Removed `OwnershipTransferFunction` from `FunctionCodegenContext.SelectCompatibilityCleanupOwners`. Only an independently checked complete heap cleanup plan may select the exact non-heap fallback set; the compatibility flag is diagnostic metadata only and never suppresses physical cleanup.
- Removed both the `SafetyTier.Unbound`/`TypeEscapesHeap` derivation and the `DirectHeapReturnPlan`/`HasCompletePartialHeapCleanup` workaround from `FunctionEmitter`.
- Updated `MemoryTests`:
  - `UnprojectedCleanupCannotAddVerifiedHeapReleases` now expects the unrelated heap owner to remain released when only the compatibility hint is present.
  - Added `CompatibilityTransferHintNeverSuppressesHeapOwnerCleanup`.
  - Added `OptimizedHeapReturnPreservesObservableTrace` with exact `-O3` observable destructor/value traces for direct two-owner return, detached Result, inferred Result, aggregate Option, and nested scalar cleanup. O0 physical allocator traces remain asserted by `HeapReturnReleasesPhysicalBackingExactlyOnce`; O3 may legally elide allocator pairs whose addresses do not escape, so O3 asserts the exact observable trace while O0 asserts exact alloc/free/destructor order.
- Added MIR/emitter boundary assertions:
  - `MirOwnershipTests.ExactReturnPlanPreservesPerOwnerReleaseIdentity` checks exact per-return transfer and released owner identities, reservation identity matching, no unresolved owner, and distinct returned owners.
  - `MirBackingTests.CompatibilityHintNeverSuppressesExactPerOwnerReleases` checks that `OwnershipTransferFunction` alone cannot remove a live heap owner selection.
  - Existing exact physical O0 traces cover two-live-owners-return-one (`DirectHeapReturnCleanup`), Result/Ok/Err and Option/Some/None/early-return (`VerifiedDetachedResultHeapCleanup`, `InferredResultHeapReturnCleanup`, `LexicalHeapReturnCleanup`, `PrivateAggregateOptionLoanCleanup`), nested/defer/finally cleanup (`NestedHeapScalarCleanup`, `NestedDetachedSnapshotHeapCleanup`), and nonescaping locals (`BoundHeapBody`, `VerifiedDetachedResultHeapCleanup`).
- Planned follow-up remains per-owner migration design in later steps; the compatibility hint is not an exemption or semantic authority.

## I1-R3 — Evidence and permission gates

### Typed policy records

- Added `src/Cvolo.Analysis/Ownership/OwnershipPolicyTable.cs`:
  - `OwnershipPolicyGate` keeps ownership, flow, copy, and shared gates distinct: `Ownership`, `Flow`, `Copy`, `Shared`.
  - `OwnershipOperationFamily` covers the current admitted place/owner/borrow operation families (`LocalStorage`, `FieldProjection`, `IndexProjection`, `HeapOwnerAcquisition`, `OwnerStageMove`, `OwnerReplacement`, `OwnerDestruction`, `OwnerReturnTransfer`, `OwnerCallTransfer`, `OwnerDeferredCleanup`, `ConditionalOwnerJoin`, `BorrowRead`, `BorrowWrite`, `SharedBorrow`).
  - `OwnershipPermissionStatus` distinguishes `Approved`, `Disabled`, and `Blocked`; `OwnershipNormativeBasis` identifies the normative rule family without granting new source permissions.
  - Every approved row has a closed gate, normative reference, precondition, transition, diagnostic, and active flag. `SharedBorrow` is `Disabled`/inactive; unknown or unresolved operations are never permitted.
- Added `src/Cvolo.Analysis/Effects/EffectPolicyTable.cs`:
  - Covers current effect operation families (`StorageFlow`, `CallEffectsClassification`, `OwnerMoveEffect`, `CleanupElaboration`, `ExitProjection`, `DeferredCleanup`, `DynamicIndexedLiveGuard`, `SharedBorrowEffect`) with the same closed-row fields and normative basis.
  - `SharedBorrowEffect` is `Disabled`/inactive.
- Added `src/Cvolo.Analysis/MIR/Verification/MirOwnershipPolicyVerifier.cs` and wired it into `MirSemanticVerifier.IsValid`: both tables must be closed, the shared gate must remain disabled, and every admitted MIR instruction/terminator must classify to permitted ownership and effect rows.
- Shared Refvar/shared-aliasing policy remains a separate disabled seam; it is not defaulted to allow/unsafe, not activated by tests, and not derived from internal tests alone.

### Gate evidence tests

- New `src/Cvolo.Tests/Ownership/PolicyGateTests.cs` verifies every registered operation has a closed row with normative reference, precondition, transition, and diagnostic; unknown/unresolved permissions are rejected; gates remain distinct; Shared policy remains disabled.
- New `src/Cvolo.Tests/MIR/MirPolicyMatrixTests.cs` checks that representative admitted MIR bodies consume the same ownership and effect permission tables and classify every required operation family.
- Unresolved future policy entries remain hard blocks; no unsupported mode defaults to allow.

## I1-R4 — Retirement and exclusion boundary

- Extended `MirRetirementLedger` in `src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs` with typed gate/cutover metadata:
  - `MirRetirementGate` (`Ownership`, `Flow`, `Effects`, `Cleanup`, `Emission`, `Cutover`, `Shared`).
  - `MirRetirementCutoverOwner` (`RetainedEngine`, `DeferredCompatibilityCutover`).
  - Every ledger row records helper, owner, disposition, contract, replacement, gate, cutover owner, and replacement requirement.
  - Retired provisional authorities (`InferBackingTransfers`, `InferPrivateBackingReleases`, `ResolvedFormattingOperations`, `ResolvedFormatterInterpolations`, `ResolvedBinaryExpressions`, `ResolvedScalarUnaryExpressions`, `ResolvedCoalesceExpressions`, `ResolvedOptionalChains`) are explicitly `DeferredCompatibilityCutover` with required replacements; retained engine mechanisms (`MirCallEffects`, `MirDropRecipes`, `MirCleanupElaboration`, `MirScalarModulePlan`, `MirScalarBodyEmitter`) are `RetainedEngine`.
  - `IsComplete()` requires a closed ledger and `RetiredAuthoritiesAwaitCutover()` checks the deferred cutover obligation. Final default CLI/source-emitter cutover and final retirement of compatibility paths are handed to INC 11.8 and are not claimed closed here.
- Static exclusion/boundary evidence:
  - New `src/Cvolo.Tests/MIR/MirScopeBoundaryTests.cs` asserts excluded feature activation markers are absent from analysis/emitter/driver sources and that the policy, syntax manifest, and retirement ledgers remain closed.
  - Extended `MirRetirementBoundaryTests` and `MirSemanticBoundaryTests` with `SharedPolicyRemainsUnactivated`, `NoNewPublicSourceFormsAccepted`, and `RetiredOwnershipAuthorityIsNotFallback`; existing `LegacyRouteRequiresExplicitOptOut` confirms legacy source emission requires explicit opt-in.
  - `HirSyntaxCoverageRetirementMatchesOwnedStage` remains on the typed MIR path; no package alias grammar, reflection, const/pack generics/CTFE, general theorem proving, New Era activation, Shared Refvar activation, new public source syntax, runtime locks, reference counting, GC, or payload ABI/representation changes are introduced.
  - `MirRetirementLedger.IsComplete()` remains true under the new metadata; removed legacy authorities are never used as a silent fallback when MIR lacks facts.

## I1 verification evidence

Executed selectively (required I1 commands) — see command/result table below; exact counts are recorded from the executed filtered runs. Unresolved policy entries and all I2–I9 items remain hard-blocked/open.

| Validation | Command | Result |
|---|---|---|
| I1-R1 source-side baseline | `rtk dotnet test src/Cvolo.Tests/Cvolo.Tests.csproj --filter "FullyQualifiedName~CompilationSessionReuseTests\|FullyQualifiedName~MirSemanticBoundaryTests\|FullyQualifiedName~MirSemanticVerifierTests\|FullyQualifiedName~MirAuthorityBoundaryTests"` | 15 passed, 0 failed |
| I1-R1 packaging baseline | `rtk dotnet test src/Cvolo.Tests.Packaging/Cvolo.Tests.Packaging.csproj --filter "FullyQualifiedName~CompilationSessionReuseTests\|FullyQualifiedName~PackPipelineTests"` | 23 passed, 0 failed |
| I1-R2 memory traces/regressions | `rtk dotnet test src/Cvolo.Tests/Cvolo.Tests.csproj --filter "FullyQualifiedName~MemoryTests"` | 610 passed, 0 failed |
| I1-R2 MIR/emitter ownership boundary | `rtk dotnet test src/Cvolo.Tests/Cvolo.Tests.csproj --filter "FullyQualifiedName~MirOwnershipTests\|FullyQualifiedName~MirBackingTests"` | 445 passed, 0 failed |
| I1-R3 permission gates | `rtk dotnet test src/Cvolo.Tests/Cvolo.Tests.csproj --filter "FullyQualifiedName~PolicyGateTests\|FullyQualifiedName~MirPolicyMatrixTests"` | 11 passed, 0 failed |
| I1-R4 retirement/exclusion | `rtk dotnet test src/Cvolo.Tests/Cvolo.Tests.csproj --filter "FullyQualifiedName~MirRetirementBoundaryTests\|FullyQualifiedName~MirSemanticBoundaryTests\|FullyQualifiedName~MirScopeBoundaryTests"` | 17 passed, 0 failed |

### Handoff

I1 is complete and verified. I2 (canonical Place identity and relation/overlap service) is next and remains incomplete. INC 11.8 owns final default cutover and final retirement of compatibility maps/source-emitter paths.
