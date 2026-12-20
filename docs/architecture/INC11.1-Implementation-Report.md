# INC 11.1 — Implementation and acceptance handoff

Specification: Cvolo002123, 0.0.21/02-INC11-v0.5.0/11.1 - Semantic Identity and Target ABI.md, §§12, 15, 16, 17.5.
Implementation checkpoint: 2cc20d2d986a37e3cef9b3746eb70e1419016899.
Branch: develop/0.0.21-architecture.

Status: implementation complete and locally verified (2026-12-20); see the target, layout and ABI verification evidence section below. Cross-increment handoff work remains tracked under Handoff.

## Recorded execution evidence

Author-provided Windows Debug solution run after 6a5db87: 3240 passed, 0 failed, 2 skipped (3242 total). Command reported in the preceding run: dotnet test --logger "console;verbosity=minimal". The last log shows seven test assemblies, including 1673 compiler, 1104 tooling, 291 packaging, 69 packages, 85 observability, 11 standard library and 7 base tests. Both skips were runtime symlink integration cases. The log does not independently record its Git SHA. No new test execution is claimed after that checkpoint. In particular the strict direct-layout gate and new fault tests need a fresh run.

Author-provided follow-up Windows Debug solution run after the report checkpoint 33365d1: **3255 passed, 0 failed, 2 skipped (3257 total)**. Compiler: 1688, tooling: 1104, packaging: 291, packages: 69, observability: 85, standard library: 11, base: 7. The same two runtime symlink integration cases were skipped. The compiler assembly increased by 15 passing cases, matching the added direct-storage, CopyKind and fault-injection theories. This establishes the local regression gate for the current checkpoint by the author's log, which does not independently include a Git SHA. Release, cross-platform execution and the remaining expanded acceptance gaps below are not certified by this run.

Author-provided follow-up Windows Debug .NET 10 solution run after the A01–A04 audit fixes (checkpoint 2cc20d2): **3260 passed, 0 failed, 2 skipped (3262 total)**. Compiler: 1693, tooling: 1104, packaging: 291, packages: 69, observability: 85, standard library: 11, base: 7. All five additional test cases passed, as inferred from the increased compiler suite count. The two runtime symlink integration tests remain skipped. The log does not include Git SHA. CI run 48055417179 was in progress when inspected. Release and cross-platform execution remain unconfirmed by this log.

## Audit fixes

- A01 (2cc20d2): Formatter role is assigned using trusted Base SDK declaration provenance. Formatting binding and LLVM lowering consume the role, not a name match. The independent two-pointer special representation remains; full managed layout parity is not yet certified.
- A02 (fb710f7): Direct ABI plans carry object size and alignment; LLVM verifies the recorded facts. ABI contract revision 3 requires package rebuild.
- A03 (fb710f7): Raw pointer storage lowering does not recursively lower the pointee. A dedicated incomplete-pointee emission test is still outstanding.
- A04 (fb710f7): Recovery, dependent and open type symbols do not acquire copy permission by default.

The local regression suite is green; this is a suitable checkpoint for the next assigned INC 11.2 work, not certification of all standalone or integration acceptance criteria.

## Consumer ledger (inspected paths, not exhaustive repository proof)

| Question | Authority / consumer | Disposition |
|---|---|---|
| Semantic type equality | TypeIdentity / TypeUniverse / TypeSymbol | Canonical keys; no display-name equality in migrated paths |
| Ownership of destructor and conformance | BindingContext | Identity-keyed registrations |
| Native integer width | TargetContext | Target facts, distinct from storage extent |
| Physical layout | TypeLayoutService | Concrete/dependent/invalid query; verified producer plans |
| D01 classification | ClassificationAnalyzer.Classify | Final physical object size after independent copy permission |
| Language union value-passing limit | ClassificationAnalyzer.CalculateValuePassingSize | Retained historical payload metric; ExpressionValidator and StatementValidator use it for existing 16-byte restriction; not a physical layout authority |
| LLVM aggregate storage | LlvmTypeLowering / DeclarationEmitter | Identity registry; unknown aggregate or primitive rejected |
| Native transport | AbiPlanService / NativeAbiAggregateLowering | Managed classifier, materialized LLVM signature; explicit aggregate load/store alignment |
| Direct and safe thunk transport | InternalAbiLowering | Managed signature with concrete size/alignment in direct values |
| Boundary attributes | NativeAbiAttributeEmitter | Managed attributes, old bool-only producer removed |
| Direct native calls | CallEmitter | Declared plan required; old AST variadic fallback and extern registries removed |
| Allocation runtime adapters | AbiPlanService.MatchesRuntimeAllocationCall | Bounded legacy malloc/free source signatures; not general native signature equality |
| Physical ABI verification | AbiStorageVerifier | Reject missing or mismatched object layout; void result exception only |
| D10 noalias | AbiPlanService.GetDefinitionNoAlias | Explicit or established definition evidence; full dataflow proofs deferred |
| D12 package transport | AbiExternalContract / PackageApiTargetLayout / imported binding | Durable descriptor revision 3; exact key coverage and semantic comparison |
| Formatter | LlvmTypeLowering | SDK provenance-selected role; special physical representation remains pending managed layout parity evidence |

