<#
  .SYNOPSIS
  Seeds a fresh worktree's bin/Debug and obj folders from a saved build seed, so its first build compiles little or nothing.

  .DESCRIPTION
  `.stile/on-worktree-new` runs this in every new worktree. It uses the seed for HEAD, else the nearest ancestor's within 50
  commits whose key matches, and refuses an ancestor when the diff since it touches a project, props, targets, global.json or
  nuget.config file. Any failure removes what it copied and leaves a cold worktree. Prints one line and exits 0 whatever
  happened; MOTIF_BUILD_SEED=0 turns it off. See docs/testing-changed-files.md, "Build seeds".

  .PARAMETER MSBuildArgument
  Extra MSBuild arguments for the restore and the compiler-skipping build; the worktree's later builds must pass the same.

  .EXAMPLE
  pwsh tools/Restore-BuildSeed.ps1
#>
[CmdletBinding()]
param([string] $RepoRoot = (Split-Path -Parent $PSScriptRoot), [string[]] $MSBuildArgument = @())
Import-Module (Join-Path $PSScriptRoot 'MotifBuildSeed.psm1') -Force
Write-Host (Restore-MotifBuildSeed -RepoRoot $RepoRoot -MSBuildArgument $MSBuildArgument)
exit 0
