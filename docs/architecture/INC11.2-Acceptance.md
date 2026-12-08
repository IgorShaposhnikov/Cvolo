# INC 11.2 — acceptance evidence

Authority: INC 11.2 v0.5.0 §§8, 15, 16.1, 19, 20.5; Work Package 11.2. This report distinguishes executed results from source inspection. It is not a final closure certificate.

## Executed baseline

Exact SHA: `6a37d4a1ed8e8e7ea86328142f610772e01b5dfe`, GitHub Actions run [48119128492](https://github.com/IgorShaposhnikov/Cvolo/actions/runs/48119128492), Windows, .NET 10, Release.

| Suite | Passed | Failed | Skipped |
|---|---:|---:|---:|
| Cvolo.Tests | 1793 | 0 | 0 |
| Cvolo.Tests.Std | 11 | 0 | 0 |
| Cvolo.Tests.Packaging | 293 | 0 | 0 |
| Cvolo.Tests.Packages | 69 | 0 | 0 |
| Cvolo.Tests.Tooling | 1173 | 0 | 0 |
| Total | 3339 | 0 | 0 |

Latest inspected SHA `d54f522c6e70041f91aea7e356defff346158378`: run 48121092302, both jobs failed during compilation (six missing BodyBindingMode namespace diagnostics in SnapshotTests). This patch adds the missing import. No tests executed at that failed SHA. The later effect/body/static-state changes must pass a new build and test run; the earlier green baseline is not transferable.

## Acceptance matrix

| Criterion | Existing evidence / remaining limitation |
|---|---|
| Q1 | QueryRuntimeTests: typed family identity, hash collisions, concurrent publication, cached errors and diagnostic ownership. |
| Q2 | GlobalLookupQueryTests, OverloadQueryTests, SnapshotTests: negative lookups, added/removed overloads and nominal types, defaults and serialized producer replacement. Full installed archive replacement and imported extension/evidence coverage not certified by these tests. |
| Q3 | TypeLayoutViewTests: real body edit reuse, field/target edit, warm/cold/uncached parity; package target-slice integration. |
| Q4 | QueryRuntimeTests and SnapshotTests: nested cancellation, validation cancellation, retry after fault, old/new revisions, busy ancestors, retained lifetime. Latest body/visibility changes need fresh CI. |
| Q5 | Existing identity, layout, alias and generic tests; bounded resource and validation-cycle oracles. Full future typed constant and generic expansion domains belong to 11.3/11.4. |
| Q6 | Runtime dependency replacement and abandoned validation, collision/order tests; actual workspace reattachment and diagnostic repair. |
| Q7 | Managed Tooling boundary CI, observed actual reuse, query observer failure tests; per-context locks. |
| Q8 | Existing producer/consumer ledger and finite Binder/flow/effect query publication. Arbitrary BindBody, transitive implementation-specific guarantees and normalized/verified graph integration are not established; downstream work must consume exact graph and proof dependencies under 11.5–11.8. Performance measurements pending. |

## Reproduce

Run from repository root with .NET 10 and the existing native toolchain requirements. Use the exact SHA under review.

```powershell
dotnet restore src/Cvolo.slnx --nologo
dotnet build src/Cvolo.slnx -c Release --no-restore --nologo
$projects = @("Cvolo.Tests", "Cvolo.Tests.Std", "Cvolo.Tests.Packaging", "Cvolo.Tests.Packages", "Cvolo.Tests.Tooling", "Cvolo.Tests.Observability", "Cvolo.Tests.Base")
foreach ($project in $projects) {
    dotnet test "src/$project/$project.csproj" -c Release --no-build --nologo -- RunConfiguration.TestSessionTimeout=1800000
    if ($LASTEXITCODE -ne 0) { throw "Failed: $project" }
}
dotnet test src/Cvolo.Tests.Tooling/Cvolo.Tests.Tooling.csproj -c Release --no-build --filter FullyQualifiedName~SemanticQueryMeasurementTests --logger "console;verbosity=detailed"
```

The new measurement scenario uses six live workspace revisions, sixteen independent functions, body-only edits and a final physical field edit in each cache mode. It reports actual query computations, hits, reuses, entries, evictions, layout computations/reuses, elapsed time, current-thread allocation and approximate managed heap delta. It asserts semantic parity and positive warm layout reuse; timing and heap values are descriptive and must not be used as hard pass/fail thresholds. Measurements include managed workspace overhead, not a precise per-query retained-byte attribution. Run repeated isolated processes for stable comparisons. No measurement numbers are available yet.

The two missing test suites (Base and Observability) are included in the reproduction instructions because the existing push workflow does not run them. No local .NET SDK is available in the editing environment. Closure remains pending fresh full test and measurement evidence plus disposition of the explicit normative gaps; do not interpret the matrix as eight passed gates.
