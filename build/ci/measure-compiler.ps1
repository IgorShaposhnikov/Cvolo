# Measure complete clean CLI compilations, independently of generated-program runtime.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$compiler = (Resolve-Path (Join-Path $root 'src/Cvolo/bin/Release/net10.0/Cvolo.exe')).Path
$out = Join-Path $root 'artifacts/performance'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$source = Join-Path $root 'src/Cvolo.Benchmarks/Scenarios/ScalarLoop/ScalarLoop.cvl'
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("cvolo-perf-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot | Out-Null
$results = @()
try {
    foreach ($opt in @('O0', 'O3')) {
        # The first invocation warms the host filesystem and is excluded from timings.
        foreach ($iteration in 0..5) {
            $dir = Join-Path $tempRoot "$opt-$iteration"
            New-Item -ItemType Directory -Path $dir | Out-Null
            $inputFile = Join-Path $dir 'ScalarLoop.cvl'
            Copy-Item -LiteralPath $source -Destination $inputFile
            Push-Location $dir
            try {
                $timer = [Diagnostics.Stopwatch]::StartNew()
                $log = & $compiler build $inputFile -O $opt 2>&1
                $exitCode = $LASTEXITCODE
                $timer.Stop()
                $log | Set-Content -LiteralPath (Join-Path $out "$opt-$iteration.log")
                if ($exitCode -ne 0) { throw "Compiler exited with $exitCode for $opt." }
                $program = Join-Path $dir 'bin/Debug/ScalarLoop.exe'
                if (-not (Test-Path -LiteralPath $program -PathType Leaf)) { throw "Missing output for $opt." }
                $answer = (& $program | Out-String).Trim()
                if ($LASTEXITCODE -ne 0 -or $answer -notmatch 'Answer:\s*805032704\b') {
                    throw "Incorrect generated program result for ${opt}: $answer"
                }
                if ($iteration -gt 0) {
                    $results += [pscustomobject]@{
                        Optimization = $opt
                        Iteration = $iteration
                        ElapsedMilliseconds = $timer.Elapsed.TotalMilliseconds
                        BinaryBytes = (Get-Item -LiteralPath $program).Length
                    }
                }
            }
            finally { Pop-Location }
        }
    }
    $results | Export-Csv -LiteralPath (Join-Path $out 'compiler-timings.csv') -NoTypeInformation
    $summary = @('## Clean CLI compilation baseline', '', 'Wall-clock time includes process startup, frontend, LLVM and linking. Hosted-runner timings are informational.', '', '| Optimization | Median ms | Binary bytes |', '| --- | ---: | ---: |')
    foreach ($opt in @('O0', 'O3')) {
        $samples = @($results | Where-Object Optimization -eq $opt | Sort-Object ElapsedMilliseconds)
        $summary += "| $opt | $('{0:F2}' -f $samples[2].ElapsedMilliseconds) | $($samples[2].BinaryBytes) |"
    }
    $summary | Set-Content -LiteralPath (Join-Path $out 'summary.md')
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
}
finally {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}
