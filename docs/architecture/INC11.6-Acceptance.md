# INC 11.6 — Semantic Lowering and MIR Acceptance Closure

This closes I9 for typed MIR lowering and verification: the executable MIR1–MIR7 acceptance matrix, every named §27 scenario, exact O0/O3 runtime traces, direct structural/semantic negative injections, clean Debug and Release builds, the full seven-project test gate in both configurations, and explicit handoff boundaries. It records live source/test evidence; it does not authorize new source syntax, new language policy, or implementation owned by INC 11.7/11.8.

## Execution summary

- Execution base/HEAD SHA: `d60bfa6e10c628b5e6089d29cb25b63325f41ae0` (`feat: add verified MIR package metadata contracts and dump revisions`). I9 test, acceptance-document and checklist changes remain in the working tree at execution time.
- Platform: Windows x64, .NET SDK 11.0.101, host triple `x86_64-pc-windows-msvc`, target-parameterized tests exercise both `i686` and `x86_64` where applicable.
- Toolchain setup for every build and test command: `$env:Path = 'C:\Program Files\LLVM\bin;' + $env:Path` (clang 22.1.8).
- Clean build (23 projects): Debug 0 errors / 536 warnings; Release 0 errors / 535 warnings.
- Full seven-project test gate with `-- RunConfiguration.TestSessionTimeout=1800000`: see the exact counts table below.
- Added I9 tests: `src/Cvolo.Tests/MIR/MirAcceptanceMatrixTests.cs` (7 scenarios), `src/Cvolo.Tests/MIR/MirNamedAcceptanceTests.cs` (all 13 §27 named scenarios at HIR, MIR and native layers), and `src/Cvolo.Tests/MIR/LoweringTraceTests.cs` additions (O0/O3 call/store order, backedge state, replacement trace, cleanup authority, deterministic dumps).

## Final build and test gate

Commands run from `D:\Programming\CvoloLang\Cvolo`:

```powershell
$env:Path = 'C:\Program Files\LLVM\bin;' + $env:Path
rtk dotnet build src/Cvolo.slnx -c Debug --no-incremental --nologo -v:minimal
rtk dotnet build src/Cvolo.slnx -c Release --no-incremental --nologo -v:minimal
# Each of the seven test projects, in both configurations:
rtk dotnet test <project> --no-build --no-restore -c Debug|Release --nologo \
  --logger "console;verbosity=minimal" -- RunConfiguration.TestSessionTimeout=1800000
```

Clean build results:

| Configuration | Projects | Errors | Warnings |
|---|---:|---:|---:|
| Debug | 23 | 0 | 536 |
| Release | 23 | 0 | 535 |

Full seven-project gate:

| Test project | Debug result | Release result |
|---|---|---|
| `Cvolo.Tests.Base` | 8 passed, 0 failed, 0 skipped | 8 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Observability` | 86 passed, 0 failed, 0 skipped | 86 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Std` | 11 passed, 0 failed, 0 skipped | 11 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Packaging` | 381 passed, 0 failed, 0 skipped | 381 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Packages` | 69 passed, 0 failed, 0 skipped | 69 passed, 0 failed, 0 skipped |
| `Cvolo.Tests` | 4664 passed, 0 failed, 0 skipped | 4664 passed, 0 failed, 0 skipped |
| `Cvolo.Tests.Tooling` | 1247 passed, 1 failed, 0 skipped | 1247 passed, 1 failed, 0 skipped |
| **Total** | **6466 passed, 1 failed, 0 skipped** | **6466 passed, 1 failed, 0 skipped** |

## MIR1–MIR7 acceptance matrix (§8)

