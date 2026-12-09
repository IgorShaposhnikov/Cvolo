# INC 11.3 — implementation and acceptance report

Authority: INC 11.3 v0.5.0 §§3–8, 11–17; Work Package 11.3; INC 11.8 §25.
Baseline: `5b56c2c6c38f58a7091ed8f2b0130f3ec0d2a82b`.
Tested implementation: `4b5dda071bf94b7f1c1e51aa958168664b184a14` (tree `453c095afda7bc7dcb0d2b61479ee1ef26479b49`).
Status: implementation delivered; full configured CI passed. G-CONST formal closure remains subject to the verification limitations below.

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

## Selected operation and formation authority

- `BindConstant` resolves admitted leaf facts and binds compound operations into a request-local typed tree before `EvaluateBoundConstant` executes them. Binding context identity is enforced; the tree cannot move between revisions or targets.
- `ConstantOperationEvaluator` executes selected unary and existing canonical binary descriptors over typed operands and target facts, without lexical lookup or overload selection. Integer and floating kernels share the approved P01 arithmetic. Checked extent and enum storage policies remain separate.
- `ConstantOperationQueries` publishes selected scalar operations within a snapshot; provisional binary bindings are not retained. Layout and enum fact queries use immutable structural keys, and cancellation/query exhaustion do not fabricate values.
- `StaticInitializerPlanner` forms typed storage and relocation plans; LLVM encodes those plans. Final static binary evaluation requires a published binding. Executable layout operators require a published concrete value, including legitimate offset zero.
- Package defaults preserve canonical values, floating bits, native width and external enum identity when available. Legacy optional metadata remains readable.

## Retirement ledger

Removed independent extent arithmetic, enum initializer arithmetic, global divisor interpretation, approximate global binary typing, global LLVM numeric/comparison AST evaluation, backend enum metadata arithmetic, duplicate default/numeric arithmetic, validation-side offset accumulation and missing-value zero fallbacks.

Retained projections (not competing arithmetic authorities):

| Entry | Disposition |
|---|---|
| `ConstantExpressionEvaluator.TryEvaluateInteger` | Checked array extent compatibility projection |
| `TryEvaluateTypedInteger`, `TryEvaluateFloating`, `TryEvaluateLayout` | Compatibility projections; removal not authorized by incomplete call-site evidence |
| `NumericConversionSemantics.TryEvaluateIntegerConstant`, `TryGetFloatingConstant`, `TryGetBooleanConstant` | Existing numeric policy/projection API, delegates to common evaluator |
| `NumericConversionSemantics.TruncateIntegerToType` | Existing context-free compatibility helper delegates to integer normalization; native-width callers must use target facts |
| `IntegerEdgeSemantics.TryEvaluateIntegerConstant` | Fixed-width compatibility projection; main edge classifier consumes typed results |
| `BindingContext.RequireLayoutConstant` | Published fact only; no lexical fallback |
| `BindingContext.RequireEnumMetadata` | Shared metadata query, no independent arithmetic |

The audit examined the changed core, declaration/default/validation consumers, global and expression lowering, value coercion and package metadata. It was targeted, not an exhaustive repository-wide search of all C# files.

## Acceptance evidence

| Criterion | Evidence in tested implementation | Disposition |
|---|---|---|
| C1 | Cross-context ordinary wrap versus checked extent, explicit/omitted defaults, runtime O0/O3 and static plan tests | Configured suites pass |
| C2 | Native 32/64 width, mixed promotion, signed/unsigned shifts, division/remainder guards, wrapping, floating range and exact binary32 midpoint oracles | Configured suites pass |
| C3 | Enum range/flags/nominal identity, typed literal defaults, aggregate/default/relocation formation and negative cases | Configured suites pass |
| C4 | Valid zero versus invalid/dependent layout, target/layout revision invalidation, cycle and resource-limit classification, cancellation/retry | Configured suites pass |
| C5 | Generic defaults, source-stripped package defaults, enum producer identity/version/bits rejection, private enum Count edit and fresh producer rebuild | Configured suites pass; live incremental producer rebuild not demonstrated by this fixture |
| C6 | Typed global storage and relocation plans, explicit/default call lowering, compiler and tooling regression suites | Configured suites pass |
| C7 | One selected-operation execution authority, bound request before arithmetic, final static binary/layout publication boundaries and retirement ledger | Targeted audit passes; exhaustive compatibility call-site inventory and root transaction evidence not complete |

The private dependency fixture serializes 2 without exporting its private enum, executes the installed consumer with omitted and explicit arguments, and verifies that adding a private variant changes the rebuilt package default to 3 without modifying the original archive.

## Approved semantic corrections

P01: ordinary arithmetic normalizes at selected width before destination conversion; integer division/remainder reject zero and signed MIN/-1; shifts reject counts outside the bound left-value domain, select signed arithmetic or unsigned logical right shift; native widths follow target; integer-to-binary32 converts directly without double rounding; floating-to-integer requires a finite representable truncated value. Checked physical extent and enum declaration range rules remain separate.

The implicit global storage reservation used by UnboundFactory remains distinct from explicit semantic default(T); plain safe delegates are not made defaultable. Invalid imported enum producer identity or changed variant bits are rejected when the new metadata is available. No new grammar, CTFE, reflection or public arithmetic configuration is enabled.

## Executed verification

[GitHub Actions #476](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/48270280496) completed successfully at the tested implementation SHA above. Both jobs passed:

| Step | Result |
|---|---|
| Restore solution | Pass |
| Build solution (Release) | Pass |
| Cvolo.Tests | Pass |
| Cvolo.Tests.Std | Pass |
| Cvolo.Tests.Packaging | Pass |
| Cvolo.Tests.Packages | Pass |
| Restore and build tooling boundary projects (Release) | Pass |
| Tooling boundary, artifact and consumer tests | Pass |

The result refers to the workflow steps actually reported by GitHub, not independently verified per-test counts. No local .NET SDK or direct GitHub network access is available in the assistant execution environment. For local verification from the repository root, use the project's .NET 11 SDK and native toolchain:

```powershell
dotnet restore src/Cvolo.slnx --nologo
dotnet build src/Cvolo.slnx -c Release --no-restore --nologo
$projects = @("Cvolo.Tests", "Cvolo.Tests.Std", "Cvolo.Tests.Packaging", "Cvolo.Tests.Packages", "Cvolo.Tests.Tooling", "Cvolo.Tests.Observability", "Cvolo.Tests.Base")
foreach ($project in $projects) {
    dotnet test "src/$project/$project.csproj" -c Release --no-build --nologo -- RunConfiguration.TestSessionTimeout=1800000
    if ($LASTEXITCODE -ne 0) { throw "Failed: $project" }
}
```

## Remaining verification and integration boundaries

- The bound request is not a cross-revision root query. Layout/enum leaf queries can complete during binding; whole-request transactional publication is not established. Do not claim that every preliminary binding or constant root is cached across revisions.
- Compatibility projections are retained. The targeted inventory is not an exhaustive proof that every caller (including historical INC08 and tooling paths) is covered.
- The complete INC 08 matrix in INC 11.8 §24.2 has not been independently mapped case by case to executed tests here. Full configured CI is evidence, not a substitute for an unverified matrix.
- HIR/MIR, INC10 scalar/text evolution and their integration requirements remain governed by their own increments. Ordinary runtime unary binding was not broadly redesigned.
- Consolidation preserves the tested code and test tree; only this report is updated. A new workflow run on the consolidated head is separate evidence.

No formal G-CONST closure certificate is issued by this report. The remaining verification items require explicit disposition; this is not a reason to reopen passed functionality or introduce new language features.
