<#
  .SYNOPSIS
  Updates tests/test-shard-weights.json and tests/test-run-seconds.json from the TRX files of one or more runs.

  .DESCRIPTION
  test.ps1 splits a project into shards by test class, and deals the classes out by the seconds this file
  records, so that the slow classes do not land in one shard. Run it after a full ./test.ps1 -All when shards look
  unbalanced, and commit the result. A class missing from the file still runs; the file only affects balance.

  A class's seconds vary twofold between runs, so give several: -ResultsDirectory takes one folder per run,
  oldest first, and each class gets the median of the runs that hold it. The last folder is the newest run: it
  says which classes exist now. They are dealt into each project's shards as the test processes will deal them,
  and each run's line in test-run-seconds.json, which the CI shard plan balances by, is the sum of the seconds
  dealt to it. For CI runs: gh run download <id> -p 'shard-results-*' --dir <folder>, once per run.

  The seconds of the classes in the run replace those classes' entries and every other entry stays, so a run of one
  project keeps the timings of the others. A class that no longer exists stays too until -Replace drops it.
  -Replace refuses unless the results hold a TRX file for every test project, so a run of one project cannot wipe the
  other projects' timings.

  A filtered, capped, default-level or partly downloaded run is refused, because a class it ran in part, or not at
  all, would make its project look nearly free. For each project a run covers, the newest run must hold every shard,
  and each run must hold the classes the weights file already lists that the project still declares: all of them in
  the newest run, and at least nine in ten in an older one, which may predate a class. A filter that keeps every
  class but drops methods cannot be seen in a TRX file.

  The names of the results folders are written beside the weights, to test-shard-weights.runs.json, as the record of
  what the weights came from, so download each CI run into a folder named for its run id.

  A test's wall time grows with the machine's load, and a gate run on a busy host records that load as if it were
  the test's cost (one class measured 190 s at load 68 and 48 s at load 6). -RunLoad scales every duration by
  min(1, processors / load), the share of a processor each runnable thread got, so the weights record work rather
  than the host's crowding. Without it the wall seconds are written unchanged.

  .PARAMETER Configuration
  The configuration whose test results to read. Defaults to Debug, as test.ps1 does.

  .PARAMETER RunLoad
  The load average (runnable threads) the run was made under, from `uptime` during the run. A value at or below the
  processor count changes nothing. Zero, the default, means do not normalise.

  .PARAMETER Replace
  Write only the classes in the run, dropping every other entry. Refused unless the results cover every test project
  (a folder or file named for each project, shard folders included), as the run of the whole suite does.

  .PARAMETER ResultsDirectory
  The folders holding the TRX files, one per run, oldest first. Defaults to test-results under
  MOTIF_TEST_RESULTS_ROOT, else under bin/<Configuration>. A Linux run keeps its TRX only when
  MOTIF_TEST_RESULTS_ROOT is set.

  .PARAMETER RepoRoot
  The repository whose tests/ folder lists the test projects -Replace checks. Defaults to this checkout.

  .PARAMETER Target
  The weights file. Defaults to tests/test-shard-weights.json.

  .PARAMETER RunSecondsTarget
  The per-run seconds file. Defaults to test-run-seconds.json beside the weights file. A project the newest run
  did not cover keeps its lines.

  .PARAMETER NormalizeLoad
  Use this machine's current five-minute load average as -RunLoad. Run it straight after the gate, on the host that
  ran it; it is no use for results copied from another machine.
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Debug',
    [double] $RunLoad = 0,
    [switch] $NormalizeLoad,
    [switch] $Replace,
    [string[]] $ResultsDirectory,
    [string] $Target,
    [string] $RunSecondsTarget,
    [string] $RepoRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = if ($RepoRoot) { $RepoRoot } else { Split-Path -Parent $PSScriptRoot }
