param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$NoBuild,
    [switch]$IncludeTiming
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$arguments = @("test", (Join-Path $root "src\Cvolo.slnx"), "-c", $Configuration, "--nologo")
if ($NoBuild) {
    $arguments += "--no-build"
}
if (-not $IncludeTiming) {
    $arguments += @("--filter", "Category!=Timing")
}

& dotnet @arguments
exit $LASTEXITCODE
