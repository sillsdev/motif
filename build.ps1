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

  The design-token gate is the same idea for the App's look: a view styles itself from Intent and Component
  keys, never from a raw colour or size, so the look changes in one place.

  .PARAMETER Configuration
  MSBuild configuration. Defaults to Debug, matching a bare `dotnet build`.

  .PARAMETER Project
  Restore and build tests/<Project>/<Project>.csproj and its references, not Motif.sln. Several projects may be
  named as a comma-separated list; they build one after another and share the references they have in common.
  For the named test projects,
  hygiene gates, ICU/PanGloss staging and the runtime interface gate still run. That gate separately builds
  tools/SampleProjects outside the test project's reference graph to generate disposable probe projects.
  The test project (through SIL.Motif.Tests.Support) builds the CLI and worker apphosts its tests start.

.PARAMETER SkipHygiene
  Compile without the grammar-data guard and the comment, documentation, design-token and localization gates. For
  bisecting a build break, and for CI's linux-build job, whose sibling linux-checks job runs those gates
  (-HygieneOnly) in parallel; the required aggregate needs both, so nothing they catch is let through.

.PARAMETER HygieneOnly
  Run the grammar-data guard and the four hygiene gates, then stop before restore and compile. CI's linux-checks job
  runs this beside the build. Cannot be combined with -SkipHygiene or -Project.

.PARAMETER FullGrammarScan
  Make the grammar-data worktree guard read every tracked file. By default, outside CI, it reads only the files that differ
  from the merge-base with origin/main plus untracked files, because the rest are byte-identical to commits that
  main's range and tip checks already vetted. CI, and a checkout with no origin/main, always scan everything.

