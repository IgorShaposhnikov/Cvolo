# INC 11.3 — implementation and acceptance checkpoint

Authority: INC 11.3 v0.5.0 §§3–8, 11–17; Work Package 11.3; INC 11.8 §25.
Inspected implementation: `70459a6efbd4765c0b42d2f5d473525c4a2b6c3c` and the global-type/edge-projection retirement change in this commit. Baseline: `5b56c2c6c38f58a7091ed8f2b0130f3ec0d2a82b`.
This is a checkpoint, not a closure certificate.

## G-CONST consumer inventory

| Consumer and actual entry | Admitted forms / selected type | Arithmetic and conversion policy | Failure / publication |
|---|---|---|---|
| BindingContext array extent → ConstantExpressionEvaluator.CheckedExtent | Integer literals, + - ~, + - * / %, layout operators, enum metadata | Checked signed 64-bit intermediates, then existing positive/representable extent and layout bounds | CVL4023; parsed expression authoritative; no serialized-literal retry on failure |
| DefaultArgumentBinder → EvaluateDefaultArgument | Existing literal categories, restricted integer unary/binary operations and casts, layout/enum metadata, matching enum variant, authorized default formation | Bound width wrapping; actual destination conversion; exact integer-to-float proof, native restrictions; source floating precision | Existing default parameter diagnostic family; only successful bound values serialized |
| NumericConversionSemantics → NumericProbe | Integer/floating literal and admitted arithmetic/cast probes, layout | Exact bound source value and IEEE precision; full-domain proof for nonconstant integer sources; direct-layout exception retained | Inapplicable conversion, no speculative default publication |
| IntegerEdgeSemantics → EdgeOperand | Integer primitive arithmetic, bitwise, shifts and casts; permitted layout/metadata | Selected width, zero/minimum/count predicate shared with integer kernel | Existing CVL4210–CVL4212 family; runtime guard when not statically proven |
| TypeDeclarationRegistrar → EnumInitializer | Integer literal, unary minus, previous variant, bitwise masks; auto numbering/flags | Check declared storage range before bits; preserve unsigned magnitude and prior member environment | CVL4143; reject explicit/automatic overflow |
| ConstantExpressionEvaluator enum metadata | Min/Max/Count; ordinary int-valued surface vs checked extent/default policy | Mathematical storage interpretation; atomic unsigned high bit counted; checked extent rejects out-of-domain values | Immutable metadata query key; ordinary and checked policies separated |
| Layout operators → EvaluateLayout → StorageConstant / FieldOffset | Concrete selected type and path or open substitution | Target nuint width; checked offsets; authoritative 11.1 layout | Invalid vs Dependent vs valid zero; CVL layout diagnostic family |
| GlobalVariableRegistrar / ValidationPass → GlobalInitializer / StaticInitializerPlanner | Existing scalar expressions, comparisons, struct fields, permitted defaults and context-free function group | Selected result types and destination bits; validated defaultability; tagged None and relocation recipes | CVL2404/2405, CVL4020, CVL4229 and existing formation diagnostics; no invalid plan emitted |
| PackageApiMetadata / BoundDefaultArgument | Canonical integer decimal payload, exact floating bits, literal/default/enum payload | Invariant encoding; native range and resolved destination checked before cast | Invalid payload rejected; producer identity/dependency coverage still needs full audit |
| Contextual default | Existing DefaultabilityAnalyzer, imported certificate, field-slot formation | No scalar arithmetic or arbitrary runtime execution; approved formation only | Existing default diagnostic family; plain safe delegates not zeroable |

Context differences are intentional: checked size arithmetic is not ordinary wrapping; enum declarations check their storage domain; ordinary defaults do not gain general floating expression grammar, CTFE or user operator execution. Runtime enum metadata preserves its existing int surface. The metadata query key includes its nonnegative policy. The remaining exact signedness/promotion and nominal metadata findings below are not new language policy.

## Retirement inventory

Removed: the old separate extent arithmetic switch; independent enum initializer arithmetic; global long divisor interpreter; GlobalEmitter numeric AST evaluator and comparison interpreter; backend enum metadata arithmetic; global initializer approximate binary result typing; independent numeric constant arithmetic in NumericConversionSemantics; duplicate literal/default evaluation in DefaultArgumentBinder; validation-side independent offset accumulation; zero fallback for missing layout values and function-group relocations.

