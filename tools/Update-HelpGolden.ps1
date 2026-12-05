<#
  .SYNOPSIS
  Rewrites the Help golden folder (one file per Help entry) from the built CLI, run in off mode as the golden test runs it.

  .DESCRIPTION
  Run this after an intended change to Help content, and commit the diff. It builds the CLI first (an incremental no-op
  when nothing changed), because the golden is only right when the binary matches the sources: a stale bin/<configuration>
  was the cause of every "Debug and Release golden differ" report. Help text does not depend on the configuration, so
  Debug (the configuration build.ps1 checks) is the default; Release gives the same bytes.

  .PARAMETER Configuration
  The configuration whose CLI is built and run. Defaults to Debug, as build.ps1 does.

  .PARAMETER SkipBuild
  Run bin/<configuration> as it is, without building it first.
#>
[CmdletBinding()]
param([string] $Configuration = 'Debug', [switch] $SkipBuild)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifHelpGolden.psm1') -Force
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $SkipBuild) {
    & dotnet build (Join-Path $repoRoot 'src/SIL.Motif.Cli') --configuration $Configuration --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet build of the CLI ($Configuration) failed." }
}
$text = Invoke-MotifOffModeHelp -RepoRoot $repoRoot -Configuration $Configuration
$count = Write-MotifHelpGolden -RepoRoot $repoRoot -Json $text
Write-Host "Wrote $count files under $(Get-MotifHelpGoldenPath $repoRoot)"
