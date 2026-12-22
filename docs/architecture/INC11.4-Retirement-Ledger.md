# INC 11.4 G7 Retirement Ledger

This ledger records every remaining consumer of name-based/string-based generic
specialization compatibility projections after the structured `TypeIdentity` and
selected evidence migration. No listed compatibility projection is a semantic identity
or evidence authority. Semantic reuse, witness selection, package external keys, and
query invalidation use `TypeIdentity` keys from the owning `BindingContext`.

| Consumer | Authority / query used | Retained role | Remaining normalization | Retirement gate / owner | Covering tests |
| --- | --- | --- | --- | --- | --- |
| `BindingContext.GetFunctionSpecializationKey` / `RegisterFunctionSpecialization` / `TryGetFunctionSpecialization` | `TypeIdentity.Constructed` owner + ordered arguments, wrapped by `TypeIdentity.WithEvidence` for selected proofs | Sole semantic key and linkage-collision oracle for function specializations | Linkage name passed only for collision diagnostics and name index publication | Keep; owned by 11.4/11.5 | `CallableSpecializationIdentityTests`, `SpecializationStateIdentityTests`, `PackageCallableIdentityTests` |
| `TypeIdentity.TryGetExternalKey` / `TryValidateExternalKey` (Evidence and Token kinds) | Structured identity components including stable evidence tokens and package declaration keys | Package and tooling external artifact identity; schema v1 validation | Length-prefixed stable encoding only; no arena ordinals | Keep; rebuild policy D12/G-TARGET | `PackageCallableIdentityTests`, `CallableSpecializationIdentityTests`, `CaptureTests` |
| `BindingContext.GetSpecializationEvidenceKeys` / `TryGetSpecializationExternalKey` | `_functionSpecializations` TypeIdentity entries filtered by `IsEvidenceKey` and external key encoding | Producer package evidence export and tooling inspection | Sorted/deduplicated by symbol plus external key | Keep; package/tooling parity owned by 11.4 | `PackageCallableIdentityTests`, `CallableSpecializationIdentityTests`, `CaptureTests` |
| `MonomorphizationIdentity` (`MonomorphizationIdentity.cs`) | None; record of definition spelling plus comma-joined type argument names | Linkage/display spelling only; used by `PrepareGenericFunction`, `PrepareGenericExtensionMethod`, and `InstantiateDispatchFunction` to form emitted names | Generic name normalizer; never parsed as equality or evidence oracle | Retire with emitted-name migration, owner 11.5–11.8 | `MonomorphizationIdentityTests`, `SpecializationStateIdentityTests` |
| `GetEvidenceSpecializationName` (`BindingContext.ConstraintEvidence.cs`) | SHA-256 linkage suffix over stable evidence facts | Emitted-name disambiguation for evidence-specialized bodies | Stable linkage spelling only; semantic cache key is `TypeIdentity.WithEvidence` | Retire with linkage/export naming work, owner 11.5–11.8 | `CallableSpecializationIdentityTests` |
| `BindingContext.MonomorphizationStates` / `IsMonomorphizationReady` | `_monomorphizationStates` keyed by symbol identity, projected by unique linkage name | Diagnostic/compatibility lookup for clients that only hold an emitted name; ambiguous names omitted | Name grouping only; never used for body reuse | Retire after external name-only callers migrate; owner 11.5–11.8 | `SpecializationStateIdentityTests` |
| `BindingContext.MonomorphizedFunctions` | Name-indexed generated symbol publication | Emitter/HIR/MIR lookup by emitted name and collision detection; semantic reuse still uses `_functionSpecializations` | Name lookup only | Retire after emitter/overload callers consume structured callable identities; owner 11.5–11.8 | `SpecializationStateIdentityTests`, `CallableSpecializationIdentityTests`, `GenericsTests` |
| `OverloadResolver.Resolve` monomorphized-candidate filter | `MonomorphizedFunctions.TryGetValue(candidate.Name, ...)` | Prevents already generated instances from re-entering ordinary overload selection | Name lookup compatibility only | Retire with overload selection identity handoff; owner 11.5–11.8 | `GenericsTests`, `PackageCallableIdentityTests` |
| `PreparedCallableRevisions` and `PreparedPhysicalContracts` generated-name binding checks | Symbol reference equality plus `MonomorphizedFunctions` key validation | Revision invalidation/publication integrity | Name index only | Keep until revision graph consumes structured handles; owner 11.5–11.8 | `SpecializationStateIdentityTests`, `GenericsTests` |
| `FunctionEmitter` monomorphized template lookup | `MonomorphizedFunctions.TryGetValue(mangledName, ...)` with template fallback | Codegen lookup after declaration binding | Linkage name spelling | Retire with emitter callable identity migration; owner 11.5–11.8 | `GenericsTests`, `MemoryTests`, `MirOwnershipTests` |
| `QuerySubstitutedSignature` / `SignatureSubstitution` query (`BindingContext.cs`) | `SemanticQueries` cache keyed by source spelling plus ordered lookup names | Display-only field-type text in diagnostics; no semantic identity, cache duplication, or evidence role | Token substitution for presentation; structured `GenericSubstitution` owns binding | Retire after diagnostic type rendering consumes structured types; owner 11.5–11.8 | `TypeFactsQueryTests`, `GenericsTests` |
| `GenericSubstitution.GetLexicalArguments` (`BindingContext.OpenGenerics.cs`) | Structured substitution map projection to lexical names | Display/legacy parameter argument projection; binding uses owner/TypeIdentity arguments | No identity normalization | Retire with legacy projection callers; owner 11.5–11.8 | `GenericsTests`, `TypeFactsQueryTests` |
| `BindingContext.GetSpecializationEvidenceDisplay` | Structured evidence key `GetEvidenceDisplayTerms` | Tooling signature-help/evidence presentation only | Stable token/declaration names only; no arena ordinals | Keep/display-layer; owner 11.4 tooling | `SignatureHelpTests` |
| Source-stripped imported template guards (`ImportedGenericTemplateBodyUnavailable`, CVL4231) | Template unit provenance plus missing body/source | Fail-closed rejection across free, extension, interface/protocol dispatch, and generic aggregates | Diagnostic wording only | Keep; package metadata/template handoff owner 11.4 | `PackageBuildIntegrationTests`, `PackageProducerSwapAcceptanceTests` |

## Cache retirement note

The duplicate string substitution caches previously owned by individual resolution paths
are not retained; `QuerySubstitutedSignature` routes through the shared
`SemanticQueries` query input and is display-only. Structured `GenericSubstitution`
maps remain the only binding-time parameter mapping.

## Handoff boundaries

- 11.5–11.8 own emitted-name/linkage migration, overload selection identity migration,
  emitter callable identity migration, and diagnostic type rendering migration.
- 11.4 intentionally does not change package alias grammar, reflection, const/pack
  generics/CTFE, or New Era feature activation.
