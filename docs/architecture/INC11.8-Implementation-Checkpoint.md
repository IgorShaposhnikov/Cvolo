# INC 11.8 implementation checkpoint — shared entry and retirement

**Inspected implementation baseline:** `493401cb1ede7c9d376cfe07f8673cc475debb53`, branch `develop/0.0.21-architecture`.
**Authority:** INC 11.8 §§2–4, 19 M1/M5/M6, 25.3–25.4; Work Packages 11.7 and 11.8.

This is an intermediate, non-acceptance checkpoint. It does not replace the complete operation/consumer retirement ledger or the final cross-INC audit. INC 11.7 has open per-owner dispositions and D01a-R1–R4 gates. The predecessor's [CI #49106492639](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49106492639) is still in progress at inspection. The last fully successful recorded 11.7 baseline is `435a86ec39f48a73004519d2d1611cda775a74ec` ([CI](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49102538496)).

## M1 executable preparation consolidation

The CLI driver, package compiler and execution-mode test harness independently assembled the prebinding try/defer/interpolation/optional rewrite sequence. Move that existing sequence into `Binder.PrepareExecutableSources`; this is a shared compatibility step on the existing binder, not a new semantic engine. Preserve the external API skip, declaration-index input, rewrite order, source context mapping, package-template membership, package export membership, caller-specific diagnostics and strict-option selection. The harness still defaults to the raw source view. Do not change source sugar semantics or remove the rewriters prematurely. The new `CompilerHarnessTests.ExecutablePreparationPreservesUnitIdentityAndMembership` tests the context and membership contract. Existing native, package and source tests must be rerun unchanged.

No new VerifiedModule capability is introduced here. Post-binding foreach lowering, managed session publication, semantic parity, and verified production cutover remain open. Local compilation and test execution are unavailable in the editing environment; successor CI is required.

## M1 shared post-binding expansion and import checks

[CI run 49107617213](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49107617213) at `0dd7b894382799630f5c2d900cd224643c41b855` succeeded in all twelve jobs, verifying the prebinding consolidation. The single-reference descriptor successor `cd2e0c8ba17a7c32f4b43c0546ba8c3c319a605d` is published under CI #49109071494.

Move the duplicated post-binding foreach/try source expansion into `Binder.LowerExecutableSources`. Keep the existing rewriter, selected bindings, generated binary registration, external-unit skip and file-context transfer. Both clients now preserve package-template membership for the rewritten unit, as Pack already did; CLI previously left that membership on the pre-expansion unit. This is an identity bookkeeping correction, not new source syntax or a semantic lowering algorithm. Pack still captures API, global ownership and ABI facts before expansion. The CLI check-only gate remains where it was: final check/compile parity requires verified generated operations, not simply moving an AST rewriter.

`Binder.BindAndValidateImports` also gives CLI, Pack and tooling the same existing bind/import-ABI validation sequence with unchanged observer and recovery contracts. Raw binding is retained for isolated semantic tests. `ForEachTests.SharedExecutableExpansionPreservesBindingAndMembership` checks actual selected array lowering, synthesized expression bindings and source/export/template identity. Successor tests are pending; neither this consolidation nor the previous one publishes a VerifiedModule.

## M0 retained suite execution coverage

`src/Cvolo.slnx` already includes `Cvolo.Tests.Base` and `Cvolo.Tests.Observability`, but the existing CI matrix compiled those projects without a test execution job. Add both as independent matrix entries using the same Windows runner, Release build, .NET SDK, timeout and artifact conventions. The test result file must exist and report nonzero executed tests; retain the discovery/execution/pass/fail/not-executed counts in the job summary and the TRX artifact. All existing compiler shards, tooling, std and package jobs remain unchanged. This makes the ordinary matrix fourteen jobs; the first execution is pending, not a measured baseline or full M6 target-matrix claim.

## Combined CI build correction

[CI run 49111001450](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/49111001450) at `7b2993eaa0773cb5dc16077e0c92fa918b1a9f9d` passed the tooling boundary job but failed all thirteen solution-building jobs before test execution. Compiler shard 1, Base and Observability logs report CS0246 at CompilerDriver.cs:193 for PackageModuleKey. The postbinding consolidation removed the Symbols.Base import after moving TypeSymbol use, but the package module registration still requires that namespace. Restore the import without changing semantic code or tests. The reference-field initializer correction and the new CI suites still require actual execution.

