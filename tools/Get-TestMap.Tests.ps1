Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Get-TestMap.ps1 picks the newest ancestor run and skips strangers and old maps.
$script = Join-Path $PSScriptRoot 'Get-TestMap.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) "motif-get-map-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null
try {
    function Invoke-Git { & git -C $root @args | Out-Null; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }
    function Assert-True($condition, [string] $message) { if (-not $condition) { throw "FAILED: $message" } }
    function Add-Commit([string] $name) { Set-Content -LiteralPath (Join-Path $root $name) -Value $name; Invoke-Git add -A; Invoke-Git commit -q -m $name; ([string] (& git -C $root rev-parse HEAD)).Trim() }
    Invoke-Git init -q -b main
    Invoke-Git config user.email t@example.org
    Invoke-Git config user.name t
    foreach ($name in 'P.One', 'P.Two') {
        New-Item -ItemType Directory -Path (Join-Path $root "tests/$name") | Out-Null
        Set-Content -LiteralPath (Join-Path $root "tests/$name/$name.csproj") -Value '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>'
    }
    $c1 = Add-Commit 'c1'
    $c2 = Add-Commit 'c2'
    Invoke-Git checkout -q -b side $c1
    $stranger = Add-Commit 'stranger'
    Invoke-Git checkout -q main
    $c3 = Add-Commit 'c3'

    # A fake gh that records the artifact it was asked for and writes a map.
    $bin = Join-Path $root '.fakebin'
    New-Item -ItemType Directory -Path $bin | Out-Null
    # A .ps1 is the one fake PowerShell resolves ahead of the real gh on every OS, with no shell or exec bit.
    Set-Content -LiteralPath (Join-Path $bin 'gh.ps1') -Value @'
Set-Content -LiteralPath $env:FAKE_GH_LOG -Value ($args -join ' ')
if ($env:FAKE_GH_FAIL_SHA -and ([string] $args[4]).Contains($env:FAKE_GH_FAIL_SHA)) { exit 1 }
New-Item -ItemType Directory -Force -Path $args[6] | Out-Null
$sha = ([string] $args[4]).Substring('test-map-'.Length)
$projects = if ($env:FAKE_GH_MISSING_PROJECT -and ([string] $args[4]).Contains($env:FAKE_GH_MISSING_PROJECT)) { @('P.One') } else { @('P.One', 'P.Two') }
[ordered]@{ version = 1; commit = $sha; projects = $projects; incompleteRuns = @(); files = @('a.cs')
    classes = [ordered]@{ 'T.One' = [ordered]@{ p = 'P.One'; f = @(0) }; 'T.Two' = [ordered]@{ p = 'P.Two'; f = @(0) } } } |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $args[6] 'coverage-map.json')
exit 0
'@
    $env:FAKE_GH_LOG = Join-Path $root 'gh.log'
    $env:PATH = "$bin$([IO.Path]::PathSeparator)$env:PATH"

    function Write-Runs($runs) { $p = Join-Path $root 'runs.json'; $runs | ConvertTo-Json -AsArray | Set-Content -LiteralPath $p; $p }
    $out = Join-Path $root 'out/coverage-map.json'

    # The newest run is a stranger (not an ancestor); the older ancestor wins.
    $runs = Write-Runs @(
        @{ databaseId = 3; headSha = $stranger; createdAt = '2026-12-03T04:47:00Z' }
        @{ databaseId = 2; headSha = $c2; createdAt = '2026-12-02T04:47:00Z' }
        @{ databaseId = 1; headSha = $c1; createdAt = '2026-12-01T04:47:00Z' })
    $result = & pwsh -NoProfile -File $script -RepositoryRoot $root -RunsJson $runs -OutputPath $out 2>&1
    Assert-True ($LASTEXITCODE -eq 0) "download failed: $result"
    Assert-True (Test-Path $out) 'the map was not written'
    Assert-True ((Get-Content $env:FAKE_GH_LOG -Raw) -match "run download 2 --name test-map-$c2") 'wrong run or artifact name chosen'
    Assert-True (($result -join ' ') -match "$c2 \(1 commits behind HEAD") 'the sha used is not printed'

    # The newest ancestor run has no artifact (the fake gh fails for it): the next older run is used.
    $failRun = Write-Runs @(
        @{ databaseId = 2; headSha = $c2; createdAt = '2026-12-02T04:47:00Z' }
        @{ databaseId = 1; headSha = $c1; createdAt = '2026-12-01T04:47:00Z' })
    $env:FAKE_GH_FAIL_SHA = $c2
    $result = & pwsh -NoProfile -File $script -RepositoryRoot $root -RunsJson $failRun -OutputPath $out 2>&1
    Assert-True ($LASTEXITCODE -eq 0 -and ($result -join ' ') -match "for $c1 ") "an ancestor without the artifact must fall back to the older run: $result"
    $env:FAKE_GH_FAIL_SHA = ''

    # A map lacking a test project is never accepted: an older complete map is used, or the download fails.
    $env:FAKE_GH_MISSING_PROJECT = $c2
    $result = & pwsh -NoProfile -File $script -RepositoryRoot $root -RunsJson $failRun -OutputPath $out 2>&1
    Assert-True ($LASTEXITCODE -eq 0 -and ($result -join ' ') -match "for $c1 " -and ($result -join ' ') -match 'lacks test project\(s\) P\.Two') "a map missing a project must be skipped for an older one: $result"
    Remove-Item (Split-Path $out) -Recurse -ErrorAction SilentlyContinue
    $onlyShort = Write-Runs @(@{ databaseId = 2; headSha = $c2; createdAt = '2026-12-02T04:47:00Z' })
    $env:FAKE_GH_MISSING_PROJECT = $c2
    & pwsh -NoProfile -File $script -RepositoryRoot $root -RunsJson $onlyShort -OutputPath $out 2>&1 | Out-Null
    Assert-True ($LASTEXITCODE -ne 0 -and -not (Test-Path $out)) 'a map missing a project must fail and write nothing'
    $env:FAKE_GH_MISSING_PROJECT = ''

    # Only a stranger, or only a map older than the limit: it fails and writes nothing.
    Remove-Item (Split-Path $out) -Recurse -ErrorAction SilentlyContinue
    $onlyStranger = Write-Runs @(@{ databaseId = 3; headSha = $stranger; createdAt = '2026-12-03T04:47:00Z' })
    & pwsh -NoProfile -File $script -RepositoryRoot $root -RunsJson $onlyStranger -OutputPath $out 2>&1 | Out-Null
    Assert-True ($LASTEXITCODE -ne 0 -and -not (Test-Path $out)) 'a non-ancestor map must fail'
    $old = Write-Runs @(@{ databaseId = 1; headSha = $c1; createdAt = '2026-12-01T04:47:00Z' })
    & pwsh -NoProfile -File $script -RepositoryRoot $root -RunsJson $old -MaxMapAge 1 -OutputPath $out 2>&1 | Out-Null
    Assert-True ($LASTEXITCODE -ne 0 -and -not (Test-Path $out)) 'a map over the age limit must fail'
    # With no -OutputPath the map lands, keyed by its commit, in the folder every worktree of the clone shares.
    $env:FAKE_GH_FAIL_SHA = ''
    $shared = & pwsh -NoProfile -File $script -RepositoryRoot $root -RunsJson $failRun 2>&1
    Assert-True ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $root ".git/motif-test-map/coverage-map-$c1.json"))) "the default output is the shared folder: $shared"
    Write-Host 'Get-TestMap: all checks passed.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
