<#
  .SYNOPSIS
  The build gate: hygiene, then solution compile. Stops at the first failure.

  .DESCRIPTION
  Use this instead of a bare `dotnet build`. The difference is the hygiene gate, and the reason it is
  wired in here rather than left to whoever remembers is that a rule nothing enforces is a rule that
  decays to a suggestion. Comment rot is silent by construction: nothing fails, nothing looks wrong,
  and a stale comment keeps being believed because it looks maintained.

  Every step is a hard failure. The hygiene gates run FIRST and on its own, because it is seconds of
  work against minutes of compilation, and because a violation is a fact about the source that does
  not depend on whether the code compiles.

  The hygiene script is invoked as a child process so that its own `exit` code arrives here intact
  rather than terminating this script's scope.

  .PARAMETER Configuration
  MSBuild configuration. Defaults to Debug, matching a bare `dotnet build`.

  .PARAMETER Project
  Restore and build tests/<Project>/<Project>.csproj and its references, not Motif.sln. Several projects may be
  named as a comma-separated list. Hygiene gates, ICU/PanGloss staging and the runtime interface gate still run.
  That gate runs tools/SampleProjects, which is outside the test projects' reference graph, to generate disposable
  probe projects, so it is restored and built too. The projects that no compile stamp covers are built by one
  `dotnet build` over a solution filter (bin/.cache/build-targets.slnf), so MSBuild walks the references they share
  once. If it fails, none of them is stamped. The test project (through SIL.Motif.Tests.Support) builds the CLI and
  worker apphosts its tests start.

.PARAMETER SkipHygiene
  Compile without the grammar-data guard and the comment, documentation gates. For
  bisecting a build break, and for CI's linux-build job, whose sibling linux-checks job runs those gates
  (-HygieneOnly) in parallel; the required aggregate needs both, so nothing they catch is let through.

.PARAMETER HygieneOnly
  Run the grammar-data guard and the four hygiene gates, then stop before restore and compile. CI's linux-checks job
  runs this beside the build. Cannot be combined with -SkipHygiene, -Project or -PrePush.

.PARAMETER CompileTouched
  Answers whether the changed projects compile: builds the git-touched projects and the test projects that reference
  one directly, printing errors only. No hygiene, staging or tests. Combines with no other switch but -Configuration.

.PARAMETER PrePush
  Run -HygieneOnly, then build the git-touched .csproj projects with MOTIF_ANALYZERS=1 so Roslyn, xUnit and platform
  analyzers run locally before push, then run the pre-push guard classes of tests/test-smoke-classes.txt unless only
  files they cannot read changed. Cannot be combined with -HygieneOnly, -SkipHygiene or -Project.

.PARAMETER FullGrammarScan
  Make the grammar-data worktree guard read every tracked file. By default, outside CI, it reads only the files that differ
  from the merge-base with origin/main plus untracked files, because the rest are byte-identical to commits that
  main's range and tip checks already vetted. CI, and a checkout with no origin/main, always scan everything.

.PARAMETER NoProcessSweep
Keep the worktree lock and process policy but skip stale-process cleanup.

