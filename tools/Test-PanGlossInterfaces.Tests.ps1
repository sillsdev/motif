[CmdletBinding()]
param(
    [string] $Configuration = 'Debug'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'PanGlossRelease.psm1') -Force
$missingRidGate = Join-Path $PSScriptRoot 'Test-PanGlossInterfaces.ps1'
$skipOutput = & $missingRidGate -RepositoryRoot $repoRoot -Configuration Release -RequireParser `
    -RuntimeIdentifier 'osx-arm64' 6>&1 | Out-String
if (Test-PanGlossPinnedForRuntime -RepositoryRoot $repoRoot -RuntimeIdentifier 'osx-arm64') {
    throw 'This check needs a runtime identifier with no PanGloss pin; osx-arm64 is now pinned, so choose another.'
}
if (-not $skipOutput.Contains('No PanGloss pin for osx-arm64; interface gate skipped.', [StringComparison]::Ordinal)) {
    throw "An unpinned runtime identifier did not skip the gate; got '$skipOutput'."
}
if (-not (Test-PanGlossPinnedForRuntime -RepositoryRoot $repoRoot)) {
    Write-Host 'No PanGloss pin for this platform; the staged-binary gate checks are skipped.' -ForegroundColor Yellow
    return
}
$fakeSource = Join-Path $repoRoot "bin/$Configuration/tests/fake-pangloss"
$fakeName = if ($IsWindows) { 'pangloss.exe' } else { 'pangloss' }
$fakePath = Join-Path $fakeSource $fakeName
$pinnedPath = Join-Path $repoRoot "bin/$Configuration/$(if ($IsWindows) { 'pangloss.exe' } else { 'pangloss' })"
if (-not (Test-Path -LiteralPath $fakePath -PathType Leaf)) {
    throw "Fake PanGloss is missing; run ./build.ps1 first: $fakePath"
}
if (-not (Test-Path -LiteralPath $pinnedPath -PathType Leaf)) {
    throw "Staged pinned PanGloss is missing; run ./build.ps1 first: $pinnedPath"
}

$testRoot = Join-Path ([IO.Path]::GetTempPath()) "motif-pangloss-interface-test-$([guid]::NewGuid().ToString('N'))"
[System.IO.Directory]::CreateDirectory($testRoot) | Out-Null
$behaviorPath = Join-Path $testRoot 'fake-behavior.json'
$previousBehavior = $env:FAKE_PANGLOSS_BEHAVIOUR_PATH
$dotnetRootNames = @('DOTNET_ROOT', 'DOTNET_ROOT_X64', 'DOTNET_ROOT_ARM64')
$previousDotnetRoots = @{}
foreach ($name in $dotnetRootNames) {
    $previousDotnetRoots[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
$gate = Join-Path $PSScriptRoot 'Test-PanGlossInterfaces.ps1'

function New-FakeParser {
    param([string] $Name)
    $target = Join-Path $testRoot $Name
    Copy-Item -LiteralPath $fakeSource -Destination $target -Recurse
    return (Join-Path $target $fakeName)
}

function Invoke-Gate {
    param([string] $Candidate, [string] $Probe)
    & $gate -RepositoryRoot $repoRoot -ParserPath $Candidate -PinnedParserPath $pinnedPath `
        -ProbeRoot $Probe -Configuration $Configuration -RequireParser
}

try {
    $env:FAKE_PANGLOSS_BEHAVIOUR_PATH = $behaviorPath
    $wrongParser = New-FakeParser 'wrong-schema'
    $wrongProbe = Join-Path $testRoot 'wrong-probe'
    $wrongBehavior = @{
        subcommands = @{
            'grammar-health' = @{
                grammarHealthReportJson = '{"schema":"pangloss.grammar-health","schemaVersion":99,"locale":"en","fieldworks_project":{},"summary":[],"diagnostics":[]}'
            }
        }
    } | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($behaviorPath, $wrongBehavior, [System.Text.UTF8Encoding]::new($false))
    $failure = $null
    try { Invoke-Gate $wrongParser $wrongProbe } catch { $failure = $_.Exception.Message }
    if ($null -eq $failure -or
        -not $failure.Contains('grammar-health schemaVersion expected', [StringComparison]::Ordinal) -or
        -not $failure.Contains('actual ''99''', [StringComparison]::Ordinal)) {
        throw "The gate did not name the wrong grammar-health version; got '$failure'."
    }

    $validParser = New-FakeParser 'valid-schema'
    $validProbe = Join-Path $testRoot 'valid-probe'
    $validBehavior = @{
        words = @()
        phases = @{
            parse = @(
                @{},
                @{ mode = 'fail'; exitCode = 1; standardError = '{"schema":"pangloss.compile-error","schemaVersion":2,"status":"compile_error","issues":[]}' }
            )
        }
    } | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($behaviorPath, $validBehavior, [System.Text.UTF8Encoding]::new($false))
    Invoke-Gate $validParser $validProbe

    $env:DOTNET_ROOT = Join-Path $repoRoot "bin/$Configuration"
    foreach ($name in @('DOTNET_ROOT_X64', 'DOTNET_ROOT_ARM64')) {
        [Environment]::SetEnvironmentVariable($name, $null, 'Process')
    }
    [Environment]::SetEnvironmentVariable('FAKE_PANGLOSS_BEHAVIOUR_PATH', $null, 'Process')
    $sampleProjectsProbe = Join-Path $testRoot 'sample-projects-runtime-root'
    Invoke-Gate $pinnedPath $sampleProjectsProbe
    Write-Host 'PanGloss interface gate rejects a wrong schema, accepts the pinned interface, and generates a real probe through the SDK host under the package runtime root.' -ForegroundColor Green
}
finally {
    $env:FAKE_PANGLOSS_BEHAVIOUR_PATH = $previousBehavior
    foreach ($name in $dotnetRootNames) {
        [Environment]::SetEnvironmentVariable($name, $previousDotnetRoots[$name], 'Process')
    }
    if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force }
}
