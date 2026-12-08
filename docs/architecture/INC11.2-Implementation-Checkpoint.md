# INC 11.2 — architecture checkpoint and remaining work

Authority: INC 11.2 v0.5.0 R3 + ID1, especially §§2–8, 10–19 and 20.4; Work Package 11.2; common contracts in 11.8. Inspected implementation baseline: `a47f791588a74951c9fd030f0de4ac230219013c` (develop/0.0.21-architecture).

This is a checkpoint, not final acceptance. No language-policy change is proposed.

## Architectural finding

The runtime and its real clients are valuable progress. The restricted `ScalarBodyBindingQueries` evaluator, however, has grown a parallel lexical/type validation path alongside `StatementValidator` and `ExpressionValidator`. Its current finite domain is useful evidence of reuse, not a general BindBody implementation. Continuing to add syntax cases one by one would introduce duplicate semantic authority, increase capture cost, and make parity harder to establish. A completed flow diagnostic result is not a complete bound body or a verified normalized graph.

Stop extending that parallel evaluator by language-feature enumeration. Preserve existing regressions and positive reuse evidence while converging on the existing Binder as the sole semantic producer. Use explicit immutable body inputs and complete result publication (or validated remapping of the entire result). If a computation cannot safely be reused, bind through the ordinary path and record the actual dependency; never label the rejection Success or claim that a full body was reused. Do not retire existing working paths until equivalence and actual reuse are demonstrated.

## Current consumer ledger (inspected, incomplete)

| Domain | Actual producer / consumer | Disposition |
|---|---|---|
| Runtime | Queries/QueryDefinition, QueryExecution, QuerySnapshot, QueryReadCapture | Typed request families, stamped inputs, recorded reads, validation, publication, cache modes; unit coverage exists. |
| Workspace | ProjectSnapshot, WorkspaceSemanticInputs, BinderAdapter | Real managed snapshot client. BinderAdapter creates Binder with snapshot.SemanticQueries; still runs Binder per changed snapshot. Rebinding is not evidence of complete body reuse. |
| Lookup | BindingContext global exact/bucket/qualified queries, OverloadResolver | Actual selected lookup evidence and negative dependencies; audit import/package/type-resolution completeness. |
| Layout and type facts | TypeLayoutService, ClassificationAnalyzer, DefaultabilityAnalyzer, ABI consumers | Existing migrated clients; verify every independent cache and target/producer input before certifying. |
| Callable defaults / evidence | CallDefaultQueries, callable specialization and contract resolution | Actual call/default/evidence consumers; complete generic body and producer dependency proof outstanding. |
| Binding | FunctionBodyValidator, StatementValidator, ExpressionValidator, ScalarBodyBindingQueries | Restricted immutable result and current-syntax reattachment; not a complete canonical body. Consolidate computation rather than extending duplicate rules. |
| Flow | FlowAnalysisPass, DefiniteAssignmentAnalyzer, ClosedBodyFlowQueries, BodyFlowQueries, AggregateAssignmentQueries | Real solver and immutable finite plans; complete diagnostic observation, actual reuse tests. Unsupported inputs use ordinary solver. |
| Graph / proof | Existing compiler pipeline and downstream lowering | No complete normalized/verified graph integration established by the inspected body query tests. Exact effect/ABI/graph revision dependency and actual CLI/pack consumers remain to be audited with 11.4–11.8. |
| Synchronization | BinderAdapter, ObservedBinderLock | No static BindLock in inspected BinderAdapter. Remaining call sites and shared mutable state must be audited before Q7 certification. |
| Observation | QuerySnapshot statistics and semantic.query.completed | Counts and observer isolation present. Full overhead, retained memory and deterministic CLI/LSP evidence not established. |

## Remaining implementation blocks

Treat these as cohesive implementation blocks, not one commit per syntax case. Each block must have actual consumer coverage, documented oracle, tests, and a reviewable Conventional Commit. A separate defect fix is justified when CI exposes a defect. Do not rewrite history without explicit permission.

