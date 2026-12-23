<#
  .SYNOPSIS
  Files a `failing-test` issue for each nightly job that failed, or comments on the open one, as a failed test does.

  .PARAMETER Name
  The failed jobs; each has its own issue, found by title. Needs GH_TOKEN and `issues: write`.

  .PARAMETER ArtifactDirectory
  Instead of -Name: read this run's jobs and file one issue per platform whose build-and-test did not pass, listing the
  first failures from the result artifacts downloaded here. Also needs `actions: read`.

  .PARAMETER Gh
  Runs `gh` with the argument array it is given; tests pass a fake.
#>
[CmdletBinding(DefaultParameterSetName = 'Name')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Name')][string[]] $Name,
    [Parameter(Mandatory, ParameterSetName = 'Run')][string] $ArtifactDirectory,
    [scriptblock] $Gh = {
        param($arguments)
        # An api call names the repository in its path, so it takes no --repo.
        if ($arguments[0] -eq 'api') { & gh @arguments } else { & gh --repo $env:GITHUB_REPOSITORY @arguments }
    }
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifFailureClassifier.psm1') -Force

$runUrl = "$($env:GITHUB_SERVER_URL)/$($env:GITHUB_REPOSITORY)/actions/runs/$($env:GITHUB_RUN_ID)"
if ($PSCmdlet.ParameterSetName -eq 'Name') {
    foreach ($job in $Name) { Publish-MotifTestIssue -Kind Nightly -TestName $job -RunUrl $runUrl -Gh $Gh }
    return
}
$lines = & $Gh @('api', '--paginate', "repos/$($env:GITHUB_REPOSITORY)/actions/runs/$($env:GITHUB_RUN_ID)/jobs", '--jq', '.jobs[] | @json')
$jobs = @($lines | ForEach-Object { $_ | ConvertFrom-Json })
if (-not $jobs) { throw 'The jobs of this run could not be read, so no nightly issue was filed.' }
foreach ($leg in Get-MotifNightlyFailure -Job $jobs -ArtifactDirectory $ArtifactDirectory) {
    Publish-MotifTestIssue -Kind Nightly -TestName $leg.Name -RunUrl $runUrl -Detail $leg.Detail -Gh $Gh
}