.PARAMETER STILE_SEED_PRODUCER
  Environment variable, not a parameter. "1" turns seed-producer mode on (stile's follow-main sets it). Unset, empty
  or "0" mean off, a normal build; any other value throws. Seed mode skips the checks CI already runs: the
  grammar-data guard, comment, documentation, design-token and localization hygiene, the PanGloss interface gate and
  the Help golden. Everything a worktree restores still compiles, and ICU and the pinned PanGloss are staged.
  Each step then prints `seed-step <slug> <seconds>` (seconds with one invariant-culture decimal), a skipped step
  prints `seed-step <slug> skipped`, and the last line is `seed-step total <seconds>`. -HygieneOnly cannot be combined.
  tools/SampleProjects is in Motif.sln, so it still compiles and its obj dir is in the seed.
  Seed mode also builds with a shared Roslyn compiler server (UseSharedCompilation=true) on a pipe private to this
  worktree (SharedCompilationId motif-seed-<hash of the worktree path>), so it never joins another agent's server. A
  Contract plus Commands bump measured about 43% less CPU (about 600 s against 1060 s) and 49% less build-step
  time. MSBuild node reuse stays off, so no MSBuild node outlives the build. The server is ended at the end of
  build.ps1, in a finally block so a failed build ends it too; only the process on that pipe is killed. A normal build
  keeps the sandbox policy (no compiler server, no node reuse). A caller-set UseSharedCompilation or SharedCompilationId wins; a caller-set
  SharedCompilationId names a server the caller owns, so build.ps1 does not shut it down.

.PARAMETER NoProcessSweep
Keep the worktree lock and process policy but skip stale-process cleanup.

.PARAMETER Force
  Run every gate, ignoring the stamps under bin/.cache/gate-stamps. Without it, a gate is skipped only when the hash of
  all its inputs equals the hash at its last pass; a gate whose last run failed has no stamp and always runs. CI never
  uses stamps; an unknown caller (a rig or lane gate) is strict too. Stamps are on only with MOTIF_GATE_STAMPS=1 or
  after -EnableGateStamps has marked this worktree (MOTIF_GATE_STAMPS=0 turns them off).

.PARAMETER EnableGateStamps
  Mark this worktree so its later build.ps1 and test.ps1 runs skip gates whose inputs are unchanged.

  .NOTES
  MSBuild node count: restore and build pass -m:N. N is MOTIF_BUILD_NODES when that is a positive whole
  number; otherwise there is no cap on CI (the CI variable is true, 1 or yes) and a quarter of the
  processors, at least two, on a developer machine, where many worktrees build at once.

  .PARAMETER BinaryLog
  Write an MSBuild binary log of the compile to this path (relative paths are under the repository root). stile's seed
  no-op check (`[build.incremental]` in .stile/manifest.toml) replays it and counts CoreCompile executions.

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
    [switch] $FullGrammarScan,
    [switch] $NoProcessSweep,
    [switch] $Force,
    [switch] $EnableGateStamps,
    [string] $BinaryLog
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = $PSScriptRoot
# Seed producer mode (follow-main); any other value fails.
$seedProducerRaw = $env:STILE_SEED_PRODUCER
if ($null -ne $seedProducerRaw -and $seedProducerRaw -ne '' -and $seedProducerRaw -notin @('0', '1')) {
    throw "STILE_SEED_PRODUCER must be 1, 0 or unset, not '$seedProducerRaw'."
}
$seedProducer = $seedProducerRaw -eq '1'
$runClock = [Diagnostics.Stopwatch]::StartNew()
$script:runExit = $null
$script:admission = $null
$script:admitWait = 0.0
$script:buildSeconds = 0.0
# Exit here so the receipt records the code; an exception leaves it null (recorded as 1).
function Exit-Run { param([int] $Code) $script:runExit = $Code; exit $Code }
if (Test-Path -LiteralPath (Join-Path $repoRoot 'bin/.seed-incomplete')) {
    Import-Module (Join-Path $repoRoot 'tools/MotifBuildSeed.psm1') -Force
    Write-Host (Clear-MotifIncompleteSeed -RepoRoot $repoRoot)
}
if ($HygieneOnly -and ($SkipHygiene -or $Project)) { throw '-HygieneOnly cannot be combined with -SkipHygiene or -Project.' }
if ($seedProducer -and $HygieneOnly) { throw 'STILE_SEED_PRODUCER=1 builds a seed; it cannot be combined with -HygieneOnly.' }
# Seed mode skips every pure check CI runs; see the .PARAMETER STILE_SEED_PRODUCER help.
if ($seedProducer) { $SkipHygiene = $true }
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
if (-not $IsWindows -and -not $HygieneOnly) { Assert-MotifStagedIcu -RepoRoot $repoRoot }
Import-Module (Join-Path $repoRoot 'tools/MotifProcessHygiene.psm1') -Force
Import-Module (Join-Path $repoRoot 'tools/MotifBuildReceipts.psm1') -Force
# Seed mode first, so its compiler server is set before the sandbox policy fills the unset values.
if ($seedProducer) { Set-MotifSeedCompilerPolicy -RepoRoot $repoRoot }
Set-MotifBuildProcessPolicy
$processLock = Enter-MotifWorktreeLock -RepoRoot $repoRoot -Context 'Motif build'

try {
    New-Item -ItemType Directory -Force -Path $env:NUGET_PACKAGES | Out-Null
    if (-not $NoProcessSweep) {
        Stop-MotifStaleProcesses -RepoRoot $repoRoot -LockHandle $processLock
    }

$stepTimes = [System.Collections.Generic.List[object]]::new()
$stepClock = $null
$stepName = $null
# Seed mode prints one parseable line per finished step: `seed-step <name with underscores> <seconds>`.
function Complete-StepClock {
    $seconds = $script:stepClock.Elapsed.TotalSeconds
    $script:stepTimes.Add([pscustomobject]@{ Name = $script:stepName; Seconds = $seconds })
    if ($seedProducer) {
        $slug = ($script:stepName -replace '[^A-Za-z0-9.]+', '_').Trim('_')
        Write-Host ('seed-step {0} {1}' -f $slug, $seconds.ToString('F1', [Globalization.CultureInfo]::InvariantCulture))
    }
}
function Write-SeedSkipped {
    param([string] $Slug)
    if ($null -ne $script:stepClock) { Complete-StepClock; $script:stepClock = $null }
    Write-Host "seed-step $Slug skipped"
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
    if ($seedProducer) { Write-Host ('seed-step total {0}' -f $runClock.Elapsed.TotalSeconds.ToString('F1', [Globalization.CultureInfo]::InvariantCulture)) }
    Write-Host ''
    Write-Host 'Build gate step times:'
    foreach ($step in $script:stepTimes) { Write-Host ('  {0,7:N1} s  {1}' -f $step.Seconds, $step.Name) }
}

Import-Module (Join-Path $repoRoot 'tools/MotifGateStamp.psm1') -Force
# One hash of the whole working tree (edits and new files included) keys every gate that reads the tree.
$treeSnapshot = Get-MotifTreeSnapshot -RepoRoot $repoRoot
$treeHash = if ($treeSnapshot) { $treeSnapshot.Hash }
if ($EnableGateStamps) { Enable-MotifGateStamps -RepoRoot $repoRoot }
function Get-GateKey {
    param([string] $Name, [string[]] $Extra = @())
    if ($null -eq $treeSnapshot) { return $null }
    Get-MotifGateKey -Part (@($Name, $treeSnapshot.Hash, $Configuration) + $Extra)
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

if ($seedProducer) { Write-SeedSkipped 'grammar_data_worktree_guard' }
elseif ($SkipHygiene) { Write-Step 'grammar-data worktree guard -- SKIPPED (-SkipHygiene)' }
else {
$grammarGate = Get-MotifGrammarGuardGate -RepoRoot $repoRoot -Snapshot $treeSnapshot -FullScan:$FullGrammarScan -Force:$Force
if ($grammarGate.Skip) { Write-GateSkipped 'grammar-data worktree guard' }
else {
    Write-Step 'grammar-data worktree guard'
    $grammarGuardArguments = @('-Mode', 'Worktree', '-RepositoryRoot', $repoRoot)
    if (-not $FullGrammarScan) { $grammarGuardArguments += '-Changed' }
    & pwsh -NoProfile -File (Join-Path $repoRoot 'tools/Check-GrammarData.ps1') @grammarGuardArguments
    if ($LASTEXITCODE -ne 0) {
        Write-Host 'Grammar-data worktree guard failed.' -ForegroundColor Red
        Exit-Run $LASTEXITCODE
    }
    Complete-MotifGate $grammarGate
}
}

if ($seedProducer) { Write-SeedSkipped 'hygiene' }
elseif ($SkipHygiene) {
    Write-Step 'comment, documentation, design-token, test and localization hygiene -- SKIPPED (-SkipHygiene)'
}
else {
    $commentGate = Start-MotifGate -RepoRoot $repoRoot -Name 'comment-hygiene' -Key (Get-GateKey 'comment-hygiene') -Force:$Force -TreeHash $treeHash
    if ($commentGate.Skip) { Write-GateSkipped 'comment hygiene' }
    else {
        Write-Step 'comment hygiene'
        Push-Location $repoRoot
        try { & dotnet run --file tools/CommentHygiene/comment-hygiene.cs --artifacts-path (Get-MotifToolArtifactsPath $repoRoot 'comment-hygiene') }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) {
            Write-Host ''
            Write-Host 'Comment hygiene failed. Run: dotnet run tools/CommentHygiene/comment-hygiene.cs -- -List' -ForegroundColor Red
            Exit-Run 1
        }
        Complete-MotifGate $commentGate
    }

    $docsGate = Start-MotifGate -RepoRoot $repoRoot -Name 'docs-hygiene' -Key (Get-GateKey 'docs-hygiene') -Force:$Force -TreeHash $treeHash
    if ($docsGate.Skip) { Write-GateSkipped 'documentation hygiene' }
    else {
        Write-Step 'documentation hygiene'
        & (Join-Path $repoRoot 'tools/DocsHygiene/Check-Docs.ps1') -Root $repoRoot
        if ($LASTEXITCODE -ne 0) { Exit-Run 1 }
        Complete-MotifGate $docsGate
    }

    $tokenGate = Start-MotifGate -RepoRoot $repoRoot -Name 'token-hygiene' -Key (Get-GateKey 'token-hygiene') -Force:$Force -TreeHash $treeHash
    if ($tokenGate.Skip) { Write-GateSkipped 'design-token hygiene' }
    else {
        Write-Step 'design-token hygiene'
        Push-Location $repoRoot
        try { & dotnet run --file tools/TokenHygiene/token-hygiene.cs --artifacts-path (Get-MotifToolArtifactsPath $repoRoot 'token-hygiene') }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) {
            Write-Host ''
            Write-Host 'Design-token hygiene failed. Run: dotnet run --file tools/TokenHygiene/token-hygiene.cs' -ForegroundColor Red
            Exit-Run 1
        }
        Complete-MotifGate $tokenGate
    }

    $testGate = Start-MotifGate -RepoRoot $repoRoot -Name 'test-hygiene' -Key (Get-GateKey 'test-hygiene') -Force:$Force -TreeHash $treeHash
    if ($testGate.Skip) { Write-GateSkipped 'test hygiene' }
    else {
        Write-Step 'test hygiene'
        Push-Location $repoRoot
        try { & dotnet run --file tools/TestHygiene/test-hygiene.cs --artifacts-path (Get-MotifToolArtifactsPath $repoRoot 'test-hygiene') }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) {
            Write-Host ''
            Write-Host 'Test hygiene failed. Run: dotnet run --file tools/TestHygiene/test-hygiene.cs -- -List' -ForegroundColor Red
            Exit-Run 1
        }
        Complete-MotifGate $testGate
    }

    $localizationGate = Start-MotifGate -RepoRoot $repoRoot -Name 'localization-hygiene' -Key (Get-GateKey 'localization-hygiene') -Force:$Force -TreeHash $treeHash
    if ($localizationGate.Skip) { Write-GateSkipped 'localization hygiene (report only)' }
    else {
        Write-Step 'localization hygiene (report only)'
        Push-Location $repoRoot
        try { & dotnet run --file tools/LocalizationHygiene/localization-hygiene.cs --artifacts-path (Get-MotifToolArtifactsPath $repoRoot 'localization-hygiene') }
        finally { Pop-Location }
        $global:LASTEXITCODE = 0
        Complete-MotifGate $localizationGate
    }
}

