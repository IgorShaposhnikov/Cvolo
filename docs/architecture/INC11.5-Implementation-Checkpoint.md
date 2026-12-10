# INC 11.5 — bound HIR integration checkpoint

Authority: INC 11.5 v0.5.0 R3 + ID1, §§6, 21, 23.5–23.6; common acceptance in INC 11.8.

**Disposition:** ready to begin INC 11.6 integration. This is not a declaration of complete normative HIR coverage or final executable cutover.

## Verified baseline

- Implementation and snapshot tests: `ea1e17802694845509140786156aff3fc801e0d0`.
- Verified CI configuration and source: `658f1ed2546668ccbb12704ec52f6a642bb4131f`, Git tree `ff9c7d78e673b5b6bbd03efe1f0dd70c511da4b9`.
- Original history: `backup/inc115` at `b7835a85bc890cf3175f16d602a81bf2ade3c3cf`, identical Git tree. INC 11.4 boundary remains `830048a127db477e7b6ee3fcecd3a97c7a57992e`.
- [CI #691](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/48538138568), [CI #692](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/48541610343), and [CI #693](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/48543584669) all succeeded.

CI #693: Release build, four disjoint compiler shards (566 + 578 + 474 + 664 = 2282), tooling (1177), standard library (11), packaging (319), packages (69). Total: 3858 passed, zero failed or skipped. Compared compiler TRX class names and test names as multisets from CI #691 and all four CI #693 shards: identical, zero missing, extra or duplicated executions. HIR coverage audit: 44 cases, 176 concrete body roots, six dependent roots, zero unrepresented roots. Counts are for the sampled audit, not the entire supported language or all nested generated bodies.

The slowest CI #693 job completed in 7 minutes 31 seconds. The compiler test step in CI #691 alone took 15 minutes 51 seconds; the slowest compiler test shard in #693 took 4 minutes 12 seconds. Future CI must retain the full test set.

## HIR handoff ledger

| Gate | Evidence at checkpoint | Remaining acceptance obligation |
|---|---|---|
| H1 | Immutable operations and body-scoped IDs, source-kind inventory, structural verification, generated constructor/destructor and callable bodies, explicit unavailable results | Prove every supported semantic variant and generated producer; no unrepresented valid bodies at cutover. |
| H2 | Selected callable identity, written/effective operands, defaults, conversions, receiver/destination; snapshot edit regressions | Retain the same selection through actual MIR lowering, source/package parity and full default corpus. |
| H3 | Selected Result calls, checked regions and catch plans, verifier regressions | Compare exact lowered Result alternatives, dispatch and runtime effect traces. |
| H4 | Bound control regions, resource transfers and cleanup intent | INC 11.6/11.7 must produce and verify explicit control edges, availability and cleanup; establish exact once-only traces. |
| H5 | Sampled concrete body audit covering aggregates, optional/coalesce, iteration, formatting, delegates, ownership, globals, native calls and lifecycle | Expand coverage when actual consumers expose a gap. Retain every existing source behavior; no blanket claim of exhaustive support. |
| H6 | Managed binding, signature help and inlay hints, recovery separation, snapshot call isolation tests | Complete tooling consumers and authoritative managed/source/package/native parity; deterministic typed dumps and no LLVM dependency. |
| H7 | Existing selected semantic plans and legacy compatibility paths remain | Retire semantic re-resolution and production fallback at the assigned INC 11.6–11.8 cutover. |

## Instructions for INC 11.6

Use the existing `HirBody`, `HirVerifier`, selected call and storage contracts as the input boundary. Do not design a second bound semantic model or repeat overload/member selection in MIR. Treat `Recovery`, `Dependent`, `RejectedSpecialization` and `Unrepresented` as non-executable results, never as verified bodies. An unsupported valid body is a migration obligation, not a new source diagnostic or justification for silently dropping behavior.

Start the actual HIR-to-MIR vertical slice, preserving source origins, exact declaration identities, operand evaluation order and explicit control/cleanup intent. Complete safety proofs at the INC 11.7 boundary. Keep legacy execution for compatibility until its replacement passes the required parity and verification gates; it is not evidence of HIR/MIR authority. Record remaining gaps and retire each fallback with its demonstrated replacement. Final acceptance remains subject to INC 11.5 §6 and INC 11.8.