## Acceptance matrix

Status P = implemented or relevant coverage inspected, but final checkpoint unverified; G = evidence gap, not certified; D = downstream integration required. Prior green solution run is regression evidence, not proof of every expanded scenario.

| Gate | Status | Evidence and outstanding work |
|---|---|---|
| T1 | P/G | TypeIdentityTests: nominal declarations, owner parameters, reference qualifiers, cross-universe rejection, producer identity. Complete nominal delegate/package collision and alias matrix not independently certified. |
| T2 | P/G | TypeLayoutServiceTests: zero/incomplete/open/recursive/overflow, TypeIdentityTests layout status. Exact source cycle diagnostic path not independently certified. |
| T3 | P/G | TypeLayoutServiceTests: size, offset, stride, alignment, imported plans, raw/tagged/NPO, explicit target profiles; AutomaticStructLayoutTests optimized/sequential and reordered cleanup. Run current suites; actual cross-target execution not established. |
| T4 | P/G | TypeIdentityTests: 15/16/17, ownership independence, incomplete, optimized 16/sequential 24. Full imported/nested/union warning counts and exclusions still need evidence. |
| T5 | P/G | UnsafeCAbiInteropTests and UnsafeCAbiFixtureTests: managed transport, callback, bool, globals, real C scalar/raw union fixtures, unsupported and recursive signatures. Full nested aggregate C execution O0/O3 and injected LLVM mismatch not independently certified. |
| T6 | P/G | PackageLayoutCompatibilityTests: roundtrip, target, identity, fingerprint, duplicate layout, ABI revision. Actual semantic ABI mismatch and reordered package/tooling demand evidence needs final review. |
| T7 | P/G | MissingLlvmAggregateCannotBorrowSameNameStorage, cross-universe faults, missing producer layout, incomplete ABI and unsupported void-only signature; remaining Formatter special case and exhaustive consumer ledger prevent full certification. |

## Expanded scenarios (§12)

| Scenario | Status / evidence |
|---|---|
| NominalDelegateIdentityAcrossNamespaces | G — full assignment/function group matrix not checked |
| ImportedDelegateIdentity | G — source-stripped generic delegate and aliases not checked |
| ReferenceCapabilityIdentity | P — CompoundIdentityUsesReferentAndQualifier; source conversion matrix not independently checked |
| OpenConstructedTypeIdentity | G — ordered dependent applications and substitution matrix not checked |
| DeclaredPointerRecursion | P — direct ABI incomplete pointer acceptance; legal source recursion needs verification |
| InlineLayoutCycle | P/G — layout and ABI rejection tests; diagnostic path needs evidence |
| LayoutOffsetZeroIsValid | P/G — layout offset and incomplete offset tests; complete unknown-member source matrix unverified |
| PointerWidthChangesLayout | P — target width, pointer and delegate layout tests; target execution unverified |
| ReorderedLayoutOwnership | P — AutomaticStructLayoutTests |
| CopyMetricPaddingBoundary | P — CopyClassificationUsesSelectedPaddingPolicy; exact warning sizes not independently certified |
| DelegateReturnShapeMatrix | G — complete retained matrix not checked |
| DelegateExposureAndContainment | G — complete retained predicate matrix not checked |
| DefaultabilityDelegate | G — complete retained matrix not checked |
| AbiSignatureConsistency | P/G — managed signature/callback tests and real C fixture; full export/nested aggregate matrix needs evidence |
| AbiUnsupportedTarget | P — unsupported aggregate and void-only signature tests |
| ImportedPlanMismatch | P — layout and package compatibility negative tests |
| PackageAndToolingLayoutParity | P/G — producer plan tests and prior green tooling; complete target-switch parity needs evidence |
| InterningOrderDeterminism | G — randomized demand-order evidence not established |

## Target matrix

TargetContext supports managed little-endian x86 (32-bit), x64 and ARM64 (64-bit) for recognized Windows/Unix triples. Native aggregate policy is restricted to existing Windows x64, SysV x64 and AArch64 families with eight-byte pointers. This describes implemented selection, not proof of successful native execution on each platform. Unsupported combinations do not acquire host layout. No target expansion authorized.

## Acceptance commands

From src, run:

```sh
dotnet test --logger "console;verbosity=minimal"
dotnet test -c Release --logger "console;verbosity=minimal"
```

Record Git HEAD, toolchain, exact target, pass/fail/skip totals and CI run links. Inspect existing TypeLayoutServiceTests, AutomaticStructLayoutTests, UnionLayoutTests, native ABI, target-specific integration, generics, ownership, packaging and managed tooling coverage. Record independent C fixture execution at O0/O3 separately from cross-target IR inspection. Do not relax existing assertions to obtain a green result.

## Handoff

11.2: compilation session / query integration, identity and target fact lifetime, demand-order determinism.
11.7: full definition proof production for D10 and later ownership analysis.
11.8: shared pipeline cutover, consumer adoption and M1 acceptance.
D09/P05: retain current ownership transport; full state ABI activation belongs to M4/M5.
D02 package alias grammar remains a separate assignment.

