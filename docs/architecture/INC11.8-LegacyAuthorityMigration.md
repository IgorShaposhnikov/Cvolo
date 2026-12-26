# INC 11.8 Legacy Authority Migration and Final Retirement Ledger

Execution SHA: `edb1d1800a2d73018b09ea62c5efc6531e4d45db` (I9 evidence uncommitted on top of this committed HEAD).

## Final disposition

- Production executable pipeline: one shared `CompilationSession`/`SemanticSnapshot` query path feeding HIR, verified MIR, and `VerifiedModule`; CLI, Pack, Library, ProjectReference and compiler harness consume only `VerifiedModule` for emission.
- Removed/retired production authorities: AST/prepared emitter entries (`EmitCore`, `EmitScalarMirForParity`, `EmitPrepared`, `EmitSyntax`, emitter overloads taking syntax/BindingContext/PreparedExecutableCompilation), `RequireLegacySourceResolution`, `MirLegacyInferenceOptIn`, `InferBackingTransfers`, `InferPrivateBackingReleases`, escaping emitter helpers (`FindEscapingReturnOwners`, `EscapingReturnOwners`, `EscapingHeapOwners`, `CarriesHeapReference`), and mutable `Resolved*` BindingContext semantic maps.
- Accepted compatibility debt (not ownership authority): `DefiniteAssignmentAnalyzer`, `OwnershipAnalyzer`, `SafetyPass` / `FunctionSafetyAnalyzer` syntax diagnostic projection. These remain `AdapterTemporary`/`FinalAcceptance` compatibility-debt rows and are covered by accepted-debt tests; verified MIR facts are authoritative.
- Retained engine mechanisms: `MirCallEffects`, `MirDropRecipes`, `MirCleanupElaboration`, `MirScalarModulePlan`, `MirScalarBodyEmitter` (verified MIR emitter machinery only).
- Retained non-competing infrastructure: `DeclarationIndex` syntax/display index (`RetainedNonCompeting`), no callable/identity authority.
- Process-wide semantic lock is not required: `BindingContext` has no `ResolutionGate`/lock-based semantic correctness, `ObservedBinderLock` has no production semantic references, and tooling locks are limited to non-semantic host ownership gates.

## Resolved map disposition

All `HirResolvedMapLedger` entries and all reflected `BindingContext` Resolved* names are accounted for in `MirRetirementLedger` and have no mutable production semantic consumer. HIR builders read frozen bound facts; emitter, tooling, package and generated/imported/template paths consume verified module/publication facts instead.

## Excluded features remain inactive

Package alias grammar, reflection, const/pack generics, CTFE/const evaluation, theorem proving, New Era activation, new public source syntax, Shared refvar activation, runtime locks, reference counting and garbage collection remain unactivated with no production hooks.

## Handoff

INC 11.8/M6 records architecture evidence only; INC 08 stays open until final acceptance after INC 09 Memory and INC 10 Unicode; then rerun DP01–DP24/approved corrections; INC 07 final gate runs last. The two baseline Optionals fixtures (`Optionals/OptionalRefNpo.cvl`, `Optionals/OptionalIsPattern.cvl`) remain recorded pre-existing fixture statuses.
