<#
  .SYNOPSIS
  Run the Unit and Integration test levels, the System level, or the full suite with -All (CI; see -AllHere).

  .DESCRIPTION
  With no level switch, this runs Unit and Integration only for a quick developer loop. That default
  run is not a merge gate. Pass -All for every level; CI and release validation use that mode. Unless
  -SkipBuild is passed, the script runs build.ps1 first so the comment gate and compile precede tests.

  The suite needs no project or checkout from outside this repo: every LibLCM project it exercises is
  built at run time by `NewLangProjFixture` and seeded by `SeededProject`. The one external dependency
  that remains is the `pangloss` executable, a separate Rust build gated by `RealParserFactAttribute` and `RealParserTheoryAttribute`
  -- those tests skip, rather than fail, when it is not built.

  Each test project runs in one or more separate processes, with concurrent processes capped at 0.6 of the
  available processor count and at one per 2 GB of memory (at least two, at most twelve; MOTIF_TEST_PROCESSES sets it). The gate is bound by
  total process time. Machine-wide test slots still bound how many suites run at once. Classes that open a LibLCM cache share a serialized xUnit collection within their
  assembly, because two caches opening in one process race; a project that declares
  <MotifTestShards>N</MotifTestShards> is split by test class into N processes, which cannot race, so its
  LibLCM tests run N at a time. Classes are dealt to shards by the seconds tests/test-shard-weights.json records
  for them (renew it with tools/Update-TestShardWeights.ps1 after a full run); a class the file does not know
  still runs. Projects are discovered from Motif.sln and their IsTestProject declarations.
  New test projects are included automatically.

  No process the run starts can show a Windows crash dialog. The script sets the error mode that suppresses
  it before anything else starts, and Windows hands that mode to every child: dotnet, the test hosts, and
  every motif, runner and parser process they launch, whatever build they come from. A crash is still
  reported, through the exit code, standard error and the Windows event log.

  .PARAMETER Configuration
  MSBuild configuration. Must match what build.ps1 produced, since the suite runs with --no-build.

  .PARAMETER SkipBuild
  Reuse the existing binaries and skip the build gate. For re-running a suite you just built, or for several
  filtered calls after one `build.ps1 -Project A,B`. It refuses, naming the newest source, when a selected test
  assembly is missing or older than a source that feeds the build, so it cannot run stale binaries. CI is exempt.

  .PARAMETER All
  Run Unit, Integration and System tests. This is the merge-gate mode, and CI runs it. Outside CI (CI=true) it is
  refused unless a -Filter narrows it, the -Project list is recorded at 1000 test-seconds or less
  (tests/test-project-seconds.json), or -AllHere gives a reason. -BuildMap, -Coverage, -RunShard and a -Project
  list above that limit are refused the same way. Outside CI no run builds the portable package: its one test,
  PortableWorkerPackageTests, is skipped with a line saying so, unless -Filter names it.

  .PARAMETER AllHere
  Run a refused selection on a developer machine, saying why: -AllHere "<reason>". Alone it implies -All; beside
  -Project, -Coverage, -RunShard or -System it keeps their levels. The reason is printed and recorded in the receipt.

  .PARAMETER Quarantined
  Run only the quarantined tests, at every level. A known flake is tagged [Trait("Quarantine", "#NNN")], or [Trait("QuarantineOffLinux", "#NNN")] when it fails only on
  Windows and macOS and Linux keeps gating on it (NNN is its
  issue) and is excluded from every other run, so it cannot fail the merge gate; CI reads it in the non-failing
  quarantined step of each pull request's Windows and macOS build-and-test jobs and its linux-quarantined job. Without -Project, only the test projects that hold a quarantined test run. Remove the
  trait in the PR that fixes the flake.

  .PARAMETER System
  Run only System tests, without selecting the full suite.

  .PARAMETER Project
  Run only the named test project, and build only it (build.ps1 -Project) rather than Motif.sln. Name several as a
  comma-separated list (-Project A,B) to run them in one call, so they share the process cap and the machine-wide
  slot instead of adding their times together; each listed project is built, as a run of that project alone would.
  -Filter applies to every listed project, so one call builds once and filters them all. A -Project run also skips the tooling regression scripts (offline
  restore, tool environment, resource sizing, test artifact plan, process hygiene, release version, publication
  policy, capture screens); a run without -Project is the full run that CI and landing batches use, and runs them.

  Order of waits: on Linux, room in memory for the test scratch (at most three minutes, on CI too, no slot held),
  then the test slot, then the test processes start. Short of room the run takes fewer test processes, and it fails
  when not even one fits; only MOTIF_TEST_NO_TMPFS=1 puts the scratch on the disk. Admission belongs to whoever runs the script: `stile run --class normal -- pwsh ./test.ps1 ...`.

  A filtered run waits for a machine-wide test slot too. MOTIF_TEST_SLOTS=0 skips the wait when an outside
  scheduler already admits runs.

  .PARAMETER Filter
  Run only matching tests in the selected projects, using the VSTest filter syntax. Each project prints how many
  tests ran under the filter ("filter matched N tests", from its results file); only a project with no results
  lists its tests, to tell a filter that matches nothing from one that matches tests at other levels. A run in which the filter matches no test in any
  selected project fails: a typo must not read as green. A project that matches none while another matches some
  is reported and does not fail the run.

  .PARAMETER AllowEmptyFilter
  Let a -Filter that matches nothing pass, for a filter that is expected to select nothing on this platform.

  .NOTES
  Idle scheduling class: when this process runs under SCHED_IDLE (chrt -i 0) or MOTIF_IDLE_CLASS=1, it takes the CPU
  nobody else wants. MSBuild nodes, xUnit threads per host and the halved shards are raised toward the core count,
  bounded by the memory budget; at normal priority the caps stay as they were. MOTIF_IDLE_CLASS=0 turns this off.

  .PARAMETER Coverage
  Collect line coverage with coverlet (restored on demand into the shared NuGet packages folder; no project
  references it) and write coverage-summary.md and coverage-summary.json under
  bin/<Configuration>/test-results/coverage/: one row per Motif assembly, plus a subtotal over every source file
  in a Parsimony or Retirement folder. Off by default, and a normal run pays nothing for it. Instrumented
  tests run slower, and the summary covers only the projects this run selected, so pair it with -Project.
  Coverlet instruments the product assemblies in place and its trackers use machine-wide mutexes, so concurrent
  test processes corrupt each other. -Coverage therefore runs one process per project and one project at a time
  (no shards). If a process aborts or reports no results, no percentage is printed: the coverage is incomplete
  and the process is named.

  .PARAMETER Changed
  The default when no other scope switch (-All, -System, -Project, -Filter, -BuildMap, -Coverage, -Quarantined, -RunShard,
  -PlanShards) is given. With no usable map it fetches one with tools/Get-TestMap.ps1, then refuses with how to get one or to
  pass -All; it never runs a partial set it cannot vouch for. Run only the test classes the current diff can affect, for a landing that should take a minute or two. The diff is
  `git diff <Base>` plus untracked files. A class is selected when the coverage map says it executes a changed
  source file, when it is declared in a changed or added test file, or when it is in the smoke set
  (tests/test-smoke-classes.txt); every selected class runs at every level, as under -All. Each selected class is
  printed with its seconds and the reason. Anything the map cannot vouch for runs the full suite instead, with the
  reason printed: no map, a map from another history or more than -MaxMapAge commits old (-Changed then stops instead of running the suite: get a map with tools/Get-TestMap.ps1), a build, project or
  tooling file, new shared test code, a source file outside src/ and tests/, or a data file no source names. The
  tooling regression scripts run only in that fallback. -All stays the full gate; docs/testing-changed-files.md has
  the rules. Outside CI a selection above 1000 recorded test-seconds, the full-suite fallback included, is capped:
  the changed test classes run, then the closest classes that fit; the output and the run receipt say what was left
  out and that the run is not a full check.

  .PARAMETER Base
  The ref -Changed diffs against. Defaults to the merge-base of HEAD with origin/main, then with main.

  .PARAMETER Explain
  With -Changed, print the selection and its reasons, and the estimated time, then stop: nothing is built or run.

  .PARAMETER BuildMap
  Build the coverage map -Changed reads: one full-suite run under coverlet (restored on demand; no project references
  it) in which every test process runs one class at a time in a private copy of its test folder, and
  SIL.Motif.Tests.Support records which source files each class executed. It takes about as long as the full gate
  plus instrumentation, so the daily test-map.yml run builds it and uploads it as the test-map-<sha> artifact;
  tools/Get-TestMap.ps1 downloads the newest one for an ancestor of HEAD (the workflow runs it per shard with -RunShard and
  merges the partial maps with Merge-MotifCoverageMapFiles). The map goes to
  <git common dir>/motif-test-map/coverage-map-<HEAD sha>.json, shared by every worktree, or to -MapPath.

  .PARAMETER AllowFailedTests
  With -BuildMap: exit 0 when tests failed but every run finished and produced results. The failed classes are flagged in the
  map and always selected. A run that crashed, reported no results or never started still fails, and so does a tooling regression.

  .PARAMETER MapPath
  The coverage map file -Changed reads and -BuildMap writes.

  .PARAMETER MaxMapAge
  The most commits the map's commit may trail HEAD before -Changed stops. Default 200.

  .PARAMETER NoProcessSweep
  Keep the worktree lock and process policy but skip stale-process cleanup.

  .PARAMETER PlanShards
  Print, and write to -PlanPath, how CI would deal the selected test runs (one process each: a project, or one in-project shard of a
  project) into at most this many shard jobs, then stop. Every run is assigned to exactly one shard, and the script throws if the
  assignment covers a run twice or not at all. The count is the recorded seconds over -ShardTargetSeconds, capped at this
  number and at the number of runs.

  .PARAMETER PlanPath
  Where -PlanShards writes its JSON plan. Defaults to bin/<Configuration>/test-run-plan.json.

  .PARAMETER ShardTargetSeconds
  The recorded process seconds one CI shard should hold (a shard runs three processes at a time); -PlanShards uses it to choose fewer shards for a small selection. Default 1000.

  .PARAMETER RunShard
  Run only shard K of N (written K/N, K from 0) of the selected test runs, dealt by the same rule as -PlanShards. Shard 0 also runs
  the tooling regressions and the process hygiene regression, which a run without -Project runs once; the other shards skip them.
  The shard writes run-shard.json beside its results, naming the runs it was dealt.

  .PARAMETER ResultsSuffix
  Name the results folder test-results-<suffix> to keep results from separate runs.

  .PARAMETER HangDump
  Write a full memory dump of a test host that hangs, and of its children. Off by default: they are hundreds of
  megabytes each. The results, dumps included, then stay on disk under bin/<Configuration>.

  .NOTES
  Where results go. MOTIF_TEST_RESULTS_ROOT, when set, holds test-results[-suffix] and nothing removes it; CI and
  any tool that reads TRX afterwards set it. Without it, a Linux run keeps results and the fixture cache in its
  RAM scratch and removes them when it ends; bin/<Configuration>/test-results then holds only a note and, if the
  run failed or was interrupted, failure-report.txt. A run that is killed leaves them in /dev/shm until the next
  test run removes them. Windows, macOS, -Coverage, -HangDump and a run with MOTIF_TEST_NO_TMPFS=1 write
  bin/<Configuration>/test-results.

  On Linux the run records what it and the processes it waited for wrote to block devices (/proc/self/io).
  Pages the kernel writes to swap are not counted, RAM scratch that is swapped out included.

  An interrupted run exits 130.

  .EXAMPLE
  ./test.ps1
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Debug',
    [switch] $SkipBuild,
    [switch] $All,
    [string] $AllHere,
    [switch] $Quarantined,
    [switch] $System,
    [string[]] $Project,
    [string] $Filter,
    [switch] $AllowEmptyFilter,
    [switch] $Coverage,
    [switch] $Changed,
    [string] $Base,
    [switch] $Explain,
    [switch] $BuildMap,
    [switch] $AllowFailedTests,
    [string] $MapPath,
    [int] $MaxMapAge = 200,
    [switch] $NoProcessSweep,
    [ValidateRange(0, 64)]
    [int] $PlanShards,
    [string] $PlanPath,
    [double] $ShardTargetSeconds = 1000,
    [ValidatePattern('\A[0-9]+/[1-9][0-9]*\z')]
    [string] $RunShard,
    [ValidatePattern('\A[A-Za-z0-9-]+\z')]
    [string] $ResultsSuffix,
    [switch] $HangDump
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# pwsh -File hands -Project A,B over as one string, so a comma-separated list is split here.
$Project = @($Project | ForEach-Object { $_ -split '[,\s]+' } | Where-Object { $_ })
if ($PSBoundParameters.ContainsKey('Project') -and $Project.Count -eq 0) { throw '-Project names no test project.' }
if ($PSBoundParameters.ContainsKey('AllHere')) {
    if (-not $AllHere.Trim()) { throw '-AllHere needs a reason: -AllHere "<why this machine must run it>".' }
    if (-not ($Project -or $Coverage -or $RunShard -or $System)) { $All = [switch]::Present }
}
$gateClock = [Diagnostics.Stopwatch]::StartNew()
$phaseClocks = @{}
$phaseClocks['whole gate'] = $gateClock