| ID | Requirement | Implementation evidence | Named tests and fixtures | Normalized dump / verifier / runtime evidence | Negative evidence |
|---|---|---|---|---|---|
| MIR1 | Receiver/index/arguments/initializer/compound and replacement evaluation traces with once-only effects | `MirLowerer`, `Lowering/ExpressionLowerer.cs`, `Lowering/CallLowerer.cs`, `Lowering/ReplacementLowerer.cs`, `MirReplacementTransaction`, `MirCallEffects` | `MirAcceptanceMatrixTests.Mir1EvaluationOrderAndReplacementTrace`; `LoweringTraceTests.CompoundIndexEvaluationCountIsExact`, `CallReceiverEvaluationPrecedesArgumentConversion`, `O0AndO3PreserveExactCallAndStoreOrder`; fixtures `IncrementDecrement/BoundCompoundIndexOrder.cvl`, `CallOrder/BoundReceiverArgumentOrder.cvl`, `OwnershipMovePaths/BoundOwnedReplacement.cvl`, `ConstructorReplacementEvaluationOrder.cvl` | MIR trace keeps one `MirInvoke` per selected call before its `MirRead`, delta call and single `MirStore` on the same `MirPlaceId`; replacement emits `MirStageMove`, `MirBeginReplacement`, `MirDestroyOld`, `MirInstallReplacement`, `MirPublishReplacement` once in order; O0/O3 output `index\ndelta` and `1\n2\n3\n4` | `MirReplacementLoweringTests.InvalidOwnerTransferEdgeIsRejected`, `MirNamedAcceptanceTests.InvalidOwnerTransferEdge`, `ReplacementReentrantAccessRejected`, `MirVerifierTests.RejectsMalformedGraph` |
| MIR2 | Branch/loop/backedge/label/switch/short-circuit/optional/foreach, joins without invented defaults, unreachable flow | `Lowering/ControlFlowLowerer.cs`, `MirStructuralVerifier`, `MirSemanticVerifier`, `MirControlFlow`, `MirScopeTransitions` | `MirAcceptanceMatrixTests.Mir2ControlFlowAndNoDefaultJoin`; `MirLoopTests.StructuredLoopsUseExplicitBoundDestinations`, `LoopBackedgeCarriesExactLiveState`, `LabeledBreakAndContinueTargetActualScope`, `LoopWithoutReturnPreservesLiveBorrow`; `MirControlFlowLoweringTests.BranchOnlyJoinPredicateHasNoDefault`, `NonReturningCallTerminatesWithoutFallthrough`; `MirScalarControlTests.LogicalAndSkipsRightInvocation`, `CoalesceKeepsSelectedResultMode`, `OptionalDelegateUsesGuardedCallable`; fixtures `Flow/BoundConditionalValues.cvl`, `DefiniteAssignment/LoopLiveBorrow.cvl`, `NumericConversions/BoundMirNumericDomains.cvl` | Join uses `MirBlockParameter` fed by one actual argument from each arm with no `MirFormDefault`/`MirDefaultConstant`; loop body `MirGoto` names the actual condition header and the borrow dominates body/backedge; skipped short-circuit edge has no right-arm `MirInvoke`; O0/O3 `1\n1\n2\n2\n4\n1\n5\n5` and empty output for the bounded borrow loop | `BranchOnlyJoinPredicateHasNoDefault`, `Mir2ControlFlowAndNoDefaultJoin` missing join argument rejected; `MirInvalidInjectionTests.JoinValueWithoutIncomingTransferRejected`; `MirVerifierTests.RejectsMalformedGraph` (`missing-scope-entry`, `foreign-block`) |
| MIR3 | Real Result shape, multiple checked steps, nested catches/finally/defer and exits, non-defaultable/owning payloads, exact error dispatch | `Lowering/ControlFlowLowerer.cs`, `MirResultTests` lowering path, `MirInvalidInjectionTests`, `MirCleanupElaboration`, `MirCleanupActivationVerifier` | `MirAcceptanceMatrixTests.Mir3ResultTryCatchFinallyDispatch`; `MirResultTests.ResultConstructionAndRawForwarding`, `CatchExpressionUsesGuardedPayloadAndTypedJoin`, `CheckedAndRawStepsShareOnlyNominalErrorDispatch`, `NestedTryRegionsKeepBindingsAndFinally`, `CatchReturnStagesValueBeforeEnclosingExit`; `TryCatchTests` (`SelectedResultExecutionSupportsNonDefaultablePayloads`, `NestedSelectedResultRunsFinallyInOrder`, `CatchCleanupCompositionPreservesExitOrder`); fixtures `TryCatch/BoundResultExecution.cvl`, `BoundResultNonDefaultable.cvl`, `BoundResultNestedFinally.cvl` | `MirResultBranch` guards actual Ok/Err variants; each step invokes once; non-defaultable fixture contains no payload `MirDefaultConstant`/`MirFormDefault`; nested regions keep `MirCleanupActions` and finally/defer routes; O0/O3 exit 0 without fabricated defaults | `MirResultTests.RejectsInvalidResultGraph` (`wrong-variant`, `missing-tag-guard`, `missing-join-argument`, `stale-result-operand`); `TryCatchTests.UnmatchedSelectedResultDoesNotProveAssignment` CVL4139; `MirInvalidInjectionTests.InactiveOptionalPayloadRejected` |
| MIR4 | Return/early exit, partial construction, conditional move, destructor/defer order, nonreturn path; elaborated graph and O0/O3 traces | `Lowering/ReplacementLowerer.cs`, `MirReplacementTransaction`, `MirReplacementState`, `MirDropRecipes`, `MirCleanupElaboration`, `MirPlaceContracts` | `MirAcceptanceMatrixTests.Mir4OwnershipReturnAndPartialStates`; `MirReplacementLoweringTests` (`SelfAssignmentStagesMoveAndClearsSource`, `PartialUnionMoveDestroysOnlyActiveVariant`, `InPlaceConstructorCapturesAddressOnce`, `StagedArgumentsDischargeOnEarlyExit`, `WholeLiveReplacementPublishesAfterInstall`); `MirOwnershipTests`, `MirConstructionTests`, `MirCleanupTests`, `MirBackingTests`; fixtures `BorrowedConstructorReplacement.cvl`, `BoundOwnedReplacement.cvl`, `BoundHeapDestructor.cvl`, `BoundPartialOwner.cvl` | Replacement phase order is `Begin`, `DestroyOld`, `Install`/`ConstructInto`, `Publish`; partial projection cleanup keeps `DestinationCleanupPlan.ProjectionAware`; heap return carries `InvokeDestructor` then backing release; O0/O3 traces `2001\n1011\n2011\n2002\n1012\n2012\n2003`, `1\n2\n3\n4`, `42\n42` | `MirNamedAcceptanceTests.DestroyDischargesOnlySelectedOwner`, `ReplacingNormalContinuationMustClose`, `BorrowedConstructorReplacement` role contract; `MirOwnershipTests` duplicate-destroy/stale receipts; `MirCleanupTests.RejectsSkippedFinallyAtControlScopeExit` |
| MIR5 | Invalid graph injection (target/type/arity/scope/terminator/origin), stale proof and missing guard rejected | `Verification/MirStructuralVerifier.cs`, `Verification/MirSemanticVerifier.cs`, `Verification/MirProof.cs`, `Verification/MirEffectRevisionBoundary.cs`, `MirInstructionSchema`, `MirTypeContracts` | `MirAcceptanceMatrixTests.Mir5InvalidInjectionRejected`; `MirVerifierTests.RejectsMalformedGraph`, `RejectsInvalidPrimitiveResult`, `RejectsCallReturnAndEffectiveArgumentMismatch`, `RejectsInvalidGuardedScalarBranch`, `RejectsMalformedIntegerGuard`; `MirSemanticVerifierTests.*`; `MirInvalidInjectionTests` (12 negative cases); `MirNamedAcceptanceTests` fault injections | Structural and semantic layers separately reject foreign targets/values, wrong call result/arity, missing scope entry/exit, stale revision/receipt, inactive optional payload, moved-source read, transferred-owner drop, stale dynamic-index proof, wrong hidden context, environment drop, borrowed-capture destructor and unverified thunk; release gate rejects unresolved external demand | `MirInvalidInjectionTests.UnresolvedOperationRejectedAtRelease`; `MirScalarEmissionTests.VerifiedModuleRejectsUnverifiedGeneratedBody`; `PackPipelineTests.PackVerifiedSelectionNeverFallsBackToLegacy` |
| MIR6 | Final graph reverified after cleanup insertion; destructor/defer effects checked; no semantic choice remains in emitter | `MirCleanupElaboration`, `MirCleanupActivationVerifier`, `MirProof`, `MirScalarModulePlan`, `VerifiedModule`, `MirScalarBodyEmitter`, `drivers` verified route | `MirAcceptanceMatrixTests.Mir6CleanupInsertionReverified`; `MirCleanupTests`; `MirSemanticVerifierTests.StaleCleanupElaborationReceiptRejectedBySemanticLayer`; `MirCleanupTests.DuplicateCleanupEvaluationRejected`; `MirRetirementBoundaryTests`; `MirScalarEmissionTests` verified-module cases | `CleanupReceipt.ElaboratedRevision` is reference-identical to final `Revision` and `ElaboratedInstance` to final `BodyInstanceId`; inserted cleanup operations appear on `MirReturn`; defer/finally fixture retains `CleanupActions`; stale receipt passes structure but fails semantic verification; verified module emitter consumes only sealed plan/proof and detached binding context | `MirRetirementBoundaryTests.EmitterCannotResolveMissingLoweringFromBindingContext`, `ProvisionalInferenceCannotMakeInvalidGraphAccepted`, `ResolvedMapAbsenceStillAllowsVerifiedEmission`; `MirScalarEmissionTests.VerifiedModuleRejectsUnverifiedGeneratedBody` |
| MIR7 | Complete generated/global/closure/constructor/intrinsic coverage, managed check equals native legality, deterministic dumps, bounded graph growth | `MirDelegatePlan`, `Lowering/DelegateLowerer.cs`, `Lowering/CallLowerer.cs`, `MirAllocationPlan`/`MirPanicPlan`/`MirTextPlan`, `MirIntrinsicContract`, `MirDump`, tooling `MirDumpService` | `MirAcceptanceMatrixTests.Mir7GeneratedAndIntrinsicCoverage`; `MirDelegateTests` (5+ cases), `MirNativeTests`, `MirFormattingTests`, `MirAllocationPanicTextTests`, `MirConstructionTests`, `MirForeachTests`, `MirBackingTests`; `MirDumpToolingTests`; fixtures `Delegates/BoundMethodHir.cvl`, `BoundLambdaBodies.cvl`, `CompileTimeOps/BoundIntrinsicCalls.cvl`, `MirEmission/IntrinsicTransport.cvl` | Generated bound-method thunk has hidden context receiver in its verified independent body; lambda implementation is verified with fresh revision; three selected intrinsics lower to `MirIntrinsic` with one ordinary invoke; global storage uses `MirGlobalAddress`; `MirDump.Write` is byte-identical across independent rebuilds and contains `state=Verified`; all graphs stay below 128 blocks/512 instructions; O0/O3 exit 0 | `MirDelegateTests.RejectsInvalidLambdaGraph`, `RejectsMismatchedForwardingSignature`; `MirFormattingTests.RejectsInvalidSinkIdentity`, `IntrinsicUsesSelectedCompilerContract`; `MirNativeTests` ABI/variadic/asm negatives; `MirAllocationPanicTextTests` negative plan mutations; `MirDumpToolingTests.GetMirDump_RecordsUnavailableWithoutExecutableGraph` |

