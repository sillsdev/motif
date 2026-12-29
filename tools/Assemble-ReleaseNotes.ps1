<#
  .SYNOPSIS
  Assembles docs/release-notes/unreleased.d/*.md (plus any legacy entries in unreleased.md) into docs/release-notes/<Version>.md.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Version,
    [string] $Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path,
    [switch] $DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') {
    throw "Invalid release version '$Version'."
}

$notesDir = Join-Path $Root 'docs/release-notes'
$fragmentDir = Join-Path $notesDir 'unreleased.d'
$legacyPath = Join-Path $notesDir 'unreleased.md'
$targetPath = Join-Path $notesDir "$Version.md"

function Convert-FragmentLinks {
    param([Parameter(Mandatory)][string] $Text)
    # Fragments move one directory up from docs/release-notes/unreleased.d/ to docs/release-notes/.
    return [regex]::Replace($Text, '(\[[^\]]*\]\(<?)\.\./', '$1')
}

$sections = [System.Collections.Generic.List[string]]::new()
$fragments = @()
if (Test-Path -LiteralPath $fragmentDir -PathType Container) {
    $fragments = @(Get-ChildItem -LiteralPath $fragmentDir -Filter '*.md' -File |
        Where-Object { $_.Name -ne 'README.md' } |
        Sort-Object -Property Name)
    foreach ($fragment in $fragments) {
        $text = ([IO.File]::ReadAllText($fragment.FullName)).Trim()
        if ($text) { $sections.Add((Convert-FragmentLinks $text)) }
    }
}

$legacyEntries = ''
if (Test-Path -LiteralPath $legacyPath -PathType Leaf) {
    $rawLegacy = [IO.File]::ReadAllText($legacyPath)
    $lines = $rawLegacy -split '\r?\n'
    $kept = @($lines | Where-Object {
        $_ -notmatch '^#\s+Unreleased\s*$' -and
        $_ -notmatch '^>\s*New PRs add a fragment file under'
    })
    $legacyEntries = ($kept -join "`n").Trim()
    if ($legacyEntries) { $sections.Add($legacyEntries) }
}

if ($sections.Count -eq 0) {
    throw 'No unreleased release-note fragments or legacy entries found.'
}

$header = "# Motif $Version"
$body = if (Test-Path -LiteralPath $targetPath -PathType Leaf) {
    ([IO.File]::ReadAllText($targetPath)).TrimEnd() + "`n`n" + ($sections -join "`n`n") + "`n"
}
else {
    $header + "`n`n" + ($sections -join "`n`n") + "`n"
}

if ($DryRun) {
    Write-Output $body
    return
}

New-Item -ItemType Directory -Force -Path $notesDir | Out-Null
[IO.File]::WriteAllText($targetPath, $body, [Text.UTF8Encoding]::new($false))
foreach ($fragment in $fragments) {
    Remove-Item -LiteralPath $fragment.FullName -Force
}
if ($legacyEntries) {
    $pointer = "# Unreleased`n`n> New PRs add a fragment file under [``unreleased.d/``](unreleased.d/README.md) instead of editing this file, to avoid merge conflicts.`n"
    [IO.File]::WriteAllText($legacyPath, $pointer, [Text.UTF8Encoding]::new($false))
}
Write-Host "Assembled $($fragments.Count) fragment(s) into $targetPath"
