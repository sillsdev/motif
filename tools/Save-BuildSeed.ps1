<#
  .SYNOPSIS
  Saves this worktree's Debug build as the build seed for HEAD.

  .DESCRIPTION
  build.ps1 calls this after a successful full Debug build. It saves only when HEAD is a commit on origin/main, the
  worktree has no changes, and no seed for HEAD exists; it keeps at most six seeds (MOTIF_BUILD_SEED_CAP), least recently
  used first out. Prints one line and exits 0 whatever happened. See docs/testing-changed-files.md, "Build seeds".

  .EXAMPLE
  pwsh tools/Save-BuildSeed.ps1
#>
[CmdletBinding()]
param([string] $RepoRoot = (Split-Path -Parent $PSScriptRoot))
Import-Module (Join-Path $PSScriptRoot 'MotifBuildSeed.psm1') -Force
Write-Host (Save-MotifBuildSeed -RepoRoot $RepoRoot)
exit 0