Full 11.1/M1 acceptance is not established. A green next run is necessary but does not close the G and D entries. No new language behavior, PR or MR is authorized by this report.

## Target, layout and ABI verification evidence - 2026-12-20

Base revision: `a2fbf3a` (branch `develop/0.0.21-architecture`). This section records current implementation evidence and supersedes the earlier "acceptance pending" status where the concrete code gaps below are covered.

Run evidence (Windows, LLVM `C:\Program Files\LLVM\bin` on PATH):
- Debug build: 0 errors, 215 warnings. Full Debug test run: `Cvolo.Tests.Packages` 69, `Cvolo.Tests.Observability` 85, `Cvolo.Tests.Base` 7, `Cvolo.Tests.Std` 11, `Cvolo.Tests.Packaging` 339 passed / 2 skipped, `Cvolo.Tests.Tooling` 883, `Cvolo.Tests` 4208 passed / 3 failed. All 3 failures were `UnauthorizedAccessException` deleting an isolated `*.exe` directory in `BinaryBindingIntegerEdgeTests.IntegerEdgeBehavior_DoesNotChangeBetweenOptimizationLevels` (`ShiftAboveWidth`, `UnsignedDivideByZero`, `CompoundDivideByZero`), caused by overlapping background test processes holding files; the clean targeted rerun passed 9/9.
- Release build: 0 errors, 387 warnings. Full Release test run: all seven assemblies reported `Failed: 0` (Packages 69, Observability 85, Base 7, Std 11, Packaging 339 passed / 2 skipped, Tooling 795, Cvolo.Tests 4211 passed). The solution-level command exited 1 only because the test runner reported its 120-second session timeout after the assemblies completed; per-assembly summaries have zero failures.

Concrete gaps closed in this implementation pass:
- **Union package layout parity:** `PackageUnionLayout` persists target, pointer width, canonical identity, representation (Raw/Tagged/NullPointer), size, alignment, payload extent, tag offset, alignment carrier index, field facts and fingerprint. `PackageApiTargetLayout.FromProducer` and `ResolveUnionLayouts` publish and validate exact concrete public union coverage with target, identity, field-shape and fingerprint checks. `PackageApiMetadata.ResolveUnionLayouts` selects the unique target slice. `TypeLayoutService` registers imported union plans, validates producer field/representation facts before use, and `GetUnionPlan` reattaches consumer target/carrier symbols without recomputing imported layout facts.
- **Target propagation:** `PackageDependencyLoader.Load` and `ProjectReferenceArtifactLoader.Load` accept explicit target triple and pointer width, resolve layouts/ABI contracts/unions for that slice, persist implementation triple/pointer width in `ResolvedPackageArtifacts`, and `GetImplementationInput` reuses that selected slice. Package scope, project references and tooling consumers register both struct and union imported plans. `BindingContext.Target` already seals the target on first access and rejects later target mutation.
- **Type-fact status and native widths:** `DelegateTypeHelpers` now exposes `TypeFactStatus`-aware predicates preserving `Dependent`/`Error`/`Unsupported` outcomes and uses cycle-safe traversals. Native integer bit widths require a target context: `TypeSymbol.IntegerBitWidth` rejects `nint`/`nuint`, `ConstantExpressionEvaluator` uses the target for enum metadata, and binary/conversion fallbacks avoid host width substitution.
- **D09/P05 ABI ownership seam:** existing `AbiSignaturePlan`/`AbiSignatureIdentity`/`AbiExternalContract` include `OwnershipState` in identity/equality/contract encoding; `AbiPlanService` rejects owning-array positions for safe thunks and attaches ownership state only to internal direct-array positions. Existing tests `MirScalarEmissionTests` and `MirOwnershipTests` assert ownership-state extent and identity parity.

Named local tests recorded:
- `PackageUnionLayoutCompatibilityTests` (4 passed): producer union roundtrip for Windows/Linux x86_64, imported consumer plan registration and authoritative plan fields, representation/fingerprint/target tamper rejection, missing/duplicate/target-mismatch rejection.
- `TargetAndTypeFactContractTests` (3 passed): 32/64-bit native width selection and targetless native-width rejection; status predicates preserve dependent outcomes; binding target facts cannot mutate after publication.
- Existing targeted suites after changes: `PackageLayoutCompatibilityTests|TargetSpecificLayoutIntegrationTests|ProjectReferenceIntegrationTests` (40 passed); `TypeLayoutServiceTests|TypeIdentityTests|Abi|DelegateTests` (335 passed).

Retirement/handoff ledger: `CalculateValuePassingSize` remains the documented historical language union value-passing metric, not a layout/ABI authority; `BindingContext`/`TypeLayoutService`/`ClassificationAnalyzer`/LLVM aggregate and native transport paths use canonical type identity and managed layout/ABI plans. 11.2 query/session owns snapshot-scoped identity/target/query invalidation; 11.7 owns D10 full proof/ownership production; 11.8 owns verified-module shared-pipeline receipts and final consumer cutover; D09/P05 runtime state transport/activation remains M4/M5; D02 `package alias` and reflection remain separate assignments.
