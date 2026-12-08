<#
  .SYNOPSIS
  Seeds a fresh worktree's bin/Debug and obj folders from a saved build seed, so its first build compiles little or nothing.

  .DESCRIPTION
  `.stile/on-worktree-new` runs this in every new worktree. It uses the seed for HEAD, else the nearest ancestor's within 50
  commits whose key matches, and refuses an ancestor when the diff since it touches a project, props, targets, global.json or
  nuget.config file. A miss (no seed or ancestor seed, a changed key, a refused ancestor) prints one line and exits 0 with
  a cold worktree. A seed that is attempted and fails removes what it copied, prints the cause and the fix hint and exits 1.
  MOTIF_BUILD_SEED=0 is the explicit opt-out and exits 0. See docs/testing-changed-files.md, "Build seeds".

  .PARAMETER MSBuildArgument
  Extra MSBuild arguments for the restore and the compiler-skipping build; the worktree's later builds must pass the same.

  .PARAMETER CleanBuildOutput
  Delete exactly what the restore treats as build output (bin/Debug and every folder Get-MotifObjDirectories lists,
  textediting/bin included; never source), print what was deleted, then restore. For re-seeding a worktree that already built.

  .EXAMPLE
  pwsh tools/Restore-BuildSeed.ps1
#>
[CmdletBinding()]
param([string] $RepoRoot = (Split-Path -Parent $PSScriptRoot), [string[]] $MSBuildArgument = @(), [switch] $CleanBuildOutput)
Import-Module (Join-Path $PSScriptRoot 'MotifBuildSeed.psm1') -Force
try { Write-Host (Restore-MotifBuildSeed -RepoRoot $RepoRoot -MSBuildArgument $MSBuildArgument -CleanBuildOutput:$CleanBuildOutput) }
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
exit 0
