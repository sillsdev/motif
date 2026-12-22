Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifTestRunPlan.psm1') -Force

function Assert-Requirements {
    param(
        [string[]] $Projects,
        [string] $Filter,
        [bool] $ExpectedPortable,
        [switch] $All,
        [switch] $System
    )

    $requirements = Get-MotifTestArtifactRequirements -All:$All -System:$System `
        -SelectedProjects $Projects -Filter $Filter
    if ($requirements.PortableWorkerPackage -ne $ExpectedPortable) {
        throw "Unexpected artifact requirements for projects '$($Projects -join ',')' and filter '$Filter'."
    }
}

Assert-Requirements @('SIL.Motif.Tests.Cli') '' $false
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~HelpCatalogTests' $false
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~PortableWorkerPackageTests' $false
Assert-Requirements @('SIL.Motif.Tests.Cli') '' $true -All
Assert-Requirements @('SIL.Motif.Tests.Cli') 'Trait=System' $true -System

Assert-Requirements @('SIL.Motif.Tests.Cli') '' $true -System
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~PortableWorkerPackageTests' $true -All
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~PortableWorkerPackageTests' $true -System
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~HelpCatalogTests' $false -All
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~HelpCatalogTests' $false -System
Assert-Requirements @('SIL.Motif.Tests.Cli') 'Name~PortablePackage' $true -All
Assert-Requirements @('SIL.Motif.Tests.Cli') 'Name~PortablePackage' $false

# A developer run leaves the package test to CI unless -Filter names it.
function Assert-LeftToCi {
    param([bool] $Selected, [string] $Filter, [string] $CiVariable, [bool] $Expected)
    if ((Test-MotifPortablePackageLeftToCi -Selected $Selected -Filter $Filter -CiVariable $CiVariable) -ne $Expected) {
        throw "Unexpected package choice for selected '$Selected', filter '$Filter' and CI '$CiVariable'."
    }
}
Assert-LeftToCi $true '' '' $true
Assert-LeftToCi $true 'Name~PortablePackage' '' $true
Assert-LeftToCi $true 'FullyQualifiedName~PortableWorkerPackageTests' '' $false
Assert-LeftToCi $true '' 'true' $false
Assert-LeftToCi $true '' '1' $false
Assert-LeftToCi $false '' '' $false

# Get-MotifClassShard matches ShardedTestFramework.Assign: heaviest first, ordinal tie-break, lightest shard.
$weights = @{ 'Z' = 10; 'A' = 10; 'M' = 5; 'b' = 1 }
$classes = @('b', 'Z', 'A', 'M', 'Unknown', 'Z')
# Heaviest-first with ordinal ties: A(0), Z(1), M(0), Unknown(1), b(1).
$expectedShards = @{ 'A' = 0; 'Z' = 1; 'M' = 0; 'Unknown' = 1; 'b' = 1 }
foreach ($entry in $expectedShards.GetEnumerator()) {
    $actual = Get-MotifClassShard -ClassNames $classes -TargetClass $entry.Key -ShardCount 2 -Weights $weights
    if ($actual -ne $entry.Value) {
        throw "Get-MotifClassShard('$($entry.Key)') returned $actual, expected $($entry.Value)."
    }
}
if ((Get-MotifClassShard -ClassNames $classes -TargetClass 'Missing' -ShardCount 2 -Weights $weights) -ne -1) {
    throw 'Get-MotifClassShard did not return -1 for a missing class.'
}
if ((Get-MotifClassShard -ClassNames $classes -TargetClass 'A' -ShardCount 1 -Weights $weights) -ne 0) {
    throw 'Get-MotifClassShard did not return 0 for a single shard.'
}

Write-Host 'Test artifact selection checks passed.' -ForegroundColor Green
