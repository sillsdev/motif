<#
Fails when a quarantined test names a closed, missing or non-issue number, or GitHub cannot be asked.
Runs from .github/workflows/stale-quarantine.yml on a schedule only, never as a pull request gate.
Needs GH_TOKEN (read access to issues) or `gh` logged in; writes the digest to the run summary.
#>
[CmdletBinding()]
param(
    [string] $Repo = $(if ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { 'sillsdev/motif' }),
    [string] $TestsRoot
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifQuarantine.psm1') -Force

$repoRoot = Split-Path $PSScriptRoot -Parent
if (-not $TestsRoot) { $TestsRoot = Join-Path $repoRoot 'tests' }
$lookup = {
    param($Number)
    $out = & gh api "repos/$Repo/issues/$Number" 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
        if ($out -match 'HTTP 404') { return [pscustomobject]@{ State = 'missing' } }
        throw "gh api failed: $($out.Trim())"
    }
    $issue = $out | ConvertFrom-Json
    # The issues endpoint also answers for a pull request number.
    if ($issue.PSObject.Properties['pull_request']) { return [pscustomobject]@{ State = 'pullrequest' } }
    $state = if ($issue.PSObject.Properties['state']) { $issue.state } else { $null }
    [pscustomobject]@{ State = $state }
}

$lines = [System.Collections.Generic.List[string]]::new()
$failed = $true
try {
    $traits = @(Get-ChildItem -LiteralPath $TestsRoot -Filter '*.cs' -File -Recurse |
        # Judged below TestsRoot only: a checkout whose own path holds bin (Windows TEMP is <repo>/bin/t) is still scanned.
        Where-Object { [IO.Path]::GetRelativePath($TestsRoot, $_.FullName) -notmatch '(^|[\\/])(obj|bin)[\\/]' } |
        ForEach-Object { Get-QuarantineTrait -Path $_.FullName -RelativeTo $repoRoot })
    # Reading no trait where the sources name one means the scan is blind, which must never look clean.
    if ($traits.Count -eq 0 -and (Get-ChildItem -LiteralPath $TestsRoot -Filter '*.cs' -File -Recurse |
            Select-String -Pattern 'Trait\(\s*"Quarantine' -Quiet)) {
        throw "No quarantine trait was read under $TestsRoot, though its sources name some: the file filter is wrong."
    }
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