Import-Module (Join-Path $PSScriptRoot 'MotifBuildReceipts.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'MotifTestRunPlan.psm1') -Force
$results = @(if ($ResultsDirectory) { $ResultsDirectory } else { Get-MotifTestResultsDirectory -RepoRoot $repoRoot -Configuration $Configuration })
$target = if ($Target) { $Target } else { Join-Path $repoRoot 'tests/test-shard-weights.json' }
$runFiles = @(foreach ($folder in $results) {
    $found = @(Get-ChildItem $folder -Filter '*.trx' -Recurse -ErrorAction SilentlyContinue)
    if ($found.Count -eq 0) { throw "No TRX files under $folder. Run ./test.ps1 first, with MOTIF_TEST_RESULTS_ROOT set to the same folder for both on Linux." }
    , $found
})

$projectShards = @{}
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests') -Filter '*.csproj' -File -Recurse) {
    $text = Get-Content -LiteralPath $file.FullName -Raw
    if ($text -notmatch '<IsTestProject>\s*true\s*</IsTestProject>') { continue }
    $projectShards[$file.BaseName] = if ($text -match '<MotifTestShards>\s*(\d+)\s*</MotifTestShards>') { [int] $Matches[1] } else { 1 }
}
# test.ps1 names each run's folder for its project, and its shard when the project has several.
function Get-TrxProject([IO.FileInfo] $Trx) { $Trx.Directory.Name -replace '\.shard\d+$', '' }

# The listed classes a project still declares, by namespace and name.
function Get-ListedClasses([string] $Project, [string[]] $Listed) {
    $folder = Join-Path $repoRoot "tests/$Project"
    if (-not (Test-Path -LiteralPath $folder)) { return }
    $declared = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($source in Get-ChildItem -LiteralPath $folder -Filter '*.cs' -File -Recurse) {
        $text = [IO.File]::ReadAllText($source.FullName)
        if ($text -notmatch '(?m)^namespace\s+([\w.]+)') { continue }
        $namespace = $Matches[1]
        foreach ($match in [regex]::Matches($text, '(?m)^\s*(?:public|internal)\s+(?:sealed\s+|partial\s+)*class\s+(\w+)')) {
            [void] $declared.Add("$namespace.$($match.Groups[1].Value)")
        }
    }
    $Listed | Where-Object { $declared.Contains($_) }
}

$listed = @(if (Test-Path -LiteralPath $target) { (Get-Content -LiteralPath $target -Raw | ConvertFrom-Json).PSObject.Properties.Name })
$required = @{}
for ($index = 0; $index -lt $runFiles.Count; $index++) {
    foreach ($group in $runFiles[$index] | Group-Object { Get-TrxProject $_ }) {
        $project = $group.Name
        if (-not $projectShards.ContainsKey($project)) { continue }
        $folders = @($group.Group | ForEach-Object { $_.Directory.Name } | Sort-Object -Unique)
        # An older run may have been dealt into another number of shards; its classes are checked below.
        if ($index -eq $runFiles.Count - 1 -and $folders.Count -lt $projectShards[$project]) {
            throw "Run $($results[$index]) holds $($folders.Count) of $($projectShards[$project]) shards of $project; a partial run cannot set weights."
        }
        if (-not $required.ContainsKey($project)) { $required[$project] = @(Get-ListedClasses $project $listed) }
        $ran = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($file in $group.Group) {
            $run = [xml](Get-Content $file.FullName -Raw)
            foreach ($test in $run.TestRun.TestDefinitions.UnitTest) { [void] $ran.Add($test.TestMethod.className) }
        }
        $missing = @($required[$project] | Where-Object { -not $ran.Contains($_) })
        $allowed = if ($index -eq $runFiles.Count - 1) { 0 } else { [Math]::Floor($required[$project].Count / 10) }
        if ($missing.Count -gt $allowed) {
            throw ("Run $($results[$index]) lacks $($missing.Count) of the $($required[$project].Count) listed classes of $project " +
                "(first: $($missing[0])); a filtered or partial run cannot set weights.")
        }
    }
}

if ($Replace) {
    $testProjects = @($projectShards.Keys)
    $covered = @($runFiles[-1] | ForEach-Object { Get-TrxProject $_ })
    $missing = @($testProjects | Where-Object { $_ -notin $covered } | Sort-Object)
    if ($missing.Count -gt 0) {
        throw "-Replace would drop the timings of projects this run did not cover: $($missing -join ', '). Run the whole suite (./test.ps1 -AllHere '<reason>') first, or leave -Replace off to merge."
    }
}

if ($NormalizeLoad -and $RunLoad -le 0) {
    $loadFile = '/proc/loadavg'
    if (-not (Test-Path -LiteralPath $loadFile)) { throw '-NormalizeLoad needs /proc/loadavg; pass -RunLoad instead.' }
    $RunLoad = [double](((Get-Content -LiteralPath $loadFile -Raw) -split '\s+')[1])
}
$scale = if ($RunLoad -gt [Environment]::ProcessorCount) { [Environment]::ProcessorCount / $RunLoad } else { 1.0 }
if ($scale -lt 1.0) {
    Write-Host ("Run load {0:N1} on {1} processors: scaling every duration by {2:N2}." -f
        $RunLoad, [Environment]::ProcessorCount, $scale)
}

