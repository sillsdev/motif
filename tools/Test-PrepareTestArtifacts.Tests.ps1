[CmdletBinding()]
param(
    [string] $Configuration = 'Debug',
    [int] $PreparationProcessId = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = [System.IO.DirectoryInfo]::new($PSScriptRoot).Parent.FullName
$configurationRoot = Join-Path $repositoryRoot "bin/$Configuration"
$prepareScript = Join-Path $PSScriptRoot 'Prepare-TestArtifacts.ps1'
if (-not (Test-Path -LiteralPath $prepareScript -PathType Leaf)) {
    throw "Test artifact preparation script is missing: $prepareScript"
}

# This never publishes, because the one real preparation owns the shared build folders; it reads that result.
$regressionBase = Join-Path $repositoryRoot 'bin/.cache/test-artifact-preparation'
$outsideRoot = Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
$refused = $false
try { & $prepareScript -Configuration $Configuration -ArtifactOutputRoot $outsideRoot } catch { $refused = $true }
if (-not $refused) { throw 'Artifact preparation accepted an output root outside the isolated cache.' }
if (Test-Path -LiteralPath $outsideRoot) { throw "A refused output root was still created: $outsideRoot" }

$linkRoot = Join-Path $regressionBase ('link-' + [Guid]::NewGuid().ToString('N'))
try {
    [System.IO.Directory]::CreateDirectory($regressionBase) | Out-Null
    $linkTarget = Join-Path $regressionBase ('target-' + [Guid]::NewGuid().ToString('N'))
    [System.IO.Directory]::CreateDirectory($linkTarget) | Out-Null
    $linked = $false
    try { New-Item -ItemType SymbolicLink -Path $linkRoot -Target $linkTarget | Out-Null; $linked = $true } catch { }
    if ($linked) {
        $refused = $false
        try { & $prepareScript -Configuration $Configuration -ArtifactOutputRoot $linkRoot } catch { $refused = $true }
        if (-not $refused) { throw 'Artifact preparation accepted an output root that is a reparse point.' }
    }
}
finally {
    foreach ($path in @($linkRoot, $linkTarget)) {
        if ($path -and (Test-Path -LiteralPath $path)) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
}

$preparationStart = $null
if ($PreparationProcessId -gt 0) {
    $preparation = Get-Process -Id $PreparationProcessId -ErrorAction SilentlyContinue
    if ($preparation) {
        $preparationStart = $preparation.StartTime
        $preparation.WaitForExit()
    }
}

$preparedRoot = Join-Path $configurationRoot 'tests/prepared'
$preparedPackage = Join-Path $preparedRoot 'portable-worker-package'
$suffix = if ($IsWindows) { '.exe' } else { '' }
foreach ($asset in @("motif$suffix", "SIL.Motif.Worker$suffix", 'SIL.Motif.Worker.Runtime.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $preparedPackage $asset) -PathType Leaf)) {
        throw "Artifact preparation did not write $asset to its package: $preparedPackage"
    }
}
$validationPath = Join-Path $preparedRoot 'portable-worker-package-validation.json'
if (-not (Test-Path -LiteralPath $validationPath -PathType Leaf)) {
    throw "Artifact preparation did not write its validation record: $validationPath"
}
if ($preparationStart -and (Get-Item -LiteralPath $validationPath).LastWriteTime -lt $preparationStart) {
    throw 'The validation record predates the preparation that just ran.'
}
$validation = Get-Content -LiteralPath $validationPath -Raw | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace([string] $validation.runtimeIdentifier)) {
    throw 'The validation record must name the runtime identifier.'
}
if ($validation.workerPublish.sharedWorkerAssetsUnchanged -ne $true) {
    throw 'The validation record says the Worker publish changed the shared Worker assets.'
}
Write-Host "Artifact preparation refuses bad output roots and wrote a valid package ($($validation.runtimeIdentifier))." -ForegroundColor Green
