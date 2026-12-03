<#
  .SYNOPSIS
  Fail unless the CI test shards between them ran every planned test run exactly once and every run produced results.

  .DESCRIPTION
  The Linux gate deals its test runs among shard jobs (test.ps1 -PlanShards writes the plan, -RunShard runs one shard). The
  aggregate job downloads each shard's results folder into a folder of its own under -ResultsDirectory and calls this. It checks:
  every shard 0..shards-1 reported once; each shard ran the runs the plan dealt it; the shards together hold every planned run
  exactly once; and each run has at least one TRX result under its shard. It prints the totals so a run can be compared with the
  single-job count. A selection that holds no test run needs no shards: pass a plan whose shards is 0.

  .PARAMETER PlanPath
  The plan JSON test.ps1 -PlanShards wrote.

  .PARAMETER MinimumTotal
  Fail when the tests counted over all shards fall below this floor (a run that finds no tests would otherwise stay green).

  .PARAMETER ResultsDirectory
  A folder holding one subfolder per shard; each shard folder holds the shard's test-results folder (run-shard.json and the per-run TRX files).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PlanPath,
    [Parameter(Mandatory)][string] $ResultsDirectory,
    [int] $MinimumTotal = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifTestRunPlan.psm1') -Force

$plan = Get-Content -LiteralPath $PlanPath -Raw | ConvertFrom-Json
$planned = @($plan.runs | ForEach-Object { [string] $_.label })
$problems = [System.Collections.Generic.List[string]]::new()
$totals = @{ total = 0; passed = 0; failed = 0; skipped = 0 }

$markers = @(Get-ChildItem -LiteralPath $ResultsDirectory -Filter 'run-shard.json' -File -Recurse -ErrorAction SilentlyContinue)
$byShard = @{}
foreach ($marker in $markers) {
    $content = Get-Content -LiteralPath $marker.FullName -Raw | ConvertFrom-Json
    $index = [int] ([string] $content.shard).Split('/')[0]
    $count = [int] ([string] $content.shard).Split('/')[1]
    if ($count -ne [int] $plan.shards) { $problems.Add("shard $($content.shard) was dealt for $count shards; the plan has $($plan.shards).") }
    if ($byShard.ContainsKey($index)) { $problems.Add("shard $index reported twice.") }
    $byShard[$index] = [pscustomobject]@{ Labels = @($content.labels | ForEach-Object { [string] $_ }); Folder = $marker.Directory.FullName }
}
for ($index = 0; $index -lt [int] $plan.shards; $index++) {
    if (-not $byShard.ContainsKey($index)) { $problems.Add("shard $index reported no results.") }
}
foreach ($index in $byShard.Keys) {
    if ($index -ge [int] $plan.shards) { $problems.Add("shard $index is not in a plan of $($plan.shards) shards."); continue }
    $expected = @($plan.partition[$index] | ForEach-Object { [string] $_ })
    $missing = @($expected | Where-Object { $_ -cnotin $byShard[$index].Labels })
    $extra = @($byShard[$index].Labels | Where-Object { $_ -cnotin $expected })
    if ($missing.Count -gt 0 -or $extra.Count -gt 0) {
        $problems.Add("shard $index ran a different set of runs than the plan dealt it. Not run: [$($missing -join ', ')]. Not dealt: [$($extra -join ', ')].")
    }
}

$ran = @($byShard.Values | ForEach-Object { $_.Labels })
try { Assert-MotifRunPartition -Label $planned -Partition @(, $ran) }
catch { $problems.Add($_.Exception.Message) }

foreach ($index in ($byShard.Keys | Sort-Object)) {
    foreach ($label in $byShard[$index].Labels) {
        $trx = @(Get-ChildItem -LiteralPath (Join-Path $byShard[$index].Folder $label) -Filter '*.trx' -File -Recurse -ErrorAction SilentlyContinue)
        if ($trx.Count -eq 0) { $problems.Add("run $label (shard $index) left no TRX result."); continue }
        $runTotal = 0
        foreach ($file in $trx) {
            [xml] $document = Get-Content -LiteralPath $file.FullName -Raw
            foreach ($result in $document.SelectNodes("//*[local-name()='UnitTestResult']")) {
                $totals.total++
                $runTotal++
                switch ($result.outcome) { 'Passed' { $totals.passed++ } 'NotExecuted' { $totals.skipped++ } default { $totals.failed++ } }
            }
        }
        if ($runTotal -eq 0) { $problems.Add("run $label (shard $index) has TRX files but no test results.") }
    }
}

Write-Host ("Shard results: {0} planned runs in {1} shards; tests total {2}, passed {3}, failed {4}, skipped {5}." -f
    $planned.Count, $plan.shards, $totals.total, $totals.passed, $totals.failed, $totals.skipped)
if ($env:GITHUB_STEP_SUMMARY) {
    "Test shards: $($planned.Count) runs in $($plan.shards) shards; tests total $($totals.total), passed $($totals.passed), failed $($totals.failed), skipped $($totals.skipped)." |
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}
if ($totals.total -lt $MinimumTotal) { $problems.Add("Only $($totals.total) tests ran; the floor is $MinimumTotal.") }
if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host "::error::$_" }
    exit 1
}