1. **Canonical body boundary (Q5 migration slice).** Inventory all outputs of ordinary body validation, including diagnostics, syntax normalization/defaults, binary/call descriptors, locals, contextual results and later semantic registries. Define the complete immutable publication/remap contract and stable environment/body input. Refactor only the needed common producer boundary, keeping the existing algorithms. Prove parity with ordinary binding and actual warm reuse; retire the competing restricted semantic rules when their coverage is replaced. No requirement to independently implement every language feature in a second evaluator.
2. **Semantic input closure.** Verify the real dependencies of the canonical producer: header/body, positive/negative lookup, visibility/imports, package/SDK, target, specialization/evidence, effect and ABI revisions. Close actual uncovered reads instead of adding speculative query families. Coordinate downstream graph/proof migration at the assigned INC boundaries; do not implement the entirety of future INCs here.
3. **Runtime and consumer finalization.** Audit competing caches, cycle policies, cancellation and publication, isolation and remaining process-wide locks, result statuses and remap. Route actual managed CLI/tooling/pack consumers through shared lifecycle where required; preserve established orchestration and coordinate 11.8.
4. **Acceptance and evidence.** Execute Q1–Q8 and §§15/19/20.5 scenarios, record exact SHA and commands, warm/cold/uncached results, real computation/reuse and dependency traces, old/new isolation, package/target edits, observer neutrality and measured overhead. Update this ledger with verified evidence and explicit gaps. Close only after mandatory gates are satisfied.

## Evidence at inspected baseline

- GitHub Actions run 48102991345, job 147607034570: Build + Tooling boundary checks passed; 1159 passed, 0 failed, 0 skipped. Compiler + package job not yet completed at inspection.
- QueryRuntimeTests covers typed family identity, concurrent demand, nested cancellation, fault retry, validation recursion, dynamic dependency replacement, cache modes, observer-independent dependency capture and diagnostic transactions. Individual assertions and complete acceptance matrix still require audit.
- SnapshotTests includes real default changes, overload addition/removal, old snapshot isolation, body plan absence/recovery, aggregate and reference binding, and comparison of closed body flow with revision-local solver. These are not by themselves proof of the complete Q1–Q8 matrix.
- All new work after the inspected baseline requires its own CI evidence. No local build was run for this checkpoint.

## Stop conditions

Do not mark INC 11.2 complete based on test count, feature checklist, or a successful restricted query. Explicit Unsupported is not a complete bound body. Preserve full ordinary semantics and lifetime/ownership/safety diagnostics. No new Cvolo language features, PR or MR are authorized.

## Canonical producer cutover (first bounded slice)

The finite `body.bind.scalar` publication now stages the actual ordinary `StatementValidator.CheckBlock` result on misses. The duplicate block/local/assignment validator is removed; capture-time type probes remain solely for current lookup and remapping evidence. The staged result uses the existing query execution/publication algorithm; the root transfer contains immutable facts and actual observed dependency stamps, not a callback retaining the mutable Binder. Unavailable producer data is a reuse miss, not Success. The admitted format retains local declarations, complete builtin binary descriptors and exact selected calls/defaults; any diagnostic or unexpected output-registry growth rejects reuse. The finite shape and registry safeguard are not proof of coverage of all Binder outputs or all environment reads. Future expansion must extend the canonical output contract, not reimplement language validation. CI and consumer parity still need confirmation for this cutover.

### Canonical cutover CI follow-up

Baseline `404721e385728966e19d4d967db2348ca32ae179`: Actions 48106017293 / 147617850651 compiled but Tooling reported 1151 passed / 8 failed. The failures concern reuse of fixed arrays and aggregate borrows, not a reported semantic difference. Ordinary binding observes the snapshot-local `type.compound` symbol construction, which is not safe to validate across revisions. Compound wrapper interning is now explicitly local representation storage after element and extent resolution, not a competing semantic query. Actual alias/nominal and constant dependencies remain at resolution; the wrapper is never reused across universes. Existing reference identity tests and a new read-ledger test cover this distinction. Follow-up CI is required before declaring the regression resolved.

## Producer environment closure (conservative body boundary)

The body binding and closed flow queries now explicitly require the actual sealed target/SDK facts and captured workspace package inputs, including the package count (removal). The common input is captured once at the Binder entry; workspace metadata includes serialized API, artifact fingerprint and contract data. This intentionally invalidates all admitted body queries on producer changes until narrower proven producer-specific dependencies exist. Ordinary project document text is excluded from this environment input. This is not complete semantic-input closure: standalone package contract capture, specialization/effect/ABI dependencies and finer invalidation remain to be audited. Baseline e909fb22c9ca18c8e1748c052680f651a40c0bff: Tooling job 147632519142 passed 1165 tests; the compiler/package job was still running at inspection.

