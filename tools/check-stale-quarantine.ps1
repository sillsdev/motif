<#
Fails when a quarantined test names an issue that is closed or does not exist, or when GitHub cannot be asked.
Runs from .github/workflows/stale-quarantine.yml on a schedule only, never as a pull request gate. Needs GH_TOKEN
(read access to issues) or `gh` logged in; writes the digest to the run summary.
#>
[CmdletBinding()]
param([string] $Repo = $(if ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'sillsdev/motif' }))
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifQuarantine.psm1') -Force

$repoRoot = Split-Path $PSScriptRoot -Parent
$testsRoot = Join-Path $repoRoot 'tests'
$lookup = {
    param($Number)
    $out = & gh api "repos/$Repo/issues/$Number" 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
        if ($out -match 'HTTP 404') { return [pscustomobject]@{ State = 'missing' } }
        throw "gh api failed: $($out.Trim())"
    }
    [pscustomobject]@{ State = ($out | ConvertFrom-Json).state }
}

$lines = [System.Collections.Generic.List[string]]::new()
$failed = $true
try {
    $traits = @(Get-ChildItem -LiteralPath $testsRoot -Filter '*.cs' -File -Recurse |
        Where-Object { $_.FullName -notmatch '[\\/](obj|bin)[\\/]' } | ForEach-Object { Get-QuarantineTrait -Path $_.FullName -RelativeTo $repoRoot })
    $verdict = Test-QuarantineIssue -Trait $traits -Lookup $lookup
    $failed = $verdict.Failed
    $lines.Add("## Stale quarantine: $($traits.Count) quarantine trait(s) checked")
    if ($failed) { $lines.AddRange([string[]]$verdict.Lines) } else { $lines.Add('- every quarantined test names an open issue') }
} catch {
    $lines.Add("## Stale quarantine: COULDN'T CHECK")
    $lines.Add("- $($_.Exception.Message)")
}
$lines | ForEach-Object { Write-Host $_ }
if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ($lines -join "`n") }
exit ([int]$failed)