$perRun = @{}
$newestClasses = @{}
for ($index = 0; $index -lt $runFiles.Count; $index++) {
    $runSeconds = @{}
    foreach ($file in $runFiles[$index]) {
        $run = [xml](Get-Content $file.FullName -Raw)
        $classOf = @{}
        foreach ($test in $run.TestRun.TestDefinitions.UnitTest) { $classOf[$test.id] = $test.TestMethod.className }
        $project = Get-TrxProject $file
        foreach ($result in $run.TestRun.Results.UnitTestResult) {
            $class = $classOf[$result.testId]
            $runSeconds[$class] = [double]($runSeconds[$class] ?? 0) + ([TimeSpan]::Parse($result.duration).TotalSeconds * $scale)
            if ($index -eq $runFiles.Count - 1 -and $projectShards.ContainsKey($project)) {
                if (-not $newestClasses.ContainsKey($project)) { $newestClasses[$project] = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal) }
                [void] $newestClasses[$project].Add($class)
            }
        }
    }
    foreach ($class in $runSeconds.Keys) {
        if (-not $perRun.ContainsKey($class)) { $perRun[$class] = [Collections.Generic.List[double]]::new() }
        $perRun[$class].Add($runSeconds[$class])
    }
}
$seconds = @{}
foreach ($class in $perRun.Keys) {
    $sorted = $perRun[$class]
    $sorted.Sort()
    $middle = [int][Math]::Floor($sorted.Count / 2)
    $seconds[$class] = if ($sorted.Count % 2) { $sorted[$middle] } else { ($sorted[$middle - 1] + $sorted[$middle]) / 2 }
}

# A class in the run takes its new seconds; every other class in the file keeps its entry unless -Replace.
$merged = @{}
if (-not $Replace -and (Test-Path -LiteralPath $target)) {
    foreach ($property in (Get-Content -LiteralPath $target -Raw | ConvertFrom-Json).PSObject.Properties) { $merged[$property.Name] = [double] $property.Value }
}
foreach ($class in $seconds.Keys) { $merged[$class] = [Math]::Round($seconds[$class], 1) }
$ordered = [ordered]@{}
foreach ($class in ($merged.Keys | Sort-Object)) { $ordered[$class] = $merged[$class] }
($ordered | ConvertTo-Json) + "`n" | Set-Content -Path $target -NoNewline -Encoding utf8
Write-Host "Wrote $($ordered.Count) class weights to $target ($($seconds.Count) classes from $($runFiles.Count) run(s), the rest kept)"

$runTarget = if ($RunSecondsTarget) { $RunSecondsTarget } else { Join-Path (Split-Path -Parent $target) 'test-run-seconds.json' }
$runLines = @{}
if (-not $Replace -and (Test-Path -LiteralPath $runTarget)) {
    foreach ($property in (Get-Content -LiteralPath $runTarget -Raw | ConvertFrom-Json).PSObject.Properties) { $runLines[$property.Name] = [double] $property.Value }
}
foreach ($project in $newestClasses.Keys) {
    foreach ($label in @($runLines.Keys)) { if (($label -replace '\.shard\d+$', '') -eq $project) { $runLines.Remove($label) } }
    $count = $projectShards[$project]
    $deal = Get-MotifClassDeal -ClassName @($newestClasses[$project]) -Count $count -Weight $merged
    $load = [double[]]::new($count)
    foreach ($class in $deal.Keys) { $load[$deal[$class]] += [double] $merged[$class] }
    for ($index = 0; $index -lt $count; $index++) {
        $label = if ($count -eq 1) { $project } else { "$project.shard$index" }
        $runLines[$label] = [Math]::Max(1, [Math]::Round($load[$index]))
    }
}
$orderedRuns = [ordered]@{}
foreach ($label in ($runLines.Keys | Sort-Object)) { $orderedRuns[$label] = [int] $runLines[$label] }
($orderedRuns | ConvertTo-Json) + "`n" | Set-Content -Path $runTarget -NoNewline -Encoding utf8
Write-Host "Wrote $($orderedRuns.Count) run lines to $runTarget"

$sources = [IO.Path]::ChangeExtension($target, '.runs.json')
(@{ runs = @($results | ForEach-Object { Split-Path -Leaf $_ }) } | ConvertTo-Json) + "`n" | Set-Content -Path $sources -NoNewline -Encoding utf8