### Specialization signature CI follow-up

Baseline 67cd2c865be55b495bd9728bca41edafa3800c16 passed Tooling 1166/1166 (job 147636251694). The preceding compiler run (147632519837) failed BankSystem with a null signature parameter during instantiation (1768 passed, 1 failed). The BankSystem printer definition lacks its own Core import; definition-site resolution must not inherit the caller's imports. Add the missing import and diagnose unresolved specialized signatures before registration, rather than dereferencing null. Preserve exact argument slots under reference wrappers before textual substitution. Full compiler/package CI remains required.

### Direct binder consumers

The common Binder input boundary also captures the actual imported ABI contracts, defaultability certificates and scoped full layout plans registered by CLI/pack, plus the consumer package module and strict/legacy flags. A synthetic API with neither workspace producer metadata nor source text fails closed for ancestor reuse. The capture is conservative and shared by binding and flow; it does not introduce a second ABI evaluator or alter the physical transport query. Direct Binder regression tests exercise unchanged warm reuse and changed environment under all three retention modes. The CLI and pack already enter through Binder.Bind; their full integration tests remain the acceptance oracle.

### Call-effect and specialization consumer audit

Flow call-effect capture now uses declared argument positions rather than the synthetic extension receiver, and consumes the bound delegate signature for indirect calls. The same effect-plan evaluator remains the authority; captured facts contain no callable/AST handles. This fixes argument classification, not a complete receiver-effect or interprocedural effect model. Specialization cache hits explicitly demand the current revision-local readiness query, preserving the Pending/Ready/Rejected distinction in caller read ledgers without altering recursive materialization. Tests cover argument remapping and effect changes plus actual specialization cache-hit observation. Baseline a28c5feab0e8dc220f5a4209d0625a3785ade71e passed Tooling 1168/1168 (job 147645837005). Full compiler/package CI and normalized effect graph integration are still outstanding.

### Runtime staged publication audit

A staged builder transfer with an obsolete or conflicting read stamp now aborts its query collector without caching a partially justified Unsupported entry. Explicit Unsupported with a complete read set remains a normal publication and keeps its reverse edges. The Binder has already produced its local output in both cases; rejection only affects retention. Runtime tests exercise stale transfer and retry under Warm, Cold and Uncached, and complete Unsupported invalidation. The finite body output inventory now also checks ownership/rebind registries, generated declaration lists, constructor delegation, native usage and diagnostic deduplication growth. These count checks are conservative admission safeguards, not proof that existing entries were never overwritten. The general immutable BindBody/remap contract, full lock audit and acceptance matrix remain open.

### Exact source output slots

Body publication checks current source-node ownership before either warm replay or ordinary staging, rejects already-bound slots, duplicate output ordinals and already-materialized defaults, and verifies the actual body-local registry key set after validation. Nominal types introduced only by output capture cannot authorize a plan whose current input map cannot restore them. This avoids full compilation-wide dictionary copies per function. Registry cardinality remains a separate guard for unrepresented side effects outside the body; arbitrary mutation of unrelated pre-existing symbols is not proven absent by this check. No new semantic rules or syntax cases were added. Baseline b771ba45d02827d81e7f4459088c7ecf57c96a3b completed both Tooling and Compiler + Packages (run 48112838324). The general immutable publication contract and acceptance remain open.

### Uncached publication follow-up

Actions run 48115409010 / job 147651355702 reported 1152 passed and 16 failed in Tooling after the stale-stage guard. Uncached mode intentionally recomputes identical child queries with distinct transient stamps; flattened immutable input observations still establish their current values. The staged guard now permits repeated transient query stamps only in Uncached, which never retains the completed root, while still rejecting inconsistent input versions. The existing differential tests are retained unchanged and a dedicated runtime regression covers repeated transient demands. Follow-up CI is required.

### Recovery binding universe and lock audit

Tooling run 48116120542 / job 147653859143 passed 1168/1168 after the transient stamp correction. Inspected Tooling completion, navigation, semantic tokens, signature help, inlay hints, implementation navigation and type hierarchy: binder gates are per BindingContext, not a process-wide BindLock. ObservedLazy provides per-snapshot publication. AmbiguousDeclarationRecovery previously retained unmodified document ASTs from the first binding pass and the second Binder reused its query store; package units were also reused. Recovery now reparses every project document from immutable compilation inputs, recreates external units and starts an independent query store in the selected cache mode, without provisional entries or local handles. The normal single-pass path is unchanged. Added a multi-document recovery regression with materialized call defaults. Remaining per-context synchronization is intentional until consumers no longer mutate lookup state; broader static-cache and Q7 concurrency audit is not certified by this change.

