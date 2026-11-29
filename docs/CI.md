# CI checks

CI is split into independent workflows. The normal Windows compiler and tooling
tests remain mandatory. Additional checks can be turned off via repository
Actions variables (set the value to `false`; unset or `true` enables the check).

| Variable | Check |
| --- | --- |
| CVOLO_CROSS_PLATFORM_ENABLED | Linux x64 on pushes/PRs, Linux ARM64 and macOS ARM64 on nightly/manual runs and integration branches |
| CVOLO_COVERAGE_ENABLED | Managed coverage per test project, weekly/manual and development branch pushes |
| CVOLO_PERFORMANCE_ENABLED | Weekly/manual and integration-branch performance baseline |
| CVOLO_SBOM_ENABLED | RID-specific compiler NuGet dependency SBOM |
| CVOLO_ATTESTATION_ENABLED | Signed compiler archive provenance and SBOM attestations |

See [release security](RELEASE_SECURITY.md) for audit and CodeQL switches.

The compiler release workflow can be rehearsed without publishing on
`ci/release-provenance`, `ci/integration` and manual dispatches.
A GitHub Release is created only for an explicit version-tag push matching the
canonical project version. Rehearsals build and smoke-test all four RIDs, but
only upload workflow artifacts. Tooling releases retain their separate tag
workflow.

SBOM generation uses the pinned CycloneDX .NET tool against the existing
NativeAOT restore graph rather than doing another restore. Its scope is the
NuGet dependency graph, including the RID's LLVM package; it is not proof that
all dependencies are embedded in the final binary or a complete native
dependency inventory. External clang/linker/OS components must be reviewed
separately. The release checksum list includes the archive, manifest and SBOM.
Artifact attestations identify the producing workflow, source revision and
archive digest. Verify an archive with:
```sh
gh attestation verify cvolo-compiler-VERSION-RID.zip --repo IgorShaposhnikov/Cvolo
```

Coverage is per test host and excludes child compiler processes and generated
native code. No coverage threshold is enforced until a baseline is measured.
Performance collects clean CLI build wall time and binary size separately from
existing BenchmarkDotNet generated-program execution measurements (including
process launch). These are observations, not stable hard performance gates on
shared hosted runners. Compare only compatible runners, toolchains and inputs.

Release packaging already normalizes archive timestamps and order, but neither
deterministic .NET builds nor archive hashes prove bit-for-bit reproducibility
across machines. Full reproducibility needs pinned SDK/native toolchain and
dependency locks plus independent rebuild comparison; it is not claimed here.
