<#
  .SYNOPSIS
  Run test.ps1; if only plain test failures remain, rerun just those tests once to classify them. Any failure fails the run.

  .DESCRIPTION
  A test that fails once fails the run, whatever the rerun says. The rerun only sorts the failures: a test that passes on
  it is flaky, one that fails again is broken. Each is listed in a ::warning:: or ::error:: and the job summary. With
  -FileIssues a flaky test also goes into a `flaky-test` issue (one per test, found by title); with -FileBroken a broken
  one goes into a `failing-test` issue. A failure that is not a plain failed test (a crashed host, a tooling
  regression) and more than -MaxRerun failed tests are a break, not a flake, and are not rerun.

  .PARAMETER PullRequestBase
  Passed to test.ps1 -PullRequestBase: run the pull-request selection against this commit instead of the whole suite.

  .PARAMETER MissBase
  A merge-queue run's base commit. Failed test classes that the pull-request selection of the same diff leaves out are named
  in one step-summary line, so the selection's miss rate can be counted.

  .PARAMETER RunShard
  Run only shard K of N of the selected test runs (test.ps1 -RunShard K/N). The rerun runs only the failed tests, whatever the shard.

  .PARAMETER FileIssues
  File or append to a GitHub issue per flaky test, through `gh` (needs GH_TOKEN and `issues: write`).

  .PARAMETER FileBroken
  File or append to a GitHub issue per broken test, through `gh` (needs GH_TOKEN and `issues: write`).

  .PARAMETER TestScript
  The script that runs the tests. Defaults to test.ps1; tests pass a fake.
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $RunShard,
    [string] $PullRequestBase,
    [string] $MissBase,
    [switch] $FileIssues,
    [switch] $FileBroken,
    [int] $MaxRerun = 25,
    [string] $TestScript = (Join-Path (Split-Path -Parent $PSScriptRoot) 'test.ps1')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'MotifFailureClassifier.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'MotifBuildReceipts.psm1') -Force
# The TRX are read after test.ps1 exits, so they must outlive it.
$callerResultsRoot = $env:MOTIF_TEST_RESULTS_ROOT
if (-not $callerResultsRoot) { $env:MOTIF_TEST_RESULTS_ROOT = Join-Path $repoRoot "bin/$Configuration" }
try {
$resultsDirectory = Get-MotifTestResultsDirectory -RepoRoot $repoRoot -Configuration $Configuration
$log = [IO.Path]::GetTempFileName()

function Add-Summary([string[]] $Line) {
    if ($env:GITHUB_STEP_SUMMARY) { $Line | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
}

$arguments = @('-NoProfile', '-File', $TestScript, '-Configuration', $Configuration, '-SkipBuild')
$arguments += if ($PullRequestBase) { @('-PullRequestBase', $PullRequestBase) } else { @('-All') }
if ($RunShard) { $arguments += @('-RunShard', $RunShard) }
& pwsh @arguments 2>&1 | Tee-Object -FilePath $log
if ($LASTEXITCODE -eq 0) { exit 0 }

$failed = @(Get-MotifFailedTests -ResultsDirectory $resultsDirectory)
if ($MissBase -and $failed.Count -gt 0) {
    try {
        Import-Module (Join-Path $PSScriptRoot 'MotifChangedTests.psm1') -Force
        $selection = Select-MotifTests -RepoRoot $repoRoot -Base $MissBase -SmokePath (Join-Path $repoRoot 'tests/test-smoke-classes.txt')
        $missed = @(Get-MotifMissedClasses -Selection $selection -FailedTest @($failed.BaseName))
        if ($missed) { Add-Summary "Pull-request selection miss: $($missed -join ', ') failed here and was not selected for the pull request." }
    }
    catch { Write-Host "::warning title=pull-request selection::The miss could not be worked out: $($_.Exception.Message)" }
}
$notTests = @(Get-MotifNonTestFailureLine -LogLine @(Get-Content -LiteralPath $log))
if ($notTests) {
    # Uploaded with the results, so the nightly's issue can name what broke.
    New-Item -ItemType Directory -Path $resultsDirectory -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $resultsDirectory 'non-test-failures.txt') -Value $notTests
    Write-Host 'The run failed for a reason other than failed tests (crashed or hung host, tooling regression); no rerun.'
    exit 1
}
if ($failed.Count -eq 0) { Write-Host 'The run failed but no test result failed; no rerun.'; exit 1 }
if ($failed.Count -gt $MaxRerun) { Write-Host "$($failed.Count) tests failed, more than $MaxRerun; that is a break, not a flake. No rerun."; exit 1 }

Write-Host "==> rerunning $($failed.Count) failed test(s) once to classify them"
$rerunResults = @()
$index = 0
foreach ($group in $failed | Group-Object Project) {
    $index++
    $suffix = "rerun-$index"
    $filter = Get-MotifRerunFilter -BaseName @($group.Group.BaseName)
    & pwsh -NoProfile -File $TestScript -Configuration $Configuration -SkipBuild -All -Project $group.Name -Filter $filter -ResultsSuffix $suffix
    $rerunResults += @(Get-MotifTrxResults -ResultsDirectory (Get-MotifTestResultsDirectory -RepoRoot $repoRoot -Configuration $Configuration -Suffix $suffix))
}

$still = @(Get-MotifStillFailing -Failed $failed -RerunResult $rerunResults)
$flaky = @($failed | Where-Object { $test = $_; -not ($still | Where-Object { $_.Project -eq $test.Project -and $_.BaseName -eq $test.BaseName }) })
$runUrl = "$($env:GITHUB_SERVER_URL)/$($env:GITHUB_REPOSITORY)/actions/runs/$($env:GITHUB_RUN_ID)"
$gh = { & gh --repo $env:GITHUB_REPOSITORY @args }

if ($still.Count -gt 0) {
    Write-Host "::error::broken (failed twice): $((($still | ForEach-Object { "$($_.Project): $($_.BaseName)" })) -join '; ')"
    Add-Summary @('### Broken tests (failed, then failed again on rerun)', '') + @($still | ForEach-Object { "- $($_.Project): ``$($_.BaseName)``" })
    if ($FileBroken) {
        foreach ($test in $still) { Publish-MotifTestIssue -Kind Broken -TestName $test.BaseName -RunUrl $runUrl -Gh $gh }
    }
}
if ($flaky.Count -gt 0) {
    Add-Summary @('### Flaky tests (failed, then passed on rerun; the run still fails)', '')
    foreach ($test in $flaky) {
        Write-Host "::warning title=flaky: passed on rerun::$($test.BaseName) ($($test.Project))"
        Add-Summary "- flaky: passed on rerun: ``$($test.BaseName)`` ($($test.Project))"
        if ($FileIssues) { Publish-MotifTestIssue -Kind Flaky -TestName $test.BaseName -RunUrl $runUrl -Gh $gh }
    }
}
exit 1
}
finally { $env:MOTIF_TEST_RESULTS_ROOT = $callerResultsRoot }