.PARAMETER Force
  Run every gate, ignoring the stamps under bin/.cache/gate-stamps. Without it, the run ends at once when nothing it
  reads has changed since its last pass and the files it left are as it left them; otherwise a gate is skipped when the
  hash of all its inputs equals the hash at its last pass. A gate whose last run failed has no stamp and always runs.
  CI uses no stamps, and MOTIF_GATE_STAMPS=0 turns them off.

  .NOTES
  MSBuild node count: restore and build pass -m:N. N is MOTIF_BUILD_NODES when that is a positive whole
  number; otherwise there is no cap on CI (the CI variable is true, 1 or yes). On a developer machine, where
  many worktrees build at once, N is 2 with -Project (each more node compiles MSBuild itself again, more CPU
  than a few compiles win back) and otherwise a quarter of the processors, at least two.

  Compiler server: a developer's Debug build leaves one running, shared by every worktree of the user with the same
  compiler and CPU priority, started only by a run that compiles, which exits after ten idle minutes. Its GC conserves memory (DOTNET_GCConserveMemory=9, and
  workstation GC: DOTNET_gcServer=0, which compiles slower by the clock and uses less CPU and memory). CI, a Release
  build, and a machine with under 6 GiB available and no such server use one server per build, on a pipe named for the
  worktree and the build, stopped when the build ends. MOTIF_NO_COMPILER_SERVER=1 compiles without one, and a
  caller-set SharedCompilationId replaces all of this; an inherited UseSharedCompilation does neither. The server lives under the memory cap of the run that started it and ends when that run is stopped.

  Build processes run with tiered PGO off (DOTNET_TieredPGO=0): they end before instrumented code pays for
  itself. A caller-set DOTNET_TieredPGO wins.

  Analyzers: a local Debug build runs no analyzers (Directory.Build.Analyzers.props); CI and Release builds run them all
  as errors. MOTIF_ANALYZERS=1 turns them on, and compiles again what was built without them.

  .EXAMPLE
  ./build.ps1

  .EXAMPLE
  ./build.ps1 -Configuration Release
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Debug',
    [string[]] $Project,
    [switch] $SkipHygiene,
    [switch] $HygieneOnly,
    [switch] $PrePush,
    [switch] $CompileTouched,
    [switch] $FullGrammarScan,
    [switch] $NoProcessSweep,
    [switch] $Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = $PSScriptRoot
$runClock = [Diagnostics.Stopwatch]::StartNew()
$script:runExit = $null
$script:buildSeconds = 0.0
# Exit here so the receipt records the code; an exception leaves it null (recorded as 1).
function Exit-Run { param([int] $Code) $script:runExit = $Code; exit $Code }
if ($HygieneOnly -and ($SkipHygiene -or $Project)) { throw '-HygieneOnly cannot be combined with -SkipHygiene or -Project.' }
if ($CompileTouched -and ($PrePush -or $HygieneOnly -or $SkipHygiene -or $Project -or $FullGrammarScan -or $Force)) {
    throw '-CompileTouched cannot be combined with another switch but -Configuration.'
}
if ($PrePush -and ($HygieneOnly -or $SkipHygiene -or $Project)) { throw '-PrePush cannot be combined with -HygieneOnly, -SkipHygiene or -Project.' }
$solution = Join-Path $repoRoot 'Motif.sln'
# pwsh -File hands -Project A,B over as one string, so a comma-separated list is split here.
$Project = @($Project | ForEach-Object { $_ -split '[,\s]+' } | Where-Object { $_ })
if ($PSBoundParameters.ContainsKey('Project') -and $Project.Count -eq 0) { throw '-Project names no test project.' }
$buildTargets = @($solution)
if ($Project) {
    $buildTargets = foreach ($name in $Project) {
        if ($name -notmatch '^[A-Za-z0-9_.]+$') { throw "-Project must be a test project name, not '$name'." }
        $target = Join-Path $repoRoot "tests/$name/$name.csproj"
        if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { throw "No test project file at $target." }
        $target
    }
}
$targetText = if ($Project) { $Project -join ', ' } else { 'Motif.sln' }

