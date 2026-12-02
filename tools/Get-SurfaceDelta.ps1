<#
Prints the CLI, MCP and output surface a change adds and removes between two git refs, as markdown (the PR comment body)
or JSON. Reads the checked-in goldens and refusal sources at each ref; see MotifSurfaceDelta.psm1. Local run:
  pwsh tools/Get-SurfaceDelta.ps1 -Base origin/main -Head HEAD
CI (.github/workflows/surface-delta.yml) runs the same script, so a local run shows what the PR comment will say.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Base,
    [string] $Head = 'HEAD',
    [string] $Repo = (Split-Path $PSScriptRoot -Parent),
    [switch] $Json
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifSurfaceDelta.psm1') -Force

$delta = Get-SurfaceDelta -Repo $Repo -Base $Base -Head $Head
if ($Json) { $delta | ConvertTo-Json -Depth 4 } else { Format-SurfaceDelta -Delta $delta }
