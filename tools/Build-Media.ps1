[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug',
    [string[]] $Only = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$configurationRoot = Join-Path $repositoryRoot (Join-Path 'bin' $Configuration)
$mediaRoot = Join-Path $configurationRoot 'media'
$helpExport = Join-Path $mediaRoot 'help-export.json'
$siteRoot = Join-Path $repositoryRoot 'site'
$stepNames = @('build', 'samples', 'help', 'media-test', 'pitch', 'site')

New-Item -ItemType Directory -Path $mediaRoot -Force | Out-Null
$selectedSteps = [System.Collections.Generic.List[string]]::new()
foreach ($item in $Only) {
    foreach ($name in $item.Split(',', [System.StringSplitOptions]::RemoveEmptyEntries)) {
        $step = $name.Trim().ToLowerInvariant()
        if ($step -notin $stepNames) {
            throw "Unknown media step '$step'. Choose from: $($stepNames -join ', ')."
        }
        if (-not $selectedSteps.Contains($step)) {
            $selectedSteps.Add($step)
        }
    }
}

function Invoke-Native {
    param([string] $File, [string[]] $Arguments)

    $command = $File
    # Only Windows runs npm through its npm.cmd shim.
    $onWindows = $PSVersionTable.PSVersion.Major -lt 6 -or $IsWindows
    if ($File -eq 'npm' -and $onWindows) {
        $windowsShim = Get-Command 'npm.cmd' -CommandType Application -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($windowsShim) {
            $command = $windowsShim.Source
        }
    }
    & $command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command '$File $($Arguments -join ' ')' exited with code $LASTEXITCODE."
    }
}

function Invoke-MediaTest {
    param([string] $Project, [string] $Filter)

    Invoke-Native 'pwsh' @(
        '-NoProfile', '-File', (Join-Path $repositoryRoot 'test.ps1'), `
        '-Configuration', $Configuration, '-SkipBuild', '-All', '-Project', $Project, '-Filter', $Filter
    )
}

function Invoke-MediaStep {
    param([string] $Step)

    Write-Host "`n==> Build-Media: $Step" -ForegroundColor Cyan
    switch ($Step) {
        'build' {
            $env:MSBUILDDISABLENODEREUSE = '1'
            $env:UseSharedCompilation = 'false'
            $env:MOTIF_NO_COMPILER_SERVER = '1'
            & (Join-Path $repositoryRoot 'build.ps1') -Configuration $Configuration
            if (-not $? -or $LASTEXITCODE -ne 0) {
                throw "./build.ps1 failed for $Configuration."
            }
        }
        'samples' {
            & (Join-Path $repositoryRoot 'tools/Build-Samples.ps1') -Configuration $Configuration
            if (-not $?) { throw 'Build-Samples.ps1 failed.' }
        }
        'help' {
            $motif = Join-Path $configurationRoot 'motif.exe'
            if (-not (Test-Path -LiteralPath $motif -PathType Leaf)) {
                $motif = Join-Path $configurationRoot 'motif'
            }
            if (-not (Test-Path -LiteralPath $motif -PathType Leaf)) {
                throw "Motif CLI was not found under '$configurationRoot'."
            }
            $json = & $motif help --all --json
            if ($LASTEXITCODE -ne 0) { throw "Help export failed with exit code $LASTEXITCODE." }
            [System.IO.File]::WriteAllText($helpExport, ($json -join "`n"), [System.Text.UTF8Encoding]::new($false))
        }
        'media-test' {
            Invoke-MediaTest 'SIL.Motif.Tests.Contract' 'FullyQualifiedName~MediaManifestTests'
        }
        'pitch' {
            $pitchRoot = Join-Path $repositoryRoot 'docs/pitch'
            Invoke-Native 'pwsh' @('-NoProfile', '-File', (Join-Path $pitchRoot 'build.ps1'), '-Format', 'pdf')
        }
        'site' {
            Invoke-Native 'npm' @('ci', '--prefix', $siteRoot)
            Import-Module (Join-Path $repositoryRoot 'tools/SyntheticSamples.psm1') -Force
            $sampleInputRoot = Resolve-SyntheticSampleRoot $repositoryRoot
            $syncArgs = @(
                'run', 'sync', '--prefix', $siteRoot, '--',
                '--help-export', $helpExport,
                '--help-root', (Join-Path $repositoryRoot 'src/SIL.Motif.Help/Content'),
                '--samples-root', $sampleInputRoot,
                '--samples-out', (Join-Path $configurationRoot 'samples'),
                '--api-xml', (Join-Path $configurationRoot 'SIL.Motif.Contract.xml')
            )
            Invoke-Native 'npm' $syncArgs
            # The site tests sync again with no arguments; they must read this export, not a Debug CLI.
            $callerHelpExport = $env:MOTIF_HELP_EXPORT
            $env:MOTIF_HELP_EXPORT = $helpExport
            try { Invoke-Native 'npm' @('test', '--prefix', $siteRoot) }
            finally { $env:MOTIF_HELP_EXPORT = $callerHelpExport }
            Invoke-Native 'npm' @('run', 'build', '--prefix', $siteRoot, '--ignore-scripts')
        }
    }
}

$failure = $null
$steps = if ($selectedSteps.Count -eq 0) { @($stepNames | Where-Object { $_ -notin @('pitch', 'site') }) } else { $selectedSteps.ToArray() }
try {
    foreach ($step in $steps) {
        Invoke-MediaStep $step
    }
}
catch {
    $failure = $_.Exception
}
finally {
    Write-Host "`nBuild-Media outputs ($Configuration):" -ForegroundColor Cyan
    foreach ($output in @(
        (Join-Path $configurationRoot 'samples'),
        $helpExport,
        (Join-Path $repositoryRoot 'docs/pitch/dist'),
        (Join-Path $siteRoot 'dist')
    )) {
        if (Test-Path -LiteralPath $output) { Write-Host "  $output" }
    }
}

if ($failure) {
    throw $failure
}