$profileRoot = $env:USERPROFILE
if ([string]::IsNullOrWhiteSpace($profileRoot)) { $profileRoot = $env:HOME }
if ([string]::IsNullOrWhiteSpace($profileRoot)) {
    $profileRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
}
if ([string]::IsNullOrWhiteSpace($profileRoot)) {
    throw 'Could not determine the user home directory for NuGet packages.'
}
if ([string]::IsNullOrWhiteSpace($env:HOME)) { $env:HOME = $profileRoot }
if ([string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
    $env:NUGET_PACKAGES = Join-Path $profileRoot '.nuget/packages'
}

# Every per-user tool cache except the shared packages folder lives under bin/.cache in this checkout.
Import-Module (Join-Path $repoRoot 'tools/MotifToolEnvironment.psm1') -Force
Initialize-MotifToolEnvironment -RepoRoot $repoRoot
# Off Windows, check the SIL ICU stage now: a missing one fails here, not after the compile.
if (-not $IsWindows -and -not $HygieneOnly -and -not $PrePush) { Assert-MotifStagedIcu -RepoRoot $repoRoot }
Import-Module (Join-Path $repoRoot 'tools/MotifProcessHygiene.psm1') -Force
Import-Module (Join-Path $repoRoot 'tools/MotifBuildReceipts.psm1') -Force
Import-Module (Join-Path $repoRoot 'tools/MotifParallelSteps.psm1') -Force
Import-Module (Join-Path $repoRoot 'tools/MotifCompileCount.psm1') -Force
$callerSharedCompilation = $env:UseSharedCompilation
$callerCompilationId = $env:SharedCompilationId
Set-MotifBuildProcessPolicy
# A worktree made before the hooks existed has neither the pre-commit guard nor pre-push; a chosen value stays.
Import-Module (Join-Path $repoRoot 'tools/MotifPrePush.psm1') -Force
Set-MotifHooksPath -RepoRoot $repoRoot
Import-Module (Join-Path $repoRoot 'tools/MotifCheckKey.psm1') -Force
if ($PrePush) {
    $keyed = Invoke-MotifKeyedPrePush -RepoRoot $repoRoot -Configuration $Configuration `
        -FullGrammarScan:$FullGrammarScan -NoProcessSweep:$NoProcessSweep -Force:$Force
    if ($null -ne $keyed) { Exit-Run $keyed }
}
if ($PrePush -or $CompileTouched) {
    $source = Get-MotifReceiptSource -RepoRoot $repoRoot
    $mode = if ($PrePush) { 'pre-push' } else { 'compile-touched' }
    $prePushExit = 1
    $compileCount = Start-MotifCompileCount
    try {
        $prePushExit = if ($PrePush) {
            Invoke-MotifPrePush -RepoRoot $repoRoot -Configuration $Configuration `
                -FullGrammarScan:$FullGrammarScan -NoProcessSweep:$NoProcessSweep -Force:$Force
        }
        else { Invoke-MotifCompileTouched -RepoRoot $repoRoot -Configuration $Configuration }
    }
    finally {
        $env:UseSharedCompilation = $callerSharedCompilation
        $env:SharedCompilationId = $callerCompilationId
        Add-MotifReceipt -RepoRoot $repoRoot -Log runs -Value ([ordered]@{
            mode = $mode; target = 'touched-projects'; worktree = $repoRoot; head = (Get-MotifHeadSha -RepoRoot $repoRoot)
            tree = $source.tree; mergeBase = $source.mergeBase
            buildSeconds = 0.0; totalSeconds = [Math]::Round($runClock.Elapsed.TotalSeconds, 1); exitCode = $prePushExit
        } + (Stop-MotifCompileCount $compileCount -Known ($prePushExit -eq 0)))
    }
    Complete-MotifPrePush -ExitCode $prePushExit
    Exit-Run $prePushExit
}
$compilerPipe = $null
# Only a run that compiles starts a server, which keeps that run's memory cap. A caller's own pipe stands.
$startCompilerServer = {
    if ($callerCompilationId) { return }
    $env:UseSharedCompilation = $env:SharedCompilationId = $null
    $script:compilerPipe = Set-MotifCompilerServerPolicy -RepoRoot $repoRoot -Configuration $Configuration
    if ($script:compilerPipe) { Start-MotifCompilerServer -PipeName $script:compilerPipe }
}
$processLock = Enter-MotifWorktreeLock -RepoRoot $repoRoot -Context 'Motif build'
Import-Module (Join-Path $repoRoot 'tools/MotifWarmCopy.psm1') -Force
$unfinishedCopy = Clear-MotifIncompleteWarmCopy -RepoRoot $repoRoot
if ($unfinishedCopy) { Write-Host $unfinishedCopy -ForegroundColor Yellow }