if ($HygieneOnly) {
    Write-StepTimes
    Write-Host ''
    Write-Host 'Hygiene OK: grammar-data guard, comment, documentation, design-token, test and localization gates passed.' -ForegroundColor Green
    Exit-Run 0
}

Write-Step 'restore inputs and build prep'
$restoreModule = Join-Path $repoRoot 'tools/MotifRestore.psm1'
Import-Module $restoreModule -Force

$buildNodes = Get-MotifBuildNodeLimit
$nodeText = if ($buildNodes -gt 0) { "-m:$buildNodes" } else { 'no node cap' }
$nodeArguments = @(if ($buildNodes -gt 0) { "-m:$buildNodes" })
if ($BinaryLog) {
    $binaryLogPath = [IO.Path]::GetFullPath($BinaryLog, $repoRoot)
    $nodeArguments += "-bl:$binaryLogPath"
}

# Restore runs again when a restore input or an assets file changed.
$assetsFiles = if ($treeSnapshot) { @(Get-MotifAssetsFiles -Snapshot $treeSnapshot) } else { @() }
function Invoke-StampedRestore {
    param([string] $Target, [string] $Label, [string] $FailureText)
    $relativeTarget = [IO.Path]::GetRelativePath($repoRoot, $Target) -replace '\\', '/'
    $restoreKey = if ($treeSnapshot) { Get-MotifRestoreGateKey -Snapshot $treeSnapshot -RelativeTarget $relativeTarget }
    $restoreGate = Start-MotifGate -RepoRoot $repoRoot -Name "restore-$($relativeTarget -replace '[/\\]', '_')" -Key $restoreKey -Force:$Force -TreeHash $treeHash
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

# The compile is skipped only when the tree is unchanged and the assemblies it left are the ones it left.
function Invoke-StampedBuild {
    param([string] $Target, [string] $Label, [string] $FailureText)
    $relativeTarget = [IO.Path]::GetRelativePath($repoRoot, $Target) -replace '\\', '/'
    $buildGate = Get-MotifCompileGate -RepoRoot $repoRoot -Configuration $Configuration -Target $relativeTarget -Snapshot $treeSnapshot -Force:$Force
    if ($buildGate.Skip) { Write-GateSkipped "dotnet build $Label"; return }
    Write-Step "dotnet build $Label ($Configuration, $nodeText)"
    & dotnet build $Target --configuration $Configuration --nologo --no-restore @nodeArguments
    if ($LASTEXITCODE -ne 0) {
        Write-Host ''
        Write-Host $FailureText -ForegroundColor Red
        Exit-Run 1
    }
    Write-MotifSourceSet -RepoRoot $repoRoot
    Complete-MotifGate $buildGate -State @(Get-MotifFileState -RepoRoot $repoRoot -RelativePath @(Get-MotifOutputAssemblies -RepoRoot $repoRoot -Configuration $Configuration))
}

# Lease the MSBuild nodes the restore and compile run, until the compile ends.
$leaseNodes = if ($buildNodes -gt 0) { $buildNodes } else { [Environment]::ProcessorCount }
Write-Step 'admission lease'
$script:admission = Enter-MotifAdmission -Jobs $leaseNodes
$script:admitWait = $script:admission.WaitSeconds
$buildClock = [Diagnostics.Stopwatch]::StartNew()
foreach ($buildTarget in $buildTargets) {
    $targetName = if ($Project) { [IO.Path]::GetFileNameWithoutExtension($buildTarget) } else { 'Motif.sln' }
    Invoke-StampedRestore -Target $buildTarget -Label $targetName -FailureText 'Restore failed.'
    Invoke-StampedBuild -Target $buildTarget -Label $targetName -FailureText 'Build failed.'
}

if ($Project) {
    $sampleProjectsTarget = Join-Path $repoRoot 'tools/SampleProjects/SIL.Motif.SampleProjects.csproj'
    Invoke-StampedRestore -Target $sampleProjectsTarget -Label 'SIL.Motif.SampleProjects' -FailureText 'SampleProjects restore failed.'
    Invoke-StampedBuild -Target $sampleProjectsTarget -Label 'SIL.Motif.SampleProjects' -FailureText 'SampleProjects build failed.'
}

$script:buildSeconds = [Math]::Round($buildClock.Elapsed.TotalSeconds, 1)
Exit-MotifAdmission $script:admission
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
    Write-Host "PanGloss was not staged beside the product: $($_.Exception.Message)" -ForegroundColor Yellow
    Write-Host 'The window and CLI from this build need MOTIF_PANGLOSS_EXE until it is.' -ForegroundColor Yellow
}

