param(
    [Parameter(Mandatory)]
    [ValidateRange(1, 13)]
    [int]$Shard,

    [ValidateSet("full", "architecture")]
    [string]$Mode = "full"
)

$ErrorActionPreference = "Stop"
$groups = Get-Content (Join-Path $PSScriptRoot "../compiler-shards.json") -Raw | ConvertFrom-Json -AsHashtable
$expected = @("1", "2", "3", "4", "5", "6", "7", "11")
if ($groups.Count -ne $expected.Count -or @($expected | Where-Object { -not $groups.Contains($_) }).Count -ne 0) {
    throw "Expected compiler class groups 1 through 7 and 11."
}

$classes = @($groups.Values | ForEach-Object { $_ })
if ($classes.Count -ne @($classes | Sort-Object -Unique).Count) {
    throw "Compiler shard class assignments overlap."
}

# Partition the expensive theories without dropping the rest of their classes.
$memory = "Cvolo.Tests.HeapBackingTransferPlanTests"
$ownershipFamily = "Cvolo.Tests.OwnershipMovePaths"
$ownershipClasses = @($groups["11"])
if ($memory -notin $groups["1"] -or $ownershipClasses.Count -eq 0) {
    throw "Expected dedicated Memory and Ownership class assignments."
}
foreach ($ownershipClass in $ownershipClasses) {
    if (-not $ownershipClass.StartsWith($ownershipFamily, [System.StringComparison]::Ordinal)) {
        throw "Unexpected class in group 11: $ownershipClass."
    }
}
foreach ($candidate in $classes) {
    if ($candidate.StartsWith($ownershipFamily, [System.StringComparison]::Ordinal) -and $candidate -notin $ownershipClasses) {
        throw "Ownership class is missing from group 11: $candidate."
    }
}

$tagged = "TaggedHeapReturnDischargesUnrelatedOwners"
$ownershipHeavy = @(
    "Ownership_Replacement_Does_Not_Change_Between_Optimization_Levels"
    "Ownership_Violations_Are_Rejected"
)
$ownershipReplacement = @(
    "Ownership_Replacement_E2E_Output"
)
$ownershipMethods = $ownershipHeavy + $ownershipReplacement

switch ($Shard) {
    8 {
        # Complement includes every new class without an explicit assignment.
        $filter = ($classes | ForEach-Object { "FullyQualifiedName!~$_." }) -join "&"
    }
    9 {
        $filter = "FullyQualifiedName~$tagged&DisplayName~-O0"
    }
    10 {
        # Complement of the O0 cases also includes any future optimization values.
        $filter = "FullyQualifiedName~$tagged&DisplayName!~-O0"
    }
    12 {
        $filter = ($ownershipHeavy | ForEach-Object { "FullyQualifiedName~$_" }) -join "|"
    }
    13 {
        $filter = ($ownershipReplacement | ForEach-Object { "FullyQualifiedName~$_" }) -join "|"
    }
    default {
        $filter = ($groups[[string]$Shard] | ForEach-Object { "FullyQualifiedName~$_." }) -join "|"
        if ($Shard -eq 1) {
            $filter = "($filter)&FullyQualifiedName!~$tagged"
        }
        elseif ($Shard -eq 11) {
            $excluded = ($ownershipMethods | ForEach-Object { "FullyQualifiedName!~$_" }) -join "&"
            $filter = "($filter)&$excluded"
        }
    }
}

if ($Mode -eq "architecture") {
    # Explicit focused mode only. Push and PR runs always use the full matrix.
    $focus = @(
        "Cvolo.Tests.HIR."
        "Cvolo.Tests.MIR."
        "Cvolo.Tests.Queries."
        "Cvolo.Tests.Generics."
        "Cvolo.Tests.HeapBacking"
        "Cvolo.Tests.HeapReturn"
        "Cvolo.Tests.Memory"
        "Cvolo.Tests.OwnershipMovePaths"
        "Cvolo.Tests.ProvenanceTests."
        "Cvolo.Tests.OptionalChaining"
        "Cvolo.Tests.NumericConversion"
        "Cvolo.Tests.BorrowLivenessHardeningTests."
        "Cvolo.Tests.CopyMoveTests."
        "Cvolo.Tests.ForEach"
        "Cvolo.Tests.Defer"
        "Cvolo.Tests.FinallyTests."
        "Cvolo.Tests.TryCatch"
        "Cvolo.Tests.DelegateTests."
        "Cvolo.Tests.FFITests."
        "Cvolo.Tests.UnsafeCAbi"
        "Cvolo.Tests.NpoTests."
        "Cvolo.Tests.LifecycleTests."
        "Cvolo.Tests.GlobalsTests."
        "Cvolo.Tests.UnionLayoutTests."
        "Cvolo.Tests.Generics"
        "Cvolo.Tests.PackageCallableIdentityTests."
        "Cvolo.Tests.CompilerHarnessTests."
        "Cvolo.Tests.ConstantExpressionTests."
    )
    $focused = ($focus | ForEach-Object { "FullyQualifiedName~$_" }) -join "|"
    $filter = "($filter)&($focused)"
}

$filter
