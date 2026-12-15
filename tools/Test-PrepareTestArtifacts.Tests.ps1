[CmdletBinding()]
param(
    [string] $Configuration = 'Debug'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = [System.IO.DirectoryInfo]::new($PSScriptRoot).Parent.FullName
$configurationRoot = Join-Path $repositoryRoot "bin/$Configuration"
$prepareScript = Join-Path $PSScriptRoot 'Prepare-TestArtifacts.ps1'
if (-not (Test-Path -LiteralPath $prepareScript -PathType Leaf)) {
    throw "Test artifact preparation script is missing: $prepareScript"
}

$regressionBase = Join-Path $repositoryRoot 'bin/.cache/test-artifact-preparation'
$regressionRoot = Join-Path $regressionBase ([Guid]::NewGuid().ToString('N'))
$artifactOutputRoot = Join-Path $regressionRoot 'artifacts'
$preparedPackage = Join-Path $artifactOutputRoot 'prepared/portable-worker-package'
$defaultPreparedRoot = Join-Path $configurationRoot 'tests/prepared'
$environmentNames = @(
    'DOTNET_ROOT', 'DOTNET_ROOT_X64', 'DOTNET_ROOT_X86', 'DOTNET_ROOT_ARM64',
    'DOTNET_CLI_HOME', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE',
    'XDG_DATA_HOME', 'XDG_CACHE_HOME', 'TMPDIR', 'TEMP', 'TMP',
    'MOTIF_SLDR_ONLINE', 'MOTIF_TEST_SLDR_CACHE_PATH',
    'MOTIF_WRITING_SYSTEM_REPOSITORY_PATH', 'MOTIF_PACKAGE_INTERMEDIATE_ROOT'
)
$previousEnvironment = @{}
foreach ($name in $environmentNames) {
    $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}

$regressionItem = $null
try {
    [System.IO.Directory]::CreateDirectory($regressionBase) | Out-Null
    [System.IO.Directory]::CreateDirectory($regressionRoot) | Out-Null
    $regressionItem = Get-Item -LiteralPath $regressionRoot -Force
    if (($regressionItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Regression output root may not be a reparse point: $regressionRoot"
    }

    $env:DOTNET_ROOT = $configurationRoot
    $env:DOTNET_ROOT_X64 = $configurationRoot
    foreach ($name in @('DOTNET_ROOT_X86', 'DOTNET_ROOT_ARM64')) {
        [Environment]::SetEnvironmentVariable($name, $null, 'Process')
    }
    $env:DOTNET_CLI_HOME = Join-Path $regressionRoot 'dotnet-home'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:XDG_DATA_HOME = Join-Path $regressionRoot 'xdg-data'
    $env:XDG_CACHE_HOME = Join-Path $regressionRoot 'xdg-cache'
    $env:TMPDIR = Join-Path $regressionRoot 'temp'
    $env:TEMP = Join-Path $regressionRoot 'temp'
    $env:TMP = Join-Path $regressionRoot 'temp'
    foreach ($directory in @($env:DOTNET_CLI_HOME, $env:XDG_DATA_HOME, $env:XDG_CACHE_HOME, $env:TMPDIR)) {
        [System.IO.Directory]::CreateDirectory($directory) | Out-Null
    }

    & $prepareScript -Configuration $Configuration -ArtifactOutputRoot $artifactOutputRoot

    $suffix = if ($IsWindows) { '.exe' } else { '' }
    foreach ($asset in @("motif$suffix", "SIL.Motif.Worker$suffix", 'SIL.Motif.Worker.Runtime.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $preparedPackage $asset) -PathType Leaf)) {
            throw "Artifact preparation did not write $asset beneath its private output root: $preparedPackage"
        }
    }
    $validationPath = Join-Path $artifactOutputRoot 'prepared/portable-worker-package-validation.json'
    if (-not (Test-Path -LiteralPath $validationPath -PathType Leaf)) {
        throw "Artifact preparation did not write its validation record: $validationPath"
    }
    $validation = Get-Content -LiteralPath $validationPath -Raw | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace([string] $validation.runtimeIdentifier)) {
        throw 'The validation record must name the runtime identifier.'
    }

    # test.ps1 prepares the real package into the shared prepared directory while this runs, so a fingerprint of that
    # directory changes legitimately; instead, nothing the shared directory holds may point into this run's private root.
    $sharedValidation = Join-Path $defaultPreparedRoot 'portable-worker-package-validation.json'
    if ((Test-Path -LiteralPath $sharedValidation -PathType Leaf) -and
        (Get-Content -LiteralPath $sharedValidation -Raw).Contains($regressionRoot)) {
        throw 'The isolated artifact preparation regression wrote into the shared prepared-artifact directory.'
    }
    if (-not $preparedPackage.StartsWith($regressionRoot, [System.StringComparison]::Ordinal)) {
        throw 'The isolated artifact preparation output is not beneath the regression root.'
    }
    Write-Host "Artifact preparation wrote a private portable package ($($validation.runtimeIdentifier)) and nothing in the shared prepared directory points at it." -ForegroundColor Green
}
finally {
    foreach ($name in $environmentNames) {
        [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
    }
    if (Test-Path -LiteralPath $regressionRoot) {
        $item = Get-Item -LiteralPath $regressionRoot -Force
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to remove a regression reparse point: $regressionRoot"
        }
        Remove-Item -LiteralPath $regressionRoot -Recurse -Force
    }
}