$parserHashes = foreach ($parserFile in @($parserTarget, $env:MOTIF_PANGLOSS_EXE)) {
    if (-not [string]::IsNullOrWhiteSpace($parserFile) -and (Test-Path -LiteralPath $parserFile -PathType Leaf)) { (Get-FileHash -LiteralPath $parserFile).Hash } else { 'absent' }
}
$interfaceStrict = $Configuration -eq 'Release' -or $env:CI -match '^(?i:true|1|yes)$'
$interfaceGate = Start-MotifGate -RepoRoot $repoRoot -Name "interface-gate-$Configuration" `
    -Key (Get-GateKey 'interface-gate' @("strict=$interfaceStrict", "parsers=$($parserHashes -join ',')", "exe=$($env:MOTIF_PANGLOSS_EXE)")) -Force:$Force -TreeHash $treeHash
if ($seedProducer) { Write-SeedSkipped 'pangloss_interface_gate' }
elseif ($interfaceGate.Skip) { Write-GateSkipped 'PanGloss interface gate' }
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
Complete-MotifGate $interfaceGate -State @(Get-MotifFileState -RepoRoot $repoRoot -RelativePath @(Get-MotifOutputAssemblies -RepoRoot $repoRoot -Configuration $Configuration))
}

$helpGate = Start-MotifGate -RepoRoot $repoRoot -Name "help-golden-$Configuration" -Key (Get-GateKey 'help-golden') -Force:$Force -TreeHash $treeHash
if ($seedProducer) { Write-SeedSkipped 'help_golden' }
elseif ($helpGate.Skip) { Write-GateSkipped 'Help golden' }
else {
    Write-Step 'Help golden'
    Import-Module (Join-Path $repoRoot 'tools/MotifHelpGolden.psm1') -Force
    $helpDiffers = Compare-MotifHelpGolden -RepoRoot $repoRoot -Configuration $Configuration
    if ($helpDiffers) {
        Write-Host ''
        Write-Host "Help golden is stale; entries that differ: $($helpDiffers -join ', ')" -ForegroundColor Red
        Write-Host "Regenerate with: pwsh ./tools/Update-HelpGolden.ps1 -Configuration $Configuration" -ForegroundColor Red
        Exit-Run 1
    }
    Complete-MotifGate $helpGate -State @(Get-MotifFileState -RepoRoot $repoRoot -RelativePath @(Get-MotifOutputAssemblies -RepoRoot $repoRoot -Configuration $Configuration))
}

# A clean Debug build of an origin/main commit is saved as a build seed; a failed save fails the build.
if ($Configuration -eq 'Debug' -and -not $Project) {
    Write-Step 'build seed'
    Import-Module (Join-Path $repoRoot 'tools/MotifBuildSeed.psm1') -Force
    try { Write-Host (Save-MotifBuildSeed -RepoRoot $repoRoot) }
    catch {
        Write-Host "The build itself succeeded; only the build seed failed: $($_.Exception.Message)" -ForegroundColor Red
        Write-StepTimes
        Exit-Run 1
    }
}

Write-StepTimes
Write-Host ''
$hygieneText = if ($seedProducer) { 'seed producer, hygiene, interface gate and Help golden skipped' } elseif ($SkipHygiene) { 'hygiene skipped' } else { 'grammar-data guard, comment, documentation and design-token hygiene' }
$gateText = if ($seedProducer) { '' } else { ', PanGloss interface gate and Help golden all passed' }
Write-Host "Build OK: $hygieneText, restore, $targetText compiles$gateText." -ForegroundColor Green
Exit-Run 0
}
finally {
    Exit-MotifAdmission $script:admission
    Add-MotifReceipt -RepoRoot $repoRoot -Log runs -Value ([ordered]@{
        mode = 'build'; target = $targetText; worktree = $repoRoot; head = (Get-MotifHeadSha -RepoRoot $repoRoot)
        admitWaitSeconds = $script:admitWait; buildSeconds = $script:buildSeconds
        totalSeconds = [Math]::Round($runClock.Elapsed.TotalSeconds, 1); exitCode = $(if ($null -eq $script:runExit) { 1 } else { $script:runExit }) })
    try {
        try {
            if (-not $NoProcessSweep) {
                Stop-MotifStaleProcesses -RepoRoot $repoRoot -LockHandle $processLock
            }
        }
        finally {
            # Seed mode's warm compiler server uses this worktree's own pipe; none stays, even on failure.
            if ($seedProducer) { $null = Stop-MotifSeedCompiler -RepoRoot $repoRoot }
        }
    }
    finally { Exit-MotifWorktreeLock -LockHandle $processLock }
}