$treeSnapshot = $null
$receiptSource = @{ tree = $null; mergeBase = $null }
$compileCount = Start-MotifCompileCount
try {
    New-Item -ItemType Directory -Force -Path $env:NUGET_PACKAGES | Out-Null
    Import-Module (Join-Path $repoRoot 'tools/MotifGateStamp.psm1') -Force
    # One snapshot of the working tree (edits and new files included) keys every gate that reads the tree.
    $treeSnapshot = Get-MotifTreeSnapshot -RepoRoot $repoRoot
    $receiptSource = Get-MotifReceiptSource -RepoRoot $repoRoot -Snapshot $treeSnapshot
    $buildGate = Get-MotifBuildGate -RepoRoot $repoRoot -Configuration $Configuration -Target $buildTargets -Snapshot $treeSnapshot -Force:$Force `
        -Parameter "SkipHygiene=$SkipHygiene", "HygieneOnly=$HygieneOnly", "FullGrammarScan=$FullGrammarScan"
    if ($buildGate.Skip) {
        # Nothing is built, so there is nothing a stale process could hold up.
        $NoProcessSweep = $true
        Write-Host "Build OK: nothing changed since the last pass ($targetText, $Configuration). build.ps1 -Force runs it." -ForegroundColor Green
        Exit-Run 0
    }
    if (-not $NoProcessSweep) {
        Stop-MotifStaleProcesses -RepoRoot $repoRoot -LockHandle $processLock
    }
    # A killed build leaves its server behind; the lock says no other build of this worktree is using one.
    $null = Stop-MotifCompilerServer -PipeName (Get-MotifCompilerPipePrefix -RepoRoot $repoRoot)

$stepTimes = [System.Collections.Generic.List[object]]::new()
$stepClock = $null
$stepName = $null
function Complete-StepClock {
    $script:stepTimes.Add([pscustomobject]@{ Name = $script:stepName; Seconds = $script:stepClock.Elapsed.TotalSeconds })
}
function Write-Step {
    param([string] $Text)
    if ($null -ne $script:stepClock) { Complete-StepClock }
    $script:stepName = $Text
    $script:stepClock = [Diagnostics.Stopwatch]::StartNew()
    Write-Host ''
    Write-Host "==> $Text" -ForegroundColor Cyan
}

function Write-StepTimes {
    if ($null -ne $script:stepClock) { Complete-StepClock; $script:stepClock = $null }
    Write-Host ''
    Write-Host 'Build gate step times:'
    foreach ($step in $script:stepTimes) { Write-Host ('  {0,7:N1} s  {1}' -f $step.Seconds, $step.Name) }
}

function Get-GateKey {
    param([string] $Name, [string[]] $Extra = @())
    if ($null -eq $treeSnapshot) { return $null }
    Get-MotifGateKey -Part (@($Name, $treeSnapshot.Hash, $Configuration) + $Extra)
}
function Get-HygieneKey {
    param([string] $Name)
    if ($treeSnapshot) { Get-MotifHygieneGateKey -Snapshot $treeSnapshot -Gate $Name }
}
function Write-GateSkipped {
    param([string] $Text)
    Write-Step "$Text -- skipped: inputs unchanged since its last pass (build.ps1 -Force runs it)"
}

if ($env:LOCAL_NUGET_REPO -and (Test-Path $env:LOCAL_NUGET_REPO)) {
    Write-Host "==> Local libpalaso override active: LOCAL_NUGET_REPO=$env:LOCAL_NUGET_REPO (see AGENTS.md)" -ForegroundColor Yellow
}
elseif ($env:LOCAL_NUGET_REPO) {
    Write-Host "==> LOCAL_NUGET_REPO is set but '$env:LOCAL_NUGET_REPO' does not exist -- ignoring" -ForegroundColor Yellow
}

if ($SkipHygiene) {
    Write-Step 'grammar-data worktree guard -- SKIPPED (-SkipHygiene)'
    Write-Step 'comment, documentation, test hygiene -- SKIPPED (-SkipHygiene)'
}
else {
    $checks = [System.Collections.Generic.List[hashtable]]::new()
    $grammarGate = Get-MotifGrammarGuardGate -RepoRoot $repoRoot -Snapshot $treeSnapshot -FullScan:$FullGrammarScan -Force:$Force
    if ($grammarGate.Skip) { Write-GateSkipped 'grammar-data worktree guard' }
    else {
        $grammarGuardArguments = @('-NoProfile', '-File', (Join-Path $repoRoot 'tools/Check-GrammarData.ps1'),
            '-Mode', 'Worktree', '-RepositoryRoot', $repoRoot)
        if (-not $FullGrammarScan) { $grammarGuardArguments += '-Changed' }
        $checks.Add(@{ Name = 'grammar-data worktree guard'; Gate = $grammarGate; File = 'pwsh'
            Arguments = $grammarGuardArguments; Advice = 'Grammar-data worktree guard failed.' })
    }
    function Add-HygieneCheck([string] $Name, [string] $Gate, [string] $File, [string[]] $Arguments, [string] $Advice) {
        $stamp = Start-MotifGate -RepoRoot $repoRoot -Name $Gate -Key (Get-HygieneKey $Gate) -Force:$Force -Snapshot $treeSnapshot -Inputs (Get-MotifHygieneInputs $Gate)
        if ($stamp.Skip) { Write-GateSkipped $Name; return }
        $checks.Add(@{ Name = $Name; Gate = $stamp; File = $File; Arguments = $Arguments; Advice = $Advice })
    }
    Add-HygieneCheck 'comment hygiene' 'comment-hygiene' 'dotnet' @('run', '--file', 'tools/CommentHygiene/comment-hygiene.cs',
        '--artifacts-path', (Get-MotifToolArtifactsPath $repoRoot 'comment-hygiene')) `
        'Comment hygiene failed. Run: dotnet run tools/CommentHygiene/comment-hygiene.cs -- -List'
    Add-HygieneCheck 'documentation hygiene' 'docs-hygiene' 'pwsh' @('-NoProfile', '-File',
        (Join-Path $repoRoot 'tools/DocsHygiene/Check-Docs.ps1'), '-Root', $repoRoot) 'Documentation hygiene failed.'
    Add-HygieneCheck 'test hygiene' 'test-hygiene' 'dotnet' @('run', '--file', 'tools/TestHygiene/test-hygiene.cs',
        '--artifacts-path', (Get-MotifToolArtifactsPath $repoRoot 'test-hygiene')) `
        'Test hygiene failed. Run: dotnet run --file tools/TestHygiene/test-hygiene.cs -- -List'
    # Under a second, so it is not stamped. It warns only and never fails the build (ADR 0050).
    $checks.Add(@{ Name = 'source cost limits'; Gate = $null; File = 'pwsh';
        Arguments = @('-NoProfile', '-File', (Join-Path $repoRoot 'tools/Report-Costs.ps1'), '-RepositoryRoot', $repoRoot) })
    foreach ($check in $checks) { $check.WorkingDirectory = $repoRoot }

    Write-Step 'hygiene checks, run together'
    $results = @(Invoke-MotifParallelSteps -Step $checks.ToArray())
    $failed = @()
    for ($i = 0; $i -lt $results.Count; $i++) {
        if ($results[$i].ExitCode -eq 0) { if ($checks[$i].Gate) { Complete-MotifGate $checks[$i].Gate } }
        elseif ($checks[$i].Gate) { $failed += [pscustomobject]@{ ExitCode = $results[$i].ExitCode; Advice = $checks[$i].Advice } }
    }
    if ($failed) {
        Write-Host ''
        foreach ($failure in $failed) { Write-Host $failure.Advice -ForegroundColor Red }
        Exit-Run $failed[0].ExitCode
    }
}

if ($HygieneOnly) {
    Complete-MotifGate $buildGate
    Write-StepTimes
    Write-Host ''
    Write-Host 'Hygiene OK: grammar-data guard, comment, documentation and test gates passed.' -ForegroundColor Green
    Exit-Run 0
}

Write-Step 'restore inputs and build prep'
$restoreModule = Join-Path $repoRoot 'tools/MotifRestore.psm1'
Import-Module $restoreModule -Force

$buildNodes = Get-MotifBuildNodeLimit -Filtered:([bool] $Project)
$nodeText = if ($buildNodes -gt 0) { "-m:$buildNodes" } else { 'no node cap' }
$nodeArguments = @(if ($buildNodes -gt 0) { "-m:$buildNodes" })

# Restore runs again when a restore input or an assets file changed.
$assetsFiles = if ($treeSnapshot) { @(Get-MotifAssetsFiles -Snapshot $treeSnapshot) } else { @() }
function Invoke-StampedRestore {
    param([string] $Target, [string] $Label, [string] $FailureText)
    $relativeTarget = [IO.Path]::GetRelativePath($repoRoot, $Target) -replace '\\', '/'
    $restoreKey = if ($treeSnapshot) { Get-MotifRestoreGateKey -Snapshot $treeSnapshot -RelativeTarget $relativeTarget }
    $restoreGate = Start-MotifGate -RepoRoot $repoRoot -Name "restore-$($relativeTarget -replace '[/\\]', '_')" -Key $restoreKey -Force:$Force -Snapshot $treeSnapshot
    if ($restoreGate.Skip) { Write-GateSkipped "dotnet restore $Label"; return }
    Write-Step "dotnet restore $Label ($nodeText)"
    $restore = Invoke-MotifRestore -Target $Target -MaxNodes $buildNodes
    $restore.Output | ForEach-Object { Write-Host $_ }
    if ($restore.ExitCode -ne 0) {
        Write-Host ''
        Write-Host $FailureText -ForegroundColor Red
        Exit-Run 1
    }
    Complete-MotifGate $restoreGate -State @(Get-MotifFileState -RepoRoot $repoRoot -RelativePath $assetsFiles)
}

$buildClock = [Diagnostics.Stopwatch]::StartNew()
Start-MotifBuildMarker -RepoRoot $repoRoot
foreach ($buildTarget in $buildTargets) {
    $targetName = if ($Project) { [IO.Path]::GetFileNameWithoutExtension($buildTarget) } else { 'Motif.sln' }
    Invoke-StampedRestore -Target $buildTarget -Label $targetName -FailureText 'Restore failed.'
}

if ($Project) {
    $sampleProjectsTarget = Join-Path $repoRoot 'tools/SampleProjects/SIL.Motif.SampleProjects.csproj'
    Invoke-StampedRestore -Target $sampleProjectsTarget -Label 'SIL.Motif.SampleProjects' -FailureText 'SampleProjects restore failed.'
    $buildTargets = @($buildTargets) + $sampleProjectsTarget
}
Invoke-MotifStampedCompile -RepoRoot $repoRoot -Configuration $Configuration -Target $buildTargets -Snapshot $treeSnapshot `
    -Force:$Force -BuildArgument $nodeArguments -OnSkip { param($label) Write-GateSkipped "dotnet build $label" } `
    -OnStart { param($labels) Write-Step "dotnet build $labels ($Configuration, $nodeText)"; . $startCompilerServer }
if ($LASTEXITCODE -ne 0) { Exit-Run 1 }
Stop-MotifBuildMarker -RepoRoot $repoRoot

$script:buildSeconds = [Math]::Round($buildClock.Elapsed.TotalSeconds, 1)
if (-not $IsWindows) {
    Write-Step 'SIL ICU beside the product and test hosts'
    if (-not (Copy-MotifStagedIcu -RepoRoot $repoRoot -Configuration $Configuration)) {
        Write-Host ''
        Write-Host 'Staging SIL ICU failed.' -ForegroundColor Red
        Exit-Run 1
    }
}

# A development build finds its parser beside itself, as a shipped one does, so it runs the pinned PanGloss.
Write-Step 'Pinned PanGloss beside the product'
$parserTarget = Join-Path $repoRoot "bin/$Configuration/$(if ($IsWindows) { 'pangloss.exe' } else { 'pangloss' })"
$pinnedParser = $null
$stagingFailed = $false
try {
    Import-Module (Join-Path $repoRoot 'tools/PanGlossRelease.psm1') -Force
    $parserRuntime = Get-CurrentPanGlossRuntimeIdentifier
    if (-not (Test-PanGlossPinnedForRuntime -RepositoryRoot $repoRoot -RuntimeIdentifier $parserRuntime)) {
        Write-Host "No PanGloss pin for $parserRuntime; staging skipped. Set MOTIF_PANGLOSS_EXE to use a local PanGloss." -ForegroundColor Yellow
    }
    else {
    $pinnedParser = Get-PinnedPanGlossArtifact -RepositoryRoot $repoRoot
    Copy-Item -LiteralPath $pinnedParser.Path -Destination $parserTarget -Force
    if (-not $IsWindows) { & chmod +x $parserTarget }
    Write-Host "PanGloss $($pinnedParser.Version) at $parserTarget"
    }
}
catch {
    if ($_.Exception.Message -like 'PanGloss download failed*') {
        Write-Host $_.Exception.Message -ForegroundColor Red
        Exit-Run 1
    }
    Write-Host "PanGloss was not staged beside the product: $($_.Exception.Message)" -ForegroundColor Yellow
    Write-Host 'The window and CLI from this build need MOTIF_PANGLOSS_EXE until it is.' -ForegroundColor Yellow
    $stagingFailed = $true
}

$parserHashes = foreach ($parserFile in @($parserTarget, $env:MOTIF_PANGLOSS_EXE)) {
    if (-not [string]::IsNullOrWhiteSpace($parserFile) -and (Test-Path -LiteralPath $parserFile -PathType Leaf)) { (Get-FileHash -LiteralPath $parserFile).Hash } else { 'absent' }
}
$interfaceStrict = $Configuration -eq 'Release' -or $env:CI -match '^(?i:true|1|yes)$'
$interfaceGate = Start-MotifGate -RepoRoot $repoRoot -Name "interface-gate-$Configuration" `
    -Key (Get-GateKey 'interface-gate' @("strict=$interfaceStrict", "parsers=$($parserHashes -join ',')", "exe=$($env:MOTIF_PANGLOSS_EXE)")) -Force:$Force -Snapshot $treeSnapshot
if ($interfaceGate.Skip) { Write-GateSkipped 'PanGloss interface gate' }
else {
Write-Step 'PanGloss interface gate'
$interfaceGateArguments = @{
    RepositoryRoot = $repoRoot
    PinnedParserPath = $parserTarget
    Configuration = $Configuration
}
if (-not [string]::IsNullOrWhiteSpace($env:MOTIF_PANGLOSS_EXE)) {
    $interfaceGateArguments.ParserPath = $env:MOTIF_PANGLOSS_EXE
}
if ($Configuration -eq 'Release' -or $env:CI -match '^(?i:true|1|yes)$') {
    $interfaceGateArguments.RequireParser = $true
}
& (Join-Path $repoRoot 'tools/Test-PanGlossInterfaces.ps1') @interfaceGateArguments
if ($LASTEXITCODE -ne 0) {
    Write-Host 'PanGloss interface gate failed.' -ForegroundColor Red
    Exit-Run 1
}
Complete-MotifGate $interfaceGate -State @(Get-MotifFileState -RepoRoot $repoRoot -RelativePath @(Get-MotifOutputFiles -RepoRoot $repoRoot -Configuration $Configuration))
}

# A run that could not stage the parser passed with a warning; the next one tries again.
if ($treeSnapshot -and -not $stagingFailed) {
    Complete-MotifGate $buildGate -State @(Get-MotifBuildState -RepoRoot $repoRoot -Configuration $Configuration -Snapshot $treeSnapshot)
}
Write-StepTimes
Write-Host ''
$hygieneText = if ($SkipHygiene) { 'hygiene skipped' } else { 'grammar-data guard, comment, documentation hygiene' }
Write-Host "Build OK: $hygieneText, restore, $targetText compiles and PanGloss interface gate all passed." -ForegroundColor Green
Exit-Run 0
}
finally {
    Add-MotifReceipt -RepoRoot $repoRoot -Log runs -Value ([ordered]@{
        tree = $receiptSource.tree; mergeBase = $receiptSource.mergeBase
        mode = 'build'; target = $targetText; worktree = $repoRoot; head = (Get-MotifHeadSha -RepoRoot $repoRoot)
        buildSeconds = $script:buildSeconds
        totalSeconds = [Math]::Round($runClock.Elapsed.TotalSeconds, 1); exitCode = $(if ($null -eq $script:runExit) { 1 } else { $script:runExit })
    } + (Stop-MotifCompileCount $compileCount -Known ($script:runExit -eq 0)))
    try {
        if ($compilerPipe -and -not (Test-MotifWarmCompilerPipe $compilerPipe)) { $null = Stop-MotifCompilerServer -PipeName $compilerPipe }
        if (-not $NoProcessSweep) {
            Stop-MotifStaleProcesses -RepoRoot $repoRoot -LockHandle $processLock
        }
    }
    finally {
        # This script also runs inside a caller's shell, where a leftover value would look like the caller's choice.
        $env:UseSharedCompilation = $callerSharedCompilation
        $env:SharedCompilationId = $callerCompilationId
        Exit-MotifWorktreeLock -LockHandle $processLock
    }
}
