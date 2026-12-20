# INC11.2 Consumer, Cache, and Gate Audit

This record closes the consumer/cache/lock audit portion of the semantic query work. It inventories every semantic memoization or ambient mutable table inspected for the audit, records what was retired versus retained as pure local state, documents the per-context tooling resolution gate and its migration boundary, and lists the explicit handoff gates to later HIR, MIR, ownership, and effect graph work.

## Cache and retained-state retirement ledger

| State | Owner / lifetime | Disposition | Authority and synchronization |
| --- | --- | --- | --- |
| `BindingContext._typeCache` | Per `BindingContext`; entries keyed by `(CompilationUnitSyntax? Unit, string? Namespace, GenericParameterScope? Scope, string Name)` | Retained local memoization; not semantic authority | Memoizes resolved type lookups inside one binder universe. Cleared by `ReplaceTypeInCache` and `InvalidateTypeCache`. Mutable resolution environment and cache writes are protected by the per-context `ResolutionGate`. Migration boundary: freeze or remove once lookups no longer depend on ambient resolution state. |
| BindingContext generic/template/publication/overload/alias tables and ambient registries | Per `BindingContext` instance | Retained local binder state; not shared across snapshots | Includes `FileContexts`, generic struct/function templates, monomorphized functions/declarations, overloaded and associated function tables, resolved call/delegate/binary-expression registries, namespace aliases, globals, symbol-unit maps, diagnostics, and visibility-leak sets. These are builder-local facts for one binding universe. `_resolutionEnvironment`, `GenericParameterScopes`, `ActiveGenericParametersStack`, `_extentTypeSubstitution`, and `_aliasExpansionStack` remain mutable per-context ambient state and are the reason tooling still needs `ResolutionGate` until they are frozen into explicit per-request state. |
| `BindingContext.CallableSpecializations.cs` tables | Per `BindingContext` instance; query-backed through `SemanticQueries` | Retained local materialization/specialization ledgers | `_functionTemplateUnits`, `_functionSpecializations`, `_generatedFunctionSymbols`, `_declaredExtensionSymbols`, `_monomorphizationStates`, `_generatedExtensionOwners`, `_deferredExtensionDemands`, and `MonomorphizationStates` track materialization inside one binder universe. Reusable cross-revision template/specialization facts remain owned by query definitions; the dictionaries do not form a second reusable authority. |
| `DeclarationIndex` | Now per `BindingContext` via `_declarationIndex`; previously a static weak-keyed table | Static `ConditionalWeakTable<BindingContext, DeclarationIndex>` cache retired | `BindingContext.GetDeclarationIndex()` builds the index once under `ResolutionGate` with double-checked publication. The index is only a local name-to-declaration memo built by entering each unit's explicit resolution environment. `SymbolResolver` consumes the context-owned instance. |
| `IndependentMirLoweringCache` | Per cache instance; `ConditionalWeakTable<HirBody, MirLoweringResult>` | Retained pure local memoization | Keyed by exact immutable `HirBody` identity. Stores independent lowering results only; it is not an authority for inferred effects, receipts, or a final verified graph. Weakly held and collectible with its HIR owner. |
| `TypeLayoutService` imported-plan dictionaries | Per `TypeLayoutService`; `_importedPlans` and `_importedUnionPlans` keyed by `(PackageDeclarationKey? Declaration, string? LocalName)` | Retained local producer-plan lookup cache | Imported producer plans are registered and validated before lookup. Layout answers remain immutable query facts in the snapshot's `PhysicalLayout` / `ConcreteStorage` definitions; the dictionaries only resolve local producer plans for a target. Tooling callers use `ResolutionGate` when entering binding/layout resolution. |
| `ObservedLazy` and `ProjectSnapshot` caches | Per `ProjectSnapshot` (`_lazyAnalysis`, `_lazyNavigation`, `_lazyCodeFixes`, `_lazyOccurrences`, `_lazyParsedUnits`) | Retained per-snapshot publication; no process-wide authority | `ObservedLazy` uses `ExecutionAndPublication` for one winner per snapshot and reports lazy state transitions. Snapshot ownership, pins, disposal, and recovery are guarded by the per-snapshot `_ownershipGate`. No lazy value is shared as authority across independent snapshots. |
| `CompletionService.BinderTokenTable` | Static `ConditionalWeakTable<BindingContext, BinderToken>` with weak context keys | Retained pure identity table | Maps a binding context to an opaque GUID token used to reject completion items from a foreign context. It stores no semantic answer and does not own query facts. |
| `BodyGraphBoundary.Published` | Static weak table keyed by `BindingContext`, containing per-context `ConcurrentDictionary<(Stage, Key), BodyGraphResult>` | Retained context-owned publication transport | Publishes fresh complete body results from the canonical producer for an exact context. It is not a reusable semantic cache and carries no cross-revision authority. |
| `DefiniteAssignmentAnalyzer._scopeIdentities` | Per analyzer; `ConditionalWeakTable<SymbolTable, object>` | Retained local identity helper | Gives each symbol table a stable identity object while it is alive; no semantic answer is cached. |
| Package caches | Package helpers and loaders | No semantic cache retained | `PackageCache` is a filesystem path / key-file helper. Package loading and dependency resolution do not keep static semantic answer caches; package facts enter the shared session as explicit source and contract inputs. |
| Emitter caches | Per module `CodegenContext` and per function `FunctionCodegenContext` registries | Retained module/function emission-local state; no semantic cache | Module registries (`Globals`, `FunctionTypes`, `LlvmStructTypes`, function parameter/return tables, native ABI plans, global variable/type/name tables) and function registries (`Locals`, `VariableTypes`, heap/move/dispose/live flags, moved field paths, and similar) are emission-local lowering state. No static semantic cache exists in `Cvolo.Emitter.LLVM`. `CodegenContext.CurrentUnit` is now read-only and derived from the explicit `BindingContext.CurrentResolution.DeclaringUnit`; emitter code no longer mutates `CurrentUnit` or `CurrentNamespace` as ambient binder state. `DeclarationEmitter` and `ValueLoader` already enter/read explicit resolution environments. |
| Immutable catalogs | Static built-in tables (`BuiltinCatalog.Entries`, `AttributeValidator` intrinsic/warning tables, `TargetTriple.Known`, primitive/keyword catalogs, tokenizer lint sets) | Retained immutable catalogs | Fixed language/target definitions, not mutable memoization or semantic query answers. |