### Remaining tooling context gates

Inlay-hint resolution now enters/restores the actual document lexical context under the existing per-binder gate. Layout inspection protects open-field projection and physical layout capture under the same gate; nested declaration layout checks use the defining unit when available. The shared empty namespace-alias map is immutable rather than a castable mutable dictionary. Added concurrent inlay/layout coverage for same-spelled declarations in separate namespaces, with context restoration checks. No process-wide lock was introduced. This is targeted consumer isolation, not proof of lock-free frozen semantic graphs or a comprehensive static-state audit. CI still required.

### Ancestor synchronization and retention

Ancestor input/candidate probes are now non-blocking: if an older query store is executing, a descendant captures its own current inputs and recomputes rather than waiting for an unrelated older demand. Local duplicate demands still serialize and publish once; validation still requires exact dependency stamps. Added deterministic gated concurrent-demand coverage and a GC regression checking that a descendant with a validated reusable result does not retain the prior store or an unrelated local-only payload. This tests the runtime ownership boundary, not retained-byte measurement of complete compiler projects. Query input tables and read ledgers remain revision-owned; total retained-memory/overhead measurement and general canonical body publication are still outstanding.

### Acceptance audit against normative sections

Re-read 11.2 §§8, 13–16, 19 and 20.5 and its Work Package. Added focused runtime oracles for abandoned validation edges after two valid child reuses, hash-colliding keys and reordered demands, and a throwing observer at the actual query runtime boundary. Added a real workspace negative nominal lookup edit (missing imported type → declaration present → removed) under all retention modes. No previous test expectations changed. Tooling run 48117779840 / job 147659771160 passed 1170/1170 at 71ee37f92ae86af8b52e7ced2fee469218c95716. New tests require CI; these scenarios do not certify complete graph/proof migration or Q8 performance. Remaining normative gaps include cancellation during ancestor validation and publication, independent target changes with real consumers, package and transitive effect/proof integration, comprehensive consumer retirement, and measured retained memory/work. §§14 and 20.4 Q5 depend on subsequent canonical HIR/MIR/ownership authorities, but the required actual dependency seam must be recorded rather than replaced by an invented proof query.

### Cancellation, target revision and serialized producer acceptance

The root demand now checks cancellation after publication, so a valid completed entry can survive but a cancelled consumer cannot return successful output. Added controlled cancellation on child reuse (during ancestor validation) and root reuse (after publication), with cold retry and exact edge checks. Workspace input capture accepts an explicit internal target and preserves it across ordinary document edits; no public target-selection feature was added. Added concurrent x64/x86 layout acceptance in all retention modes and serialized package API default replacement (5→7, unchanged consumer and signature), including previous syntax isolation and actual computation counters. Existing package integration tests remain authoritative for native pack/link; this new fixture exercises the serialized API rehydration boundary, not installation of a real replacement archive. Follow-up CI required. Full final-link/effect closure and measured acceptance still open.

### Existing effect authority and bounded completion scope

The current noalias definition proof now consumes a query over exact local source, canonical bound store positions, target and registered producer environment. The existing analyzer still captures the actual assignment bindings and attaches inferred evidence to the current symbol; the ABI consumer reads that evidence. Unsupported bodies (including every call) establish no automatic guarantee; no new transitive proof or public metadata was invented. Added standalone Binder/ABI acceptance for same-signature implementation changes, unknown effects, unrelated body edits, reuse and restoration in all cache modes. This migrates the existing finite proof domain, not the future interprocedural proof solver assigned to INC11.7. Scope freeze: remaining implementation work is restricted to existing authoritative body/consumer contracts and acceptance of INC11.2; HIR/MIR/verified graphs and new effect capabilities remain with their assigned increments. Do not introduce new feature blocks during the closure audit. CI at 6a37d4a1ed8e8e7ea86328142f610772e01b5dfe: Build + Tooling boundary checks succeeded (run 48119128492); compiler/package job was in progress. This new commit remains unverified.
