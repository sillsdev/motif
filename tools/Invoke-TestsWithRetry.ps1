<#
  .SYNOPSIS
  Run test.ps1; if only plain test failures remain, rerun just those tests once.

  .DESCRIPTION
  A test that fails and then passes on the retry does not fail the run. Each is listed as "flaky: passed on retry" in a
  ::warning:: and the job summary, and with -FileIssues also in a `flaky-test` issue (one per test, found by title).
  A test that fails twice fails the run, as does any failure that is not a plain failed test (a crashed host, a
  tooling regression) and more than -MaxRetry failed tests, which is a break, not a flake.

  .PARAMETER Project
  Test projects to run, passed to test.ps1 -Project. Omit for the whole suite.

  .PARAMETER RunShard
  Run only shard K of N of the selected test runs (test.ps1 -RunShard K/N). A retry reruns only the failed tests, whatever the shard.

  .PARAMETER FileIssues
  File or append to a GitHub issue per flaky test, through `gh` (needs GH_TOKEN and `issues: write`).

  .PARAMETER TestScript
  The script that runs the tests. Defaults to test.ps1; tests pass a fake.
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string[]] $Project,
    [string] $RunShard,
    [switch] $FileIssues,
    [int] $MaxRetry = 25,
    [string] $TestScript = (Join-Path (Split-Path -Parent $PSScriptRoot) 'test.ps1')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'MotifFlakyRetry.psm1') -Force
$resultsDirectory = Join-Path $repoRoot "bin/$Configuration/test-results"
$log = [IO.Path]::GetTempFileName()

function Add-Summary([string[]] $Line) {
    if ($env:GITHUB_STEP_SUMMARY) { $Line | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
}

$arguments = @('-NoProfile', '-File', $TestScript, '-Configuration', $Configuration, '-SkipBuild', '-All')
if ($Project) { $arguments += @('-Project', ($Project -join ',')) }
if ($RunShard) { $arguments += @('-RunShard', $RunShard) }
& pwsh @arguments 2>&1 | Tee-Object -FilePath $log
if ($LASTEXITCODE -eq 0) { exit 0 }

$failed = @(Get-MotifFailedTests -ResultsDirectory $resultsDirectory)
if (Test-MotifNonTestFailure -LogLine @(Get-Content -LiteralPath $log)) {
    Write-Host 'The run failed for a reason other than failed tests (crashed or hung host, tooling regression); no retry.'
    exit 1
}
if ($failed.Count -eq 0) { Write-Host 'The run failed but no test result failed; no retry.'; exit 1 }
if ($failed.Count -gt $MaxRetry) { Write-Host "$($failed.Count) tests failed, more than $MaxRetry; that is a break, not a flake. No retry."; exit 1 }

Write-Host "==> retrying $($failed.Count) failed test(s) once"
$retryResults = @()
$index = 0
foreach ($group in $failed | Group-Object Project) {
    $index++
    $suffix = "retry-$index"
    $filter = Get-MotifRetryFilter -BaseName @($group.Group.BaseName)
    & pwsh -NoProfile -File $TestScript -Configuration $Configuration -SkipBuild -All -Project $group.Name -Filter $filter -ResultsSuffix $suffix
    $retryResults += @(Get-MotifTrxResults -ResultsDirectory (Join-Path $repoRoot "bin/$Configuration/test-results-$suffix"))
}

$still = @(Get-MotifStillFailing -Failed $failed -RetryResult $retryResults)
if ($still.Count -gt 0) {
    Write-Host "::error::failed twice: $((($still | ForEach-Object { "$($_.Project): $($_.BaseName)" })) -join '; ')"
    Add-Summary @('### Tests failed twice', '') + @($still | ForEach-Object { "- $($_.Project): ``$($_.BaseName)``" })
    exit 1
}

$runUrl = "$($env:GITHUB_SERVER_URL)/$($env:GITHUB_REPOSITORY)/actions/runs/$($env:GITHUB_RUN_ID)"
Add-Summary @('### Flaky tests (failed, then passed on retry)', '')
foreach ($test in $failed) {
    Write-Host "::warning title=flaky: passed on retry::$($test.BaseName) ($($test.Project))"
    Add-Summary "- flaky: passed on retry: ``$($test.BaseName)`` ($($test.Project))"
    if ($FileIssues) {
        Publish-MotifFlakyIssue -TestName $test.BaseName -RunUrl $runUrl -Gh { & gh --repo $env:GITHUB_REPOSITORY @args }
    }
}
exit 0
