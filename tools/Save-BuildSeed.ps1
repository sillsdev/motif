<#
  .SYNOPSIS
  Saves this worktree's Debug build as the build seed for HEAD.

  .DESCRIPTION
  build.ps1 calls this after a successful full Debug build. It saves only when HEAD is a commit on origin/main, the
  worktree has no changes, and no seed for HEAD exists; it keeps at most six seeds (MOTIF_BUILD_SEED_CAP), least recently
  used first out. Prints one line and exits 0 for a save or a skip
  (disabled, CI, not on origin/main, a dirty tree). A save that is attempted and fails (no reflinks, a copy error, too little
  disk) prints the cause and the fix and exits 1; MOTIF_BUILD_SEED=0 opts out. See docs/testing-changed-files.md, "Build seeds".

  .EXAMPLE
  pwsh tools/Save-BuildSeed.ps1
#>
[CmdletBinding()]
param([string] $RepoRoot = (Split-Path -Parent $PSScriptRoot))
Import-Module (Join-Path $PSScriptRoot 'MotifBuildSeed.psm1') -Force
try { Write-Host (Save-MotifBuildSeed -RepoRoot $RepoRoot) }
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
exit 0