Retained projections (not additional operation evaluators): BindingContext.RequireLayoutConstant and RequireEnumMetadata, TryEvaluateInteger for the extent resolver, TryEvaluateLayout, NumericConversionSemantics.TryEvaluateIntegerConstant/TryGetFloatingConstant/TryGetBooleanConstant, IntegerEdgeSemantics.TryEvaluateIntegerConstant, and the evaluator's compatibility TryEvaluateTypedInteger/TryEvaluateFloating. IntegerEdgeSemantics now consumes ConstantResult directly. Do not delete public or internal compatibility methods without a complete call-site check. This checkpoint inspected the actual changed compiler paths and targeted consumers, not an exhaustive repository-wide search.

## C1–C7 evidence and limitations

| Criterion | Evidence | Remaining verification |
|---|---|---|
| C1 | DefaultConstantArithmeticSemantics, NumericConversionTests.FloatingCallArgumentsMatchCanonicalDefaults, packed producer explicit/omitted parity, TypedStaticPlan | Final cross-context independent matrix on latest SHA |
| C2 | NativeIntegerConstantCastsFollowBindingTarget, NumericConversionTests floating bit/range and runtime guard tests, BinaryBindingIntegerEdgeTests, overflow extent regressions | Audit mixed-width native promotion and right-shift selection against approved P01; direct binary32 integer rounding oracle on all supported hosts |
| C3 | EnumsTests storage boundaries, wide flag metadata, existing literal/default tests, GlobalTaggedDefaults and invalid delegate formations | Latest enum/aggregate/relocation tests; nominal imported enum identity and all admitted literal categories |
| C4 | ConstantResultsDistinguishDependentAndResourceLimit, ConstantCancellationRemainsExternal, TypeFactsQueryTests zero/invalid/open layout and target revision | Full cycle and recursive query cancellation/transaction publication evidence |
| C5 | DefaultFunctionParameterPackageTests (source-stripped producer, floating bits, malformed payload, native width), GenericLayoutDefaultsUseConcreteSubstitution | Verify stable external nominal identities and private dependency edits, not just name matching |
| C6 | TypedStaticInitializerPlanExecutes, static function relocation O0/O3, runtime range guards, global default formation | Latest complete CI, managed/tooling parity, exact representation of all admitted formation kinds |
| C7 | Shared typed primitive operations and explicit policies, retired paths above | Exhaustive current call graph and adapter inventory; bind-once typed operation boundary, query publication and downstream 11.5–11.8 integration obligations |

## Executed evidence