# Windows hands this error mode to every process started from here, so no crash in the run shows a dialog.
if ($IsWindows) {
    Add-Type -Namespace Motif -Name ErrorMode -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern uint SetErrorMode(uint mode);
[System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern uint GetErrorMode();
'@
    # SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX, as CrashDialogs.Suppress sets.
    [void][Motif.ErrorMode]::SetErrorMode([Motif.ErrorMode]::GetErrorMode() -bor 0x8003)
}

# ADR 0030 makes headless checks the UI gate, so Linux tests must not connect to a desktop.
if ($IsLinux) {
    Remove-Item Env:DISPLAY -ErrorAction SilentlyContinue
    Remove-Item Env:WAYLAND_DISPLAY -ErrorAction SilentlyContinue
}

$repoRoot = $PSScriptRoot
Import-Module (Join-Path $repoRoot 'tools/MotifBuildReceipts.psm1') -Force
$ioStart = Get-MotifProcessIo
$ioAfterBuild = $null
# On Linux each step runs under a counter that also waits for what outlives it, so no step's writes go unseen.
$python = if ($IsLinux) { Get-Command python3 -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1 }
$countingPython = if ($python) { $python.Source }
$counterScript = Join-Path $repoRoot 'tools/motif-count-writes.py'
$uncounted = [Collections.Generic.List[string]]::new()
if ($IsLinux -and -not $countingPython) {
    $uncounted.Add('every step: python3 was not found, so a process that outlives its parent is not counted')
}
# Commands run inline, with no step of their own: what outlives one of them is in no figure.
$notMeasured = [Collections.Generic.List[string]]::new()
Import-Module (Join-Path $repoRoot 'tools/MotifChangedTests.psm1') -Force
$ciRun = Test-MotifCiRun
# Refused before anything is locked, swept or built.
if (-not (Confirm-MotifFullRun -All:$All -BuildMap:$BuildMap -Coverage:$Coverage -RunShard $RunShard -Quarantined:$Quarantined `
        -PlanShards $PlanShards -Project $Project -Filter $Filter -AllHere $AllHere -CI $ciRun `
        -ProjectSecondsPath (Join-Path $repoRoot 'tests/test-project-seconds.json'))) { exit 1 }
$solution = Join-Path $repoRoot 'Motif.sln'
$testsRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'tests')) + [IO.Path]::DirectorySeparatorChar
$env:MOTIF_DEVELOPER_COMMANDS = '1'
# Every per-user tool cache except the shared packages folder lives under bin/.cache in this checkout.
Import-Module (Join-Path $repoRoot 'tools/MotifToolEnvironment.psm1') -Force
Initialize-MotifToolEnvironment -RepoRoot $repoRoot
$ramTools = Use-MotifRamToolCache -RepoRoot $repoRoot
# Slots are machine-wide, so their folder is fixed before TEMP moves into this checkout.
Import-Module (Join-Path $repoRoot 'tools/MotifTestSlot.psm1') -Force
$testSlotDirectory = Get-MotifTestSlotDirectory
# Windows: a checkout folder Defender skips. Linux chooses later, when the memory the build used is free again.
$testTemporaryDirectory = Initialize-MotifTestTemporaryDirectory -RepoRoot $repoRoot
$scratch = $null
if ($testTemporaryDirectory -and $IsWindows) { Write-Host "Test temporary folder: $testTemporaryDirectory" }
Import-Module (Join-Path $repoRoot 'tools/MotifProcessHygiene.psm1') -Force
Set-MotifBuildProcessPolicy
$runClock = [Diagnostics.Stopwatch]::StartNew()
$script:runExit = $null
$script:buildSeconds = 0.0
$script:testSeconds = 0.0
$capped = $null
$resultsRoot = $null
$diskResultsRoot = $null
$resultsInRam = $false
$fixtureCache = $null
$jobs = $null
$portablePrepare = $null
$failureLogs = [Collections.Generic.List[string]]::new()
$failureReasons = [Collections.Generic.List[string]]::new()
$stoppedByError = $false
# Exit here so the receipt records the code; an exception leaves it null (recorded as 1).
function Exit-Run { param([int] $Code) $script:runExit = $Code; exit $Code }
$processLock = Enter-MotifWorktreeLock -RepoRoot $repoRoot -Context 'Motif tests'
$testSlot = $null
$callerResultsRoot = $env:MOTIF_TEST_RESULTS_ROOT
$callerPreparedRoot = $env:MOTIF_TEST_PREPARED_ROOT