## §27 named scenario matrix

Each scenario is implemented in `src/Cvolo.Tests/MIR/MirNamedAcceptanceTests.cs` with the exact fixture name and also checked at the HIR, MIR verifier and native O0/O3 layers where source execution is defined.

| §27 scenario | HIR layer | MIR structural/semantic layer | Native O0/O3 trace |
|---|---|---|---|
| `ReplacementReentrantAccessRejected` | `BoundOwnedReplacement.cvl` selects two `HirOwnedReplace` operations and validates | Injecting an ordinary constant instruction inside the live replacement interval is rejected | `1\n2\n3\n4` |
| `CleanupAuthorityDoesNotEscape` | Same fixture HIR validates ownership replacement | Duplicating the selected destroy operation in `MirDestroyOld.Operations` is rejected | `1\n2\n3\n4` |
| `DestroyDischargesOnlySelectedOwner` | Same fixture HIR validates ordered replacement | Destroy destination equals prepared destination; a forged destination is rejected | `1\n2\n3\n4` |
| `ReplacingNormalContinuationMustClose` | `ConstructorReplacementEvaluationOrder.cvl` validates owned replacement/move | Begin/destroy/construct/publish order is explicit; removing publication is rejected | Full constructor/destructor trace matches expected order |
| `VariantSpecificPostconditionRequiresTag` | `BoundOwnedTagged.cvl` retains `TagAwareUnionCleanup` | Tag-aware replacement requires that cleanup postcondition; `None` replacement is rejected | `10\n1\n2\n5\n3\n4` |
| `CallArgumentTransferNotRolledBackByErr` | `BoundPartialOwner.cvl` selects owned argument move into call | Invoke retains ordered evaluated arguments; empty argument list is rejected | `1\n2\n3\n4` |
| `InvalidOwnerTransferEdge` | `BoundOwnedReplacement.cvl` validates owned replacement | Install destination must equal the prepared place; forged destination is rejected | `1\n2\n3\n4` |
| `OldGenerationPlaceRejectedAfterReuse` | Same fixture HIR validates | Fresh `MirGraphRemap` generation with identical block ordinal rejects the old `MirPlaceId` | `1\n2\n3\n4` |
| `BorrowedBackingNeverFreedByDescriptor` | `BorrowedConstructorReplacement.cvl` selects borrow binding | `MirBorrow` is non-owning and `MirPlaceContract` borrowed role rejects deallocation | `2001\n1011\n2011\n2002\n1012\n2012\n2003` |
| `DeallocationMatchesActualAllocator` | `Memory/BoundHeapDestructor.cvl` validates heap owner | Return cleanup retains guard/release/discharge order; owner matches exact allocator and mismatched/static/borrowed deallocation is rejected | `42\n42` |
| `LoopWithoutReturnPreservesLiveBorrow` | `DefiniteAssignment/LoopLiveBorrow.cvl` selects bounded while loop | Borrowed value dominates loop header/body and backedge targets actual header; forged backedge target is rejected | Exit code 0, empty output |
| `TerminatedBranchHasNoSyntheticValue` | `ControlFlow/BoundNonReturningPath.cvl` validates | Trap blocks have no successors and no default constants; injecting a fabricated value in a trap block is rejected | Exit code 0, empty output |
| `StaleCleanupProofRejected` | `BoundOwnedReplacement.cvl` validates | Stale `CleanupReceipt.ElaboratedRevision` passes structure but fails semantic verification | `1\n2\n3\n4` |

