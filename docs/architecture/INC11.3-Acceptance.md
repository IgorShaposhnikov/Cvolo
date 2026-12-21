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

## I4 design record — constant query policy, consumer propagation and operation parity

- Constant operation queries remain snapshot-local. `ConstantOperationQueries` unary/binary definitions are not revision-independent, so 11.2 snapshots never reuse their results across target or declaration revisions. Within one snapshot, keys use canonical scalar values, selected type identity and value-equal `TargetContext` facts; provisional binary descriptors are evaluated directly without publication or caching, and published descriptors are required for cached binary execution.
- `TargetContext` equality and hashing are value-based over the effective target fields (triple, pointer width, data layout, architecture, platform/endianness, layout support, pointer alignment and native aggregate family), so equal independently created targets are interchangeable query keys and any effective difference remains distinct. Revision-independent storage, concrete layout and enum metadata queries retain explicit dependency evidence captured through 11.2 read capture; enum variant values, flags interpretation, shape and policy changes invalidate/recompute affected facts.
- Every scalar consumer entry point accepts and forwards external cancellation without translating `OperationCanceledException` into a semantic result: evaluator try/evaluate helpers, default argument binding/import validation, array extent evaluation, static initializer planning, layout/enum evaluation, defaultability queries, package API metadata compilation and tooling capture/restore. Budget and cycle exhaustion produce explicit `ConstantResourceLimit`/`ConstantInvalid` outcomes or diagnostics, never zero/default fallbacks. Tooling restore fails closed on unparseable external units instead of silently dropping them, and cancellation propagates out of capture discovery/restore without partial results.
- Mixed signed/unsigned and native-width constant operations use the same canonical descriptor semantics as runtime LLVM lowering. Selected operation type/signedness, operand conversions, arithmetic vs logical shifts and comparison predicates are checked at O0/O3, including `nint`/`nuint` on i686/x86_64. MIR scalar comparison emission now derives unsigned predicate selection from the canonical operation type (`MirScalarBodyEmitter.IsUnsignedIntegerComparison`), matching `ResolvedBinaryExpression.IsUnsignedIntegerComparison` and `ExpressionEmitter`; constant evaluation uses the same canonical comparison and division signedness.

## I4 verification evidence

Run from `D:\Programming\CvoloLang\Cvolo` on 2026-12-21 with clang available:

- `rtk dotnet build src/Cvolo.slnx -clp:ErrorsOnly` — succeeded, 0 errors, 281 warnings.
- `rtk dotnet test src/Cvolo.Tests/Cvolo.Tests.csproj --no-build --filter "FullyQualifiedName~NumericConversionTests|FullyQualifiedName~TypeFactsQueryTests"` — 156 passed, 0 failed, 0 skipped.
- `rtk dotnet test src/Cvolo.Tests/Cvolo.Tests.csproj --no-build --filter "FullyQualifiedName~NumericConversionTests|FullyQualifiedName~BinaryBindingIntegerEdgeTests"` — 179 passed, 0 failed, 0 skipped.
- `rtk dotnet test src/Cvolo.Tests.Tooling/Cvolo.Tests.Tooling.csproj --no-build --filter "FullyQualifiedName~CaptureTests"` — 17 passed, 0 failed, 0 skipped.

Added I4 coverage includes `TargetContextUsesEffectiveValueEquality`, `ConstantOperationQueries_DoesNotReuseAcrossTargetOrDeclarationRevision`, `ConstantOperationQueries_CanonicalReuseOnlyWhenValueAndTypeIdentityMatch`, `ConstantDependencies_RecordDefinitionTargetAndConstantReferences`, `ConstantInvalidation_OnEnumValuesFlagsShapePolicyRevision`, `ConstantConsumerEntryPointsPreserveCancellationAndResourceLimits`, `MixedSignedUnsignedConstantOperationsMatchRuntime`, `MixedNativeConstantComparisonMatchesRuntime`, `ConstantFactsReuseAcrossSnapshotsOnlyForMatchingDeclarations`, `CancellationDuringEnumMetadataReuseAbandonsDependentRoot`, `DefaultabilityBudgetAndCancellationStayExternal`, `ConstantAndRuntimeDescriptors_AgreeForMixedSignednessAndShifts`, and `CaptureAndRestore_PreserveCancellationWithoutPartialDefaults`.
