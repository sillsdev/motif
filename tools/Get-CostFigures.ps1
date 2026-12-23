<#
  .SYNOPSIS
  Downloads the cost figures of the latest successful merge-queue runs, one folder per run, for Report-Costs.ps1.
  It never fails: what cannot be downloaded is left out, and the report says when it has nothing to compare with.
#>
param(
    [Parameter(Mandatory)][string] $Directory,
    [int] $Runs = 7,
    # Only runs started on or before this day, yyyy-MM-dd.
    [string] $Before
)

try {
    $query = @('run', 'list', '--workflow', 'ci.yml', '--event', 'merge_group', '--status', 'success', '--limit', $Runs, '--json', 'databaseId', '--jq', '.[].databaseId')
    if ($Before) { $query += @('--created', "<=$Before") }
    $ids = @(& gh @query)
    if ($LASTEXITCODE -ne 0) { Write-Host 'The earlier runs could not be listed.'; $ids = @() }
    foreach ($id in $ids) {
        & gh run download $id --name cost-figures --dir (Join-Path $Directory $id) 2>$null
    }
}
catch { Write-Host "Earlier cost figures could not be downloaded: $($_.Exception.Message)" }
exit 0
