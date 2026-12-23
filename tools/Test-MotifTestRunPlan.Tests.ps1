Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifTestRunPlan.psm1') -Force

function Assert-Requirements {
    param(
        [string[]] $Projects,
        [string] $Filter,
        [bool] $ExpectedPortable,
        [bool] $ExpectedLeftOut,
        [switch] $All,
        [switch] $System
    )

    $requirements = Get-MotifTestArtifactRequirements -All:$All -System:$System `
        -SelectedProjects $Projects -Filter $Filter
    if ($requirements.PortableWorkerPackage -ne $ExpectedPortable -or
        $requirements.PortablePackageLeftOut -ne $ExpectedLeftOut) {
        throw "Unexpected artifact requirements for projects '$($Projects -join ',')' and filter '$Filter'."
    }
}

# Only a filter that names the package test builds the package; the package workflow runs it otherwise.
Assert-Requirements @('SIL.Motif.Tests.Cli') '' $false $false
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~PortableWorkerPackageTests' $false $false
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~PortableWorkerPackageTests' $true $false -All
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~PortableWorkerPackageTests' $true $false -System
Assert-Requirements @('SIL.Motif.Tests.Cli') '' $false $true -All
Assert-Requirements @('SIL.Motif.Tests.Cli') 'Trait=System' $false $true -System
Assert-Requirements @('SIL.Motif.Tests.Cli') 'Name~PortablePackage' $false $true -All
Assert-Requirements @('SIL.Motif.Tests.Cli') 'FullyQualifiedName~HelpCatalogTests' $false $false -All
Assert-Requirements @('SIL.Motif.Tests.Worker') '' $false $false -All

Write-Host 'Test artifact selection checks passed.' -ForegroundColor Green
