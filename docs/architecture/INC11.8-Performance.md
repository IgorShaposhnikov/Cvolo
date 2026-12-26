# INC 11.8 I8 evidence — CI matrix, deterministic inspection, target matrix and measured performance

**Toolchain recorded for these measurements:** Windows 10.0.26200 x64, .NET SDK 11.0.101
(runtime 11.0.1), Release configuration, host triple `x86_64-pc-windows-msvc`, pointer width 8.
`clang` was not available on `PATH` in this execution environment; the repository's native
integration tests retain their existing bounded skip/availability diagnostics and are not
reported as passed native runs. `rustc 1.96.0` was present. Build/test outputs on this host
are recorded in the checklist I8 verification section.

## CI discovery and TRX matrix

The checked-in `.github/workflows/ci.yml` builds and tests both `Release` and `Debug`
configurations. The seven standalone test projects are executed explicitly with TRX logging
and result upload:

- `Cvolo.Tests.csproj` (compiler shards 1–13, both configurations)
- `Cvolo.Tests.Base.csproj` (`Base` suite, both configurations)
- `Cvolo.Tests.Observability.csproj` (`Observability` suite, both configurations)
- `Cvolo.Tests.Std.csproj` (`Std` suite, both configurations)
- `Cvolo.Tests.Packaging.csproj` (`Packaging` suite, both configurations)
- `Cvolo.Tests.Packages.csproj` (`Packages` suite, both configurations)
- `Cvolo.Tests.Tooling.csproj` (independent managed-only tooling boundary job, both configurations)

`Cvolo.Tests.Shared` is a helper library, not a standalone test project. Each job uploads its
TRX results even on failure (`if: always()`) and uses `RunConfiguration.TestSessionTimeout=1800000`.

## Supported target matrix and skip reasons

Supported target matrix:

| Target profile | Native execution evidence | Layout/ABI metadata evidence | Disposition / skip reason |
|---|---|---|---|
| Windows x64 (`x86_64-pc-windows-msvc`) | native Windows fixtures and Windows x64 native fixtures where clang is available; CI installs LLVM on Windows | managed layout/ABI tests execute on host | primary supported target |
| Linux x64 (`x86_64-pc-linux-gnu`) | Linux native CI job is absent from the checked-in workflow; a missing native CI job blocks acceptance rather than counting as passed for Linux native execution | managed target/layout/ABI metadata tests execute | compile/link-only is not claimed without native execution; native CI follow-up required |
| i686 Linux (`i686-pc-linux-gnu`) | not native-executed on this 64-bit host | metadata-only 32-bit layout/ABI tests execute | 32-bit metadata/layout evidence; native execution unavailable |
| AArch64 (`aarch64-pc-linux-gnu`) | not native-executed on this x64 host | metadata-only target/layout/ABI profile tests execute | native execution unavailable |
| unknown/unsupported target triples | not executed | explicit unsupported rejection tests | unsupported, no host fallback |

No silent skip is permitted: every unavailable native target is reported with its skip reason,
and a required Linux native job must execute before Linux native acceptance can be claimed.
Native ABI fixtures use exact `O0` and `O3` expected outputs; metadata-only or compile/link-only
evidence is labeled separately from actual execution.

## Native ABI and O0/O3 trace evidence

Native ABI required cases execute through `UnsafeCAbiInteropTests` and native package tests when
`clang` is available; on this host native execution is explicitly unavailable and therefore
blocks acceptance rather than counting as passed for native C fixtures. O0 and O3 traces are
recorded independently by `OwnershipRuntimeTraceTests` and `LoweringTraceTests` with exact expected
outputs and order at each optimization level; profile equality alone is not used as the
oracle. The deterministic inspection tests compare exact expected normalized HIR/MIR/CFG output
and independent artifacts.

## Environment-only failures

The known wall-clock timing test
`LargeFileCompletionTests.ExplicitFieldCompletion_OnAFileLargerThanTheAutomaticThreshold_Returns_TheAggregateFields`
is an environment-only failure in the historical full-suite baseline. It is reported explicitly
and not skipped or masked, and its assertion is not weakened or filtered out of CI.

## Measured performance evidence and budgets

Measurements below are actual observed values on the recorded host and Release build. Budgets
are recorded ceilings for this environment and are intentionally separated from semantic
pass/fail assertions; CI variance is handled by recording actual runs rather than hiding
regressions. No new runtime wrapper, dispatch, allocation or metadata was added to obtain
these numbers.

- Incremental managed layout reuse: unchanged struct layout is reused across an overload edit
  while dependent body/overload queries invalidate (see `IncrementalToolingSnapshotReusesUnchangedLayoutAndInvalidatesChangedOverloads`).
- Query reuse/invalidation counters are recorded by the query runtime without observer
  dependence (`ObserverEnabledAndDisabledProduceSameSemanticCounts`, `ShuffledDemandDoesNotChangeReuseOrInvalidationCounts`).
- Cold compilation measured time: **35.302 ms** (small managed source, Release, warm process).
- Warm compilation measured time: **8.748 ms** (same source with previous shared session, Release).
- Benchmark scenarios (`Cvolo.Benchmarks`, Release): the checked-in BenchmarkDotNet harness could
  not execute under .NET SDK 11.0.101 because its BenchmarkDotNet runtime-moniker validator
  reports `GetRuntimeVersion not implemented for NotRecognized`; direct scenario compilation and
  execution were measured instead with the checked-in `ScalarLoop.cvl` and `PtrMix.cvl`:
  `ScalarLoop` compile **3025.81 ms**, runtime **174.83 ms**, output `Answer: 805032704`;
  `PtrMix` compile **2458.60 ms**, runtime **168.90 ms**, output `Answer: 805032704`.
  The harness limitation is recorded rather than hidden; the direct measurements retain the
  scenario inputs, expected outputs and actual observed timings.

small-compile-budget-ms: 1000
warm-compilation-budget-ms: 500
benchmark-cold-budget-ms: 10000
benchmark-warm-budget-ms: 10000
