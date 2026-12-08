<#
  .SYNOPSIS
  Prints the median and p90 of the per-machine build seed and build/test run receipts.

  .DESCRIPTION
  Reads <git common dir>/motif-build-receipts/restore.jsonl and runs.jsonl (see MotifBuildReceipts.psm1). Restores are
  grouped by outcome (exact, ancestor, miss); runs by mode (build, test) with admit wait, build and test seconds.

  .PARAMETER Last
  Only the newest N lines of each log; 0 reads all.

  .EXAMPLE
  pwsh tools/Get-BuildReceipts.ps1
#>
[CmdletBinding()]
param([string] $RepoRoot = (Split-Path -Parent $PSScriptRoot), [int] $Last = 0)
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'MotifBuildReceipts.psm1') -Force
$directory = Get-MotifReceiptDirectory -RepoRoot $RepoRoot

function Get-Percentile {
    param([double[]] $Value, [double] $P)
    if ($Value.Count -eq 0) { return $null }
    $sorted = @($Value | Sort-Object)
    $index = [Math]::Min($sorted.Count - 1, [int][Math]::Ceiling($P * $sorted.Count) - 1)
    return $sorted[[Math]::Max(0, $index)]
}
function Get-Lines {
    param([string] $Name)
    $path = Join-Path $directory "$Name.jsonl"
    if (-not (Test-Path -LiteralPath $path)) { return @() }
    $lines = @(Get-Content -LiteralPath $path)
    if ($Last -gt 0) { $lines = @($lines | Select-Object -Last $Last) }
    foreach ($line in $lines) { try { $line | ConvertFrom-Json } catch { } }
}
function Write-Stat {
    param([string] $Label, [object[]] $Rows, [string] $Field)
    $values = @($Rows | Where-Object { $null -ne $_.PSObject.Properties[$Field] -and $null -ne $_.$Field } | ForEach-Object { [double] $_.$Field })
    if ($values.Count -eq 0) { return }
    '{0,-22} {1,-18} n={2,-4} median {3,8:N1}  p90 {4,8:N1}' -f $Label, $Field, $values.Count, (Get-Percentile $values 0.5), (Get-Percentile $values 0.9)
}

$restores = @(Get-Lines 'restore')
foreach ($group in $restores | Group-Object result) { Write-Stat "restore $($group.Name)" $group.Group 'seconds'; Write-Stat "restore $($group.Name)" $group.Group 'changedFiles' }
$runs = @(Get-Lines 'runs')
foreach ($group in $runs | Group-Object mode) {
    foreach ($field in 'admitWaitSeconds', 'buildSeconds', 'testSeconds', 'totalSeconds') { Write-Stat "run $($group.Name)" $group.Group $field }
    "{0,-22} exit codes: {1}" -f "run $($group.Name)", (($group.Group | Group-Object exitCode | ForEach-Object { "$($_.Name) x$($_.Count)" }) -join ', ')
}
if ($restores.Count -eq 0 -and $runs.Count -eq 0) { "no receipts under $directory" }