## Initial consumer and authority ledger (actual source, not completion)

| Current producer/consumer (baseline paths relative to src/) | Current fact | Required replacement / remaining gate |
|---|---|---|
| Cvolo/Drivers/CompilerDriver.cs, Compile | Creates Binder, prebind rewrites, Bind/ValidateImportedAbiContracts, check-only exit, postbind foreach, CodeGenerator.Emit | M1 prebind consolidation in this successor; common checked executable result must also cover generated operations before check-only succeeds |
| Cvolo.Packaging/PackCompilation.cs, Compile | Separate binding orchestration, package API/default/layout export capture, postbind foreach, CodeGenerator.Emit | M1 prebind consolidation; maintain export ownership and producer identity, shared checked body products and verified emission |
| Cvolo.Tests.Shared/CompilerHarness.cs, AnalyzeProject | Separate Binder and optional executable prebind sequence, source-view default | M1 executable prebind consolidation; production acceptance harness must ultimately consume common verified result, preserve internal source/graph tests |
| Cvolo.Compiler.Tooling/Internal/BinderAdapter.cs | Binder(snapshot.SemanticQueries), Bind and ValidateImportedAbiContracts; retains recovery and snapshot use | Common managed snapshot with source origins and full diagnostic parity; retain recovery and DTO boundary, not an executable AST path |
| Cvolo.Analysis/Binder.cs, Bind | Declaration, validation, flow, safety, ownership passes; HIR finalization and NoAliasAnalyzer.CompleteMir | Preserve shared semantic facts; move competing control/ownership authorities to normalized graph; exact revision-bound verification |
| Cvolo.Emitter.LLVM/CodeGenerator.cs, Emit | Public AST + mutable BindingContext entry; PrepareVerifiedHeapCleanupPlans; dispatches source FunctionEmitter.EmitBody; LLVM verification at end | One final verified module boundary including concrete/generated bodies and imports; LLVM verification is additional, not source proof |
| Cvolo.Emitter.LLVM/Codegen/FunctionCodegenContext.cs, SelectCompatibilityCleanupOwners | Function-level OwnershipTransferFunction excludes all HeapAllocatedVars | 11.7 per-owner dispositions on every applicable exit; remove broad suppression rather than rename or assume absent proof means release |
| Cvolo.Emitter.LLVM/Codegen/Emitters/FunctionEmitter.cs and StatementEmitter.cs | Function flag derived from Unbound return escape, disabled by exact projection; compatibility fallback at return/normal scope/jump/void fallthrough | Retire after all current supported body/exit dispositions are authoritative |
| Cvolo.Syntax/Rewriters/ForeachLoweringRewriter.cs | CLI/Pack post-bind AST expansion; package additionally tracks template membership | Transfer semantic iteration/control to verified HIR/MIR; preserve source inspection and actual import membership |
| .github/workflows/ci.yml | .NET 11.0.x, build/tooling and compiler eight shards, std/packaging/packages | Full required Base/Observability and target matrix, independent ABI oracles, actual discovery/pass/fail/skip and comparable measured performance budgets for M6 |

## M1/M5 shared executable preparation and check parity

At `95bff30f8f487509076162e9102a2a035475ae6e`, CLI check returned before post-binding foreach/try expansion, and LLVM alone requested heap cleanup plans. Introduce the explicitly transitional `PreparedExecutableCompilation` from the same Binder after binding, import validation and executable expansion. Freeze ordered unit membership and the independently checked heap-plan map; require the exact registered lowered containers and reject missing projections for already selected exact heap returns. CLI check now completes this same preparation before reporting success. CLI build and Pack pass the product to LLVM rather than asking the emitter to recompute the plans. Pack preserves its pre-expansion metadata capture and chooses external body membership before preparation. The execution-oriented harness uses the same managed stage; source-only and recovery inspection remain available.

The product is **not VerifiedModule**: mutable legacy context, unsupported source bodies, partial cleanup, generated-body demand verification, and raw isolated emitter entry remain temporary migration liabilities. The new stage does not claim full semantic parity, immutable proof revision checks or retirement of blanket suppression. The existing target and LLVM verifier checks are unchanged. Added unit-membership/foreign/stale-container tests and check/build parity regressions. Build and tests have not been run.

