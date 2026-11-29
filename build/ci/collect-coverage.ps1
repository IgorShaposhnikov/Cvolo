# Collect independent reports to avoid conflating coverage of separate test hosts.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Join-Path $PSScriptRoot '../..'
$out = Join-Path $root 'artifacts/coverage'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$projects = @(
    'Cvolo.Tests',
    'Cvolo.Tests.Base',
    'Cvolo.Tests.Std',
    'Cvolo.Tests.Packaging',
    'Cvolo.Tests.Packages',
    'Cvolo.Tests.Observability',
    'Cvolo.Tests.Tooling'
)
$failed = $false
$lines = @(
    '## Managed code coverage by test suite',
    '',
    'Coverage is measured in the instrumented .NET test host; child compiler processes and generated native code are not included.',
    '',
    '| Suite | Line coverage | Branch coverage |',
    '| --- | ---: | ---: |'
)
foreach ($project in $projects) {
    $results = Join-Path $out $project
    dotnet test (Join-Path $root "src/$project/$project.csproj") -c Release --no-build --nologo --logger trx --collect 'XPlat Code Coverage' --results-directory $results -- RunConfiguration.TestSessionTimeout=1800000
    if ($LASTEXITCODE -ne 0) { $failed = $true }
    $reports = @(Get-ChildItem -LiteralPath $results -Filter coverage.cobertura.xml -File -Recurse -ErrorAction SilentlyContinue)
    if ($reports.Count -ne 1) {
        $failed = $true
        $lines += "| $project | missing or ambiguous report | - |"
        continue
    }
    [xml]$report = Get-Content -LiteralPath $reports[0].FullName -Raw
    $line = [double]::Parse($report.coverage.'line-rate', [Globalization.CultureInfo]::InvariantCulture)
    $branch = [double]::Parse($report.coverage.'branch-rate', [Globalization.CultureInfo]::InvariantCulture)
    $lines += "| $project | $('{0:P1}' -f $line) | $('{0:P1}' -f $branch) |"
}
$lines | Set-Content -LiteralPath (Join-Path $out 'summary.md')
if ($env:GITHUB_STEP_SUMMARY) { $lines | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
if ($failed) { throw 'A test suite failed or did not produce coverage.' }
