<#
  .SYNOPSIS
  Download the newest coverage map built for an ancestor of HEAD, into the path ./test.ps1 -Changed reads.

  .DESCRIPTION
  The daily test-map.yml run builds the map (./test.ps1 -BuildMap) and uploads it as the artifact test-map-<sha>, where
  <sha> is the main commit it measured. This script lists the completed runs of that workflow (a failed slow-scale job does not
  lose the map), takes the newest whose commit is an ancestor of HEAD, not more than -MaxMapAge commits behind it, and
  holding the artifact, and downloads it to
  <git common dir>/motif-test-map/coverage-map-<sha>.json, shared by every worktree of the clone (-OutputPath names another file). It fails, and leaves any existing map alone, when no such run exists.
  Needs the gh CLI signed in with read access to the repository.

  .PARAMETER RunsJson
  A file holding the run list (id, headSha, createdAt) instead of asking gh; for the regression test.
#>
[CmdletBinding()]
param(
    [string] $RepositoryRoot = (Split-Path -Parent $PSScriptRoot),
    [string] $Workflow = 'test-map.yml',
    [int] $MaxMapAge = 200,
    [int] $RunLimit = 60,
    [string] $RunsJson,
    [string] $OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifChangedTests.psm1') -Force
$sharedDirectory = if (-not $OutputPath) { Get-MotifTestMapDirectory -RepoRoot $RepositoryRoot }

function Get-MapRuns {
    if ($RunsJson) { return @(Get-Content -LiteralPath $RunsJson -Raw | ConvertFrom-Json) }
    $json = & gh run list --workflow $Workflow --status completed --limit $RunLimit --json databaseId,headSha,createdAt 2>&1
    if ($LASTEXITCODE -ne 0) { throw "gh run list failed: $json" }
    return @(($json -join "`n") | ConvertFrom-Json)
}

function Get-MapCandidates {
    param($Runs, [string] $Root, [int] $MaxAge)
    # Newest first; a candidate's commit must be an ancestor of HEAD and close enough.
    foreach ($run in @($Runs | Sort-Object { [datetime] $_.createdAt } -Descending)) {
        $sha = [string] $run.headSha
        & git -C $Root cat-file -e "$sha^{commit}" 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        & git -C $Root merge-base --is-ancestor $sha HEAD 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        $behind = [int] (& git -C $Root rev-list --count "$sha..HEAD")
        if ($behind -le $MaxAge) { [pscustomobject]@{ Run = $run; Sha = $sha; Behind = $behind } }
    }
}

function Test-MapComplete {
    param([string] $Path, [string] $Sha, [string] $Root)
    try { $map = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable } catch { return "it is not valid JSON ($($_.Exception.Message))" }
    if ($map -isnot [hashtable] -or $map.version -ne 1 -or $map.commit -ne $Sha) { return "it is not a version 1 map of $Sha" }
    if (-not $map.ContainsKey('projects') -or -not $map.ContainsKey('incompleteRuns')) { return 'it does not record which test projects ran' }
    if (@($map.incompleteRuns).Count -gt 0) { return "it records incomplete runs: $(@($map.incompleteRuns) -join ', ')" }
    $missing = @(Get-MotifTestProjectNames -RepoRoot $Root -Commit $Sha | Where-Object { $_ -notin @($map.projects) })
    if ($missing.Count -gt 0) { return "it lacks test project(s) $($missing -join ', ')" }
    $covered = @($map.classes.Values | ForEach-Object { $_.p } | Sort-Object -Unique)
    $silent = @(@($map.projects) | Where-Object { $_ -notin $covered })
    if ($silent.Count -gt 0) { return "it holds no classes for project(s) $($silent -join ', ')" }
    return $null
}

$runs = Get-MapRuns
$staging = Join-Path ([IO.Path]::GetTempPath()) "motif-test-map-$([guid]::NewGuid().ToString('N'))"
try {
    foreach ($choice in @(Get-MapCandidates -Runs $runs -Root $RepositoryRoot -MaxAge $MaxMapAge)) {
        $directory = Join-Path $staging ([string] $choice.Run.databaseId)
        & gh run download ([string] $choice.Run.databaseId) --name "test-map-$($choice.Sha)" --dir $directory 2>$null
        $downloaded = Join-Path $directory 'coverage-map.json'
        # A run with no such artifact (the map job failed, or it expired) is skipped; the next older run is tried.
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $downloaded -PathType Leaf)) { continue }
        # A map missing a test project would hide regressions there; try an older run.
        $problem = Test-MapComplete -Path $downloaded -Sha $choice.Sha -Root $RepositoryRoot
        if ($problem) { Write-Warning "Run $($choice.Run.databaseId) (test-map-$($choice.Sha)) skipped: $problem"; continue }
        $target = if ($OutputPath) { $OutputPath } else { Join-Path $sharedDirectory "coverage-map-$($choice.Sha).json" }
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        $temporary = "$target.$([guid]::NewGuid().ToString('N')).tmp"
        Copy-Item -LiteralPath $downloaded -Destination $temporary -Force
        Move-Item -LiteralPath $temporary -Destination $target -Force
        if ($sharedDirectory) { Remove-MotifOldTestMaps -Directory $sharedDirectory }
        Write-Host "Test map for $($choice.Sha) ($($choice.Behind) commits behind HEAD, run $($choice.Run.databaseId)) written to $target"
        return
    }
}
finally { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue }
Write-Error "No $Workflow run holds a test map for an ancestor of HEAD within $MaxMapAge commits ($(@($runs).Count) runs read; run 'git fetch origin' if main has moved, or build one with ./test.ps1 -BuildMap)."
exit 1
