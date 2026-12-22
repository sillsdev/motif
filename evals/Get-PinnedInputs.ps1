<#
  .SYNOPSIS
  Put every pinned test input into this checkout from the per-user machine cache, filling the cache when needed.

  .DESCRIPTION
  .stile/on-worktree-new runs this in each new worktree and test.ps1 does the same before it builds; run it by
  hand in a worktree that predates them. It replaces a damaged copy from the cache. Exit code 1 names each set
  that is still missing.

  .PARAMETER BudgetSeconds
  The time downloads and lock waits may take in all.
#>
[CmdletBinding()]
param([double] $BudgetSeconds = 120)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Import-Module (Join-Path $repositoryRoot 'tools/MotifPinnedInputs.psm1') -Force
$missing = @(Initialize-MotifPinnedInputs -RepoRoot $repositoryRoot -BudgetSeconds $BudgetSeconds)
if ($missing.Count -eq 0) {
    Write-Output 'pinned inputs: ready'
    exit 0
}
foreach ($set in $missing) { Write-Output "pinned inputs: $($set.Name) MISSING ($($set.Reason))" }
Write-Output 'pinned inputs: run pwsh ./evals/Get-PinnedInputs.ps1 once the cause is fixed.'
exit 1
