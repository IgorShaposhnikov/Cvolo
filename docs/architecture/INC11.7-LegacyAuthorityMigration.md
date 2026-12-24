# INC 11.7 Legacy Authority Migration and Handoff Ledger

- **Acceptance revision:** `ad5359de3c116e9aa9d438ee33ecb7f9c0a60d85`
- **Canonical acceptance record:** `docs/architecture/INC11.7-Acceptance.md`
- **Ledger authority:** `MirRetirementLedger.Entries` in `src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs`

## Retired semantic helpers (deferred compatibility cutover owned by INC 11.8)

The current ledger keeps the bounded provisional and analysis rows below as `Retired` with cutover owner `DeferredCompatibilityCutover` and replacement required. Production ownership, flow, and effect paths cannot use these helpers as final authority.

| Helper | Owner | Contract | Replacement | Gate |
| --- | --- | --- | --- | --- |
| `InferBackingTransfers` | Explicit legacy compatibility route | Provisional inference cannot issue a final proof or replace strict lowering. | `MirCallEffects` and `MirDropRecipes` | Flow |
| `InferPrivateBackingReleases` | Explicit legacy compatibility route | Private release inference is bounded compatibility evidence only. | `MirCallEffects` and `MirCleanupElaboration` | Ownership |
| `OwnershipAnalyzer` | Legacy source-resolution compatibility route | Verified MIR ownership and cleanup facts are the sole ownership authority. | `MirOwnershipFlowFacts` and `MirCleanupFactSnapshot` | Ownership |
| `OwnershipPass` | Legacy source-resolution compatibility route | Syntax ownership publication is gated compatibility analysis only. | Verified MIR ownership obligations | Ownership |
| `FlowAnalysisPass` | Legacy source-resolution compatibility route | Syntax definite-assignment publication is gated compatibility analysis only. | `MirOwnershipFlowFacts` | Flow |
| `DefiniteAssignmentAnalyzer` | Legacy source-resolution compatibility route | Definite-assignment facts must consume verified graph revisions when published as authority. | Verified MIR flow revision facts | Flow |
| `SafetyPass` | Legacy source-resolution compatibility route | Borrow, escape and delegate safety facts are derived from verified MIR graph facts. | Canonical MIR borrow and delegate facts | Ownership |

## Temporary compatibility adapters awaiting retirement

The INC 11.8 audit inventory replaces the old draft treatment of live maps as already retired. All 50 `Resolved*` semantic maps listed by `HirResolvedMapLedger`, including `ResolvedFormattingOperations`, `ResolvedFormatterInterpolations`, `ResolvedBinaryExpressions`, `ResolvedScalarUnaryExpressions`, `ResolvedCoalesceExpressions`, and `ResolvedOptionalChains`, are explicitly recorded as `AdapterTemporary` rows with live production consumers and a concrete retirement milestone. Orchestration, package, tooling, source-rewriter, and emission adapters are recorded in the same ledger rather than treated as absent.

The emitter escape-closure helpers remain present in production as temporary adapters and are explicitly inventoried:
- `FindEscapingReturnOwners` and `EscapingReturnOwners` in `FunctionEmitter`, `FunctionCodegenContext`, and `StatementEmitter`.
- `EscapingHeapOwners` in `FunctionEmitter`, `FunctionCodegenContext`, and `CleanupEmitter`.
- `CarriesHeapReference` in `FunctionCodegenContext`, `FunctionEmitter`, and `ExpressionEmitter`.

These rows carry disposition `AdapterTemporary`, a concrete retirement milestone, live consumers, and remaining call sites; they are neither silently retired nor retained as alternate authority. Static guards scan the emitter for renamed identifiers in the escape/heap-owner family and require every tracked identifier to stay in the retirement ledger. They must be retired during the INC 11.8 I3/I4 cutover.

The trace suites `OwnershipRuntimeTraceTests` and `AllocationTraceTests` currently rely solely on the legacy default route. They must exercise the verified MIR pipeline before final acceptance and cutover; the INC 11.8 audit checklist records this requirement in I3, I4, and I9.

## Retained engine mechanisms in INC 11.7

Every row below has disposition `RetainedMechanism`, cutover owner `RetainedEngine`, and `ReplacementRequired = false`.

| Helper | Owner | Contract | Replacement | Gate |
| --- | --- | --- | --- | --- |
| `MirCallEffects` | MIR effect analysis | Revision-scoped call effect evidence supplied to the final proof. | Revision-scoped MIR effect facts supplier | Effects |
| `MirDropRecipes` | MIR cleanup elaboration | Canonical logical drop recipes consumed by cleanup elaboration. | Canonical logical drop recipe engine | Cleanup |
| `MirCleanupElaboration` | MIR cleanup elaboration | Inserted cleanup effects and receipt bound to the elaborated revision. | Revision-scoped cleanup receipt | Cleanup |
| `MirScalarModulePlan` | Verified module admission | Physical inventory that consumes the composed MIR proof and cleanup contract. | Verified scalar module inventory | Cutover |
| `MirScalarBodyEmitter` | LLVM backend | Physical realization only; never selects source semantics or cleanup order. | Physical scalar body realization | Emission |

## Retained non-competing syntax index

`DeclarationIndex` in `Cvolo.Syntax` is retained with disposition `RetainedNonCompeting` because it indexes declaration spelling and error attribute shapes for navigation only. It makes no callable, overload, overload-ranking, Result, payload, or default decision and is non-competing with HIR/MIR semantic facts.

## INC 11.8 cutover boundary

INC 11.8 owns final unified-pipeline integration and cutover, plus final retirement of the deferred compatibility authorities above, legacy source emission and syntax normalization, and remaining `Resolved*` compatibility maps. This handoff record does not claim INC 11.8 completion. INC 11.7 does not activate Shared refvar or any excluded feature: package alias grammar, reflection, const or pack generics, CTFE, general theorem proving, New Era activation, new public source syntax, runtime locks, reference counting, and garbage collection remain outside this acceptance record.
