<#
  .SYNOPSIS
  The parse step of docs/agent-plugin-release-smoke.md: parses five Tamil words against the sample grammar tam-v0.1.0
  with the motif and bundled PanGloss of an extracted CLI package, so PanGloss is exercised end to end.
  .DESCRIPTION
  Downloads the pinned grammar release (or uses -GrammarArchive), checks its sha256, extracts it into -WorkDirectory,
  and runs `motif assess <fwdata> --words <file> --summary --json`. It never touches a real project: the grammar is a
  fresh copy and Motif's store for it stays under the work directory's home. Run it on each platform you release for.
#>
[CmdletBinding()]
param(
    # The motif executable of the extracted package.
    [Parameter(Mandatory = $true)] [string] $Motif,
    # An empty or missing folder for the grammar and Motif's home.
    [Parameter(Mandatory = $true)] [string] $WorkDirectory,
    # A local copy of the grammar archive; otherwise it is downloaded from the pinned release.
    [string] $GrammarArchive
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifReleaseSmoke.psm1') -Force

if (-not (Test-Path -LiteralPath $Motif -PathType Leaf)) { throw "motif not found: $Motif" }
New-Item -ItemType Directory -Force -Path $WorkDirectory | Out-Null
if (-not $GrammarArchive) {
    $GrammarArchive = Join-Path $WorkDirectory 'tam-v0.1.0.zip'
    Invoke-WebRequest -Uri (Get-SampleGrammarPin).Url -OutFile $GrammarArchive
}
$project = Expand-SampleGrammar -Archive $GrammarArchive -Destination (Join-Path $WorkDirectory 'grammar')
$words = Join-Path $PSScriptRoot 'ReleaseSmoke/tam-words.txt'
$wordCount = @(Get-Content -LiteralPath $words -Encoding utf8 | Where-Object { $_.Trim() }).Count

# Keep Motif's per-user state out of the real profile.
$smokeHome = Join-Path $WorkDirectory 'home'
New-Item -ItemType Directory -Force -Path $smokeHome | Out-Null
$saved = @{ HOME = $env:HOME; USERPROFILE = $env:USERPROFILE; LOCALAPPDATA = $env:LOCALAPPDATA; XDG_DATA_HOME = $env:XDG_DATA_HOME }
try {
    $env:HOME = $smokeHome; $env:USERPROFILE = $smokeHome; $env:LOCALAPPDATA = Join-Path $smokeHome 'local'; $env:XDG_DATA_HOME = Join-Path $smokeHome 'share'
    $output = & $Motif assess $project --words $words --summary --json
    if ($LASTEXITCODE -ne 0) { throw "motif assess exited $LASTEXITCODE." }
}
finally {
    foreach ($name in $saved.Keys) {
        if ($null -eq $saved[$name]) { Remove-Item -Path "env:$name" -ErrorAction SilentlyContinue } else { Set-Item -Path "env:$name" -Value $saved[$name] }
    }
}
Assert-ParseSummary -Json ($output -join "`n") -WordCount $wordCount
