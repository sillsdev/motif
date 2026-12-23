<#
  .SYNOPSIS
  Files a `failing-test` issue for each nightly job that failed, or comments on the open one, as a failed test does.

  .PARAMETER Name
  The failed jobs; each has its own issue, found by title. Needs GH_TOKEN and `issues: write`.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string[]] $Name)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifFailureClassifier.psm1') -Force

$runUrl = "$($env:GITHUB_SERVER_URL)/$($env:GITHUB_REPOSITORY)/actions/runs/$($env:GITHUB_RUN_ID)"
$gh = { & gh --repo $env:GITHUB_REPOSITORY @args }
foreach ($job in $Name) { Publish-MotifTestIssue -Kind Nightly -TestName $job -RunUrl $runUrl -Gh $gh }
