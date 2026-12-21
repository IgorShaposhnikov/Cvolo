# INC 11.3 — Typed Constant Evaluation acceptance and design record

This record is owned by INC 11.3. It records the approved typed value/formation boundary and verification evidence as implementation increments land. No general compile-time heap, CTFE, reflection, package alias grammar, or user-function constant evaluation is authorized here.

## I3 design record — scalar value domain and static formation authority

- `ConstantResult` is the scalar evaluation result domain (`IntegerConstant`, `FloatingConstant`, `BooleanConstant`, `CharacterConstant`, `StringConstant`, `EnumConstant`, and explicit non-value outcomes). It is not an aggregate, array, tagged-union, relocation, or storage representation.
- `StaticInitializerPlan` is the typed formation-plan authority for global scalar and aggregate storage: scalar leaves, aggregates, repeated arrays, canonical Option `None` tagged storage, and noncapturing safe function relocations. The backend consumes only published plans and performs no initializer AST arithmetic.
- `StaticInitializerPlanner` is the authoritative global formation path. Scalar leaves are evaluated once by the shared typed constant evaluator, including enum variants/booleans/characters and destination conversions. Aggregate, array, tagged, and relocation formation is composed from those typed leaves; omitted fields use validated implicit-storage rules, explicit field defaults use embedded defaultability, and duplicate/unknown/non-defaultable members fail with deterministic diagnostics instead of selecting a zero recipe.
- `HirGlobalInitializer` binds declaration identity, origin, formation kind (`ImplicitStorage`, `ExplicitDefault`, `ExplicitValue`), the immutable plan, and selected callable/forwarding identity. A `StaticZeroInitializer` recipe is storage authorization only; it is never a semantic defaultability proof or invalid-member recovery value, and it is rejected for safe delegate and canonical Option storage.
- `GlobalVariableRegistrar` and `ValidationPass` use shared typed evaluation and enum resolution for declaration compatibility/validation; legacy syntax admission no longer admits enum variants inconsistently, and planning publishes no plan when diagnostics occur. `GlobalEmitter` rejects missing, extra, null, mismatched, or noncanonical plans explicitly rather than emitting zero storage.

## I3 verification evidence

Run from `D:\Programming\CvoloLang\Cvolo` on 2026-12-21 with clang available and `RunConfiguration__TestSessionTimeout=1800000`:

- `rtk dotnet build src/Cvolo.slnx -c Release --nologo -v q` — succeeded, 23 projects, 0 errors.
- `rtk dotnet test src/Cvolo.Tests -c Release --no-build --filter "FullyQualifiedName~GlobalsTests|FullyQualifiedName~DefaultFunctionParametersTests|FullyQualifiedName~CompileTimeLayoutOperatorTests|FullyQualifiedName~TypeFactsQueryTests"` — 105 passed, 0 failed, 0 skipped.
- `rtk dotnet test src/Cvolo.Tests -c Release --no-build --filter "FullyQualifiedName~ContextualDefaultTests|FullyQualifiedName~EnumsTests"` — 108 passed, 0 failed, 0 skipped.

Required named tests added in I3:

- `GlobalsTests`: `StaticPlan_CoversScalarFloatingEnumAggregateArrayTaggedAndFunctionRelocation`, `StaticPlan_ZeroRecipeIsOnlyStorageNotSemanticDefault`, `StaticPlan_RejectsMissingOrMismatchedPlanAtEmitter`, `GlobalFloatNegativeZeroPlanPreservesBits`, `GlobalEnumPlanPreservesExplicitUnderlyingValue`, `GlobalArrayTaggedFunctionPlansMatchEmission`, `GlobalAggregateOmittedFieldUsesValidatedDefault`, `GlobalAggregateDuplicateAndUnknownMembersRejected`, `GlobalNonConstantDependentInvalidMemberProducesDiagnosticWithoutPlan`, `GlobalSafeDelegateDefaultAndNullRejected`, `StaticInitializerPlanner_RejectsUnvalidatedSafeDelegateZero`, `GlobalEmitter_RejectsMissingFieldAndMismatchedPlan`.
- `DefaultFunctionParametersTests`: `SafeDelegateDefaultIsNotZeroInitializableWhileOptionalNoneIsDefaultable`.
- `CompileTimeLayoutOperatorTests`: `ValidZeroOffsetIsNotConfusedWithMissingLayoutField`.