## M5 exact body inspection in the managed preparation

At `d99bbb315ff7ad974d355be645837e32a4c332ea`, the shared executable product retained only projected heap cleanup. Capture the original declaration/unit identities already visited by source HIR finalization and inspect them alongside registered materialized bodies and nested lambda occurrences. Keep unavailable HIR, missing publications, excluded/dependent bodies, specialization state and strict MIR failure distinguishable. Record the exact pre/post-binding unit pairing and package external membership. One preparation-local strict MIR inspection per frozen HIR object supplies both the heap-plan adapter and body inventory; the final verifier and backing receipts remain the existing authority. Partial private-release queries remain separate and cannot turn into a complete graph.

The prepared product rejects changed external membership, generated declaration sequence, specialization state or replaced HIR publication before emission. This is a bounded stale-product check, not a complete dependency fingerprint or final VerifiedModule. Global initializer demand, backend-generated wrappers not in the registry, exact transitive demand and source-emitter retirement remain open. Existing AST emission is deliberately not switched based on this inspection. The regressions check original declaration identity, lowered container identity, exact HIR/MIR revision, single inspection reuse, dependent template versus materialized specialization membership and rejection after external-unit or generated-declaration membership mutation. Build, tests and performance have not been run.

## M5 static storage demand and bound unit identity

At `911bcfb21cb04f242cfc9429cddcef412075c9c7`, LLVM still selected global definitions and linkage from mutable unit membership and fetched the initializer through the symbol. Move this selection to the common managed product. A local definition must have its existing exact declaration-bound HIR static initializer with a matching storage identity and target representation. Foreign globals, external package declarations and globals excluded by the package definition filter have no initializer demand in this module. The exact source-to-executable unit mapping preserves SDK origin and external membership even after the original file-context key is removed. This corrects the previous loss of SDK origin at expansion. LLVM consumes the selected definition, linkage and initializer rather than deriving another answer. The raw isolated emitter entry uses the same selection routine. CLI and Pack still use their existing artifact-specific policies.

The prepared product captures the target object, exact registered compilation contexts, global declaration/symbol order and initializer references, and the package definition filter. Reject a different filter at emission; reject an expanded unit set not equal to the previously bound set. The existing expansion regression now registers its external input before binding; added regressions cover package/ordinary global demand, changed initializer, mismatched filter and an unbound unit. This is not complete dependency revision tracking, transitive callable demand, or final VerifiedModule. Build, tests and performance remain unverified.

## M5 managed top-level function definition demand

At `507261898a03f9824d3a10248311409942b2fdcc`, LLVM still selected source and materialized function definitions by walking source containers and overload registries. Move that ordered schedule into the shared managed preparation, preserving name reservation, template exclusion, specialization state, external unit exclusion and explicit selected-symbol behavior. Source lifecycle wrappers retain their original declaration through an exact post-binding reconstruction callback. The constructor matching routine is shared with signature predeclaration, without expanding its current overload rules. The production emitter now consumes the prepared definition sequence; the isolated raw entry uses the same managed selector. Check and build therefore see the same top-level body selection.

The new tests cover ordinary source, generated specialization and destructor wrapper origins. The schedule is not the complete transitive MIR demand closure: native prototype selection, legacy lifecycle overload matching, lambda and delegate helper emission and other backend-generated functions remain separate. The body inventory still reports MIR availability independently; unsupported bodies continue through the existing source adapter. Build, tests and performance have not been run.

## Critical path / acceptance boundary

1. Complete and verify 11.7 per-owner cleanup and D01a gates; close current reference transport regression evidence. No blanket release/suppression based on missing proof.
2. Continue shared session migration and semantic parity, including target/revision/implementation identity and generated bodies. Inventory every remaining operation and consumer, not only the rows above.
3. Implement opaque final verified executable product; migrate all consumers to a single verified production route and remove AST semantic emission and competing authority after coverage. No per-body fallback.
4. Complete M6 integrated retained corpus, invalid injection tests, target/package/LSP parity, independent physical/ABI oracles, deterministic inspection and approved measured performance budgets. Record exact tested SHA and results. Do not mark INC 08 closed before INC 09/10.

A successful current CI alone is not M6 acceptance. No FROZEN claim.
