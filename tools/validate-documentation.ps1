[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [switch] $ReleaseValidation,

    [string] $ParserArtifact,

    # Why the whole suite is to run on this machine; CI needs none.
    [string] $AllHere
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ($Configuration -ne 'Release') {
    throw 'Documentation validation requires a Release build.'
}
if ($ReleaseValidation -and [string]::IsNullOrWhiteSpace($ParserArtifact)) {
    $ParserArtifact = $env:MOTIF_PANGLOSS_EXE
}

Import-Module (Join-Path $PSScriptRoot 'MotifChangedTests.psm1') -Force
if (-not (Confirm-MotifFullRun -All -AllHere $AllHere -CI (Test-MotifCiRun))) { exit 1 }
$env:MSBUILDDISABLENODEREUSE = '1'
$env:UseSharedCompilation = 'false'
$runRoot = Join-Path $repoRoot ('bin/Release/documentation-validation/' + [Guid]::NewGuid().ToString('N'))
# The window that recorded the Guide captures is gone; the site reads the checked-in captures.
$walkthroughOutput = Join-Path $repoRoot 'site/fixtures/walkthroughs'

$pinModule = Join-Path $PSScriptRoot 'PanGlossRelease.psm1'
Import-Module $pinModule -Force
& (Join-Path $PSScriptRoot 'Test-PanGlossRelease.ps1') -RepositoryRoot $repoRoot `
    -ProbeRoot (Join-Path $runRoot 'pan-gloss-pin-probe')
if ($ReleaseValidation) {
    $pinnedParser = Get-PinnedPanGlossArtifact -RepositoryRoot $repoRoot -ArtifactPath $ParserArtifact
    $env:MOTIF_PANGLOSS_EXE = $pinnedParser.Path
}

Push-Location $repoRoot
try {
    & (Join-Path $repoRoot 'build.ps1') -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'The repository build wrapper failed.' }

    & (Join-Path $repoRoot 'tools/Build-Samples.ps1') -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'The sample build failed.' }

    $cliName = if ([OperatingSystem]::IsWindows()) { 'motif.exe' } else { 'motif' }
    $cliPath = Join-Path $repoRoot "bin/$Configuration/$cliName"
    if (-not (Test-Path -LiteralPath $cliPath -PathType Leaf)) {
        throw "Built CLI was not found at $cliPath."
    }
    $env:MOTIF_SITE_CLI_EXE = $cliPath

    # Release validation reads the TRX after test.ps1 exits, so they must outlive it.
    if ($ReleaseValidation -and -not $env:MOTIF_TEST_RESULTS_ROOT) { $env:MOTIF_TEST_RESULTS_ROOT = Join-Path $repoRoot "bin/$Configuration" }
    $testArguments = @{ Configuration = $Configuration; SkipBuild = $true; All = $true }
    if (-not [string]::IsNullOrWhiteSpace($AllHere)) { $testArguments.AllHere = $AllHere }
    & (Join-Path $repoRoot 'test.ps1') @testArguments
    if ($LASTEXITCODE -ne 0) { throw 'The repository test wrapper failed.' }
    if ($ReleaseValidation) {
        & (Join-Path $repoRoot 'tools/Assert-RequiredPanGloss.ps1') -ResultsDirectory (Join-Path $env:MOTIF_TEST_RESULTS_ROOT 'test-results')
    }

    $nodeVersionText = (& node --version).Trim().TrimStart('v')
    if ([Version] $nodeVersionText -lt [Version] '22.12.0') {
        throw "Documentation site requires Node 22.12 or newer; found $nodeVersionText."
    }
    $npmCommand = (Get-Command npm -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    & $npmCommand ci --prefix (Join-Path $repoRoot 'site') --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw 'Could not install the documentation site dependencies.' }

    $helpProjectDirectory = Join-Path $repoRoot 'src/SIL.Motif.Help'
    $helpProjects = @(Get-ChildItem -LiteralPath $helpProjectDirectory -File -Filter '*.csproj')
    if ($helpProjects.Count -ne 1) { throw "Expected one Help project under $helpProjectDirectory." }
    [xml] $helpProject = Get-Content -LiteralPath $helpProjects[0].FullName -Raw
    $contentRoots = @()
    foreach ($resource in $helpProject.SelectNodes("//*[local-name()='EmbeddedResource']")) {
        $include = [string] $resource.GetAttribute('Include')
        $wildcard = $include.IndexOf('*')
        if ($wildcard -lt 0) { continue }
        $prefix = $include.Substring(0, $wildcard).TrimEnd([char[]] @('\', '/'))
        if ([string]::IsNullOrWhiteSpace($prefix)) { continue }
        $contentRoots += [System.IO.Path]::GetFullPath((Join-Path $helpProjects[0].DirectoryName $prefix))
    }
    $contentRoots = @($contentRoots | Select-Object -Unique | Where-Object {
        Test-Path -LiteralPath $_ -PathType Container
    })
    if ($contentRoots.Count -ne 1) {
        throw "Could not resolve one authored Help content root from $($helpProjects[0].FullName)."
    }
    $helpRoot = $contentRoots[0]

    $helpExportPath = Join-Path $runRoot 'help-export.json'
    $helpErrorPath = Join-Path $runRoot 'help-export.stderr.log'
    $helpEnvironment = @{
        MOTIF_WORKER_ROOT = (Join-Path $runRoot 'worker')
        MOTIF_RUNNER_NAMESPACE = ('documentation-' + [IO.Path]::GetFileName($runRoot))
    }
    $helpProcess = Start-Process -Environment $helpEnvironment -FilePath $cliPath -ArgumentList @('help', '--all', '--json') -RedirectStandardOutput $helpExportPath -RedirectStandardError $helpErrorPath -Wait -PassThru -NoNewWindow
    if ($helpProcess.ExitCode -ne 0) {
        $details = if (Test-Path -LiteralPath $helpErrorPath) {
            Get-Content -LiteralPath $helpErrorPath -Raw
        }
        else {
            ''
        }
        throw "Built CLI Help export failed with exit code $($helpProcess.ExitCode): $details"
    }
    if (-not (Test-Path -LiteralPath $helpExportPath -PathType Leaf) -or
        (Get-Item -LiteralPath $helpExportPath).Length -eq 0) {
        throw 'Built CLI Help export was empty.'
    }

    $samplesOutput = Join-Path $repoRoot "bin/$Configuration/samples"
    $apiXml = Join-Path $repoRoot "bin/$Configuration/SIL.Motif.Contract.xml"
    Import-Module (Join-Path $repoRoot 'tools/SyntheticSamples.psm1') -Force
    $sampleInputRoot = Resolve-SyntheticSampleRoot $repoRoot
    $env:MOTIF_SITE_SYNC_MODE = 'production'
    $env:MOTIF_HELP_EXPORT = $helpExportPath
    $env:MOTIF_HELP_CONTENT_ROOT = $helpRoot
    $env:MOTIF_WALKTHROUGH_OUTPUT = $walkthroughOutput
    $env:MOTIF_CONTRACT_XML = $apiXml
    $env:MOTIF_SAMPLES_ROOT = $sampleInputRoot
    $env:MOTIF_SAMPLES_OUT = $samplesOutput
    $env:MOTIF_DOCS_ROOT = Join-Path $repoRoot 'docs'
    $env:MOTIF_BUILD_CONFIGURATION = $Configuration

    & $npmCommand run build --prefix (Join-Path $repoRoot 'site')
    if ($LASTEXITCODE -ne 0) { throw 'Production documentation sync or site build failed.' }

    $syncMode = $env:MOTIF_SITE_SYNC_MODE
    try {
        $env:MOTIF_SITE_SYNC_MODE = ''
        & $npmCommand test --prefix (Join-Path $repoRoot 'site')
        if ($LASTEXITCODE -ne 0) { throw 'Documentation site tests failed.' }
    }
    finally {
        $env:MOTIF_SITE_SYNC_MODE = $syncMode
    }

    if ($ReleaseValidation) {
        Write-Output ("Release documentation artifacts: " + (Join-Path $repoRoot 'site/dist'))
    }
    else {
        Write-Output ("Documentation artifacts: " + (Join-Path $repoRoot 'site/dist'))
    }
}
finally {
    Pop-Location
}