try {
    # This run alone writes there: a test or script it starts must not inherit, and empty, the folder.
    Remove-Item Env:MOTIF_TEST_RESULTS_ROOT -ErrorAction SilentlyContinue
    if (-not $NoProcessSweep) {
        Stop-MotifStaleProcesses -RepoRoot $repoRoot -LockHandle $processLock
    }

# Short-lived, oversubscribed test processes spend CPU on tiering and spinning: 4 suites used 25% less without.
$env:DOTNET_TieredPGO = '0'
$env:DOTNET_ThreadPool_UnfairSemaphoreSpinLimit = '0'
$env:DOTNET_TC_CallCounting = '0'
# Shards take classes by recorded seconds, not by hash; tools/Update-TestShardWeights.ps1 renews the file.
$shardWeights = Join-Path $PSScriptRoot 'tests/test-shard-weights.json'
if (Test-Path $shardWeights) { $env:MOTIF_TEST_SHARD_WEIGHTS = $shardWeights }
# Failed test names are kept in a machine-wide file across runs; see TestFailureLog.
if (-not $env:MOTIF_TEST_FAILURE_LOG) { $env:MOTIF_TEST_FAILURE_LOG = Join-Path $testSlotDirectory 'test-failures.tsv' }
if ($All -and $System) { throw 'Choose either -All or -System.' }
if ($Changed -and ($All -or $System -or $Project -or $Filter -or $BuildMap)) {
    throw '-Changed selects its own classes; do not combine it with -All, -System, -Project, -Filter or -BuildMap.'
}
if ($AllowFailedTests -and -not $BuildMap) { throw '-AllowFailedTests applies only to -BuildMap.' }
if ($BuildMap -and ($System -or $Project -or $Filter -or $Coverage)) {
    throw '-BuildMap runs the whole suite; do not combine it with -System, -Project, -Filter or -Coverage.'
}
# A bare run tests what the diff can affect; every other scope switch names its own.
if (-not ($Changed -or $All -or $System -or $Project -or $Filter -or $BuildMap -or $Coverage -or $Quarantined -or $RunShard -or $PlanShards)) {
    $Changed = [switch]::Present
}
if ($Explain -and -not $Changed) { throw '-Explain belongs to -Changed.' }
if ($RunShard -and $PlanShards) { throw 'Choose either -RunShard or -PlanShards.' }
if (($RunShard -or $PlanShards) -and ($Changed -or $Coverage -or ($BuildMap -and $PlanShards))) {
    throw '-RunShard and -PlanShards deal the selected runs among CI jobs; do not combine them with -Changed or -Coverage (only -RunShard combines with -BuildMap).'
}
if ($BuildMap -and $RunShard -and -not $MapPath) {
    throw '-BuildMap with -RunShard writes a partial map that Merge-MotifCoverageMapFiles (tools/MotifChangedTests.psm1) combines; name it with -MapPath so it never lands in the shared map folder.'
}
$runShardIndex = $null
$runShardCount = 0
if ($RunShard) {
    $runShardIndex = [int] $RunShard.Split('/')[0]
    $runShardCount = [int] $RunShard.Split('/')[1]
    if ($runShardIndex -ge $runShardCount) { throw "-RunShard $RunShard names a shard past the last (shards count from 0)." }
}
if ($BuildMap) {
    $All = [switch]::Present
    Assert-MotifSymlinkSupport -Directory (Join-Path $repoRoot 'bin')
}
$levelSelection = if ($All -or $Changed) { 'All' } elseif ($System) { 'System' } else { 'Unit,Integration' }

$solutionProjectPaths = @{}
foreach ($line in Get-Content $solution) {
    if ($line -match '^Project\("[^"]+"\)\s*=\s*"[^"]+",\s*"([^"]+\.csproj)"') {
        $relativePath = $Matches[1].Replace('\', [IO.Path]::DirectorySeparatorChar)
        $projectPath = [IO.Path]::GetFullPath((Join-Path $repoRoot $relativePath))
        if ($projectPath.StartsWith($testsRoot, [StringComparison]::OrdinalIgnoreCase)) {
            $solutionProjectPaths[$projectPath] = $true
        }
    }
}

# Quarantine traits (see -Quarantined) are filtered out of every run but -Quarantined.
Import-Module (Join-Path $repoRoot 'tools/MotifQuarantine.psm1') -Force
$quarantineIssues = @{}
$quarantineProjects = @{}
$solutionTestDirs = @($solutionProjectPaths.Keys | ForEach-Object { $_.Substring($testsRoot.Length).Split([char[]]@('\', '/'))[0] })
foreach ($sourceFile in Get-ChildItem -LiteralPath $testsRoot -Filter '*.cs' -File -Recurse |
    Where-Object { $_.FullName -notmatch '[\\/](obj|bin)[\\/]' -and
        $solutionTestDirs -contains $_.FullName.Substring($testsRoot.Length).Split([char[]]@('\', '/'))[0] }) {
    foreach ($q in Get-QuarantineTrait -Path $sourceFile.FullName) {
        $trait = $q.Trait
        # The trait name is part of the key: the same issue can quarantine one test everywhere and another off Linux.
        if ($trait -eq 'QuarantineOffLinux' -and $IsLinux) { continue }
        $quarantineIssues["${trait}!=#$($q.Issue)"] = $trait
        $quarantineProjects[$sourceFile.FullName.Substring($testsRoot.Length).Split([char[]]@('\', '/'))[0]] = $true
    }
}
$quarantineFilter = if ($Quarantined) { (@($quarantineIssues.Values | Sort-Object -Unique | ForEach-Object { "$_~#" }) -join '|') }
    else { (@($quarantineIssues.Keys | Sort-Object | ForEach-Object { $_ }) -join '&') }
if ($Quarantined) {
    if ($System -or $Changed -or $BuildMap) { throw '-Quarantined runs by itself; do not combine it with -System, -Changed or -BuildMap.' }
    if ($quarantineIssues.Count -eq 0) { Write-Host 'No quarantined tests.'; Exit-Run 0 }
    $All = [switch]::Present
    $levelSelection = 'All'
    if (-not $Project) { $Project = @($quarantineProjects.Keys | Sort-Object) }
}
$runFilter = if ($quarantineFilter -and $Filter) { "($Filter)&$quarantineFilter" } elseif ($quarantineFilter) { $quarantineFilter } else { $Filter }

if ($Filter -and -not $Project) { throw '-Filter requires -Project.' }

# -Changed picks classes from the diff and the coverage map; unknown means everything.
$changedSelection = $null
$changedPlan = $null
$defaultMapDirectory = $null
if ($Changed -or $BuildMap) {
    $defaultMapDirectory = Get-MotifTestMapDirectory -RepoRoot $repoRoot
}
if ($Changed) {
    $mapToRead = $MapPath
    if (-not $mapToRead) {
        $mapToRead = Find-MotifTestMap -RepoRoot $repoRoot -Directory $defaultMapDirectory -MaxMapAge $MaxMapAge
        if (-not $mapToRead) {
            # Nothing usable is shared yet: fetch the newest CI-built map for an ancestor of HEAD.
            Write-Host '  no usable coverage map in the shared folder; fetching one with tools/Get-TestMap.ps1' -ForegroundColor Cyan
            Push-Location $repoRoot
            $notMeasured.Add('the coverage map download')
            try { & pwsh -NoProfile -File (Join-Path $repoRoot 'tools/Get-TestMap.ps1') -RepositoryRoot $repoRoot -MaxMapAge $MaxMapAge }
            finally { Pop-Location }
            $mapToRead = Find-MotifTestMap -RepoRoot $repoRoot -Directory $defaultMapDirectory -MaxMapAge $MaxMapAge
        }
        if (-not $mapToRead) {
            Write-Host "  No coverage map for an ancestor of HEAD within $MaxMapAge commits, so the affected tests cannot be chosen, and test.ps1 will not run a partial set it cannot vouch for." -ForegroundColor Red
            Write-Host '  Get one: ./tools/Get-TestMap.ps1 (needs gh; run git fetch origin first).' -ForegroundColor Red
            Write-Host '  Or push a draft PR and read CI, running the tests you changed here with -All -Project <name> -Filter <expression>.' -ForegroundColor Red
            Exit-Run 1
        }
    }
    $changedSelection = Select-MotifChangedTests -RepoRoot $repoRoot -Base $Base -MaxMapAge $MaxMapAge `
        -MapPath $mapToRead `
        -SmokePath (Join-Path $repoRoot 'tests/test-smoke-classes.txt')
    if (-not $changedSelection.MapProblem) {
        $changedSelection = Limit-MotifChangedSelection -Selection $changedSelection -RepoRoot $repoRoot -MapPath $mapToRead `
            -CI $ciRun -WeightsPath (Join-Path $repoRoot 'tests/test-shard-weights.json')
        if ($changedSelection.PSObject.Properties['Capped']) { $capped = $changedSelection.Capped }
    }
    $changedPlan = Get-MotifChangedPlan -Selection $changedSelection `
        -WeightsPath (Join-Path $repoRoot 'tests/test-shard-weights.json')
    Write-MotifChangedSelection -Selection $changedSelection -Plan $changedPlan
    # Without a usable map -Changed would run everything; stop instead.
    if ($changedSelection.MapProblem) {
        Write-Host "  coverage map unusable: $($changedSelection.MapProblem). Run ./tools/Get-TestMap.ps1 (newest daily map for an ancestor of HEAD), or push a draft PR and read CI." -ForegroundColor Red
        Exit-Run 1
    }
    Write-Host "  coverage map used: $($changedSelection.MapCommit) ($($changedSelection.MapAge) commits behind HEAD)" -ForegroundColor Cyan
    if ($Explain) { Exit-Run 0 }
    if ($changedSelection.Full) { $All = [switch]::Present }
}
$changedClasses = $Changed -and -not $changedSelection.Full
# A capped full-suite selection still runs the tooling regressions: they are what most full-run reasons need.
$classesOnly = $changedClasses -and -not ($capped -and $capped.WasFull)

function Write-Step {
    param([string] $Text)
    Write-Host ''
    Write-Host "==> $Text" -ForegroundColor Cyan
}

function Write-PhaseDuration {
    param([string] $Name)
    $phase = $phaseClocks[$Name]
    $phase.Stop()
    Write-Host ('  {0,-34} {1,6:N1} s' -f $Name, $phase.Elapsed.TotalSeconds)
}

# Before the build, so a run that cannot pass for want of pinned inputs stops in seconds.
if (-not $PlanShards) {
    Import-Module (Join-Path $repoRoot 'tools/MotifPinnedInputs.psm1') -Force
    Assert-MotifPinnedInputs -RepoRoot $repoRoot -Project $Project -Filter $Filter -Quarantined:$Quarantined `
        -SelectedOnly:$changedClasses -ClassSelection $(if ($changedClasses) { $changedPlan.SelectionEntries })
}

$phaseClocks['build gate'] = [Diagnostics.Stopwatch]::StartNew()
$buildExitCode = 0
if ($SkipBuild) {
    Write-Step 'build gate -- SKIPPED (-SkipBuild)'
    Import-Module (Join-Path $repoRoot 'tools/MotifGateStamp.psm1') -Force
    $guardGate = Get-MotifGrammarGuardGate -RepoRoot $repoRoot
    if ($guardGate.Skip) { Write-Step 'grammar-data worktree guard -- skipped: inputs unchanged since its last pass' }
    else {
        Write-Step 'grammar-data worktree guard'
        $notMeasured.Add('the grammar-data guard')
        # The guard compiles itself; in RAM that writes nothing, and the folder keeps it until the machine restarts.
        $guardPlace = if ($ramTools) {
            @{ MOTIF_TOOL_ARTIFACTS_ROOT = 'runfile'; XDG_DATA_HOME = 'xdg-data'; TMPDIR = 'tmp'
                # Restore's audit downloads NuGet's vulnerability data, about 1 MiB, into this cache.
                NUGET_HTTP_CACHE_PATH = 'nuget-http'; NUGET_PLUGINS_CACHE_PATH = 'nuget-plugins' }
        }
        else { @{} }
        $beforeGuard = @{}
        foreach ($entry in $guardPlace.GetEnumerator()) {
            $beforeGuard[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
            $place = Join-Path $ramTools $entry.Value
            [IO.Directory]::CreateDirectory($place) | Out-Null
            [Environment]::SetEnvironmentVariable($entry.Key, $place)
        }
        try {
            & pwsh -NoProfile -File (Join-Path $repoRoot 'tools/Check-GrammarData.ps1') -Mode Worktree -RepositoryRoot $repoRoot -Changed
            $buildExitCode = $LASTEXITCODE
        }
        finally {
            foreach ($entry in $beforeGuard.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
        }
        if ($buildExitCode -eq 0) { Complete-MotifGate $guardGate }
    }
}
else {
    $buildArguments = @{ Configuration = $Configuration }
    if ($Project) { $buildArguments.Project = $Project -join ',' }
    if ($NoProcessSweep) { $buildArguments.NoProcessSweep = $true }
    if ($countingPython) {
        $buildCounts = Join-Path ([IO.Path]::GetTempPath()) "motif-build-writes-$PID"
        New-Item -ItemType Directory -Force -Path $buildCounts | Out-Null
        $buildReceipt = Join-Path $buildCounts 'build gate.io'
        Set-Content -LiteralPath "$buildReceipt.uncounted" -Value 'no receipt was written'
        $buildReceiptRead = $false
        try {
            & $countingPython -I -S $counterScript $buildReceipt `
                pwsh -NoProfile -File (Join-Path $repoRoot 'build.ps1') @buildArguments
            $buildExitCode = $LASTEXITCODE
            foreach ($line in @(Get-MotifUncountedWrites -Directory $buildCounts)) { $uncounted.Add($line) }
            $buildReceiptRead = $true
        }
        finally {
            if (-not $buildReceiptRead) { $uncounted.Add('build gate: stopped before its receipt was read') }
            Remove-Item -LiteralPath $buildCounts -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    else {
        & pwsh -NoProfile -File (Join-Path $repoRoot 'build.ps1') @buildArguments
        $buildExitCode = $LASTEXITCODE
    }
}
Write-PhaseDuration 'build gate'
$ioAfterBuild = Get-MotifProcessIo
$script:buildSeconds = [Math]::Round($phaseClocks['build gate'].Elapsed.TotalSeconds, 1)
if ($buildExitCode -ne 0) {
    Write-PhaseDuration 'whole gate'
    Exit-Run 1
}

# A -Project run is an iteration; a full run, which CI and landing use, runs the regressions beside the tests.
$regressions = @()
if (-not $Project -and -not $classesOnly -and ($null -eq $runShardIndex -or $runShardIndex -eq 0)) {
    $regressions = @(
        @{ Name = 'offline restore'; Title = 'offline restore regression'; Script = 'OfflineRestore.Tests.ps1' }
        @{ Name = 'queue keeper regression'; Title = 'queue keeper regression'; Script = 'MotifQueueKeeper.Tests.ps1' }
        @{ Name = 'stale quarantine regression'; Title = 'stale quarantine regression'; Script = 'MotifQuarantine.Tests.ps1' }
        @{ Name = 'surface delta regression'; Title = 'API surface delta report regression'; Script = 'MotifSurfaceDelta.Tests.ps1' }
        @{ Name = 'tool environment regression'; Title = 'tool environment regression'; Script = 'MotifToolEnvironment.Tests.ps1' }
        @{ Name = 'resource sizing regression'; Title = 'node, slot and thread sizing regression'; Script = 'MotifTestResources.Tests.ps1' }
        @{ Name = 'artifact plan regression'; Title = 'test artifact plan regression'; Script = 'Test-MotifTestRunPlan.Tests.ps1' }
        @{ Name = 'round-trip wrapper regression'; Title = 'RecordStore round-trip wrapper regression'; Script = 'Test-RecordStoreRoundTrip.Tests.ps1' }
        @{ Name = 'release version regression'; Title = 'release version regression'; Script = 'MotifReleaseVersion.Tests.ps1' }
        @{ Name = 'release smoke regression'; Title = 'release smoke helper regression'; Script = 'MotifReleaseSmoke.Tests.ps1' }
        @{ Name = 'PanGloss interface regression'; Title = 'PanGloss interface regression'; Script = 'Test-PanGlossInterfaces.Tests.ps1'; Configured = $true }
        @{ Name = 'PanGloss download retry regression'; Title = 'PanGloss download retry regression'; Script = 'PanGlossDownload.Tests.ps1' }
        @{ Name = 'tunnel staging regression'; Title = 'tunnel staging regression'; Script = 'Test-StageTunnelClient.Tests.ps1' }
        @{ Name = 'publication policy regression'; Title = 'publication policy regression'; Script = 'MotifReleasePublication.Tests.ps1' }
        @{ Name = 'help golden regression'; Title = 'help golden gate regression'; Script = 'MotifHelpGolden.Tests.ps1' }
        @{ Name = 'build incremental manifest regression'; Title = 'seed no-op check wiring regression'; Script = 'BuildIncrementalManifest.Tests.ps1' }
        @{ Name = 'shard abort regression'; Title = 'aborted shard detection regression'; Script = 'MotifShardVerdict.Tests.ps1' }
        @{ Name = 'changed-files selection regression'; Title = 'changed-files selection regression'; Script = 'MotifChangedTests.Tests.ps1' }
        @{ Name = 'shard weights regression'; Title = 'shard weight merge regression'; Script = 'Update-TestShardWeights.Tests.ps1' }
        @{ Name = 'slow-scale list regression'; Title = 'slow-scale required-list regression'; Script = 'Assert-SlowScaleRan.Tests.ps1' }
        @{ Name = 'affected projects regression'; Title = 'affected test project selection regression'; Script = 'Select-AffectedTestProjects.Tests.ps1' }
        @{ Name = 'test map download regression'; Title = 'coverage map download regression'; Script = 'Get-TestMap.Tests.ps1' }
        @{ Name = 'grammar-data range regression'; Title = 'grammar-data range resolution regression'; Script = 'Resolve-GrammarDataRange.Tests.ps1' }
        @{ Name = 'shard plan regression'; Title = 'test shard plan regression'; Script = 'MotifTestShardPlan.Tests.ps1' }
        @{ Name = 'failure classifier regression'; Title = 'failed-test classification regression'; Script = 'MotifFailureClassifier.Tests.ps1' }
        @{ Name = 'receipts regression'; Title = 'run receipt, failure report and exit code regression'; Script = 'MotifBuildReceipts.Tests.ps1' }
        @{ Name = 'gate stamp regression'; Title = 'gate stamp and idle class regression'; Script = 'MotifGateStamp.Tests.ps1' }
        @{ Name = 'build seed regression'; Title = 'build seed file handling regression'; Script = 'MotifBuildSeed.Tests.ps1' }
        @{ Name = 'filtered build regression'; Title = 'one-run filtered build regression'; Script = 'MotifFilteredBuild.Tests.ps1' }
        @{ Name = 'pinned input regression'; Title = 'pinned test input cache regression'; Script = 'MotifPinnedInputs.Tests.ps1' }
    )
}

$testProjects = @()
foreach ($projectFile in Get-ChildItem -LiteralPath $testsRoot -Filter '*.csproj' -File -Recurse) {
    $projectPath = [IO.Path]::GetFullPath($projectFile.FullName)
    [xml] $projectDocument = [IO.File]::ReadAllText($projectPath)
    $testProjectNode = $projectDocument.SelectSingleNode("//*[local-name()='IsTestProject']")
    if (-not $testProjectNode -or $testProjectNode.InnerText.Trim() -ne 'true') { continue }
    if (-not $solutionProjectPaths.ContainsKey($projectPath)) {
        throw "Test project is not listed in Motif.sln: $projectPath"
    }
    $shardNode = $projectDocument.SelectSingleNode("//*[local-name()='MotifTestShards']")
    $shards = 1
    if ($shardNode -and -not [int]::TryParse($shardNode.InnerText.Trim(), [ref] $shards)) { $shards = 0 }
    if ($shards -lt 1) { throw "MotifTestShards must be a positive whole number in $projectPath" }
    $levelNode = $projectDocument.SelectSingleNode("//*[local-name()='MotifTestDefaultLevel']")
    $defaultLevel = if ($levelNode) { $levelNode.InnerText.Trim() } else { '' }
    if ($defaultLevel -notin @('Unit', 'Integration', 'System')) {
        throw "MotifTestDefaultLevel must be Unit, Integration or System in $projectPath"
    }
    if (-not $All -and -not $System -and -not $changedClasses -and $defaultLevel -eq 'System') { continue }
    if ($changedClasses -and -not $changedPlan.Projects.Contains($projectFile.BaseName)) { continue }
    if ($Project -and $Project -notcontains $projectFile.BaseName) { continue }
    $testProjects += [pscustomobject]@{
        Name = $projectFile.BaseName; Path = $projectPath; Shards = $shards; DefaultLevel = $defaultLevel
        Assembly = Join-Path (Join-Path $repoRoot "bin/$Configuration/tests") "$($projectFile.BaseName).dll"
    }
}

if ($testProjects.Count -eq 0) {
    if ($Project) { throw "No selected test project named '$($Project -join ', ')' was found under tests/ and listed in Motif.sln." }
    throw 'No test projects were found under tests/ and listed in Motif.sln.'
}
$missingNames = @($Project | Where-Object { $_ -notin $testProjects.Name })
if ($missingNames.Count -gt 0) { throw "No selected test project named '$($missingNames -join ', ')' was found under tests/ and listed in Motif.sln." }
if ($SkipBuild -and $env:CI -notmatch '^(?i:true|1|yes)$') {
    Import-Module (Join-Path $repoRoot 'tools/MotifGateStamp.psm1') -Force
    try { Assert-MotifBuildOutputsCurrent -RepoRoot $repoRoot -Configuration $Configuration -AssemblyPath @($testProjects.Assembly) }
    catch {
        # A source touched without a content change leaves untouched projects older; build.ps1 vouches for those.
        $snapshot = Get-MotifTreeSnapshot -RepoRoot $repoRoot
        $unvouched = @($testProjects | Where-Object {
            -not (Test-MotifCompileVouched -RepoRoot $repoRoot -Configuration $Configuration -Snapshot $snapshot `
                -Target ([IO.Path]::GetRelativePath($repoRoot, $_.Path) -replace '\\', '/'))
        })
        if ($unvouched.Count -gt 0) { throw }
    }
}
$duplicateNames = @($testProjects | Group-Object Name | Where-Object Count -gt 1)
if ($duplicateNames.Count -gt 0) { throw "Test project names must be unique: $($duplicateNames.Name -join ', ')" }
Import-Module (Join-Path $repoRoot 'tools/MotifTestRunPlan.psm1') -Force
Import-Module (Join-Path $repoRoot 'tools/MotifIdleClass.psm1') -Force
Import-Module (Join-Path $repoRoot 'tools/MotifShardVerdict.psm1') -Force
$availableProcessors = [Environment]::ProcessorCount
# 0.6 of the processors, one per 2 GB, at most twelve; see the help text. MOTIF_TEST_PROCESSES overrides.
$projectConcurrency = Get-MotifTestProcessConcurrency -ProcessorCount $availableProcessors
$projectConcurrencyCap = $projectConcurrency
# Coverlet instruments the product directory in place: one instrumented process at a time.
if ($Coverage -and -not $BuildMap) {
    $projectConcurrency = 1
    Write-Host '-Coverage: one test process at a time, no shards, so coverlet instruments the product assemblies once.'
}
# Longest shards first, by seconds per shard from tests/test-project-seconds.json.
$projectSeconds = @{}
$projectSecondsPath = Join-Path $repoRoot 'tests/test-project-seconds.json'
if (Test-Path -LiteralPath $projectSecondsPath) {
    foreach ($property in (Get-Content -LiteralPath $projectSecondsPath -Raw | ConvertFrom-Json).PSObject.Properties) {
        $projectSeconds[$property.Name] = [double] $property.Value
    }
}
$startOrder = @($testProjects | Sort-Object `
    @{ Expression = { if ($projectSeconds.ContainsKey($_.Name)) { $projectSeconds[$_.Name] / $_.Shards } else { 0 } }; Descending = $true }, `
    @{ Expression = { $_.Shards }; Descending = $true }, `
    @{ Expression = { $_.Name } })
$idleClass = Test-MotifIdleClass
if ($idleClass) { Write-Host 'Idle scheduling class: shards are not halved, and xUnit threads scale to the cores and memory.' }
$testRuns = @(foreach ($testProject in $startOrder) {
    $runShards = $testProject.Shards
    if ($changedClasses) { $runShards = [Math]::Min($runShards, $changedPlan.Projects[$testProject.Name].Shards) }
    elseif ($Filter -or $Quarantined) { $runShards = 1 }
    elseif (-not $All -and -not $idleClass) { $runShards = [Math]::Max(1, [int][Math]::Ceiling($runShards / 2.0)) }
    # With one project selected, shards past the process cap would only run as a short second wave.
    if ($Coverage -and -not $BuildMap) { $runShards = 1 }
    # A CI deal caps at six (TEST_SHARDS_MAX) so every runner derives the same labels.
    if ($testProjects.Count -eq 1) { $runShards = [Math]::Min($runShards, $(if ($PlanShards -gt 0 -or $RunShard) { 6 } else { $projectConcurrency })) }
    for ($index = 0; $index -lt $runShards; $index++) {
        $label = if ($runShards -eq 1) { $testProject.Name } else { "$($testProject.Name).shard$index" }
        [pscustomobject]@{
            Project = $testProject.Name; Label = $label; Assembly = $testProject.Assembly; CoverageSettings = ''
            Shard = if ($runShards -eq 1) { '' } else { "$index/$runShards" }
            NeedsPortable = ($testProject.Name -eq 'SIL.Motif.Tests.Cli')
        }
    }
})
$runShardLabels = $null
if ($PlanShards -gt 0 -or $RunShard) {
    # A run is worth its seconds in tests/test-run-seconds.json, else its project's share.
    $runsPerProject = @{}
    foreach ($run in $testRuns) { $runsPerProject[$run.Project] = 1 + [int] $runsPerProject[$run.Project] }
    # The file holds each run's seconds from a CI shard run.
    $runSeconds = @{}
    $runSecondsPath = Join-Path $repoRoot 'tests/test-run-seconds.json'
    if (Test-Path -LiteralPath $runSecondsPath) {
        foreach ($property in (Get-Content -LiteralPath $runSecondsPath -Raw | ConvertFrom-Json).PSObject.Properties) { $runSeconds[$property.Name] = [double] $property.Value }
    }
    foreach ($run in $testRuns) {
        $seconds = if ($runSeconds.ContainsKey($run.Label)) { $runSeconds[$run.Label] }
            elseif ($projectSeconds.ContainsKey($run.Project)) { $projectSeconds[$run.Project] / $runsPerProject[$run.Project] } else { 30.0 }
        Add-Member -InputObject $run -NotePropertyName Weight -NotePropertyValue ([double] $seconds)
    }
    # Shard 0 also carries the tooling regressions, which only run there (about two minutes of one processor).
    $shardZeroLoad = if ($Project) { 0.0 } else { 120.0 }
    if ($PlanShards -gt 0) {
        $planCount = Get-MotifShardCount -Run $testRuns -Maximum $PlanShards -TargetSeconds $ShardTargetSeconds
        $partition = Get-MotifRunPartition -Run $testRuns -Count $planCount -FirstShardLoad $shardZeroLoad
        Assert-MotifRunPartition -Label @($testRuns.Label) -Partition $partition
        $plan = [ordered]@{
            shards = $planCount
            runs = @($testRuns | ForEach-Object { [ordered]@{ label = $_.Label; project = $_.Project; weight = [Math]::Round($_.Weight, 1) } })
            partition = @($partition | ForEach-Object { , @($_) })
        }
        if (-not $PlanPath) { $PlanPath = Join-Path $repoRoot "bin/$Configuration/test-run-plan.json" }
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $PlanPath) | Out-Null
        $plan | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $PlanPath
        for ($i = 0; $i -lt $planCount; $i++) {
            $load = ($testRuns | Where-Object { $_.Label -in $partition[$i] } | Measure-Object -Property Weight -Sum).Sum
            Write-Host ('  shard {0}/{1}: {2,2} runs, about {3,5:N0} s  {4}' -f $i, $planCount, $partition[$i].Count, $load, ($partition[$i] -join ' '))
        }
        Write-Host "Test run plan: $($testRuns.Count) runs in $planCount shards, written to $PlanPath"
        Exit-Run 0
    }
    $partition = Get-MotifRunPartition -Run $testRuns -Count $runShardCount -FirstShardLoad $shardZeroLoad
    Assert-MotifRunPartition -Label @($testRuns.Label) -Partition $partition
    $runShardLabels = @($partition[$runShardIndex])
    $testRuns = @($testRuns | Where-Object { $_.Label -in $runShardLabels })
    Write-Host "Shard $RunShard of the selected test runs: $($testRuns.Count) of $($partition | ForEach-Object { $_.Count } | Measure-Object -Sum | ForEach-Object Sum) runs."
    if ($testRuns.Count -eq 0) { throw "Shard $RunShard holds no test runs; there are more shards than runs." }
}
# Sized from the cap, not the run count, so a one-project run still leaves room for other worktrees' suites.
$projectConcurrency = [Math]::Min($testRuns.Count, $projectConcurrency)
$testThreads = Get-MotifTestThreadCount -ProjectConcurrency $(if ($idleClass) { $projectConcurrency } else { $projectConcurrencyCap }) -ProcessorCount $availableProcessors

# Held until this script exits, so a machine running many worktrees runs only a few suites at once.
$phaseClocks['test slot wait'] = [Diagnostics.Stopwatch]::StartNew()
# Linux takes the slot while choosing the scratch folder, so no slot is held while it waits for memory.
if ($IsLinux) {
    # Result files are claimed only when they will lie in the run folder; a few MiB per shard were measured.
    $resultBytes = if ($callerResultsRoot -or $Coverage -or $HangDump) { 0 } else { 64MB }
    try {
        $scratch = Initialize-MotifLinuxScratchRoot -Processes $projectConcurrency -ArtifactBytes $resultBytes `
            -EnterSlot { Enter-MotifTestSlot -Directory $testSlotDirectory }
    }
    catch {
        # A refused run still records its figures in the receipt.
        $scratch = [pscustomobject]@{ Record = $_.Exception.Data['scratch'] }
        throw
    }
    $testSlot = $scratch.Slot
    $testTemporaryDirectory = $scratch.Directory
    if ($scratch.Record.reason -eq 'fewer-processes') { $projectConcurrency = $scratch.Processes }
    $scratch.Record.testProcesses = $projectConcurrency
}
else { $testSlot = Enter-MotifTestSlot -Directory $testSlotDirectory }
Write-PhaseDuration 'test slot wait'

$binRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'bin')) + [IO.Path]::DirectorySeparatorChar
$diskResultsRoot = Get-MotifTestResultsDirectory -RepoRoot $repoRoot -Configuration $Configuration -Suffix $ResultsSuffix -Root ''
if (-not $diskResultsRoot.StartsWith($binRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Results path must stay under the repository bin directory: $diskResultsRoot"
}
$ramScratch = if ($IsLinux) { $testTemporaryDirectory }
$resultsInRam = [bool] ($ramScratch -and -not $callerResultsRoot -and -not $Coverage -and -not $HangDump)
$resultsRoot = if ($callerResultsRoot) {
    Get-MotifTestResultsDirectory -RepoRoot $repoRoot -Configuration $Configuration -Suffix $ResultsSuffix -Root $callerResultsRoot
}
elseif ($resultsInRam) { Join-Path $ramScratch (Split-Path -Leaf $diskResultsRoot) }
else { $diskResultsRoot }
# Cleared even when unused, so earlier results are never read as this run's.
foreach ($stale in @($diskResultsRoot, $resultsRoot | Select-Object -Unique)) {
    if (Test-Path -LiteralPath $stale) { Remove-Item -LiteralPath $stale -Recurse -Force }
}
New-Item -ItemType Directory -Force -Path $resultsRoot | Out-Null
# The counter saves what each step wrote, so the run can say which step the bytes belong to.
$stepIoDirectory = Join-Path $resultsRoot 'io'
if ($countingPython) {
    Remove-Item -LiteralPath $stepIoDirectory -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $stepIoDirectory | Out-Null
}
function Get-StepStart([string] $Step, [string[]] $Arguments) {
    if (-not $countingPython) { return @{ FilePath = 'pwsh'; ArgumentList = $Arguments } }
    $counter = Join-Path $stepIoDirectory "$Step.io"
    Set-Content -LiteralPath "$counter.uncounted" -Value 'no receipt was written'
    $counted = @('-I', '-S', ('"{0}"' -f $counterScript), ('"{0}"' -f $counter), 'pwsh')
    return @{ FilePath = $countingPython; ArgumentList = $counted + $Arguments }
}
if ($resultsInRam) {
    New-Item -ItemType Directory -Force -Path $diskResultsRoot | Out-Null
    Set-Content -LiteralPath (Join-Path $diskResultsRoot 'results-location.txt') -Value @(
        "This run's results are in RAM: $resultsRoot"
        'They are removed when it ends. If it was killed, they stay there until the next test run on this machine or a reboot removes them.')
    Write-Host "Test results: $resultsRoot (RAM, removed when the run ends)"
}
elseif ($callerResultsRoot) { Write-Host "Test results: $resultsRoot" }
if ($runShardLabels) {
    [ordered]@{ shard = $RunShard; labels = @($runShardLabels) } | ConvertTo-Json -Depth 3 |
        Set-Content -LiteralPath (Join-Path $resultsRoot 'run-shard.json')
}

# Test processes copy the seeded LibLCM masters from here; names carry an input hash, old folders go.
$fixtureCache = if ($ramScratch) { Join-Path $ramScratch 'test-fixtures' } else { Join-Path $repoRoot "bin/.cache/test-fixtures/$Configuration" }
if (Test-Path -LiteralPath $fixtureCache) {
    Get-ChildItem -LiteralPath $fixtureCache -Directory |
        Where-Object { $_.LastWriteTimeUtc -lt [datetime]::UtcNow.AddDays(-3) } |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}
$env:MOTIF_TEST_FIXTURE_CACHE = $fixtureCache
# Artifact preparation and the tests that read the prepared package use this folder; a caller's choice wins.
if ($ramScratch -and -not $callerPreparedRoot) { $env:MOTIF_TEST_PREPARED_ROOT = Join-Path $ramScratch 'prepared' }

# build.ps1 stages the pinned parser beside the tests; use it unless the caller named one explicitly.
if (-not $env:MOTIF_PANGLOSS_EXE) {
    $stagedParser = Join-Path $repoRoot "bin/$Configuration/$(if ($IsWindows) { 'pangloss.exe' } else { 'pangloss' })"
    if (Test-Path -LiteralPath $stagedParser -PathType Leaf) {
        $stagedParser = [IO.Path]::GetFullPath($stagedParser)
        $env:MOTIF_PANGLOSS_EXE = $stagedParser
        if (-not $env:MOTIF_PANGLOSS_SERVE_EXE) { $env:MOTIF_PANGLOSS_SERVE_EXE = $stagedParser }
        Write-Host "Using the staged parser for PanGloss-dependent tests: $stagedParser"
    }
}

$coverageAdapter = ''
$coverageSettings = ''
$mapDirectory = ''
$classSelectionFile = ''
if ($BuildMap) {
    Import-Module (Join-Path $repoRoot 'tools/MotifCoverage.psm1') -Force
    Import-Module (Join-Path $repoRoot 'tools/MotifChangedTests.psm1') -Force
    Write-Step 'coverage collector (coverage-map build: the whole suite, one class at a time per process)'
    $coverageAdapter = Install-MotifCoverageCollector -RepoRoot $repoRoot
    $mapDirectory = Join-Path $resultsRoot 'coverage-map'
    New-Item -ItemType Directory -Force -Path $mapDirectory | Out-Null
    $coverageSettings = Join-Path $repoRoot 'tools/coverage/map.runsettings'
}
if ($changedClasses) {
    $classSelectionFile = Join-Path $resultsRoot 'class-selection.txt'
    Set-Content -LiteralPath $classSelectionFile -Value @($changedPlan.SelectionEntries)
    if ($capped) { Set-Content -LiteralPath (Join-Path $resultsRoot 'left-out-classes.txt') -Value $capped.LeftOut }
}
if ($Coverage) {
    Import-Module (Join-Path $repoRoot 'tools/MotifCoverage.psm1') -Force
    Write-Step 'coverage collector'
    $coverageAdapter = Install-MotifCoverageCollector -RepoRoot $repoRoot
    $coverageSettings = Join-Path $repoRoot 'tools/coverage/coverage.runsettings'
}

# This one sweeps processes and kills the test run's, so it finishes first.
if (-not $Project -and -not $classesOnly -and ($null -eq $runShardIndex -or $runShardIndex -eq 0)) {
    $phaseClocks['process hygiene regression'] = [Diagnostics.Stopwatch]::StartNew()
    Write-Step 'worktree process hygiene regression'
    $notMeasured.Add('the process hygiene regression')
    & pwsh -NoProfile -File (Join-Path $repoRoot 'tools/Test-MotifProcessHygiene.Tests.ps1')
    $hygieneExitCode = $LASTEXITCODE
    Write-PhaseDuration 'process hygiene regression'
    if ($hygieneExitCode -ne 0) {
        Write-PhaseDuration 'whole gate'
        Exit-Run 1
    }
}
$phaseClocks['test artifact preparation'] = [Diagnostics.Stopwatch]::StartNew()
$selectedProjectNames = @($testRuns | Select-Object -ExpandProperty Project -Unique)
$artifactRequirements = Get-MotifTestArtifactRequirements -All:$All -System:$System `
    -SelectedProjects $selectedProjectNames -Filter $Filter
if ($changedClasses) {
    # Only the classes that read a prepared artifact need it prepared.
    $artifactRequirements = [pscustomobject]@{
        PortableWorkerPackage = $changedPlan.NeedsPortable
    }
}
$preparePortable = $artifactRequirements.PortableWorkerPackage
# Publishing the package is costly, and CI runs its test on every full run.
$packageLeftToCi = Test-MotifPortablePackageLeftToCi -Selected $preparePortable -Filter $Filter -CiVariable "$env:CI"
if ($packageLeftToCi) { $preparePortable = $false }
$env:MOTIF_TEST_PACKAGE_LEFT_TO_CI = if ($packageLeftToCi) { '1' } else { $null }
# With weights, only the CLI shard running PortableWorkerPackageTests prepares it.
if ($preparePortable -and $All -and -not $Filter -and -not $Quarantined -and -not $changedClasses) {
    $cliRuns = @($testRuns | Where-Object { $_.Project -eq 'SIL.Motif.Tests.Cli' -and $_.Shard })
    $weightsPath = if (-not [string]::IsNullOrWhiteSpace($env:MOTIF_TEST_SHARD_WEIGHTS)) { $env:MOTIF_TEST_SHARD_WEIGHTS } else { $shardWeights }
    if ($cliRuns.Count -gt 0 -and $weightsPath -and (Test-Path -LiteralPath $weightsPath -PathType Leaf)) {
        $weights = @{}
        foreach ($property in (Get-Content -LiteralPath $weightsPath -Raw | ConvertFrom-Json).PSObject.Properties) {
            $weights[$property.Name] = [double] $property.Value
        }
        if ($weights.Count -gt 0) {
            $cliSample = $cliRuns[0]
            $shardCount = [int] ($cliSample.Shard.Split('/')[1])
            $listArguments = @('test', $cliSample.Assembly, '--configuration', $Configuration, '--nologo', '--no-build', '--list-tests')
            if ($runFilter) { $listArguments += @('--filter', $runFilter) }
            $notMeasured.Add('the test listing')
            $listOutput = & dotnet @listArguments 2>&1
            if ($LASTEXITCODE -eq 0) {
                $headerIndex = -1
                for ($lineIndex = 0; $lineIndex -lt $listOutput.Count; $lineIndex++) {
                    if ("$($listOutput[$lineIndex])" -match '^\s*The following Tests are available:') { $headerIndex = $lineIndex; break }
                }
                if ($headerIndex -ge 0) {
                    $classNames = @(for ($lineIndex = $headerIndex + 1; $lineIndex -lt $listOutput.Count; $lineIndex++) {
                        if ("$($listOutput[$lineIndex])" -match '^\s{4}([^\s(]+)\.[^.(\s]+') { $Matches[1] }
                    })
                    $targetClass = 'SIL.Motif.Tests.Integration.PortableWorkerPackageTests'
                    $portableShard = Get-MotifClassShard -ClassNames $classNames -TargetClass $targetClass `
                        -ShardCount $shardCount -Weights $weights
                    if ($portableShard -ge 0) {
                        foreach ($cliRun in $cliRuns) {
                            $cliShardIndex = [int] ($cliRun.Shard.Split('/')[0])
                            $cliRun.NeedsPortable = ($cliShardIndex -eq $portableShard)
                        }
                        $preparePortable = @($testRuns | Where-Object NeedsPortable).Count -gt 0
                        Write-Host ("PortableWorkerPackageTests is assigned to SIL.Motif.Tests.Cli shard {0}/{1}; " -f $portableShard, $shardCount) -NoNewline
                        Write-Host $(if ($preparePortable) { 'preparing portable Worker package.' } else { 'skipping portable Worker package prep on this runner.' })
                    }
                }
            }
        }
    }
}
$prepareTestArtifacts = Join-Path $repoRoot 'tools/Prepare-TestArtifacts.ps1'
if ($preparePortable) {
    if (-not (Test-Path -LiteralPath $prepareTestArtifacts -PathType Leaf)) {
        throw "Required test artifact preparation script is missing: $prepareTestArtifacts"
    }
}
# Only the Cli process consumes the 50 s of publishes, so they run beside the other tests and it waits.
$portablePrepare = $null
if ($preparePortable) {
    Write-Step 'prepare selected test artifacts: portable Worker package (in the background)'
    $portableInput = Join-Path $resultsRoot 'portable-package.stdin'
    [IO.File]::WriteAllText($portableInput, 'portable-package')
    $prepareStart = Get-StepStart 'portable package preparation' @('-NoProfile', '-File', ('"{0}"' -f $prepareTestArtifacts), '-Configuration', $Configuration)
    $portablePrepare = Start-Process @prepareStart -PassThru -NoNewWindow `
        -RedirectStandardInput $portableInput -RedirectStandardOutput (Join-Path $resultsRoot 'portable-package.log') `
        -RedirectStandardError (Join-Path $resultsRoot 'portable-package.stderr.log')
    [void] $portablePrepare.Handle
}
# Run the preparation-host regression on whichever shard actually prepares the package.
if (-not $Project -and -not $classesOnly -and $portablePrepare) {
    $regressions = @($regressions) + @(
        @{ Name = 'artifact preparation host regression'; Title = 'artifact preparation host regression'; Script = 'Test-PrepareTestArtifacts.Tests.ps1'; Configured = $true; AfterPrepare = $true }
    )
}
Write-PhaseDuration 'test artifact preparation'

$regressionRuns = foreach ($regression in $regressions) {
    $scriptPath = Join-Path $repoRoot "tools/$($regression.Script)"
    $regressionArguments = @('-NoProfile', '-File', ('"{0}"' -f $scriptPath))
    if ($regression.ContainsKey('Configured')) { $regressionArguments += @('-Configuration', $Configuration) }
    # It reads the one real preparation's result, so it waits for that process and publishes nothing itself.
    if ($regression.ContainsKey('AfterPrepare')) {
        if (-not $portablePrepare) { continue }
        $regressionArguments += @('-PreparationProcessId', $portablePrepare.Id)
    }
    $regressionName = $regression.Name -replace '\s', '-'
    $regressionInput = Join-Path $resultsRoot "regression-$regressionName.stdin"
    [IO.File]::WriteAllText($regressionInput, "regression-$regressionName")
    $regressionLog = Join-Path $resultsRoot "regression-$regressionName.log"
    $regressionStart = Get-StepStart $regression.Name $regressionArguments
    $regressionProcess = Start-Process @regressionStart -PassThru -NoNewWindow `
        -RedirectStandardInput $regressionInput -RedirectStandardOutput $regressionLog `
        -RedirectStandardError (Join-Path $resultsRoot "regression-$regressionName.stderr.log")
    [void] $regressionProcess.Handle
    [pscustomobject]@{ Regression = $regression; Process = $regressionProcess; Log = $regressionLog }
}

Write-Step ("dotnet test ($levelSelection levels, $($testProjects.Count) projects in $($testRuns.Count) processes, " +
    "up to $projectConcurrency at a time, $(if ($testThreads -gt 0) { "$testThreads xUnit threads each" } else { 'default xUnit threads' }); " +
    "$availableProcessors processors)")
$clock = [Diagnostics.Stopwatch]::StartNew()
$phaseClocks['test processes'] = $clock
$jobs = foreach ($run in $testRuns) {
    $projectResults = Join-Path $resultsRoot $run.Label
    $projectLog = Join-Path $resultsRoot "$($run.Label).log"
    $projectErrorLog = Join-Path $resultsRoot "$($run.Label).stderr.log"
    # A private standard input: git and python stall at startup on a shared pipe that something is reading.
    $projectInput = Join-Path $resultsRoot "$($run.Label).stdin"
    $inputToken = "$($run.Label)-$([guid]::NewGuid().ToString('N'))"
    [IO.File]::WriteAllText($projectInput, $inputToken)
    $runSettings = $coverageSettings
    $runAssembly = $run.Assembly
    if ($BuildMap) {
        $runAssembly = New-MotifMapRunDirectory -ProductDirectory (Join-Path $repoRoot "bin/$Configuration") `
            -Destination (Join-Path $repoRoot 'bin') -Label $run.Label -Assembly $run.Assembly
        Test-MotifMapRunDirectory -Root (Split-Path -Parent $runAssembly | Split-Path -Parent)
        $runSettings = New-MotifMapRunSettings -Template $coverageSettings -Project $run.Project `
            -TestProjects @($testProjects.Name) -OutputPath (Join-Path $resultsRoot "$($run.Label).runsettings")
    }
    Start-ThreadJob -Name $run.Label -ThrottleLimit $projectConcurrency `
        -ArgumentList $run.Label, $runAssembly, $run.Shard, $runFilter, $levelSelection, $Configuration,
            $projectResults, $projectLog, $projectErrorLog, $projectInput, $inputToken, $coverageAdapter,
            $runSettings, $testThreads, $(if ($run.NeedsPortable) { $portablePrepare } else { $null }),
            $mapDirectory, $classSelectionFile, $HangDump.IsPresent, $countingPython, $counterScript,
            (Join-Path $stepIoDirectory "$($run.Label).io") -ScriptBlock {
        param($name, $assemblyPath, $shard, $filter, $levels, $configuration, $projectResults, $log, $errorLog,
            $inputPath, $inputToken, $coverageAdapter, $coverageSettings, $threads, $portablePrepare,
            $mapDirectory, $classSelectionFile, $hangDump, $countingPython, $counterScript, $counter)
        $projectClock = [Diagnostics.Stopwatch]::StartNew()
        if ($portablePrepare) {
            $portablePrepare.WaitForExit()
            if ($portablePrepare.ExitCode -ne 0) {
                $prepareLog = Join-Path (Split-Path -Parent $log) 'portable-package.log'
                $prepareTail = if (Test-Path -LiteralPath $prepareLog) { (Get-Content -LiteralPath $prepareLog -Tail 40) -join [Environment]::NewLine } else { '(portable-package.log is missing)' }
                Set-Content -Path $log -Value "The portable Worker package preparation failed with exit code $($portablePrepare.ExitCode); see portable-package.log. Its last lines:$([Environment]::NewLine)$prepareTail"
                return [pscustomobject]@{
                    Name = $name; ExitCode = 1; Seconds = $projectClock.Elapsed.TotalSeconds; Log = $log
                    ErrorLog = $errorLog; ResultsDirectory = $projectResults; StopReason = 'artifact preparation failed'
                }
            }
        }
        # Waits are generous and scaled for a loaded machine: x MOTIF_TEST_DEADLINE_SCALE (1 to 20).
        $deadlineScale = 1.0
        $scaleText = $env:MOTIF_TEST_DEADLINE_SCALE
        if (-not [string]::IsNullOrWhiteSpace($scaleText)) {
            $parsedScale = 0.0
            if ([double]::TryParse($scaleText, [System.Globalization.NumberStyles]::Float,
                    [System.Globalization.CultureInfo]::InvariantCulture, [ref] $parsedScale) -and
                [double]::IsFinite($parsedScale) -and $parsedScale -ge 1) {
                $deadlineScale = [Math]::Min($parsedScale, 20.0)
            }
        }
        $exitGraceSeconds = [int][Math]::Ceiling(1800 * $deadlineScale)
        # Past the longest test wait (30 minutes) at the same scale, so a stuck wait names itself before the host dies.
        $blameHangMinutes = [int][Math]::Ceiling(40 * $deadlineScale)
        $arguments = @(
            'test'
            ('"{0}"' -f $assemblyPath)
            '--configuration'
            $configuration
            '--nologo'
            '--no-build'
            '--results-directory'
            ('"{0}"' -f $projectResults)
            '--logger'
            ('"trx;LogFileName={0}.trx"' -f $name)
        )
        # A hung test fails and names itself in the blame sequence file instead of stalling the run.
        $dumpType = if ($hangDump) { 'full' } else { 'none' }
        # The SDK drops the dump type for an assembly on Linux; this form keeps it.
        if ($IsLinux) { $arguments += ('"--Blame:CollectHangDump;TestTimeout={0}m;HangDumpType={1}"' -f $blameHangMinutes, $dumpType) }
        else { $arguments += @('--blame-hang-timeout', ('{0}m' -f $blameHangMinutes), '--blame-hang-dump-type', $dumpType) }
        if ($filter) { $arguments += @('--filter', ('"{0}"' -f $filter)) }
        if ($coverageAdapter) {
            $arguments += @('--collect', '"XPlat Code Coverage"', '--test-adapter-path', ('"{0}"' -f $coverageAdapter),
                '--settings', ('"{0}"' -f $coverageSettings))
        }
        # Passed to the test host alone: a thread job's own environment is shared with every other job.
        if ($shard) { $arguments += @('--environment', ('"MOTIF_TEST_SHARD={0}"' -f $shard)) }
        $arguments += @('--environment', ('"MOTIF_TEST_LEVELS={0}"' -f $levels))
        if ($mapDirectory) { $arguments += @('--environment', ('"MOTIF_TEST_COVERAGE_MAP_DIR={0}"' -f $mapDirectory)) }
        if ($classSelectionFile) { $arguments += @('--environment', ('"MOTIF_TEST_CLASS_SELECTION={0}"' -f $classSelectionFile)) }
        $arguments += @('--environment', ('"TESTINGPLATFORM_TELEMETRY_OPTOUT={0}"' -f $env:TESTINGPLATFORM_TELEMETRY_OPTOUT))
        $arguments += @('--environment', ('"MOTIF_TEST_STDIN_TOKEN={0}"' -f $inputToken))
        # RunSettings arguments follow a literal -- and must come last; xUnit hands them to the sharded framework.
        if ($threads -gt 0) { $arguments += @('--', ('xUnit.MaxParallelThreads={0}' -f $threads)) }
        # Without -NoNewWindow, Start-Process gives every project its own console window for the whole run.
        $command = 'dotnet'
        if ($countingPython) {
            [IO.File]::WriteAllText("$counter.uncounted", "no receipt was written`n")
            $arguments = @('-I', '-S', ('"{0}"' -f $counterScript), ('"{0}"' -f $counter), $command) + $arguments
            $command = $countingPython
        }
        $process = Start-Process -FilePath $command -ArgumentList $arguments -PassThru -NoNewWindow `
            -RedirectStandardInput $inputPath -RedirectStandardOutput $log -RedirectStandardError $errorLog
        $summarySeenAt = $null
        $stopReason = $null
        while (-not $process.HasExited) {
            if ($null -eq $summarySeenAt) {
                $summary = @(Select-String -Path @($log, $errorLog) `
                    -Pattern '^\s*(Passed!|Failed!|Test Run Successful|Test Run Failed)' `
                    -ErrorAction SilentlyContinue | Select-Object -First 1)
                if ($summary.Count -gt 0) { $summarySeenAt = [datetime]::UtcNow }
            }
            if ($null -ne $summarySeenAt -and ([datetime]::UtcNow - $summarySeenAt).TotalSeconds -ge $exitGraceSeconds) {
                $stopReason = "the test summary was written but dotnet (project $name) did not exit within $exitGraceSeconds seconds"
            }
            if ($stopReason) {
                try { $process.Kill($true); $process.WaitForExit() } catch { }
                break
            }
            [void] $process.WaitForExit(1000)
        }
        [pscustomobject]@{
            Name = $name
            ExitCode = if ($stopReason) { 124 } elseif ($process.HasExited) { $process.ExitCode } else { 125 }
            Seconds = $projectClock.Elapsed.TotalSeconds
            Log = $log
            ErrorLog = $errorLog
            ResultsDirectory = $projectResults
            StopReason = $stopReason
        }
    }
}
$outcomes = @($jobs | Receive-Job -Wait -AutoRemoveJob | Sort-Object Name)
Write-PhaseDuration 'test processes'

# The regressions ran beside the tests; their output and verdicts come now, in their old order.
$regressionFailed = $false
foreach ($run in $regressionRuns) {
    $run.Process.WaitForExit()
    Write-Step $run.Regression.Title
    foreach ($log in @($run.Log, ($run.Log -replace '\.log$', '.stderr.log'))) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log | Write-Host }
    }
    Write-Host ('  {0,-34} done' -f $run.Regression.Name)
    if ($run.Process.ExitCode -ne 0) {
        Write-Host "  $($run.Regression.Name) FAILED with exit code $($run.Process.ExitCode)" -ForegroundColor Red
        $failureLogs.Add($run.Log)
        $failureLogs.Add(($run.Log -replace '\.log$', '.stderr.log'))
        $failureReasons.Add("$($run.Regression.Name) failed with exit code $($run.Process.ExitCode)")
        $regressionFailed = $true
    }
}

$failed = $regressionFailed
$emptyFilterProjects = 0
$totals = @{ total = 0; passed = 0; failed = 0; notExecuted = 0 }
$skipCategories = [ordered]@{ platform = 0; capture = 0; harness = 0; 'parser-absent' = 0; capability = 0; other = 0 }
$incompleteCoverage = [System.Collections.Generic.List[string]]::new()
$missingParserTests = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($outcome in $outcomes) {
    $counters = @{ total = 0; passed = 0; failed = 0; notExecuted = 0 }
    foreach ($trx in Get-ChildItem $outcome.ResultsDirectory -Filter '*.trx' -Recurse -ErrorAction SilentlyContinue) {
        # Counted from the results: the TRX summary counters leave xUnit's skips out of notExecuted.
        [xml] $trxDocument = Get-Content $trx.FullName -Raw
        foreach ($result in $trxDocument.SelectNodes("//*[local-name()='UnitTestResult']")) {
            $counters.total++
            if ($result.outcome -eq 'NotExecuted' -and $result.OuterXml -match '(?i)pangloss not found') {
                [void] $missingParserTests.Add([string] $result.testName)
            }
            switch ($result.outcome) {
                'Passed' { $counters.passed++ }
                'NotExecuted' {
                    $counters.notExecuted++
                    $skipText = $result.OuterXml
                    $skipCategory = if ($skipText -match '(?i)pangloss not found|RealParserFactAttribute|RealParserTheoryAttribute') { 'parser-absent' }
                    elseif ($skipText -match '(?i)screen.?shot|walkthrough capture|MOTIF_(?:SCREENSHOTS|WALKTHROUGH)') { 'capture' }
                    elseif ($skipText -match '(?i)not available on (?:Windows|Linux|macOS)|only available on (?:Windows|Linux|macOS)|requires Administrator elevation') { 'platform' }
                    elseif ($skipText -match '(?i)No Python 3 interpreter|helper.*(?:missing|not found)|tool.*not installed') { 'harness' }
                    elseif ($skipText -match '(?i)capabilit|not supported|requires .* feature') { 'capability' }
                    else { 'other' }
                    $skipCategories[$skipCategory]++
                }
                default { $counters.failed++ }
            }
        }
    }
    foreach ($key in @($totals.Keys)) { $totals[$key] += $counters[$key] }

    # A host that Blame aborted still prints a passing summary for the tests that ran, so the evidence is read too.
    $abortReasons = @(Get-MotifShardAbortReasons -ResultsDirectory $outcome.ResultsDirectory `
        -LogPaths @($outcome.Log, $outcome.ErrorLog) -ExitCode $outcome.ExitCode)
    # A failed test still leaves full coverage; only crash evidence counts.
    $crashReasons = @($abortReasons | Where-Object { $_ -notmatch '^dotnet test exited with code' })
    # A filter that selects nothing is not a stale shard; the run-level rule below decides whether that fails.
    $userFiltered = [bool] ($Filter -or $Quarantined)
    $empty = $null
    if ($userFiltered -and $counters.total -eq 0) {
        $notMeasured.Add('the test listing')
        $empty = Get-MotifEmptyRunVerdict -ExitCode $outcome.ExitCode -CrashReasons $crashReasons -Filter $runFilter `
            -Assembly ($testRuns | Where-Object Label -eq $outcome.Name).Assembly -Configuration $Configuration `
            -InputPath (Join-Path $resultsRoot "$($outcome.Name).stdin") -LogPath "$($outcome.Log).list.txt"
    }
    $noneMatched = $null -ne $empty -and $empty.Verdict -eq 'none-matched'
    if ($noneMatched) { $emptyFilterProjects++ }
    $stale = $counters.total -eq 0 -and -not $noneMatched
    # A host that ran no test exits 0, or 8 under the testing platform.
    $exitOk = $outcome.ExitCode -eq 0 -or ($noneMatched -and $outcome.ExitCode -eq 8)
    if ($crashReasons.Count -gt 0 -or $stale -or (-not $exitOk -and $counters.failed -eq 0)) { $incompleteCoverage.Add($outcome.Name) }
    $ok = $exitOk -and -not $stale -and $abortReasons.Count -eq 0
    # The tests that never ran cannot be counted, so an aborted shard counts as one failure at least.
    if ($abortReasons.Count -gt 0 -and $counters.failed -eq 0) { $counters.failed = 1; $totals.failed++; $totals.total++ }
    $line = '  {0,-36} {1,6:N1} s  passed {2,5}  failed {3,3}  skipped {4,3}' -f $outcome.Name, $outcome.Seconds,
        $counters.passed, $counters.failed, $counters.notExecuted
    Write-Host $line -ForegroundColor $(if ($ok) { 'Gray' } else { 'Red' })
    if ($userFiltered -and $counters.total -gt 0) { Write-Host "    filter matched $($counters.total) tests" }
    elseif ($noneMatched) { Write-Host '    filter matched no test' -ForegroundColor Yellow }
    elseif ($userFiltered -and $empty.Verdict -eq 'none-at-levels') { Write-Host "    filter matched $($empty.Matched) tests, but none ran at the selected levels (-All or -System selects more)" -ForegroundColor Red }
    elseif ($userFiltered -and $empty.Verdict -eq 'run-failed') { Write-Host '    the run failed before reporting any result, so what the filter matches was not checked' -ForegroundColor Red }
    elseif ($userFiltered) { Write-Host "    no results, and listing the tests failed, so what the filter matches is unknown$(if (-not $resultsInRam) { "; see $($outcome.Log).list.txt" })" -ForegroundColor Red }
    elseif ($stale) { Write-Host '    reported zero test results (a shard with none means too many shards)' -ForegroundColor Red }
    if (-not $ok) {
        $failed = $true
        $failureLogs.Add($outcome.Log)
        $failureLogs.Add($outcome.ErrorLog)
        foreach ($reason in $abortReasons) { $failureReasons.Add("$($outcome.Name): $reason") }
        if ($outcome.StopReason) { $failureReasons.Add("$($outcome.Name): stopped: $($outcome.StopReason)") }
        if ($stale) { $failureReasons.Add("$($outcome.Name): reported zero test results") }
        if ($abortReasons.Count -gt 0) {
            Write-Host "    $($outcome.Name) did not finish cleanly, so tests may not have run: $($abortReasons -join '; ')" -ForegroundColor Red
        }
        if ($outcome.StopReason) { Write-Host "    stopped: $($outcome.StopReason)" -ForegroundColor Red }
        # A path in RAM scratch is gone by the time anyone could open it.
        if (-not $resultsInRam) { Write-Host "    log: $($outcome.Log)" -ForegroundColor Red }
        else { Write-Host "    log: in $(Join-Path $diskResultsRoot 'failure-report.txt')" -ForegroundColor Red }
        $failureDetails = foreach ($log in @($outcome.Log, $outcome.ErrorLog)) {
            Get-Content $log -ErrorAction SilentlyContinue |
                Select-String -Pattern '^\s*(Failed|Error Message|\[xUnit.*\] .*FAIL)' -Context 0, 6 |
                ForEach-Object { $_ }
        }
        $failureDetails | Select-Object -First 20 | ForEach-Object {
            Write-Host "    $($_.Line)"
            $_.Context.PostContext | ForEach-Object { Write-Host "    $_" }
        }
    }
}
if (($Filter -or $Quarantined) -and $outcomes.Count -gt 0 -and $emptyFilterProjects -eq $outcomes.Count) {
    if ($AllowEmptyFilter) { Write-Host '  the filter matched no test in any selected project (allowed by -AllowEmptyFilter)' -ForegroundColor Yellow }
    else {
        Write-Host '  the filter matched no test in any selected project; fix the filter, or pass -AllowEmptyFilter if that is expected' -ForegroundColor Red
        $failureReasons.Add("no test matched the filter$(if ($Filter) { " '$Filter'" })")
        $failed = $true
    }
}
if ($totals.notExecuted -gt 0) {
    $categorySummary = @($skipCategories.GetEnumerator() | Where-Object Value -gt 0 |
        ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ', '
    Write-Host "  skip reasons: $categorySummary"
}
Write-Host ('  {0,-36} {1,6:N1} s  passed {2,5}  failed {3,3}  skipped {4,3}  (total {5})' -f 'all projects',
    $clock.Elapsed.TotalSeconds, $totals.passed, $totals.failed, $totals.notExecuted, $totals.total)
if ($packageLeftToCi) {
    Write-Host ('  not run here: PortableWorkerPackageTests, which CI runs; to run it: pwsh ./test.ps1 -All ' +
        '-Project SIL.Motif.Tests.Cli -Filter FullyQualifiedName~PortableWorkerPackageTests') -ForegroundColor Yellow
}
if ($missingParserTests.Count -gt 0) {
    Write-Host "Parser validation incomplete: $($missingParserTests.Count) PanGloss-dependent test(s) skipped because pangloss was not found." -ForegroundColor Yellow
}
if ($Coverage) {
    $coverageSummary = Merge-MotifCoverage -ResultsDirectory $resultsRoot -OutputDirectory (Join-Path $resultsRoot 'coverage')
    if ($incompleteCoverage.Count -gt 0) {
        Write-Host ('  line coverage is incomplete, so no percentage is printed: {0} aborted or reported no results; partial per-assembly rows are in {1}' -f
            ($incompleteCoverage -join ', '), (Join-Path $resultsRoot 'coverage/coverage-summary.md')) -ForegroundColor Red
    }
    else { Write-Host ('  line coverage: Parsimony and Retirement folders {0}% ({1} of {2} lines); per assembly in {3}' -f
        $coverageSummary.parsimony.percent, $coverageSummary.parsimony.covered, $coverageSummary.parsimony.total,
        (Join-Path $resultsRoot 'coverage/coverage-summary.md')) }
}
if ($BuildMap) {
    $mapCommit = (& git -C $repoRoot rev-parse HEAD).Trim()
    $mapTarget = if ($MapPath) { $MapPath } else { Join-Path $defaultMapDirectory "coverage-map-$mapCommit.json" }
    if (& git -C $repoRoot status --porcelain --untracked-files=no) {
        Write-Host '  the worktree has uncommitted changes; the map is keyed by HEAD but measures the working tree' -ForegroundColor Yellow
    }
    Get-ChildItem -LiteralPath (Join-Path $repoRoot 'bin') -Directory -Filter 'map-run-*' | Remove-Item -Recurse -Force
    # A project ran if no run of it crashed, had no results or never started; failing tests do not unrun it.
    $incompleteProjects = @($testRuns | Where-Object { $_.Label -in $incompleteCoverage } | ForEach-Object Project)
    $ranMapProjects = @($testRuns | ForEach-Object Project | Where-Object { $_ -notin $incompleteProjects } | Sort-Object -Unique)
    $mapResult = Merge-MotifCoverageMap -InputDirectory $mapDirectory -OutputPath $mapTarget -RepoRoot $repoRoot `
        -Commit $mapCommit -ResultsDirectory $resultsRoot -Shard $RunShard -Projects $ranMapProjects `
        -IncompleteRuns @($incompleteCoverage) -FailedTests $totals.failed
    Write-Host ('  coverage map: {0} classes over {1} source files, commit {2}, written to {3}' -f
        $mapResult.Classes, $mapResult.Files, $mapCommit.Substring(0, 9), $mapResult.Path)
    if (-not $MapPath) { Remove-MotifOldTestMaps -Directory $defaultMapDirectory }
    if ($failed) { Write-Host '  the suite had failures, so the classes that failed have partial coverage' -ForegroundColor Yellow }
}
Write-PhaseDuration 'whole gate'
$script:testSeconds = [Math]::Round($clock.Elapsed.TotalSeconds, 1)

# A map build that only had failing tests is complete: those classes are flagged always-selected in the map.
if ($failed -and $BuildMap -and $AllowFailedTests -and $incompleteCoverage.Count -eq 0 -and -not $regressionFailed) {
    Write-Host ''
    Write-Host "Coverage map kept despite $($totals.failed) failing test(s): every run finished, and the classes that failed are always selected." -ForegroundColor Yellow
    Exit-Run 0
}
if ($capped) {
    Write-Host ''
    Get-MotifCapNotice -Capped $capped | ForEach-Object { Write-Host $_ -ForegroundColor Yellow }
    $leftOut = Join-Path $resultsRoot 'left-out-classes.txt'
    if ($resultsInRam) {
        Copy-Item -LiteralPath $leftOut -Destination $diskResultsRoot
        $leftOut = Join-Path $diskResultsRoot 'left-out-classes.txt'
    }
    Write-Host "  left-out classes: $leftOut" -ForegroundColor Yellow
}
if ($failed) {
    Write-Host ''
    Write-Host 'Tests failed.' -ForegroundColor Red
    Exit-Run 1
}

Write-Host ''
if ($capped) { Write-Host "Capped run passed: $($changedPlan.ClassCount) classes. NOT a full check; CI must pass before this merges." -ForegroundColor Yellow }
elseif ($changedClasses -and $changedPlan.ClassCount -eq 0) { Write-Host 'No tests ran: the changes touch only files no test executes (-Changed); CI runs the full suite.' -ForegroundColor Yellow }
elseif ($changedClasses) { Write-Host "Tests OK: $($changedPlan.ClassCount) selected classes (affected tests, the default); CI runs the full suite." -ForegroundColor Green }
elseif ($BuildMap) { Write-Host 'Coverage map built from a full-suite run.' -ForegroundColor Green }
elseif ($Project -and $All) { Write-Host "Tests OK: $($Project -join ', '), all levels; not the whole suite (no tooling regressions)." -ForegroundColor Green }
elseif ($All) { Write-Host 'Tests OK: full suite.' -ForegroundColor Green }
elseif ($System) { Write-Host 'Tests OK: System subset.' -ForegroundColor Green }
else { Write-Host 'Tests OK: Unit+Integration subset; default run is not a merge gate.' -ForegroundColor Green }
Exit-Run 0
}
catch {
    # Ctrl-C never reaches a catch, so a run with no exit code after this was interrupted.
    $script:runExit = 1
    $stoppedByError = $true
    $failureReasons.Add("the run stopped on an error: $($_.Exception.Message)")
    throw
}
finally {
    # A bare dotnet test run from the same shell afterwards must not inherit the skip.
    $env:MOTIF_TEST_PACKAGE_LEFT_TO_CI = $null
    # After Ctrl-C the jobs and their processes may still be writing into the scratch folder removed below.
    if ($jobs) { $jobs | Stop-Job -ErrorAction SilentlyContinue }
    if (-not $NoProcessSweep) {
        try { Stop-MotifStaleProcesses -RepoRoot $repoRoot -LockHandle $processLock }
        catch { Write-Warning "process sweep failed: $($_.Exception.Message)" }
    }
    if ($scratch -and $resultsRoot) {
        $scratch.Record.resultsInRam = $resultsInRam
        $scratch.Record.resultsBytes = Get-MotifDirectoryBytes $resultsRoot
        $scratch.Record.fixtureBytes = Get-MotifDirectoryBytes $fixtureCache
    }
    if ($resultsInRam) {
        $report = Join-Path $diskResultsRoot 'failure-report.txt'
        $note = "This run's results were in RAM and were removed when it ended. Set MOTIF_TEST_RESULTS_ROOT=<folder> to keep them."
        try {
            if ($script:runExit -ne 0) {
                $status = if ($null -eq $script:runExit) { 'was interrupted' } elseif ($stoppedByError) { 'stopped on an error' } else { 'failed' }
                if ($portablePrepare -and $portablePrepare.HasExited -and $portablePrepare.ExitCode -ne 0) {
                    $failureReasons.Add("the portable Worker package preparation failed with exit code $($portablePrepare.ExitCode)")
                    $failureLogs.Add((Join-Path $resultsRoot 'portable-package.log'))
                    $failureLogs.Add((Join-Path $resultsRoot 'portable-package.stderr.log'))
                }
                Write-MotifTestFailureReport -ResultsDirectory $resultsRoot -ReportPath $report -Status $status `
                    -Reason $failureReasons -LogPath $failureLogs -AllLogs:($null -eq $script:runExit -or $stoppedByError)
                $note += " Failures: $report"
                Write-Host "Failure report: $report" -ForegroundColor Red
            }
            Set-Content -LiteralPath (Join-Path $diskResultsRoot 'results-location.txt') -Value $note
        }
        catch { Write-Warning "no failure report could be written, and the results are removed: $($_.Exception.Message)" }
    }
    $diskWrites = Get-MotifDiskWrites -Start $ioStart -AfterBuild $ioAfterBuild -End (Get-MotifProcessIo)
    # Read before the RAM scratch that holds the counter files is removed.
    if ($diskWrites -and $resultsRoot) {
        $ioDirectory = Join-Path $resultsRoot 'io'
        foreach ($line in @(Get-MotifUncountedWrites -Directory $ioDirectory)) { $uncounted.Add($line) }
        $diskWrites.steps = Get-MotifStepWrites -Directory $ioDirectory -DiskWrites $diskWrites
    }
    if ($diskWrites) {
        if ($null -eq $script:runExit -or $stoppedByError) { $uncounted.Add('the run was stopped, so what was still running is not counted') }
        $diskWrites.uncounted = @($uncounted)
        $diskWrites.notMeasured = @($notMeasured | Select-Object -Unique)
    }
    if ($testSlot) { $testSlot.Dispose() }
    if ($IsLinux) { Remove-MotifLinuxScratchRoot -Directory $testTemporaryDirectory }
    if ($callerResultsRoot) { $env:MOTIF_TEST_RESULTS_ROOT = $callerResultsRoot }
    $env:MOTIF_TEST_PREPARED_ROOT = $callerPreparedRoot
    # CI adds the shards' records up and holds the total to its limit (tools/Assert-DiskWrites.ps1).
    if ($diskWrites -and $callerResultsRoot -and $resultsRoot -and (Test-Path -LiteralPath $resultsRoot)) {
        $diskWrites | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $resultsRoot 'disk-writes.json')
    }
    if ($diskWrites) {
        $held = if ($scratch -and $scratch.Record.Contains('resultsBytes')) {
            '; results held {0:N1} MiB, fixtures {1:N1} MiB' -f ($scratch.Record.resultsBytes / 1MB), ($scratch.Record.fixtureBytes / 1MB)
        }
        Format-MotifDiskWrites -DiskWrites $diskWrites -Held $held -Steps:$ciRun | ForEach-Object { Write-Host $_ }
    }
    Add-MotifReceipt -RepoRoot $repoRoot -Log runs -Value ([ordered]@{
        scratch = $(if ($scratch) { $scratch.Record })
        diskWrites = $diskWrites
        mode = 'test'; worktree = $repoRoot; head = (Get-MotifHeadSha -RepoRoot $repoRoot)
        buildSeconds = $script:buildSeconds; testSeconds = $script:testSeconds
        totalSeconds = [Math]::Round($runClock.Elapsed.TotalSeconds, 1); exitCode = $(if ($null -eq $script:runExit) { 130 } else { $script:runExit })
        allHere = $(if ($AllHere) { $AllHere } else { $null })
        capped = $(if ($capped) { [ordered]@{ capSeconds = $capped.CapSeconds; runClasses = $capped.RunClasses; leftOutClasses = $capped.LeftOutClasses; leftOutSeconds = $capped.LeftOutSeconds; fullCheck = $false } } else { $null }) })
    Exit-MotifWorktreeLock -LockHandle $processLock
    # Without this pwsh exits 0 from an interrupted script, which a caller reads as a pass.
    if ($null -eq $script:runExit) { $host.SetShouldExit(130) }
}
