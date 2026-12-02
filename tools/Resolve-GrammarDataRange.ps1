[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $EventName,
    [Parameter(Mandatory)][string] $EventPath,
    [Parameter(Mandatory)][string] $Sha,
    [Parameter(Mandatory)][string] $RepositoryRoot
)

# The commit range the CI grammar-data check walks. A pull request and a merge group name their own base and head. Any
# other event (a manual dispatch) walks from the merge-base with origin/main, so it checks only what the ref adds; a
# fixed base would re-walk every commit since it, and reject one a later commit fixed. A dispatch on main has an empty
# range (base equals head): the merge queue already range-checked those commits.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$event = Get-Content -LiteralPath $EventPath -Raw | ConvertFrom-Json
switch ($EventName) {
    'pull_request' { $base = [string] $event.pull_request.base.sha; $head = [string] $event.pull_request.head.sha }
    'merge_group' { $base = [string] $event.merge_group.base_sha; $head = [string] $event.merge_group.head_sha }
    default {
        $head = $Sha
        $global:LASTEXITCODE = 0
        $base = ([string] (& git -C $RepositoryRoot merge-base origin/main $Sha 2>$null)).Trim()
        if ($LASTEXITCODE -ne 0 -or $base -notmatch '^[0-9a-f]{40,64}$') { throw "No merge-base between origin/main and $Sha; fetch full history." }
    }
}
if ([string]::IsNullOrWhiteSpace($base) -or [string]::IsNullOrWhiteSpace($head)) { throw 'The event has no authoritative grammar-data base and head.' }
[pscustomobject]@{ Base = $base; Head = $head; EmptyRange = ($base -eq $head) }
