# INC 11.7 Legacy Authority Migration and Handoff Ledger

- **Acceptance revision:** `ad5359de3c116e9aa9d438ee33ecb7f9c0a60d85`
- **Canonical acceptance record:** `docs/architecture/INC11.7-Acceptance.md`
- **Ledger authority:** `MirRetirementLedger.Entries` in `src/Cvolo.Analysis/MIR/Verification/MirEffectRevisionBoundary.cs`

## Retired semantic helpers (deferred compatibility cutover owned by INC 11.8)

Every row below has disposition `Retired`, cutover owner `DeferredCompatibilityCutover`, and replacement required. Production ownership, flow, and effect paths cannot use these helpers as final authority.

| Helper | Owner | Contract | Replacement | Gate |
| --- | --- | --- | --- | --- |
| `InferBackingTransfers` | Explicit legacy compatibility route | Provisional inference cannot issue a final proof or replace strict lowering. | `MirCallEffects` and `MirDropRecipes` | Flow |
| `InferPrivateBackingReleases` | Explicit legacy compatibility route | Private release inference is bounded compatibility evidence only. | `MirCallEffects` and `MirCleanupElaboration` | Ownership |
| `ResolvedFormattingOperations` | Legacy source-resolution compatibility route | MIR formatting operations are the authoritative consumer contract. | MIR formatting operation facts | Effects |
| `ResolvedFormatterInterpolations` | Legacy source-resolution compatibility route | MIR formatting operations are the authoritative consumer contract. | MIR formatter interpolation facts | Effects |
| `ResolvedBinaryExpressions` | Legacy source-resolution compatibility route | HIR binary operations and MIR lowering consume selected facts. | HIR binary operation and MIR lowering | Flow |
| `ResolvedScalarUnaryExpressions` | Legacy source-resolution compatibility route | HIR unary operations and MIR lowering consume selected facts. | HIR unary operation and MIR lowering | Flow |
| `ResolvedCoalesceExpressions` | Legacy source-resolution compatibility route | HIR coalesce operations and MIR lowering consume selected facts. | HIR coalesce operation and MIR lowering | Flow |
| `ResolvedOptionalChains` | Legacy source-resolution compatibility route | HIR optional chains and MIR lowering consume selected facts. | HIR optional chain and MIR lowering | Flow |
| `OwnershipAnalyzer` | Legacy source-resolution compatibility route | Verified MIR ownership and cleanup facts are the sole ownership authority. | `MirOwnershipFlowFacts` and `MirCleanupFactSnapshot` | Ownership |
| `OwnershipPass` | Legacy source-resolution compatibility route | Syntax ownership publication is gated compatibility analysis only. | Verified MIR ownership obligations | Ownership |
| `FlowAnalysisPass` | Legacy source-resolution compatibility route | Syntax definite-assignment publication is gated compatibility analysis only. | `MirOwnershipFlowFacts` | Flow |
| `DefiniteAssignmentAnalyzer` | Legacy source-resolution compatibility route | Definite-assignment facts must consume verified graph revisions when published as authority. | Verified MIR flow revision facts | Flow |
| `SafetyPass` | Legacy source-resolution compatibility route | Borrow, escape and delegate safety facts are derived from verified MIR graph facts. | Canonical MIR borrow and delegate facts | Ownership |

## Retained engine mechanisms in INC 11.7

Every row below has disposition `RetainedMechanism`, cutover owner `RetainedEngine`, and `ReplacementRequired = false`.

| Helper | Owner | Contract | Replacement | Gate |
| --- | --- | --- | --- | --- |
| `MirCallEffects` | MIR effect analysis | Revision-scoped call effect evidence supplied to the final proof. | Revision-scoped MIR effect facts supplier | Effects |
| `MirDropRecipes` | MIR cleanup elaboration | Canonical logical drop recipes consumed by cleanup elaboration. | Canonical logical drop recipe engine | Cleanup |
| `MirCleanupElaboration` | MIR cleanup elaboration | Inserted cleanup effects and receipt bound to the elaborated revision. | Revision-scoped cleanup receipt | Cleanup |
| `MirScalarModulePlan` | Verified module admission | Physical inventory that consumes the composed MIR proof and cleanup contract. | Verified scalar module inventory | Cutover |
| `MirScalarBodyEmitter` | LLVM backend | Physical realization only; never selects source semantics or cleanup order. | Physical scalar body realization | Emission |

## INC 11.8 cutover boundary

INC 11.8 owns final unified-pipeline integration and cutover, plus final retirement of the deferred compatibility authorities above, legacy source emission and syntax normalization, and remaining `Resolved*` compatibility maps. INC 11.7 does not activate Shared refvar or any excluded feature: package alias grammar, reflection, const or pack generics, CTFE, general theorem proving, New Era activation, new public source syntax, runtime locks, reference counting, and garbage collection remain outside this acceptance record.
