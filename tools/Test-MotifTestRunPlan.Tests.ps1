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

Write-Host 'Test artifact selection checks passed.' -ForegroundColor Green
