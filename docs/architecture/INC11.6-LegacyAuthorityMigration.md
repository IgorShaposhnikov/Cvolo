# INC 11.6 — Legacy Semantic Authority Migration Handoff

This note records the semantic-authority retirement boundary established by the
consumer migration step. It complements `INC11.5-Acceptance.md` and is the
starting point for the later verified-module emitter/tooling cutover.

## Authority boundary

- Normalized typed MIR and its elaborated cleanup graph are the semantic
  authority. `MirProof` requires an explicit `IMirOwnershipEffectFactsSupplier`
  receipt bound to the exact graph revision, body instance and cleanup receipt.
- `MirLocalOwnershipEffectFactsSupplier` is the bounded local supplier for the
  current pipeline. Later ownership/effect revision receipts can implement the
  same interface without changing lowering, verification or emission.
- `MirEffectRevisionBoundary` checks receipt/cleanup identity. `MirProof`,
  `MirScalarModulePlan` and `MirScalarBodyEmitter` reject stale or altered
  cleanup/effect contracts before admission or emission.

## Legacy source-compatibility gates

- `BindingContext.DisableLegacySourceResolution()` opts out of mutable resolved
  source maps. Legacy source emission calls `RequireLegacySourceResolution` and
  fails unless `EnableLegacySourceResolution()` explicitly restores that
  compatibility route. Verified module emission detaches `BindingContext` and
  never reads resolved maps.
- Provisional backing inference (`InferBackingTransfers` and
  `InferPrivateBackingReleases`) is available only through the explicit
  `MirLegacyInferenceOptIn.Explicit` token. A default token is rejected. The
  legacy `BindingContext` publication path passes the token only inside its
  bounded compatibility gate; provisional inference cannot issue a final proof.
- `MirOwnershipFlowFacts` exposes verified graph facts (`IMirOwnershipFlowFacts`)
  to flow/definite-assignment/ownership compatibility paths and heap-return
  projection. Missing or provisional graphs supply no facts.
- Unsupported constructs fail at HIR/MIR admission with deterministic reasons;
  emitters never repair missing lowering from binding context.

## Migration ledger

`MirRetirementLedger` is the code-visible classification:

- Retired compatibility-only entries: provisional transfer/private-release
  inference and legacy resolved maps (`ResolvedFormattingOperations`,
  `ResolvedFormatterInterpolations`, `ResolvedBinaryExpressions`,
  `ResolvedScalarUnaryExpressions`, `ResolvedCoalesceExpressions`,
  `ResolvedOptionalChains`).
- Retained engine mechanisms: `MirCallEffects`, `MirDropRecipes`,
  `MirCleanupElaboration`, `MirScalarModulePlan`, `MirScalarBodyEmitter`.

The remaining source-emitter compatibility route stays opt-in until the later
unified verified-module cutover; it must not be resurrected as a parallel
semantic authority.