## O0/O3 trace evidence

All runtime trace assertions compile with the real compiler and execute the produced native binary at `-O0` and `-O3` independently; expected output is derived from source semantics, not from optimization-level equality alone.

| Fixture | Exact O0/O3 observable output | Exercises |
|---|---|---|
| `IncrementDecrement/BoundCompoundIndexOrder.cvl` | `index`, `delta` | Once-only projected index and RHS order (MIR1) |
| `OwnershipMovePaths/BoundOwnedReplacement.cvl` | `1`, `2`, `3`, `4` | Partial move and whole replacement cleanup (MIR1/MIR4) |
| `OwnershipMovePaths/BoundPartialOwner.cvl` | `1`, `2`, `3`, `4` | Partial aggregate projection cleanup and call transfer (MIR4) |
| `OwnershipMovePaths/BorrowedConstructorReplacement.cvl` | `2001`, `1011`, `2011`, `2002`, `1012`, `2012`, `2003` | Borrowed referent in-place replacement (MIR4) |
| `OwnershipMovePaths/ConstructorReplacementEvaluationOrder.cvl` | Constructor/argument/destructor sequence from `1001` through `2023` | Argument staging before old drop and array slot cleanup (MIR1/MIR4) |
| `OwnershipMovePaths/BoundOwnedTagged.cvl` | `10`, `1`, `2`, `5`, `3`, `4` | Tag-aware union, option and result replacement (MIR4) |
| `Memory/BoundHeapDestructor.cvl` | `42`, `42` | Heap destructor before backing release (MIR4/MIR6) |
| `Flow/BoundConditionalValues.cvl` | `1`, `1`, `2`, `2`, `4`, `1`, `5`, `5` | Selected conditional arms and typed joins (MIR2) |
| `TryCatch/BoundResultExecution.cvl` | Exit code 0 | Selected overload/default and stopping checked error (MIR3) |
| `TryCatch/BoundResultNonDefaultable.cvl` | Exit code 0 | Non-defaultable success/error payloads (MIR3) |
| `TryCatch/BoundResultNestedFinally.cvl` | Exit code 0 | Nested catch/finally order and coverage (MIR3) |
| `DefiniteAssignment/LoopLiveBorrow.cvl` | Exit code 0 | Backedge preserving live borrow (MIR2) |
| `Finally/BoundMirCleanupReturn.cvl` | Exit code 0 | Return staging with finally and defer cleanup (MIR6) |
| `Delegates/BoundMethodHir.cvl` | Exit code 0 | Generated bound-method context thunk (MIR7) |
| `CompileTimeOps/BoundIntrinsicCalls.cvl` | Exit code 0 | Selected intrinsic contract and evaluation (MIR7) |
| `ControlFlow/BoundNonReturningPath.cvl` | Exit code 0 | Guarded trap path with no fabricated continuation (MIR5/MIR2) |