GitHub Actions [#458](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/48255737603) at `cd776496e6b12f2668472bd0e713abe5032cec70`: both jobs completed successfully on .NET 11. The source-stripped package failure in #454–#457 (float passed without widening to double) was fixed at that SHA; assertions were retained. #457 ran 1875 compiler tests and 11 std tests successfully and had 310/311 packaging tests passing. #459 and #460 build and Tooling jobs passed; compiler/package jobs were still running at inspection. No local SDK is available. New static default and retirement changes have not yet completed CI.

Run from repository root with .NET 11 and existing native toolchain requirements:

```powershell
dotnet restore src/Cvolo.slnx --nologo
dotnet build src/Cvolo.slnx -c Release --no-restore --nologo
$projects = @("Cvolo.Tests", "Cvolo.Tests.Std", "Cvolo.Tests.Packaging", "Cvolo.Tests.Packages", "Cvolo.Tests.Tooling", "Cvolo.Tests.Observability", "Cvolo.Tests.Base")
foreach ($project in $projects) {
    dotnet test "src/$project/$project.csproj" -c Release --no-build --nologo -- RunConfiguration.TestSessionTimeout=1800000
    if ($LASTEXITCODE -ne 0) { throw "Failed: $project" }
}
```

The checkpoint must not be used to close G-CONST or declare all C1–C7 passed. Final evidence must include the exact accepted SHA and the disposition of remaining findings. No additional CTFE, reflection, const generic syntax or full HIR/MIR implementation is authorized by this report.

## Regression correction: implicit global storage

The local compiler suite reported two failures in the existing UnboundFactory fixture after the static-default change: CVL4196 on `global var Node g;`. This declaration reserves storage for later unbound initialization; it is not an explicit semantic default(T). The correction preserves that distinction, keeps the safe-delegate non-null invariant for active aggregate slots, and retains explicit field/defaultability checks. The original UnboundFactory source and both assertions are unchanged. Added negative tests distinguish explicit reference-bearing default from implicit storage and ensure a reference field does not hide a later safe-delegate field. Fresh execution is required.

## P01 correction: target promotion and shift signedness

The ordinary binder previously compared native widths using the fixed primitive table (64 bits) even when the target used 32-bit native integers. Concrete binding now uses TargetContext.GetIntegerBitWidth and preserves existing wider-type selection and left-operand ties. An ordinary right shift of an unsigned left operand now selects the logical builtin; signed left operands select arithmetic shift, while >>> remains explicitly logical. Both changes flow through the existing selected-operation kernel and LLVM lowering. Existing tests are unchanged; managed 32/64 mixed promotion and independent constant/runtime right-shift regressions are added. Full execution remains pending.

## C4/C5 follow-up

Enum defaults now carry the existing stable TypeIdentity external key when available and the exact 64-bit variant carrier. Import checks the selected destination key and rejects changed variant bits. Legacy metadata without these optional facts remains readable, so the same strong check cannot be claimed for such packages. The source-stripped integration fixture exercises a ulong high-bit variant and explicit/omitted parity.

Constant requests translate query budget exhaustion and semantic query cycles into explicit resource-limit/invalid outcomes; cancellation remains external and is not converted into a semantic result. New real-storage tests exercise a by-value recursive layout repaired in a later revision, a nested query budget limit, and cancellation during child reuse with an unpublished constant root followed by a successful retry. These tests require fresh execution; this does not establish a complete bind-once constant query architecture.

## Final C4/C5 regression checks

The enum metadata reconstruction test now exercises the actual binder with matching package identity, a different package ID, a different package version and changed variant bits. A legacy payload is used as a compatibility control; the external key is obtained from a bound declaration rather than synthesized in the test.

The direct enum metadata entry point (also used by executable metadata consumers) now classifies query work exhaustion without relying on the enclosing syntax evaluator. A zero-work-budget test verifies that no metadata computation is published and that cancellation remains an exception. These new regressions await execution in CI.

## C7 final static binding boundary and C1/C2 oracles

Declaration-time scalar probes continue to select operations without publishing speculative bindings because operator registration may not be complete. Final static storage planning now requires the existing published binary descriptor; a missing descriptor cannot trigger another overload search. The boundary is tested with a nested binary under a unary operation, including the missing and published cases. This is a final-consumer guarantee, not a complete bind-once architecture for every declaration-time request or unary operator.

Added independent expected values for the four ordinary integer consumer policies versus checked extent arithmetic, and six binary32 bit-pattern oracles around positive and negative large-integer midpoints. The preceding package provenance fixture correction was reported passing locally by the maintainer. New tests and the latest full CI remain pending; private dependency edits and full G-CONST closure are not certified here.

## Private producer dependency regression and normative cross-check

The original INC 11.3 v0.5.0 (§§8, 11, 14, 17) and work package 11.3 were rechecked in the architecture repository `Cvolo002123`. The maintainer reported no test failures on `75f4ba5`.

The existing source-stripped package integration fixture now includes an integer default derived from a non-public enum's Count. It checks independent expected value 2, explicit/omitted argument parity in the installed consumer, and the absence of that enum from the exported API. After editing only the enum to add a variant, a fresh pack must serialize 3 while the original archive retains 2. This tests fresh producer build invalidation, not reuse of a live incremental compiler across package builds. Existing layout revision tests cover semantic query invalidation independently. Execution of the extended fixture remains pending.

The normative bind/evaluate separation in §11 is broader than the final static binary binding check already implemented. Do not claim full closure based on the latter alone; remaining typed request and adapter boundaries must be accounted for without enabling CTFE or new source grammar.

## Retire emission-side layout name resolution

INC 11.3 §§7, 11.1, 17.1 requires removal of re-evaluation paths. `BindingContext.RequireLayoutConstant` now only consumes the concrete `ResolvedLayoutConstants` entry published by validation; missing publication is an invariant failure even if the syntax could be evaluated in the current scope. Valid offset zero remains an ordinary published value. The declaration-side layout evaluator and query authority are unchanged. Generic function substitution creates concrete layout syntax before validation; post-binding foreach lowering preserves expression identities. A regression checks unpublished size/offset, published size/zero, and isolation across binding contexts. The compatibility `TryEvaluateLayout` projection is not removed without an exhaustive call-site check. Full execution is pending.

## Selected primitive operation execution boundary

The syntax evaluator now selects an explicit typed unary operation (including resolved cast destination) and delegates to `ConstantOperationEvaluator`. Binary execution consumes the existing `ResolvedBinaryExpression` descriptor through the same entry point. The primitive executor takes typed values and optional target facts, never a `BindingContext`, so it cannot re-enter name resolution or overload selection. The existing checked extent and enum declaration policies remain distinct; no new expression forms are enabled. Independent managed tests invoke the actual executor directly, checking native target dependency, signed reinterpretation, negation, wrapping and rejection of incompatible operands.

This is a reusable selected-operation execution seam, not a complete immutable bound expression tree or query-cached root for all constant requests. Declaration-side syntax traversal still interleaves child evaluation and operation selection, and ordinary runtime unary binding remains outside this migration. New tests and the prior emission-side layout change require full CI confirmation.

## Selected operation requests and final verification scope

Selected scalar unary operations and final published binary operations now use snapshot-local typed query keys, with exact scalar payloads and target facts. Semantic errors are explicit query statuses; cancellation is external. Provisional binary descriptors are deliberately not retained, and context-free probes still use the same primitive executor directly. The regression verifies cache hits, changed input, 32/64-bit target changes, absence of cross-revision descriptor reuse, no publication of provisional binary descriptors, cancellation and successful retry.

This closes the selected-operation query integration, not the broader requirement for a fully immutable bound expression root across all declaration-time policies. Root binding still traverses syntax and obtains layout/enum facts before demanding selected operations. A complete repository-wide compatibility call-site inventory and all final test results remain required. No additional source features or downstream HIR/MIR work are included. GitHub Actions #473 passed Release builds and Tooling checks at 6eee4ce; compiler/package tests were still running at inspection. The local execution environment has no .NET SDK and cannot access GitHub directly; changes were made through the repository connector. No closure certificate is issued until the outstanding obligations are verified or explicitly dispositioned by the maintainer.

## Bound expression request and execution separation

The scalar frontend now binds a request-local typed expression tree before executing compound operations. Leaf literals, layout and enum facts are resolved in the existing declaration environment; unary casts retain the resolved type, ordinary binary nodes retain the canonical descriptor, and checked extent/enum policies are explicit nodes. Execution consumes the tree and propagates the first non-value in operand order, without syntax traversal or lexical/operator selection. The prior selected-operation query path is the current consumer of the reusable executor. A regression checks no operation execution during binding, independent int-wrap-before-long-conversion, reuse of a previously selected operation and earlier invalid operand precedence. The tree is not a cross-revision cache key and does not add CTFE or new syntax. Binding can demand layout/enum leaf facts before execution, so this is not a transactional root cache across declaration environments. Full build/test execution and the retirement audit remain necessary before closure.

## Final implementation audit checkpoint

The branch comparison against 5b56c2c6c38f58a7091ed8f2b0130f3ec0d2a82b contains 30 commits through b7e8174. Rechecked the current evaluator, operation query/executor, default binder, global registrar/planner, enum registrar, ordinary validation, BindingContext, numeric conversion and integer edge helpers, GlobalEmitter and ValueCoercion. The migrated paths use the common operation authority; the global emitter and value coercion do not invoke the source constant evaluator. Layout emission consumes published values. Runtime enum metadata still demands the shared metadata query, not a separate arithmetic interpreter. Public compatibility projections and unused-or-unverified internal projections are intentionally retained rather than deleted on partial call-site evidence.

Bound constant requests now enforce their original binding-context identity, preventing a prebound native or declaration-dependent value from being interpreted with a different target or revision. A regression checks 32-bit signed native conversion, rejects execution in a new context, and rebinds for the independent 64-bit result. The remaining known boundary is that layout/enum leaf facts may be requested during binding; the entire bound tree is not a cross-revision root query. Future HIR/MIR and INC10 integration obligations remain in their own increments.

This is the final implementation checkpoint for the inspected scope, not an assertion that every normative acceptance item has been executed. The current inventory is targeted, not an exhaustive search of all 751 C# source files. Full CI #475 was still running at inspection. A fresh full-suite result on the accepted final SHA and an explicit disposition of the remaining verification gaps are required for G-CONST closure. No history rewrite is performed while verification is in progress.
