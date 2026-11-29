# Release security checks

Security checks are independent of compiler and tooling version numbers. They do
not publish releases or merge dependency updates. The compiler release is still
triggered by an explicit `v*` tag and tooling by an explicit `tooling-*` tag.

## Repository settings

In **Settings > Security > Advanced Security** (the exact labels may vary),
enable the dependency graph, Dependabot alerts, Dependabot security updates,
and secret scanning/push protection where available. These settings are
repository-wide and are not enabled by committing a workflow file.

The checked-in Dependabot configuration starts version updates when it is on
the default branch. It proposes weekly NuGet and GitHub Actions updates.
LLVM and ANTLR dependencies are grouped separately; grouping does not guarantee
that their proposed versions are ABI compatible. Review and test them together.
There is no auto-merge. Security updates target the default branch.

The CodeQL workflow uses advanced setup. If CodeQL default setup is already
enabled, switch it off before using this workflow, rather than running both.
Review CodeQL alerts before release; a successful analysis job alone does not
mean that no alerts were found.

## Release gate

The strict NuGet audit is enabled by default for compiler and tooling releases.
It runs during source restore and each compiler RID's publish-time restore.
The standalone Security checks workflow also audits the solution before release. CodeQL runs in its own independent workflow.
Both direct and transitive packages are audited at all advisory severities.
NU1901–NU1904 are treated as errors; NU1900 and NU1905 also fail the gate
when vulnerability information cannot be obtained. A failed required restore
prevents release publication.

The ANTLR build task's transitive MSBuild utilities dependency is pinned to the centrally managed patched version (CVE-2025-55247). The audit uses NuGet.org as an explicit advisory source. It detects known
NuGet advisories, not all vulnerabilities in Cvolo, native LLVM binaries,
operating-system dependencies or external clang/linker tools. Check upstream
LLVM security advisories and review outstanding GitHub security alerts before
creating a release tag. Verify accepted dependency updates with the full CI.

## Disable or re-enable checks

Go to **Settings > Secrets and variables > Actions > Variables** and create
repository variables as needed:

| Variable | Default | Set to `false` to |
| --- | --- | --- |
| `CVOLO_RELEASE_SECURITY_GATE` | Enabled | Skip the standalone NuGet gate and disable strict audit errors in release workflows. Normal restore audit warnings may still appear. |
| `CVOLO_CODEQL_ENABLED` | Enabled | Skip the CodeQL job. |

Remove the variable or set it to `true` to re-enable the check. These switches
do not skip normal build, test, smoke-test or packaging steps. If a release
gate must be disabled exceptionally, review and document the reason before
rerunning the tagged workflow. Disable Dependabot alerts/security updates in
repository security settings; disable scheduled version-update PRs by removing
the config or setting the corresponding `open-pull-requests-limit` to `0`.

Run the strict audit locally from the repository root:

```bash
dotnet restore src/Cvolo.slnx --nologo -p:CvoloReleaseSecurityGate=true
```
