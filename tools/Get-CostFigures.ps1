<#
  .SYNOPSIS
  Downloads the cost figures of the latest successful merge-queue runs, one folder per run, for Report-Costs.ps1.
  It only warns: what cannot be downloaded is left out.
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
    foreach ($id in @(& gh @query)) {
        & gh run download $id --name cost-figures --dir (Join-Path $Directory $id) 2>$null
    }
}
catch { Write-Host "::warning::Earlier cost figures could not be downloaded: $($_.Exception.Message)" }
exit 0
