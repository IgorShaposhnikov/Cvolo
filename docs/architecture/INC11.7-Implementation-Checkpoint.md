# INC 11.7 — ownership and effects integration checkpoint

Authority: INC 11.7 v0.5.0, §6, §§8, 16, 27 and 41; Work Package 11.7; D01a pinned source audit; joint INC 11.8 acceptance. This checkpoint records implementation evidence, not normative approval or production cutover.

## Pinned evidence

- Verified baseline: `7260ce2bc7448a62aa2fc982aaf59dd9f7a5614a`, tree `635e4e9af78f40f368ee76f19d3b2d1f7523eb9c`. [CI #956](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/48984946474) succeeded in all twelve jobs; compiler shard 1/8 reported 853 passed, zero failed, zero skipped.
- Current branch at inspection: `0497dea23ae9e770eb9cd8c11dcbb605ee20a0e3`. [CI #957](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/48986236520) had eleven successful jobs and one running compiler shard.
- Prepared successor `32eb916a2d71ce2574feb443eb69ba76290f441e` extends selected opaque callback and iterator boundaries and physical traces; it had not been built or tested at inspection.
- The source references below were inspected at the verified baseline unless otherwise stated. The successful workflow is corpus evidence; no exhaustive bound-form inventory, individual TRX audit, local build, sanitizer run or benchmark was performed here.

- Verified successor: `6644db89f849b97b8bdcde19aac42ee933e36755` passed all twelve jobs in [CI #981](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49012515851), including the compiler group containing the receiver replacement and constructor argument order regressions. CI #980 was cancelled only for compiler shard 1/8; #981 supplies the full successor evidence.

## D01a evidence ledger

| Gate | Existing source and test evidence | Remaining obligation |
|---|---|---|
| R1 — forwarding, rebind, receiver and protected scope | `BorrowLivenessHardeningTests.ReceiverOnlyUseDoesNotReleaseBorrowBeforeTheCall`, `EnclosingReferenceIsNotReleasedByAnInnerBlockScan`, `NestedExpressionVariantsDoNotSilentlyHideReferenceUse`; `SafetyTests.NestedNllMustNotPrematurelyReleaseOuterReference`; `MirReferenceOriginsTests.RebindRetainsEvaluatedOriginsAndTargetsStore` checks old/new evaluated roots and targeted store invalidation. | Inventory all currently accepted forwarding/reborrow forms and their positive/negative receiver/protected-scope combinations; show production consumers obey the common graph facts rather than infer a second name-based authority. No new source reborrow permission. |
| R2 — tiers, escape and backing | `SafetyTests.LifetimeConstrained`, `BorrowLockRejections`; `MemoryTests.DirectHeapReturnDischargesUnrelatedOwners`, `ReboundHeapReturnReleasesUnrelatedOwners`, `PrivateHeapReleasesCoverProtectedExits`, `PrivateHeapReleasesFollowSelectedErrorExits` and physical traces below. `MirReferenceOriginsTests.FormedHandleRetainsBorrowedDependency` checks actual local dependency, not nominal handle type. | Enumerate nested tier paths and imported/indirect origins, including accepted bodies with no verified projection; resolve actual escape/retention and transferred-owner disposition. Retire broad suppression only after these are covered. |
| R3 — destructor authority | `OwnershipMovePathsTests.EmptyDestructorDischargesRemainingChildrenOnce`, `NonEmptyDestructorDischargesChildrenOnEveryNormalExit`, `ClosedDestructorCallsDischargeRemainingChildrenOnce` assert independent exact O0/O3 traces for P02 normal exits, replacement and selected closed helper calls. | Manual child destruction permission and sole responsibility, reentry, abnormal exit, depth-limit behavior, and callback cases outside the closed family still require direct evidence. Normal-exit traces do not establish these contracts. |
| R4 — checked extraction, temporaries and captures | `MirResultTests.CatchExpressionUsesGuardedPayloadAndTypedJoin`, `CheckedAndRawStepsShareOnlyNominalErrorDispatch`; `MirReferenceOriginsTests.MatchedPayloadRetainsActualStorageDependency`; `OwnershipMovePathsTests.CheckedDiscardAndRawResultExecuteActualCleanup`, `CheckedSuccessTransfersAndReplacesOwner`, `ForOwnerStepsPreserveFullExpressionCleanup`; `MirDelegateTests.LambdaRetainsGeneratedBodyAndCaptureMode`. | Complete grammar/bound-operation inventory, full-expression lifetime and all currently supported capture/checked-extraction combinations. Mixed owning defer capture expansion is pending CI #957. Do not infer additional extraction or manual-drop permissions. |

## D01a-R3 receiver replacement boundary

Source inspection at `6e4d046630c399faf9e1ed0497828d5b2b457929`:

- P02 (approved decisions, item 5) requires sole ownership responsibility; it does not introduce manual child move-out or reentrant receiver permissions.
- `FunctionBodyValidator.ValidateExtensionBody` binds the lifted field and the actual receiver identity. `OwnershipAnalyzer.Analyze` currently reconstructs a scope from declared parameters only, which does not include those lifted receiver fields or the implicit receiver. Its ordinary assignment and ancestor checks cannot be used as evidence of a completed receiver-child replacement.
- `ExpressionEmitter.EmitAssignStore` has a separate implicit-field store path which does not call `EmitOwnershipPreStoreCleanup`. Explicit member stores do call the pre-store helper but still require an actual selected ownership operation. This is a source-level gap, not a proven manual discharge.
- `ScalarHirBuilder.BindOwnedReplacement` admits selected local/field/array replacements; the existing borrowed replacement path requires an exact live borrowed owner in MIR. Neither is a blanket grant of authority over a Destroying receiver.

The existing consuming-source ancestor restriction now also uses the exact selected destructor receiver and canonical logical field path for direct lifted/explicit receiver projections. The negative fixtures `DestructorReceiverImplicitMoveFail`, `DestructorReceiverExplicitMoveFail`, and `DestructorReceiverCallMoveFail` require CVL4215. This is not a replacement or alias-retention proof; indirect aliases, runtime indices and the full consuming-expression inventory remain open.

The required follow-up is an actual receiver-place ownership binding, verified old-child destruction and fresh installation, and matched native traces for both implicit and explicit receiver-field forms, preserving the existing ancestor and overlap restrictions. The finite direct-child replacement subset now uses the existing HIR/MIR replacement transaction for a fresh scalar-field resource literal and the exact checked old leaf destructor. Implicit and explicit receiver fields share the selected logical slot. The old drop and fresh install restore whole-live before the normal epilogue, and the emission adapter receives the plan only after receiver preservation is proved. Tests cover both spellings, a conditional early return, an opaque leaf destructor and a forged unavailable disposition. This is not a proof for indirect/nested replacement, arbitrary consuming RHS, disposal methods or reentry; those remain outside automatic epilogue authority. Closed scalar-only methods on a live child may be admitted through the exact selected receiver and transitive non-retention evidence; this does not prove manual disposal.

## P02 inline array storage regression

[CI #976](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49006817979), at `38d30bd11a0fd0ec836b6d05469cda456113dcd4`, failed both native `DestructorContainerChildrenAreDestroyedOnce` cases (O0/O3). The selected union payload and user destructor events were correct; the array child destructor read unrelated integer values instead of the initialized IDs. The remaining compiler shards and build/tooling checks passed.

The explicit and contextual struct initializer paths wrote the pointer returned by `EmitArrayInitialization` into an inline array field; the union payload path had the same literal materialization error. Use the selected slot type and the existing in-place array initializer for these cases. No drop recipe or expected destruction trace is changed. Verify the original native regression and the separate scalar field/variant initialization trace on both optimization levels before closing this issue. Array transfers from existing owners and receiver-child replacement are not established by this literal-only fix.

## P02 constructor replacement argument staging

The existing `BoundMirConstructorReplacement` source and 11.7 §35 require the old owner to remain live while explicit constructor arguments are evaluated; the selected constructor itself runs after the old destruction. At `a5aa68a53fc1d7fcde831d8a442a5bdb2f6caa28`, the LLVM in-place assignment adapter instead called old cleanup before entering `CallEmitter.Emit`, which evaluates arguments internally. For a live local with old ID 1, two observable arguments and replacement ID 6, the source inspection predicts old drop before both argument events rather than after them. The new exact trace oracle requires argument events 101 and 103, old drop 2001, construction 1006, and final drop 2006 in that order (after the initial construction).

The existing call argument lowering now accepts an explicit constructor replacement continuation, executed immediately before the selected constructor invocation. Local, field, fixed/dynamic array and other already supported destination paths reuse their existing cleanup plans. Array indices remain evaluated once, and the live flag is read for old cleanup after argument staging; the installed array slot is published after the constructor. The new `ConstructorReplacementEvaluationOrder` O0/O3 cases cover local, field and both array selection forms. No existing expectations are changed. Native O0/O3 verification is covered by successful CI #981; this does not establish every borrowed destination, nonreturning constructor or unsupported receiver authority.

## S6 independent scalar array backing

At `6644db89f849b97b8bdcde19aac42ee933e36755`, release-only candidate discovery excluded every heap array with a local address, even when the descriptor was used exclusively for checked scalar indexing, length or value iteration. It also could not publish a partial release for a call-free joined return when no call-effect evidence had been initialized.

The verified MIR use sets now distinguish direct descriptor slot reads and confined scalar operations from address publication, descriptor transport, element loans and edge forwarding. Candidate selection still feeds the existing fixed-point activation and exact source projection; it does not authorize a transfer or a new cleanup route. The call-free fallback initializes the same revision-local evidence before attempting the independent release query. `PrivateScalarArrayCleanup` checks exact selected owners and lowered callable identity, O0/O3 semantic traces and physical allocation/free identities. The opaque element loan and ambiguous returned owners intentionally remain outside this release proof. Verification of the new cases is pending. No blanket compatibility suppression is removed by this bounded extension.

## S6 ordinary extension return cleanup

At `3febbfa64642e1c0129d3be9684e61a8ecddbf79`, ordinary ownership analysis queued only free-function declarations for backing inference, and both exact and independent release entry points rejected any instance receiver. The existing verified cleanup projection is consumed by ordinary function emission, including extension definitions.

Select ordinary instance and associated functions through their registered declaration symbols. A MIR receiver is admitted only when it is the immutable incoming reference descriptor of a scalar-field struct without a destructor; this is borrowed external storage, not a local allocation. The shared graph verification checks the boundary on both provisional and final exact graphs. Existing origin, retention and activation checks remain required. Lifecycle methods, owning or reference-bearing receiver payloads, and generated extension inference remain outside this extension. `ExtensionHeapReturnCleanup` adds exact/partial plan checks for both receiver modes and an associated callable, native O0/O3 traces and physical allocation/release evidence. New tests are not yet verified.

## S6 CI #983 regression corrections

At `26737e88ac6f4b80472e9cd3a121be9853569d78`, [CI #983](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49014889535) passed eleven jobs but compiler shard 1/8 reported 918 passed, ten failed, zero skipped. All ten failures concern the new extension or scalar array cases. `ExtensionHeapReturnCleanup` physically freed allocation 1 before the caller read it; the three plan checks found no selection. `PrivateScalarArrayCleanup.Opaque` had no private projection and omitted destructor event 90 and frees 5, 4 and 2. The joined-return plan check passed.

The ordinary extension registrar computed the effective method tier for parameter validation but failed to assign it to the registered symbol. The exact same symbol now carries that tier into ownership analysis and LLVM emission. The HIR operand gate also excluded value foreach over a heap slice despite existing typed slice iteration lowering. Admit only the selected non-reference scalar slice collection; ordinary MIR verification, backing exposure and release selection remain mandatory. No expected traces are changed. Rechecking both corrections in CI is required; the separately prepared generated extension successor is not included here.

## P02 constructor replacement through an exact mutable loan

At `88b69b21af68a8e5dda7d9bafb2f6654fbdd1ca2`, a constructor assignment to a local reference passed the descriptor slot to the constructor and old destruction. The existing direct-store path instead loaded the evaluated referent. The HIR and MIR fresh borrowed replacement contracts also admitted only staged structure values.

Reuse the existing constructor transaction and exact borrowed-owner proof for a live local stack resource or a tracked scalar-field destructor leaf. Only scalar value constructor arguments are admitted in this extension. The captured referent is used before argument evaluation, old cleanup is checked at begin, and ordinary constructor effects remain a barrier. Successful publication restores only the selected leaf (and its enclosing path), not sibling availability. `BorrowedConstructorReplacement` exercises local and projected destinations, unavailable/unknown/expired origins, omitted cleanup, publication and native O0/O3 order. CI verification is pending. This does not establish borrowed parameters, dynamically selected referents, reference-bearing constructor arguments or non-returning constructor authority.

## S6 generated extension return cleanup

The ordinary extension boundary at `26737e88ac6f4b80472e9cd3a121be9853569d78` did not admit ready generated instance or associated bodies in the post-ownership inference entry. In addition, associated callers were omitted from the revision-local effect input index, so an inferred exact return requiring a checked call could lose that evidence during the final projection. Registering their published caller revision does not authorize a closed callee summary.

The same ready-body inference and receiver restrictions now apply to generated extension definitions. LLVM emission consumes the registered concrete symbol rather than looking it up by linkage. `GenericExtensionHeapReturnCleanup` tests two concrete generic owners and both instance and associated members, separate source revisions and callable identities, strict re-verification with the selected Marker effect, physical releases and O0/O3 traces. No new receiver, ABI, generic or escape permissions are introduced. The new evidence is pending CI.

## S6 whole-object confined call loans

[CI #984](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49016457147) at `88b69b21af68a8e5dda7d9bafb2f6654fbdd1ca2` succeeded in all twelve jobs. Compiler shard 1/8 passed 928 tests, zero failed or skipped, including all ten regressions from #983. Its successor `45896970c35472fc1620368c857b9fcc98b9dff3` integrates borrowed constructor replacement and generated extension return cleanup and is being checked by #985.

The independent release query previously required a nonempty direct field path for every confined call loan. Apply the same checked complete SSA use-set restriction to a whole non-owning struct with scalar fields and no destructor. The caller's exact origins, selected non-retaining free-call evidence and ordinary argument-relative effects remain required. `PrivateWholeObjectLoanCleanup` contrasts direct scalar payload read/write calls with a stored handle and an opaque call to another heap object. The release projection must include only the unrelated resource and confined object, with independent physical allocation identities and native O0/O3 traces. Existing expectations are unchanged. This adds no general loan-retention or caller-side release permission and does not establish dispositions for the stored or opaque noncandidates. New evidence is pending CI.


[CI #986](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49090986141) at `f820ae525cac951eb918e8e88cd0b880e1527203` passed eleven jobs; compiler shard 1/8 reported 934 passed, five failed, zero skipped. All five failures originate in `PrivateWholeObjectLoanCleanup`: `alias` is a reserved lexer token (`ALIAS`), causing CVL4004 before any new cleanup behavior can be tested. Rename the local to `storedLoan` without changing operations, expected release identities or native output. This is a fixture correction, not evidence that the whole-object proof has passed.

## S6 confined reference slot transport

[CI #985](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49017513677) at `45896970c35472fc1620368c857b9fcc98b9dff3` succeeded in all twelve jobs (compiler shard 1/8: 934 passed, zero failed or skipped). `f820ae525cac951eb918e8e88cd0b880e1527203` was published; its fixture correction is recorded above. Whole-object proof verification remains pending.

The existing confinement query now follows reference qualification, exact reborrow and direct reads of a nonparameter reference slot with one static initializer and no other address use or deferred capture. Backward propagation of any disallowed use rejects the whole incoming transport chain, including uses in loops and cleanup blocks. Forward reachability from admitted heap loans selects the specific borrow sites; the existing fixed-point origin, lifetime and backing activation verification remains authoritative. No rebind, aggregate or edge-argument transport is admitted. This is a complete-use-set restriction, not a new liveness analysis or a claim of general retention safety.

The intentional cleanup delta in `PrivateWholeObjectLoanCleanup.Mixed` is the additional release of the already existing `stored` allocation (physical free 6, between frees 8 and 5). The prior confined direct-call proof did not discharge that obligation because the handle was stored; 11.7 per-owner cleanup requires release once confinement is proved. Its source and observable scalar/destructor output are unchanged. `StoredOpaque` adds both a stored mutable loan passed only to a checked call and a second stored loan with an opaque invocation; the latter must still be excluded, with exact native and physical traces. New evidence awaits CI. Rebinding, general captures, nonlocal storage and other transport families remain open.

## S6 conservative confined rebind transport

[CI #987](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49094059605) at `f243e5b02c9f555deea38fedd1c14511b25ef0ef` succeeded in all twelve jobs (compiler shard 1/8: 939 passed, zero failed or skipped). This verifies the direct whole-object proof after the fixture correction. The stored-slot successor `54c63c5439b90d5a806be41bb32d45a61da70972` is published under CI #988.

Extend the complete-use-set query to direct `MirRebindReference` writes of the same closed local reference slot. Each static writer is conservatively linked to every reader; no reaching-version claim or independent strong update is introduced. The existing CFG origin and activation solver still checks the actual evaluated reference at each invocation and exit. An unproved input to a shared transport site prevents suppressing exposure at downstream reborrows. `PrivateReboundLoanCleanup` covers zero and repeated loop iterations with only verified non-retaining calls, and a later opaque read that excludes both potential writers while independently releasing an unrelated confined object and resource. Physical and native expected traces are independent; existing test expectations are unchanged. This is not precise version-specific confinement across an opaque rebind, general edge transport, captured slots or unknown reference origins. Verification is pending.

## S6 block-local reference version confinement

[CI #988](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49095378374) at `54c63c5439b90d5a806be41bb32d45a61da70972` succeeded in all twelve jobs (compiler shard 1/8: 940 passed, zero failed or skipped). This confirms the confined reference slot cases. The conservative rebind successor `c87cca6abd05a395731a003808578f76d3b27715` is published under CI #989.

A read of a closed reference slot after a direct initializer or rebind in the same verified MIR block has that preceding written value as its source; a storage begin clears the local selection. Use this exact block-local relationship in the existing complete-use-set query. Do not propagate the selection across CFG edges; every static writer remains a possible input when no preceding block-local write is available. Address escape and capture exclusions, mixed-writer checks, evaluated origins and activation verification remain mandatory. This adds no independent ownership-state solver.

The intentional 11.7 per-owner cleanup delta relative to the conservative rebind successor is an additional release of `first` in `PrivateReboundLoanCleanup.Opaque` (physical free 10 after free 12), because its confined calls precede the rebind and the later opaque call receives only `second`. Source behavior and previous observable scalar/destructor output are unchanged. `CrossBlockOpaque` verifies that a read in a different block does not assume the preceding lexical writer and still excludes both potential sources. This is a restricted reaching-version proof, not general CFG reaching definitions. Verification is pending.

## S6 ordinary CFG reaching writes

The block-local successor `aa33d3530e0d6026d2fb5f59002be1993b3fc831` is the input for this extension. A read with no preceding block-local write can now enumerate the last direct writes along the existing verified CFG predecessor paths. Scope exits, storage begins with no subsequent definition, missing evidence, and invocation-sensitive cleanup bodies retain the all-writer fallback. The backward traversal is a finite static use relation; the existing evaluated-origin, activation and effect solvers remain authoritative. No new strong ownership update or cleanup route is inferred.

The intentional 11.7 per-owner delta relative to the block-local successor is an additional release of `first` in `PrivateReboundLoanCleanup.CrossBlockOpaque` (physical free 15 after free 17). The opaque call in the successor block receives the second backing, so it does not disqualify the earlier first backing with confined use. The new `BranchOpaque` case requires both potential owners to remain excluded because the two branches can actually pass different owners to opaque calls; independent releases remain checked. Prior source behavior and scalar/destructor traces are unchanged. All new cases are pending CI. Reference block arguments, aggregate and captured transport and precise cleanup invocation contexts remain outside this extension.

## S6 confined scalar loan access

[CI #989](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49099019644) at `c87cca6abd05a395731a003808578f76d3b27715` succeeded in all twelve jobs (compiler shard 1/8: 945 passed, zero failed or skipped). This verifies conservative direct rebind confinement. The block-local and ordinary CFG reaching-write successors are published at `65e8391006849609dd6f594fcaef4e75e01b292a` under CI #990.

Extend the complete-use-set query to scalar read/store consumers of a direct dereference or its immediate scalar field. Such operations observe or update the payload without transporting its reference descriptor. Address formation is not itself treated as publication; every actual place consumer still participates through the existing evaluated dependency enumeration. Non-scalar payloads, other projections and opaque uses remain barriers. The ordinary origin, availability, effect and activation checks are unchanged.

`PrivateScalarLoanAccessCleanup` requires independent release after scalar field reads and writes through a stored whole-object loan, and scalar assignment through a stored field loan. A second whole-object loan used both for scalar access and an opaque invocation must remain excluded. The MIR cleanup projection and O0/O3 native and physical traces are independent evidence; existing expectations are unchanged. Verification is pending. Aggregate and general edge-argument transport, captured and external origins remain outside this extension.

## S6 confined receiver loan uses

The scalar access successor `a6b12568c4ad0c162ef28a203cd12b0f5431e09a` extends the complete-use-set query to direct scalar read/write operations. Extend its existing checked call case to use the complete evaluated operand set of an instance invocation as well. The revision-local `ProvesBackingPreservingCall(body, call)` already validates the selected receiver convention, callee identity, signature and closed non-retention summary. No new callee family or opaque effect is admitted. The existing activation verifier still validates actual receiver and declared argument origins independently.

`PrivateReceiverLoanCleanup` requires independent release of the stored receiver backing and a distinct explicit reference argument of a checked instance call, and rejects a stored receiver also used by an opaque instance invocation. MIR plan checks, native O0/O3 and physical allocation/release traces retain exact owner order. No existing expected trace is changed. Both the scalar-access predecessor and this extension await CI; general reference-bearing aggregate, CFG argument and captured transport remain open.

## S6 confined scalar field reborrows

[CI #49102538496](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49102538496) at `435a86ec39f48a73004519d2d1611cda775a74ec` succeeded in all twelve jobs, verifying the scalar-access and receiver-loan successors together.

The complete-use-set relation previously followed a reborrow of a direct dereference but treated a reborrow of its immediate scalar field as a disallowed use of the parent loan. Extend the same relation to that evaluated parent reference when the projected field is scalar and the existing borrow has no captured index or conflicting loans. All downstream consumers of the field reference participate in the same backwards exclusion and mixed-input checks. Ordinary verified origins, lifetime, availability, call effects and activation remain mandatory.

`PrivateFieldReborrowCleanup` requires release of the original independent heap object (physical free 2 after free 3) after a checked scalar field reborrow; the same chain followed by an opaque field call must exclude the original backing while releasing the unrelated resource. Exact partial MIR projections, native O0/O3 and physical identity traces are additive. No prior expectations or language permissions are changed. The new fixture and proof await CI. General projections, aggregate and CFG argument transport, and captures remain open.

## S6 ordinary reference block argument confinement

The field-reborrow successor `9b2b93a95656bddd941eee84d828589d47a745eb` is the input for this extension. At inspection [CI run 49104497878](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49104497878) had eleven successful jobs with compiler shard 1/8 still running.

After ordinary operand/CFG verification, link each direct reference edge argument to its corresponding typed block parameter in the existing complete-use relation. All incoming edges of the target must preserve scope and have no cleanup boundary. Bodies with cleanup actions retain the earlier conservative treatment, and aggregate arguments remain excluded. Backward exclusion follows every possible input; the existing origin, availability and activation checks still decide the actual release. This is not a new reaching-definition or ownership solver, nor a relaxation of call origin requirements.

`MirBackingTests.PrivateBackingReleaseFollowsOrdinaryReferenceJoin` extends the existing provisional scalar-loan fixture's graph with two ordinary paths and a reference join. A scalar read must preserve the independent release; returning that same joined reference must exclude its original backing. This is synthetic typed-graph evidence, not proof of a new source reference expression or native transport. Existing source fixtures and native expectations remain unchanged. CI verification is pending; source-level joins, backedges and cleanup invocation transport still need separate evidence.

## S6 reference join test compilation correction

[CI run 49105228892](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49105228892) at `65aa15f1c31d5ae491696f02d614692ddf38b24e` failed before test execution. Build/tooling passed; the shared test-project build failed in all eleven test jobs. The inspected compiler shards and packaging logs report CS0121 in `MirBackingTests.cs`: the collection expression passed to `ImmutableArray<MirBlock>.AddRange` is ambiguous between the immutable-array and span overloads on the current .NET 11 toolchain. Give the continuation collection its explicit immutable-array type before appending. The graph, expected release sets and production verifier remain unchanged. The preceding field-reborrow CI finished with eleven successes and compiler shard 1/8 cancelled, so neither the new join tests nor the field-reborrow regression corpus is established by these runs. Recheck both on the corrected successor.

## S6 closed single-reference descriptor transport

[CI run 49106492639](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49106492639) at `493401cb1ede7c9d376cfe07f8673cc475debb53` passed all twelve jobs (compiler shard 1/8: 962 passed, zero failed or skipped). This verifies the field reborrow and ordinary reference join successors together.

Extend the existing complete-use relation to flat, non-owning structs containing exactly one reference field and otherwise scalar fields. Formation transports only the reference operand. A nonparameter nonheap local with a single initializer and no unsupported address consumer may transport the whole descriptor, its copy, or its reference field. Scalar field observations do not transport references. Any write/borrow/unsupported projected use excludes the descriptor slot; scope transitions and cleanup continuations still block joins. Ordinary origin and activation checks remain mandatory. A single reference component permits the existing value-node relation without conflating independent fields. No component-sensitive multi-reference proof, nested aggregate proof, or new retention permission is claimed.

`PrivateDescriptorLoanCleanup` exercises descriptor formation, local copy and scalar observation of its referent and separate scalar field; the opaque call through an extracted reference must exclude that backing. Added independent expected partial release sets, O0/O3 output and physical allocation/release identity traces. New verification is pending. General aggregate mutation, tagged transport, captured references and full per-owner dispositions remain open.

## S6 reference field initializer capture

[CI run 49109071494](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49109071494) at `cd2e0c8ba17a7c32f4b43c0546ba8c3c319a605d` passed eleven jobs; compiler shard 1/8 had 963 passed, four failed, zero skipped. All failures concern the new `PrivateDescriptorLoanCleanup.Mixed`: no cleanup plan was published, the expected destructor event 129 and physical release 6 were missing. The confined variant passed.

Source inspection identifies a capture barrier before the MIR transport proof: `ref Point view = copied.Value` binds to a typed `HirLoad`, but reference declaration initializers in both ScalarHirBuilder and HirVerifier exclude this operation. Admit the already checked load of a direct local struct field with an exact reference type; do not admit arbitrary indirect, index or global loads through this seam. Existing HIR field/load typing, visibility, MIR origins, retention and activation checks still apply. The lowering already maps HirLoad to MirRead and the independent test oracle is unchanged. This is a targeted capture correction; CI must confirm that it resolves all four failures.

## S6 repeat failure and stage isolation

[CI run 49114727526](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49114727526) at `fcfabd8244d37339b0e10403acd0facd5f76aec9` completed with thirteen successful jobs. Compiler shard 1/8 again had 963 passed, four failed and zero skipped; all four original Mixed failures are unchanged after allowing the HIR field initializer. The underlying rejection therefore remains unresolved; do not infer the previous capture correction fixed the release. Base (7 passed) and Observability (85 passed) succeeded without skips.

Add stage-specific diagnostic evidence without changing the admission predicate: capture provisional HIR explicitly, verify independent MIR releases with a failure reason, check the graph terminal release identities, and then require the original source projection. Existing runtime/physical expectations and partial release assertions remain. Publish this isolated diagnostic change on the current branch before the unverified CompilationSession/nested/multi-component work is replayed; the latter must not obscure the existing regression. The next run must identify the failing boundary, not be treated as a fix or acceptance.

## S6 stage-isolation test build correction

[CI run 49116806322](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49116806322) failed solution builds before test execution: CS1061 in MirBackingTests.cs, because HirLocal deliberately does not store a source variable name. Use the existing provisional publication HeapOwners map, keyed by the exact HirLocalId from the verified cleanup step, to compare the independently expected source owner identities. This is test-only; no proof condition or oracle changes. The underlying Mixed rejection is still unlocated.

## S6 HIR operand accounting correction

[CI run 49117796871, compiler shard 8](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49117796871/job/151091967557) locates the Mixed failure in frozen HIR structural verification (888 passed, one failed, zero skipped). The reference-field initializer check uses `Use(load.Place)` and `Use(field.Receiver)` even though the earlier HirLoad and HirFieldPlace cases already account for those evaluation edges. `Use` increments the corresponding operand counts; the final exactly-once operation-use check therefore rejects this valid body. Inspect the already verified operations through GetOperation instead, without introducing additional use edges. The initializer type and admitted direct local field shape, earlier operand checks, lexical verification and exactly-once invariant remain unchanged. The existing independent HIR/MIR test and all original native and physical release expectations are retained. Successful execution is still required; further MIR rejection remains possible.

## S6 nested single-reference descriptor transport

[CI #1001](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49118589779) at `ca524c40e3fc2d8e6b7713a90ab17509f0825e7b` completed successfully in all fourteen jobs, including all eight compiler shards, Base and Observability. This establishes the preceding reference-field initializer and HIR operand-accounting regressions.

Under 11.7 §§27, 29.1–29.3 and 41.4, the same complete-use relation can transport a nested, non-owning structure when every level has only scalar siblings and the chain terminates in exactly one reference leaf. Resolve direct logical field paths through the existing MirDirectPlace; all non-field projections, writes, captures, unsupported shapes and cycles remain outside the closed-slot proof. Ordinary origin and activation verification remain mandatory. No new HIR permissions, multi-component transport or cleanup authority is introduced.

The separate PrivateNestedDescriptorLoanCleanup fixture adds nested formation, whole-value copy, inner descriptor extraction and nested scalar field observation, contrasting confined use against an opaque call. The independent expected terminal releases are unrelated,independent and unrelated respectively; native O0/O3 and physical traces preserve the independently specified resource IDs and retained allocations. The flat descriptor expectations are unchanged. New evidence awaits CI; this does not establish arbitrary nested aggregates or discharge the remaining per-owner dispositions.

## S6 component-sensitive descriptor transport

[CI #1002](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49120309844) at `b013061595a6f71c981ca66a92a9e0920e715d42` succeeded in all fourteen jobs. This verifies the nested single-reference fixture and preceding regressions.

Under 11.7 §§27, 29.1–29.3 and 41.4, refine the existing complete-use relation from a value node to a value plus logical reference-leaf identity. The leaf ordinal indexes a type-specific ordered list of field paths, not an address or name. Formation prefixes the selected field; a direct projected read removes its path; whole copies and ordinary same-scope joins preserve corresponding paths. Whole-value opaque consumers block every leaf; downstream opaque use of one extracted field blocks that field's incoming relation, not unrelated sibling components. The same reverse exclusion, forward reachability and mixed-input checks apply to the refined relation. Unknown shapes, more than 64 reference leaves, recursive by-value paths, unsupported writes/address exposure, cleanup transport and captures remain conservative barriers. Ordinary origin and activation verification still determine release.

PrivateMultiDescriptorLoanCleanup adds independent terminal cleanup expectations (unrelated,second,independent for Confined; unrelated,independent for Mixed), both source projection and provisional graph checks, O0/O3 native traces and exact physical allocation identities. In Mixed the exposed second component must remain retained while the first is released. Existing flat and nested expectations are unchanged. CI verification is pending. This is not general aggregate mutation, tagged transport, or complete per-owner disposition evidence.

## S6 closed descriptor scalar sibling stores

At `d7642c648a72093339792cfaa1823c371134df65`, [CI #1003](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49123030478) had thirteen successful jobs and compiler shard 1/8 still running at inspection. Component-sensitive descriptor transport is not yet fully verified.

Under 11.7 §§25.3, 29.1 and 41.4, a direct scalar store into a closed descriptor's logical field cannot replace its reference components. The complete-use slot scan now preserves the existing reference writer relation for this exact scalar sibling store. The ordinary MIR type/capability verifier, origin transfer and activation verification remain authoritative. Reference-bearing stores, indirect destinations, index projections and address escape remain barriers. No new source permission, general aggregate mutation or ownership update is introduced.

PrivateScalarDescriptorStoreCleanup adds a nested scalar write and a top-level scalar write before descriptor extraction in both the confined and opaque cases. Independent terminal release identities remain unrelated,independent and unrelated respectively. New native oracles are 10,120,11 and 40,30,132,31; physical free identities remain identical to the nested-descriptor fixture. Existing test expectations are unchanged. Verification is pending. General reference-bearing field replacement, tagged transport and complete per-owner dispositions remain open.

## S6 whole private descriptor replacement

Under 11.7 §§25.3, 29.1 and 41.4, extend the existing direct slot reaching-write relation to whole non-owning descriptor stores. The destination must be a direct private local and its exact closed descriptor type must match the stored value. Reuse the same block-local and CFG writer selection, component transport, mixed-input rejection and ordinary origin/activation verification. Earlier copies continue to refer to their evaluated value. Projected reference replacement and indirect stores remain barriers.

PrivateDescriptorReplacementCleanup checks a copied earlier version after replacement and a confined earlier version followed by an opaque use of the replacement. Independent expected terminal releases are unrelated,second,independent and unrelated,independent respectively, with separate graph, publication, O0/O3 and physical identity oracles. No existing expectations or source permissions are changed. CI #1003 was cancelled with thirteen successful jobs; at preparation CI #1004 remained in progress. This successor is unverified.

## S6 projected descriptor replacement

[CI #1004](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49123714445) at `ac0f633780d3f6d07f5663dc74bf26674fd40b71` succeeded in all fourteen jobs. This establishes the preceding multi-reference and scalar sibling store tests. Whole descriptor replacement `198f4bb736efeea0d0516e674870eeef84cead2d` was published under CI #1005.

Under 11.7 §§25.3, 29.1 and 41.4, refine the existing reaching-write index from slot to slot plus logical reference leaf. Direct whole or projected non-owning descriptor stores define only the mapped leaves; each projected read uses its matching preceding writer or CFG may-set, preserving the earlier value and unrelated sibling. The same conservative all-writer fallback applies per leaf, and unsupported address consumers invalidate the entire private slot. No new ownership flow domain, indirect update or reference-field rebind permission is introduced. Origin and activation verification remain mandatory.

PrivateProjectedDescriptorStoreCleanup uses the same backing in two descriptor fields, then replaces only one with a distinct backing. A saved copy and the untouched sibling must continue to observe the first backing, and an opaque use of the replacement must not block the confined sibling's release. Independent terminal release sets remain unrelated,second,independent and unrelated,independent. New exact native traces are 10,162,11 and 40,30,199,31; physical release identities remain those of the whole replacement fixture. All prior oracles are unchanged. This successor is unverified; arbitrary projected reference rebinds, tagged transport, captures and complete per-owner dispositions remain open.

## S6 nullable-reference option transport

Under 11.7 §§25.4, 29.1–29.3 and 41.4, extend the existing complete-use relation to the established NPO Option<ref T> shape. Its logical Some payload is the sole possible reference component. Verified Some formation prefixes the actual variant ordinal; checked option payload and by-value pattern extraction remove it. Verified tag tests are observations rather than publication. Whole value transport uses the same slot/reaching-write and component relation; None does not introduce a loan. Reference-based pattern extraction, other tagged shapes, opaque effects, unsupported address consumers and cleanup transitions remain conservative. Ordinary origin, variant, activation and backing checks remain mandatory; no new source or ABI contract.

PrivateNullableLoanCleanup adds positive confined and opaque extraction cases. Independent expected release sets are unrelated,independent and unrelated respectively, with O0/O3 and exact physical allocation identities. Existing cases are unchanged. This successor is prepared on top of the projected descriptor replacement commit, which has not yet been published or verified. CI #1005 remains in progress at preparation. General union/Result, reference-based pattern transport, and complete per-owner dispositions remain open.

## S6 nullable pattern verification gate correction

[CI #1007](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49129276583) at `5f2be8c53f8c49838b4f3eb4b7d99b0ef36562a8` completed with twelve successful jobs and two failing compiler shards (1/8 and 8/8). All seven failures are the new PrivateNullableLoanCleanup cases: both independent MIR checks reject provisional verification, both publication checks lack a verified plan, O0/O3 omit unrelated destruction, and the physical test finds no free call. Build and other jobs succeeded. The last fully successful baseline is `5cd8a19277ee30a71571cbbb84209fe75dfecf7e` (CI #1006).

The provisional private-release instruction gate rejects MirVariantTest and MirPatternPayload before the ordinary VerifyBlock check and complete-use relation can run. LowerIf/InitializePattern actually emit those operations. Admit only by-value nullable-reference Option observations in private-release mode, with bounded operand lookup. The later structural verifier still checks matched predecessor, tag and exact payload type; the ordinary origin, complete-use and activation checks remain required. Reference-based patterns, other tagged shapes and exact-transfer inference remain outside this change. Existing seven oracles are unchanged, including the opaque negative case. The gate correction requires a new CI run; any additional failure must be investigated rather than assuming the gate is the sole cause.

Prepared union, Result and aggregate Option successors are not published. Replay them onto the corrected, tested baseline only after the regression is resolved. No FROZEN claim.

## S6 closed union value transport

[CI #1005](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49125269157) at `198f4bb736efeea0d0516e674870eeef84cead2d` completed successfully in all fourteen jobs. The projected descriptor successor `5cd8a19277ee30a71571cbbb84209fe75dfecf7e` is now published with CI #1006. Nullable-reference option transport is prepared but not yet in the branch.

Under 11.7 §§25.4, 29.1–29.3 and 41.4, extend the existing reference-path schema to closed ordinary union values containing reference-bearing copyable payloads and scalar/void alternatives. Paths start with the actual logical variant ordinal. Formation transports only the selected payload; discriminant tests and by-value switch dispatch do not publish the loan. Verified by-value pattern extraction selects the matching variant path. Unsupported payloads, owning shapes, reference-based pattern extraction and writes through tagged payload addresses remain barriers. The existing structural verifier checks tag and pattern identity; ordinary origin and activation verification still determine release. No physical layout, ABI or source permission changes.

PrivateUnionLoanCleanup contrasts a confined extracted reference field with an opaque call through the extracted field. The independent release sets are unrelated,independent and unrelated respectively, with graph/publication checks and O0/O3 and physical traces. The new successor is unverified and prepared atop the nullable-reference option commit. General Result transport, tagged payload mutation, reference-based promotion and remaining per-owner dispositions are not closed.

### Replay after nullable verification correction

The union transport changes are replayed on `e44caa583e290079fb4929cba2ec3b29d91023a8`, preserving its private-release instruction gate correction. CI #1008 has thirteen successful jobs including compiler shard 8/8 (previous independent MIR failures); shard 1/8 is still running at preparation. The same gate now permits verified by-value non-owning union subjects, not reference-based subjects. The complete-use analysis still rejects unsupported component shapes, and structural/activation checks remain unchanged. No existing test expectations are changed. This replay is unverified.

## S6 canonical Result value transport

Under 11.7 §§25.4, 29.1–29.3 and 41.4, include closed non-owning canonical Result shapes in the existing component path relation. Use the declared Ok and Err ordinals, not their physical discriminator or assumed ordering. Formation connects only the supplied variant payload; verified Result branches and variant tests are observations; by-value extraction selects the checked component. Origin-free scalar or enum alternatives do not introduce reference paths. Unsupported shapes, indirect payload access, owning Result transport and cleanup continuation edges remain conservative barriers. Ordinary structural, origin and activation verification remain mandatory.

PrivateResultLoanCleanup checks copied Ok payload extraction followed by either a confined scalar observation or an opaque call. The independent graph/publication release expectations are unrelated,independent and unrelated, with O0/O3 and exact physical release identities. This tests Ok transport with an enum Err alternative; reference-bearing Err, alternative joins and actual Result branch extraction need additional evidence. This successor is prepared atop the unpublished union and option commits. CI #1006 was still in progress at preparation. No existing expectations were changed.

### Replay after nullable verification correction

[CI #1008](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49131106894) at `e44caa583e290079fb4929cba2ec3b29d91023a8` completed successfully in all fourteen jobs, including all seven nullable-reference transport oracles. Union replay `7c12a3f2822f3d87719efa6336094f0015a44845` is now published.

The Result successor is replayed on that union revision. Extend the private-release gate to verified by-value non-owning canonical Result observations, including MirResultPayload. The existing scalar/enum ResultPayload exception for exact-transfer inference is unchanged. The full structural verifier and activation/retention checks remain authoritative. No test expectations were changed. The replay is unverified; its new ResultPayload gate admission needs dedicated evidence beyond the existing Ok pattern tests.

## S6 ordinary aggregate Option transport

[CI #1006](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49127032454) at `5cd8a19277ee30a71571cbbb84209fe75dfecf7e` completed successfully in all fourteen jobs. The nullable-reference successor `5f2be8c53f8c49838b4f3eb4b7d99b0ef36562a8` is now published. The union and Result successors remain prepared.

Under 11.7 §§25.4, 29.1–29.3 and 41.4, use the same logical Some ordinal and recursive reference paths for ordinary Option payloads as for NPO. Closed aggregate payloads participate in the existing slot and value transport; replacing a private Option slot does not change previously evaluated copies. Struct field extraction from a verified detached value selects the actual logical field; origin-free scalar observations are not publication. Indirect access, owning or unsupported shapes and opaque effects remain conservative barriers. No new layout, ABI or tag authority is introduced.

PrivateAggregateOptionLoanCleanup forms Some with a reference-bearing Holder, copies the Option, overwrites the original with None and extracts the saved payload. Independent release expectations are unrelated,independent for Confined and unrelated for Mixed, with graph/publication and native O0/O3 and physical oracles. The new successor is unverified and prepared atop the Result commit. Conditional variant joins, actual detached field extraction, reference-based promotion and remaining per-owner dispositions require further evidence. Existing oracles are unchanged.

### Replay after nullable verification correction

Replay the aggregate Option successor on the corrected Result revision `09c7447c228e542b94212384c75f897d0057bfed`. The partial-release gate accepts checked by-value non-owning Option subjects, and accepts detached MirValueField only when its receiver is an ordinary MirOptionPayload of non-owning struct type, as required by the existing structural verifier. The gate is not a proof of confinement; unsupported component paths, opaque calls and retention are still independently checked. Exact-transfer admission and all test expectations remain unchanged. This prepared replay has not been built or tested.

## S6 explicit empty normal scope projection

[CI #1009](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49132580314) at `7c12a3f2822f3d87719efa6336094f0015a44845` completed successfully. Result replay `09c7447c228e542b94212384c75f897d0057bfed` is published. Aggregate Option replay remains prepared.

Under 11.7 §§25.3 and 41.4 and the 11.8 retirement obligations, preserve checked empty normal-scope partial release projections rather than discarding their exact declaration identities. The existing emitter already consumes a non-null completion with an empty ReleasedBackings set, keeping ordinary stack cleanup and selecting no heap backing. This removes the missing-projection fallback for that represented scope; it does not infer a retention or transfer receipt for an unresolved owner. Other missing projections remain on the existing compatibility path.

PrivateEmptyScopeReleaseCleanup contrasts a nested opaque reference use with an unrelated independently releasable terminal owner. The projection oracle requires the exact nested declaration and an explicit empty release set. Native O0/O3 and physical allocation-ID oracles check the existing conservative behavior. Existing expectations remain unchanged. This successor is unverified, prepared after the aggregate Option replay. Complete per-owner dispositions and blanket fallback retirement remain open.

## S6 exact heap owner identity at the emitter boundary

[CI #1010](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49133820741) at `09c7447c228e542b94212384c75f897d0057bfed` succeeded in all fourteen jobs. Aggregate Option replay `0465dad45f4745ca2df0d4c3100dc7d1845d1d81` is published.

Under the 11.7/11.8 source identity and cleanup retirement obligations, the existing AST compatibility emitter records the canonical declaration at each heap object/array storage registration. All verified heap transfers and terminal, normal, direct jump and routed releases must match this identity before consuming their name-indexed LLVM storage. Generated cleanup copies use the existing CleanupOrigin. This is a consumer consistency check, not a new proof or ownership authority; existing live flags, lexical order, and compatibility behavior remain unchanged.

VerifiedHeapOwnerRequiresExactDeclaration distinguishes absent registration, same-name/same-span unrelated declarations, and generated copies of the original declaration. Existing native and generated cleanup fixtures continue to exercise the real consumer paths. The successor is unverified and based on the prepared explicit-empty-scope projection. This does not solve name-indexed ordinary storage or remove the unresolved compatibility path. Complete per-owner dispositions remain open.

## S6 active reservation dispositions

[CI #1011](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49137793282) at `0465dad45f4745ca2df0d4c3100dc7d1845d1d81` succeeded in all fourteen jobs. Explicit empty scope projection `8e8a9f605b3af9f2b224b01653c5eebbf3612d4a` is published; the emitter identity successor remains prepared.

The existing activation solver records every active exiting heap reservation in a private-release query before removal, including noncandidate reservations removed at the terminal. It classifies only published checked candidates as Release; all others remain Unresolved, not transferred or retained. Every repeated physical exit must agree on these identities and dispositions. Evidence is returned only after the same successful activation verification and nonempty release query. Source publication validates the reservation and declaration mapping and exact agreement with the existing release obligations; it does not construct an independent ownership proof. The existing descriptor graph tests additionally require exact active reservation coverage and independently specified released/unresolved sets.

This successor is unverified, prepared after the emitter identity check. Full exact transfer receipts, explicit unresolved source projection, conditional activation and legacy retirement remain open. No existing release expectation or physical behavior was changed.

## S6 exact transfer dispositions

[CI #1012](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49139172031) at `8e8a9f605b3af9f2b224b01653c5eebbf3612d4a` succeeded in all fourteen jobs. Emitter identity successor `fedda3901f3587f4e13f0f69aca3b32fe6559574` is published. The private disposition successor is still prepared.

Extend the same optional activation evidence from the partial query to exact symbolic and final elaborated verification. A Transfer is recorded only for the verified return roots after the existing exact reservation comparison; other active reservations leaving scope retain their ordinary Release disposition. Unresolved remains exclusive to the private query. The shared evidence type is named MirBackingDisposition accordingly. Final verification publishes evidence only if the exact exit plan and cleanup elaboration also pass. The source adapter consumes that same final verification result and cross-checks every terminal reservation against the elaborated release operations and verified return transfer selection; it does not re-run a separate solver. Existing converged-return tests now compare reservation identities for both dispositions and reject forged claims without publishing any evidence.

This successor is prepared atop the unverified private-disposition commit. It does not claim a complete proof for unsupported or conditional activation families, nor retire the compatibility path. No release expectation was relaxed.

## S6 unresolved terminal owner projection

[CI #1013](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49140506858) at `fedda3901f3587f4e13f0f69aca3b32fe6559574` succeeded in all fourteen jobs. Private disposition commit `58bcb0c457a6ec7ead111583de924497d77200da` is published.

Preserve the active unresolved owner identities on every partial source terminal, including checked empty sets, directly from the activation evidence. The source adapter rejects duplicate local dispositions or a transfer in a private query. The LLVM adapter requires the unresolved set for the same terminal and validates its exact registered declaration and storage, disjoint from the independent release set. No unresolved owner has its live flag cleared or obtains release authority by this validation. Existing release selection and ordinary stack cleanup are unchanged.

The existing descriptor publication tests now independently require the unresolved declaration identities (selected, and exposed in Mixed) and disjoint release sets; the empty scope regression verifies the nested unresolved owner is not in the terminal set. This successor is prepared after the exact transfer disposition commit and remains unverified. Nonterminal unresolved projection, complete consumer migration and blanket compatibility retirement remain open.

## S6 normal scope unresolved reservation projection

At preparation CI #1014 at `58bcb0c457a6ec7ead111583de924497d77200da` has passed the build, with compiler shards still running. This successor is based on the prepared terminal unresolved projection `4cfcfd9004adf0d01e26ba24736e72e6c92a4843`; neither successor is claimed verified.

Normal lexical completions now retain unresolved active declaration identities from the same checked activation dispositions, not the complement of release selections among all lexical declarations. All shared completion edges must agree on the unresolved identities as well as the existing release identities; mismatches conservatively reject the partial projection. Full projections remain unchanged. The emitter checks the canonical source identities, disjointness and uniqueness before consuming the existing release list. No new release or transfer permission is derived from unresolved state.

The explicit empty-scope regression requires the unresolved identity to match the original nested declaration, while the existing private lexical exit theory requires no unresolved owners in the wholly released scopes. No existing native or physical expectations are changed. Direct jump and routed unresolved identities, conditional activation, broader release proofs and legacy retirement remain open.

## S6 direct jump unresolved reservation projection

[CI #1014](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49142666975) completed successfully in all fourteen jobs at `58bcb0c457a6ec7ead111583de924497d77200da`. Exact transfer dispositions `44bd9680373d2afcc8f349317182bc18388bebe6` are published; terminal and scope unresolved projections remain prepared.

The existing direct jump projection now returns both the ordered releases and the unresolved active declarations from the same private activation evidence for that edge. Source jump and executable error identity checks remain shared. A managed query without an executable error site retains its previous conservative behavior: no release may be claimed there. The emitter validates the unresolved identities against active lexical storage and rejects overlap with releases, without changing live flags. Intermediate routed boundaries remain separate.

PrivateJumpDispositionCleanup exercises break and continue with the same independent released iteration owner and unresolved exposed owner. The source projection checks both sets and exact shared declaration identities; native O0/O3 and allocation-ID expectations cover the actual loop exits. Existing lexical regression rows additionally check the empty unresolved sets. This successor is prepared on the unverified normal-scope successor. No existing expected results changed; error-site unresolved coverage and routed projection remain open.

## S6 routed unresolved reservation projection

At preparation CI #1015 for `44bd9680373d2afcc8f349317182bc18388bebe6` has passed the build; the full compiler test matrix is still running. This successor follows the prepared direct jump projection `35a8448dd33977484b7f146c6d43118a9dc284c3`.

The existing source-splice projection preserves the unresolved active heap identities on each intermediate cleanup boundary from the same activation evidence. A boundary with unresolved owners but no release is not silently discarded: it still requires the exact executable source splice. Shared routes must agree on the existing destruction program and unresolved identities. The emitter checks unresolved storage and disjointness from the destruction program, without clearing flags or claiming a transfer. Complete projections and existing release ordering remain unchanged.

PrivateRoutedDispositionCleanup exercises an exposed nested owner and an independent sibling on an early routed return and ordinary completion through two defer groups. The source projection checks both the routed and normal identities; native O0/O3 and allocation-ID expectations check destruction order. The existing routed regression requires an empty unresolved set for its independent nested owner. This successor is prepared but unverified. A finally-specific unresolved fixture, unresolved-only routed native evidence, full conditional activation and compatibility retirement are still open.

## S6 unresolved-only activation evidence

[CI #1015](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49143782348) for `44bd9680373d2afcc8f349317182bc18388bebe6` succeeded in all fourteen jobs. Terminal projection `4cfcfd9004adf0d01e26ba24736e72e6c92a4843` is published and CI #1016 is in progress. This successor follows the prepared routed projection `b31f44ba14b273b3ceaa5f0434f6d9e10c1c98f1`.

Under INC 11.7 §41.9, an empty private release candidate set is not a failed activation proof. A disposition query may run the same existing verifier with that empty set and retain unresolved active exiting reservations. The lowerer still rejects failed verification and graphs without any active exiting backing. No call, structural, retention, lifetime or exact-transfer gate is relaxed; no unresolved reservation authorizes release or transfer. The existing private source adapter can now consume a checked empty terminal release set instead of the historical missing-plan fallback.

PrivateUnresolvedOnlyCleanup covers a known local opaque call on the sole returned backing. The MIR regression requires its exact active reservation, no release and no transfer; the source regression requires the empty release list and unresolved declaration on the same source return; native O0/O3 rows check the returned value. The existing unknown callback negative remains unchanged. The physical allocation-ID oracle independently expects exactly one acquisition, the observed value and the caller read, with no release. The existing helper still requires a free call for every previous release-bearing row; the new release-free row instruments every actual malloc/free call and compares the complete trace. No static absence-of-free assumption is made for other unreachable functions in the module. This successor is prepared, not built or tested. Unadmitted operation/return families, full conditional activation and compatibility retirement remain open.

## S6 complete nonterminal disposition cross-check

The prepared direct jump, routed, and unresolved-only successors are now published together by a fast-forward to `a0dd026dc67345c6aff0aab0d367d0c5f58a1ce9`, without waiting for intermediate CI, at the author's request. The last independently confirmed full successful run remains #1016 at `4cfcfd9004adf0d01e26ba24736e72e6c92a4843` at inspection.

Extend the complete source adapter's existing terminal receipt consistency check to every verified physical MIR edge. Each release must match the elaborated reservation in order, each local must match its exact source heap declaration, and nonterminal edges must not claim transfer. An edge with no activation evidence cannot supply an elaborated backing release. This consumes the existing solver receipts, not a new ownership proof. The converged-activation theory now also checks nonterminal reservation identities and the absence of nonterminal transfer claims.

PrivateErrorDispositionCleanup extends the existing selected Err regression with a separate exposed nested owner, preserving both exact acquisition prefixes and the unresolved reservation on each generated error exit. Native O0/O3 and physical allocation-ID traces distinguish the first failure, second failure and success. The original error fixture now also checks its empty unresolved sets. These changes are not yet built or tested. The general coverage gap for unrepresented source exits and retirement remain open; no change to unsupported language permissions is claimed.

## S6 private source exit coverage

At `7eb52e94575f977f5047ed282f99ef8088ba9e3d`, the partial source adapter checked whether a nonempty release list had a source edge marker. That check neither covered unresolved-only edges nor established that a marked edge had actually been mapped to an executable source site.

Record physical exit identities only after successful terminal, direct jump, normal completion or routed projection. Before publication, require coverage of every nonempty release obligation and every nonempty backing disposition, including unresolved-only exits. Empty administrative edges require no executable cleanup site. Missing executable error identity with unresolved backing now fails the coverage check rather than being silently treated as empty. This is an adapter coverage gate, not a new release proof; unsupported projections remain conservatively unavailable.

The independent MIR regression uses PrivateEmptyScopeReleaseCleanup and removes its actual unresolved-only scope edge from the coverage set. The missing edge must be rejected even though its release list is empty. The same fixture must still publish its genuine source projection. Existing expectations remain unchanged. This commit is published without waiting for CI at the author's request; no build or test success is claimed. Complete migration and legacy retirement remain open.

## S6 unresolved-only routed evidence

At `67423e8da3fdffe7ed29a4c61d0dc019708111c4`, the partial adapter requires executable coverage for unresolved-only edges. PrivateUnresolvedRoutedCleanup removes the independently releasable nested owner from the existing two-defer case. Its intermediate boundary and ordinary scope completion must preserve the same exposed declaration, with no release at either exit. The existing routed test is parameterized without weakening its original assertions. Native O0/O3 and independently enumerated allocation-ID traces cover both the early return and ordinary completion, including action and root destruction but no release of either exposed reservation. This is additional regression evidence, not a new disposition proof. It is not yet built or tested; finally-specific coverage, broader activation support and legacy retirement remain open.

## S6 partial conditional terminal alternatives

At `e911ec281223845b6c375762eba72617f037f698`, speculative private release publication retained only the unsplit source input; the terminal adapter rejected every split return even when each physical terminal had the same verified obligations. Retain the existing explicit conditional input (but not predecessor replay). Prefer it only when the existing private verification and source projection succeed; otherwise preserve the original unsplit fallback. The terminal adapter requires a unique physical exit for each source return operation, a complete Then/Else pair and identical ordered release and unresolved declaration identities. It records coverage only after the full terminal group succeeds. LLVM executes the original condition once and uses the shared private cleanup on each arm, with no selected transfer. Exact conditional emission uses the same existing branch routine.

PrivateConditionalDispositionCleanup exercises two opaque return reservations and one independently released resource. The independent MIR test rejects a missing terminal and conflicting unresolved receipts, and checks the published split projection; native O0/O3 and physical allocation-ID rows cover both outcomes. These changes are not built or tested. This covers conditional return projection, not general conditional reservation activation at a shared continuation, finally-specific coverage or legacy retirement.

## S6 partial predecessor replay

At `8fd6543e047749462eb8975b235656b24edab776`, exact transfer inference could replay the finite checked reference-copy/projected-store suffix on the original predecessors, but partial disposition projection rejected the same source identities. Preserve the provisional predecessor input and admit it only if the independent proof and source projection succeed. Both physical terminals must have the same ordered release and unresolved identities and the exact same replay suffix. The existing exact source suffix matcher is shared with LLVM's partial path; a changed or missing suffix cannot execute as an ordinary return. The partial emitter validates the receipt after executing the selected suffix and never clears a transfer flag. The existing unsplit fallback remains available.

PrivatePredecessorDispositionCleanup exercises an opaque pair of returned reservations, reference rebinding and two copied descriptors, with the unrelated resource independently released. The existing MIR theory now also checks predecessor receipt agreement, exact suffix identities and rejection of a reordered suffix, with native O0/O3 and allocation-ID oracles. No existing expectation is weakened. The change is not built or tested. Differing per-path obligations, general conditional activation and legacy retirement remain open; no new source ownership permission is claimed.

## S6 conditional reservation phases in logical MIR

At `644cb0e36621083dfc67254f1967e2d2d2c1c1f9`, activation joins required identical reservations and formation phases, and edge obligations were recorded during propagation before convergence. Separate provisional transition cleanup from publication: the existing worklist still computes per-edge effects, but actual physical exit receipts are collected only from the final invocation-sensitive states. Exact agreement across separate invocation contexts remains mandatory.

One non-addressed static heap reservation may now merge absent, reserved and published phases while its lexical storage declaration remains definite. The finite phase union is not an ordinary usable owner: reservation, initialization, publication and address use still require the appropriate definite state. Differing reservation identities, incompatible reserved field prefixes, address/capture uses, unsafe scopes and private release queries retain the conservative restriction. Cleanup records conditional acquisition and conditional value publication independently; the existing whole-live and backing guards bind destruction and release. Final verification recomputes the symbolic flags and elaborated operations. The source adapter rejects conditional or unpublished cleanup instead of treating logical MIR evidence as an executable source projection.

The new six-row MIR theory exercises optional acquisition, optional publication and both, on terminal and normal lexical exits. It checks converged receipts, exact reservation identity, both independent guards and rejection of forged unconditional cleanup and post-join use/reacquisition. This is logical MIR coverage, not a new source ownership permission or LLVM conditional acquisition implementation. Build and tests are not verified. Conditional storage declaration activation, addressed/escaping reservations, private source projection and compatibility retirement remain open.

## S6 conditional storage activation

At `ef11adedccd04e906728827bc52bdc33c7bbe933`, the conditional backing phase domain still required identical storage declarations at joins. Following INC 11.7 §27 (mixed obligations and actual runtime state), separate possible storage activation from definite activation in the existing invocation-sensitive solver. The may set joins by union; the must set joins by intersection. Begin requires absence from may; reserve and exact return transfer require membership in must. Scope exit removes the declaration from both sets and discharges only actual possible backing obligations. Storage without reservation creates no destruction or release obligation. This does not grant conditional address use or conditional transfer. Only the already bounded non-addressed heap subset can differ at joins; ordinary value owners, direct local users, captures, unsafe regions and private release queries retain the stricter contract.

The existing conditional phase theory retains its six original cases and adds six cases of conditional declaration activation, including lexical reentry on loop backedges. It checks that an already discharged activation cannot leak into the final return, and that storage-only alternatives produce no cleanup and cannot reserve at a may-only join. Rebegin, reacquire, republish and ordinary address formation remain rejected at mixed activation. These are internal logical MIR checks under the §27 contract; no change in accepted Cvolo source programs or LLVM storage/ABI encoding is asserted. Build and tests have not been run. The physical LLVM path and adapter for conditional backing acquisition/publication, addressed reservations, full private proof integration and legacy retirement remain open.

## S6 independent physical cleanup guards

At `749e28eef0159fceeacde235aa679e682417816f`, LLVM's heap cleanup coupled value destruction and allocation release in one function. Separate the two physical operations and place them under the selected backing guard. An independent publication flag can guard only value destruction, or a reserved-only plan can omit destruction; backing release still executes exactly once after any selected destructor. The primitive discharges each actual flag. Existing atomic source declarations use their original single flag for both guards and do not allocate another runtime bit. Source projection still rejects mixed acquisition/publication receipts until their exact acquisition and publication events and exit identities can be mapped to executable source. No new source ownership permission is introduced.

The physical IR theory checks the shared-flag, independent-flag and reserved-only shapes, including two sequential cleanup sites, branch count, distinct discharge stores, nested guard placement and LLVM verification. The existing allocation-ID probe additionally covers ten ordinary object/array loop initializer releases (exhaustion, break, continue, early return and zero iterations). This is the physical cleanup primitive and compatibility integration, not a complete conditional source or verified MIR backend cutover. The independent-state IR fixture is synthetic; native execution of that fixture and full test/build evidence remain outstanding. The source guard cannot yet be selected from a mixed MIR receipt. Existing test expectations are unchanged.

## S6 conditional atomic source projection

At `7c7fb28dbb4c724b388d658d69dc3b37f2c460c6`, both an absent-or-published backing and an absent-or-reserved-or-published backing could have the same two conditional receipt flags. Record the possible acquired-but-unpublished phase explicitly in the independently recomputed symbolic cleanup and disposition receipts. An atomic source release is legal only if publication is guaranteed on every acquired path and both existing conditional flags agree. Release receipts must match their ordered symbolic obligations; a selected transfer still requires definite publication.

The complete source adapter now admits the atomic absent/published case without allocating a second LLVM flag. A newly admitted conditional plan must map every conditional obligation to an actual return, jump, normal scope completion or routed boundary before publication; the executable-source projection repeats that coverage check. No conditional plan may gain authority through an omitted source exit. The existing private-query restrictions remain unchanged. The twelve-row phase theory now distinguishes absence-only from incomplete formation, checks atomic projection eligibility and coverage, and rejects a forged phase receipt. Reserved-only and published-only destructor evidence is also checked. This establishes the logical adapter contract for the atomic subset; no new source fixture producing a genuinely mixed receipt has been demonstrated, and independent acquisition/publication event mapping for non-atomic owners remains open. Build and tests were not run.

## S6 physical reserve and publish events

At `f79718e61120ea4804f58bdcf149f864a144eec7`, source declarations received the completed allocation expression and only then installed its address/descriptor. Split the physical declaration path at the real allocation event: object storage receives the reserved pointer before field or constructor formation; array count is evaluated once before reservation, and the slice descriptor is formed directly in the declaration slot. The source binding is still registered only after its initializer completes. The exact expression-scoped callback does not observe nested heap expressions. The existing physical cleanup now resolves acquisition and whole-value flags separately, and verified transfers discharge both. Atomic source owners retain one entry-initialized flag and do not emit a reserve flag store. The independent representation is exercised by the physical event IR theory but is not enabled for source owners without a verified non-atomic mapping.

The added source oracle checks acquisition/field evaluation, count/acquisition, destruction and release order using real allocation IDs. No existing expectations are weakened. The source adapter still rejects acquired-but-unpublished exits; the present HIR declaration and executable source rewrites do not establish that a synthetic mixed formation graph has an equivalent source emission path. Full MIR-driven emission and conditional private release proof are still open. Build, test and native execution have not been run.

## S6 ordinary scalar cleanup projection

At `2ff18dc691a2158662bbb5e0aecc069d0d14301c`, complete source backing projections were restricted to explicit exact heap-transfer inference, even when an ordinary scalar HIR/MIR body already proved the release complement. Preserve exact source owner, return, jump and cleanup identities for ordinary HIR publications without changing their semantic return claims. Track whether the legacy name-addressed emitter can represent the captured declarations without ambiguous local identities. Ordinary explicit scalar-return bodies with heap owners, unique local names and no unsafe/native or unsupported action/foreach routes now enter the same strict MIR-to-source projection, with zero transferred backings. All actual heap release exits must be covered, not just conditional ones. The existing FunctionEmitter consumes the result using the same terminal, direct jump and normal scope paths; no new cleanup emitter or transfer inference is introduced. The public historical transfer-plan query remains limited to actual exact transfer plans.

The four-row MIR regression checks two ordinary heap owners, a destructor, and object/array for initializer lifetimes including jump and normal cleanup receipts. Physical allocation traces are added for the ordinary pair and destructor; existing loop traces are retained. Source identity preservation on executable container reconstruction and the native tests have not been verified by running a build. Implicit void terminals, generated action/error routes, opaque escaping bodies and name-shadowed scopes remain outside this new ordinary projection. The blanket suppression mechanism still exists for unresolved escaping functions; this change does not claim retirement of it. Build/tests and compile-time performance measurements are outstanding.

## S6 ordinary void terminals

At `d61d3c34cc5813b31b7a9edabd6538da9ed5ae85`, the ordinary scalar projection excluded implicit terminal edges. Admit void bodies using the existing strict MIR verification and complete release coverage. A source-less terminal must be unique, belong to the root scope, have the root origin, exit exactly that scope and carry neither value nor transfer. Its release list must agree with the root heap declarations in verified order. Map it to normal lexical completion, not a fabricated source return. Explicit void returns keep their own source identities and cleanup program. A verified absence of fallthrough is distinct from a checked empty implicit terminal.

The LLVM function epilogue no longer reselects heap owners after the checked root completion; ordinary remaining value/parameter cleanup keeps its existing order and guards. An unreachable merge after explicit void returns is terminated with unreachable. The new four-row regression covers mixed explicit/implicit exits, only implicit, only explicit and nested-only allocations with an empty root receipt. Native output and allocation-ID oracles cover eight acquisitions and releases. This is a bounded extension of the ordinary projection, not a new verifier or removal of the escaping-function fallback. Protected/foreach routes, non-atomic formation and full production MIR ownership remain open. Build/tests were not run.

## Physical evidence (S6 / A12)

`MemoryTests.HeapReturnReleasesPhysicalBackingExactlyOnce` instruments generated O0 LLVM IR by replacing the malloc/free symbols with test-only wrappers that call the host CRT. Independent expected traces include allocation identity, destructor events and release order. The six cases at the verified baseline are:

- `DirectHeapReturnCleanup`: two selectable backings and an unrelated resource; release the nonselected backing and resource, retain the selected backing.
- `InferredTryHeapReturnCleanup`: checked success/error routes and finally.
- `PartialOpaqueHeapCleanup`: independent release alongside a retained opaque loan.
- `PartialOpaqueLexicalHeapCleanup`: nested scopes, break, continue and early return.
- `PartialOpaqueForeachHeapCleanup`: array/slice iteration and early exits.
- `PartialOpaqueProtectedHeapCleanup`: defer/finally and distinct checked-error acquisition prefixes.

All six belong to the successful #956 baseline. The probe rejects invalid and duplicate free. It does not establish eventual caller-side release of returned backings or general allocator correctness. Physical traces are O0; ordinary native destructor/result traces cover O0 and O3. Explicit Option.None and Result.Err physical traces and selected opaque callback/iterator traces are present in the prepared successor but not yet verified.

## Retirement ledger

| Mechanism | Current disposition |
|---|---|
| `CleanupEmitter.skipHeapFree` | Removed; physical destruction consumes selected owner storage. |
| Historical `DirectHeapReturnPlan.TryBind` AST proof | Moved to the test assembly as `HistoricalHeapReturnOracle`; existing differential assertions are unchanged. Production retains only the source-identity projection records. |
| `FunctionCodegenContext.OwnershipTransferFunction` and `SelectCompatibilityCleanupOwners` | **Open.** The current compatibility path excludes all heap names when the function-level flag is set. |
| `FunctionEmitter.CreateFunctionContext` | Still derives the flag from Unbound tier and `TypeEscapesHeap`; exact verified return projection disables it. |
| `StatementEmitter.EmitReturnCleanup`, `EmitNormalScopeCleanup`, `EmitExitedOwnerCleanup` | Consume exact or partial MIR projections when available; otherwise invoke compatibility selection. Void fallthrough in `FunctionEmitter.EmitBody` also invokes compatibility selection. |
| `BindingContext.TryPublishInferredHeapReturn`, `ProjectPrivateBackingReleases` | Full inference publishes exact selections; partial release proof selects only independent verified obligations, not a complete graph or transfer claim. Missing projection is not proof of retention. |
| `OwnershipAnalyzer` and safety traversal | Still perform source-level ownership/provenance analysis. Their remaining semantic authority is not retired by the cleanup adapter. |

The partial proof does not discharge all obligations for the noncandidate set. Unknown callback targets, non-admitted HIR/MIR bodies, receiver and native/unsafe boundaries, and ownership shapes outside the verified subset must be classified by actual supported source behavior. Removing or renaming the flag without resolving these dispositions would not satisfy S6. Do not turn absence of evidence into either a transfer or a release; do not add an equivalent broad bypass.

## Exit conditions

1. Complete per-owner dispositions for supported source bodies and all applicable exits, including previously unprojected cases, with exact source/revision identity; retire the blanket compatibility selection and its callers.
2. Finish D01a-R1–R4 evidence inventory and permission gates; complete A12 and applicable S1–S9 checks, including post-elaboration verification, independently expected native traces and final successful CI.
3. Keep the remaining production MIR consumer and competing-authority retirement obligations explicit for the joint INC 11.7/11.8 work. No FROZEN or acceptance claim follows from this checkpoint.

No language or ABI permissions are changed by this document.