## Cross-pipeline regression reconciliation

The full seven-project gate above includes the existing Flow, DefiniteAssignment, TryCatch, Defer, Finally, OptionalChaining, OwnershipMovePaths, Memory, Generics, Native, Packaging, Tooling and HIR/acceptance suites. The package metadata boundary suite added in I8 runs in `Cvolo.Tests.Packaging`; HIR and MIR tooling dumps run in `Cvolo.Tests.Tooling`; no assertion was weakened or skipped to pass the gate.

- Full-gate reconciliation found and fixed one real proof-identity regression in `PreparedMirInspection.cs`: `PreparedMirProof.MatchesGraph()` now requires its outer `Dispositions` receipt to be reference-identical to the issued `MirProof.Dispositions`, so a copied proof with altered backing dispositions cannot match the graph. The targeted `StrictBackingReceiptRejectsChangedDisposition`, `MirSemanticBoundaryTests` and `MirSemanticVerifierTests` filters passed (11 passed, 0 failed, 0 skipped) before the final clean builds and full gates.
- Single remaining failure in both configurations: `Cvolo.Tests.Tooling.LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_ReturnsTheAggregateFields`, an environment-only wall-clock timing guard (Debug `Completion took 8866ms`, Release `Completion took 5138ms`; threshold 5000ms). No assertion or expectation was weakened; every semantic, MIR, HIR, package and tooling assertion passed.

## Consumer retirement and handoff boundaries

- **INC 11.6 final authority:** normalized typed MIR, structural and semantic verifiers, revision-bound cleanup receipts, verified-module admission, package metadata boundary and deterministic MIR inspection are the final semantic authority for this increment.
- **INC 11.7 owns ownership/effects exact revision receipts:** final effect/ownership fact suppliers and exact revision receipts (`IMirOwnershipEffectFactsSupplier`, `MirEffectRevisionReceipt`, cleanup/ownership receipt closure) remain a separate handoff. INC 11.6 supplies explicit ordered operations, obligations and cleanup-elaborated graphs consumed through that seam; it does not claim INC 11.7 receipt closure is finished.
- **INC 11.8 owns final integration/cutover and retirement:** unified verified-module integration, default source-emitter/tooling cutover, and retirement of legacy `Resolved*` maps and remaining source-lowering compatibility consumers remain owned by INC 11.8. INC 11.6 keeps verified emission opt-in and preserves the explicit compatibility gate; it does not claim those legacy consumers are retired.
- **Explicit exclusions (not acceptance criteria for INC 11.6):** package alias grammar, reflection, const generics, pack generics and CTFE, general theorem proving, and New Era feature activation remain excluded and were not added or activated by this increment.
