# INC 11.4 D03/D04 Design Record

## D03 — Explicit specialization migration

### Historical trace and inventory

Before the INC 11.4 migration, a source declaration of the form `int Read<int>(int value, int offset = 2)` was parsed as a separate explicit specialization override for the generic template `int Read<T>(T value, int offset = 2)`. The old executable fixture `src/Cvolo.Tests/TestCases/DefaultFunctionParameters/ExplicitGenericSpecializationDefaults.cvl` produced `12:15` for calls `Read<int>(10)` and `Read<int>(10, 5)`: the explicit specialization's ordinary declaration owned `offset = 2`, overriding generic declaration defaults.

Affected historical paths:

- Parser/declaration registration: `AntlrSyntaxParser.BuildFunctionDeclarationCore` accepted a generic parameter list rendered as concrete type arguments and registered the separate explicit-specialization declaration.
- Lookup: generic call resolution consulted the explicit-specialization table before the generic template.
- Binding/export: the explicit-specialization declaration was materialized and exported as an independent source declaration while internal concrete monomorphization remained the mechanism for ordinary generic calls.

Legacy identifiers `_explicitFunctionSpecializations`, `RegisterExplicitFunctionSpecialization`, and `BindExplicitFunctionSpecializations` were removed during the migration.

### Approved old/new delta

- Ordinary overload declarations and generic declarations remain independent candidates; a generic declaration never inherits defaults from an ordinary declaration.
- Explicit generic arguments select eligible generic declarations. The historical source override form is rejected with **CVL4230** (`SourceGenericSpecializationNotSupported`) by `AntlrSyntaxParser.BuildFunctionDeclarationCore`; parser recovery continues for following declarations.
- The historical fixture is retained as a migration fixture with the documented old trace (`12:15`). Its new expected behavior is the stable CVL4230 diagnostic, covered by `DefaultFunctionParametersTests.InvalidDefaultDeclarations_ProduceStableDiagnostics`.
- Equivalent behavior is covered by independent declarations (`IndependentGenericOverloadDefaults`) and selected-declaration defaults (`GenericAndRanking`), both preserving ordinary and generic defaults independently.
- Internal concrete specialization/monomorphization remains the implementation mechanism for valid generic declarations; no replacement source grammar is introduced.
- Package and tooling syntax paths use the same parser and therefore report the same CVL4230 diagnostic; tooling recovery is covered by `GenericCallValidationTests`.

## D04 — Definition environment and use-site witness selection

### Model

`ConstraintEvidence` carries distinct identity fields:

- `EnvironmentKey`: the environment in which declaration-bound names and selected witness/member facts were resolved. Producer-defined signatures, private helpers, defaults, and constraints resolve in the declaration/definition environment reconstructed from the producer unit and private closure.
- `UseSiteEnvironmentKey`: the caller/use-site resolution environment when an existing language rule permits use-site witness selection (for example structural protocol/interface dispatch evidence). Caller imports or aliases alone never change producer-internal lookup.
- `ProofOrigin` plus `ConstraintDependency` records: selected implementations, positive/negative lookup keys, resolution environment, and transitive dependencies.

The effective specialization key includes canonical requirement identity, selected witness/implementation identities, and nested evidence only where those facts change selected implementation. Irrelevant imports do not alter the key; different selected witnesses or replaced implementations do.

### Evidence and regression closure

- `ProtocolsTests.ForwardedEvidenceRetainsEnvironmentAndDependencies` proves distinct use-site witnesses produce distinct environment/implementation dependency keys while retaining exact requirement signatures.
- `ProtocolsTests.TransitiveImplementationRevisionInvalidatesEvidence` replaces a selected implementation and proves the resulting specialization key changes.
- `ProtocolsTests.GenericConstraintAmbiguity` and `ConstraintVisibilityInvalidation` prove ambiguity and visibility removal never satisfy a constraint.
- `InterfacesTests.InterfaceConstraintVisibilityMismatchNeverSatisfies` and `InterfaceEvidenceSelectedMemberIdentityChangesProof` cover nominal interface visibility and selected-member identity invalidation.
- `ProducerPrivateClosureTests.PackageTemplatePrivateClosure` proves source-backed generic templates retain producer-private helpers/enums in template source so consumer imports cannot alter definition-scope lookup.
- Tooling parser recovery and package template closure tests pin source/package/tooling parity; stale/mixed metadata rejection remains covered by the packaging metadata validation and template-source fail-closed paths.
