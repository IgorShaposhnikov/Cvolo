param(
    [Parameter(Mandatory = $true)][ValidateSet('win-x64','linux-x64','linux-arm64','osx-arm64')][string]$Rid,
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$OutputDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Use the exact restore graph left by the production NativeAOT publish.
# This is a NuGet dependency SBOM, not a binary scanner or an OS toolchain inventory.
$assets = Get-Content -LiteralPath 'src/Cvolo/obj/project.assets.json' -Raw | ConvertFrom-Json -AsHashtable
$targets = @($assets.targets.Keys | Where-Object { $_ -like "*/$Rid" })
if ($targets.Count -ne 1) { throw "Missing or ambiguous published restore target for $Rid." }
$expectedNative = "libLLVM.runtime.$Rid"
$nativeKeys = @($assets.targets[$targets[0]].Keys | Where-Object { $_ -like "$expectedNative/*" })
if ($nativeKeys.Count -ne 1) { throw "Missing expected native LLVM dependency for $Rid." }

$toolPath = Join-Path ([IO.Path]::GetTempPath()) ("cvolo-sbom-" + [guid]::NewGuid().ToString('N'))
try {
    dotnet tool install CycloneDX --tool-path $toolPath --version 6.3.2
    if ($LASTEXITCODE -ne 0) { throw 'Failed to install pinned CycloneDX tool.' }
    $tool = Join-Path $toolPath $(if ($IsWindows) { 'dotnet-CycloneDX.exe' } else { 'dotnet-CycloneDX' })
    $name = "cvolo-compiler-$Version-$Rid.cdx.json"
    & $tool 'src/Cvolo/Cvolo.csproj' --recursive --disable-package-restore --runtime $Rid --output $OutputDir --filename $name --output-format Json --spec-version 1.6 --set-name "Cvolo compiler ($Rid)" --set-version $Version
    if ($LASTEXITCODE -ne 0) { throw 'CycloneDX generation failed.' }
    $bom = Get-Content -LiteralPath (Join-Path $OutputDir $name) -Raw | ConvertFrom-Json
    if ($bom.bomFormat -ne 'CycloneDX' -or @($bom.components).Count -eq 0) { throw 'Invalid or empty CycloneDX SBOM.' }
    $nativeVersion = ($nativeKeys[0] -split '/', 2)[1]
    if (@($bom.components | Where-Object { $_.name -eq $expectedNative -and $_.version -eq $nativeVersion }).Count -eq 0) {
        throw "SBOM omitted $expectedNative $nativeVersion."
    }
}
finally {
    Remove-Item -LiteralPath $toolPath -Recurse -Force -ErrorAction SilentlyContinue
}
