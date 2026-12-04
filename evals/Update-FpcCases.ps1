<#
.SYNOPSIS
  Rewrites evals/fpc-cases.lock.json from a local fieldworks-parser-conformance checkout.
.DESCRIPTION
  The lock names every edge case directory at one fpc commit, and nothing else: no grammar, no words.
  A refusal's `grounding.fpc` in Help/Content/en/refusals.json must name a case in it (ADR 0037 D5).
  Reads the checkout's git objects only; it never fetches.
.PARAMETER Checkout
  Path to a fieldworks-parser-conformance clone that already holds the commit.
.PARAMETER Commit
  The fpc commit to pin. Defaults to the checkout's origin/main.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Checkout,
    [string] $Commit = 'origin/main'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$resolved = & git -C $Checkout rev-parse --verify --quiet "$Commit^{commit}"
if ($LASTEXITCODE -ne 0 -or -not $resolved) { throw "Commit '$Commit' is not in $Checkout. Fetch it there first; this script never fetches." }
$sha = $resolved.Trim()
$cases = @(& git -C $Checkout ls-tree -d --name-only $sha 'edge-cases/')
[Array]::Sort($cases, [StringComparer]::Ordinal)
if ($cases.Count -eq 0) { throw "No edge-cases/ directories at $sha." }

$lock = [ordered]@{
    repository = 'https://github.com/sillsdev/fieldworks-parser-conformance'
    commit     = $sha
    cases      = $cases
}
$path = Join-Path $PSScriptRoot 'fpc-cases.lock.json'
[IO.File]::WriteAllText($path, (($lock | ConvertTo-Json -Depth 3) + "`n"))
Write-Host "Pinned $($cases.Count) fpc cases at $sha."