## Tooling resolution gate audit

`ObservedBinderLock.Run` only takes `lock (gate)` on the caller-supplied gate and optionally emits wait/hold observability events. There is no static or process-wide bind lock. `BinderAdapter` creates a fresh binder per analysis pass from the snapshot's `SemanticQueries` store.

All remaining tooling binder locks are isolated behind one dedicated per-context object, `BindingContext.ResolutionGate`. Raw `lock (context)` / `lock (_binderContext)` sites and every `ObservedBinderLock.Run` gate argument were migrated to `ResolutionGate` in:

- `CompletionService`, `NavigationService`, `SignatureHelpService`, `SemanticTokenService`
- `TypeLayoutView`, `TypeHierarchyNavigation`, `InlayHintService`, `DocumentHighlightService`, `ImplementationNavigation`

Gate ownership:

- `BindingContext.ResolutionGate`: per binding context / snapshot. It protects the remaining mutable ambient resolution environment, generic-parameter stacks, type cache invalidation/publication, and binder lookup dictionaries.
- `QuerySnapshot._gate`: per snapshot. The initial scheduler serializes synchronous evaluation on that snapshot; nested child demands on the same snapshot reenter the same single executor.
- `ProjectSnapshot._ownershipGate`: per snapshot ownership/pin/disposal state.
- `CompilerInputReader._gate`: per reader instance.

Lock-order and no-cross-lock proof:

1. Tooling acquires `ResolutionGate` for a context, then a binder lookup may synchronously demand root query facts from that context's snapshot. The observed order is therefore `ResolutionGate -> that snapshot's _gate`.
2. Query definition evaluators and snapshot observers never acquire `ResolutionGate` and never acquire another snapshot's gate. They only demand facts through the same snapshot's query context.
3. Nested child demands inside a snapshot reenter the same serialized snapshot executor on the same thread; there is no child demand that waits on a lock held by another worker.
4. Ancestor/previous-snapshot inspection during input reuse uses a nonblocking `Monitor.TryEnter`, so a busy older snapshot is skipped rather than waited on while the current snapshot holds its lock.
5. Independent snapshots own distinct `ResolutionGate` instances and distinct `QuerySnapshot._gate` instances. There is no process-wide lock shared by independent snapshots.

Remaining migration boundary: `ResolutionGate` can be removed only after the mutable binder lookup surface is frozen or made explicit per request, specifically `_resolutionEnvironment`, `GenericParameterScopes`, `ActiveGenericParametersStack`, `_typeCache`, alias/template/publication/overload/registry dictionaries, and mutable diagnostics/visibility state. Until then it stays a per-context gate, not a process-wide one.

## Consumer routing

| Consumer | Shared facts path |
| --- | --- |
| CLI check/build (`src/Cvolo/Drivers/CompilerDriver.cs`) | Builds explicit source and package inputs, calls `CompilationSession.Create(...)`, and obtains the binder through `session.CreateBinder()`. |
| Pack (`src/Cvolo.Packaging/PackCompilation.cs`) | Uses `CompilationSession.Create(...)` with explicit project-reference inputs and contract/API/template/implementation revisions, then `session.CreateBinder()`. |
| LSP / tooling (`WorkspaceSemanticInputs`, `ProjectSnapshot`, `BinderAdapter`) | Captures inputs with `CompilationInputDomain.Capture`, creates snapshots with `CompilationInputDomain.CreateSnapshot(..., previous?.SemanticQueries, ...)`, and binds through `new Binder(snapshot.SemanticQueries)`. `Cvolo.Compiler.Tooling` references no LLVM emitter assembly. |
| Compiler harness (`src/Cvolo.Tests.Shared/CompilerHarness.cs`) | `AnalyzeProject` now builds explicit source inputs and policy, calls `CompilationSession.Create(...)`, and uses `session.CreateBinder()`. Standalone `Binder` and layout entry points remain on the explicit standalone input domain covered by contract tests. |

## Handoff gates to later milestones

These are explicit boundaries only; this milestone does not implement the later graph stages or duplicate their outputs.

- **11.5 (HIR):** HIR body/result production and canonical identity are owned by the HIR milestone and its existing handoff artifacts. The consumer layer only relies on the shared query/session facts and explicit source/target inputs; no HIR reconstruction cache was added here.
- **11.6 (MIR):** Verified MIR lowering, body analysis, and verification remain the final authority for MIR results. `IndependentMirLoweringCache` is only a local memo and must not be reused as a cross-stage verified result authority.
- **11.7 (Ownership/effects):** Cleanup, borrow, move, and effect facts with exact revision receipts are produced by that milestone. The publication transport and local caches here do not claim effect-graph authority.
- **11.8 (Integration/cutover):** Final verified module integration, legacy fallback/emitter retirement, final cache disposition, and closure of the overall retirement ledger remain with 11.8. The package and emitter cache entries above are inventoried for that final cutover.

## Verification evidence

Targeted verification run for this audit:

- Tooling focused filter over `ConcurrencyTests`, `SnapshotTests`, `CompletionTests`, `NavigationTests`, `SignatureHelpTests`, `SemanticTokenTests`, and `ConsumerTests`: 277 passed, 0 failed.
- Compiler/query focused filter over `CompilerHarnessTests`, `ConsumerLedgerTests`, `QuerySessionContractTests`, and `QueryRuntimeTests`: 103 passed, 0 failed.

Full suite runs:

- `Cvolo.Tests`: 4265 passed, 8 failed, 8 skipped. The 8 failures (`EmbedTests` 7, `GlobalsTests.BindingContext_TracksSameShortNameAcrossNamespaces` 1) were reproduced unchanged in a clean detached worktree at HEAD `cc8a507` and are pre-existing on the baseline, not caused by this audit.
- `Cvolo.Tests.Tooling`: 904 passed, 1 failed, 0 skipped. The single failure is the timing-threshold test `LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_ReturnsTheAggregateFields` (Completion took ~10.4–10.8 s); it also failed at HEAD `cc8a507` in a clean detached worktree (~12.2 s), so it is a pre-existing environment/timing baseline failure.
- `Cvolo.Tests.Packaging`: 356 passed, 0 failed, 0 skipped.
- `Cvolo.Tests.Observability`: 86 passed, 0 failed, 0 skipped.
- `Cvolo.Tests.Base`: 8 passed, 0 failed, 0 skipped.
- `Cvolo.Tests.Packages`: 69 passed, 0 failed, 0 skipped.
