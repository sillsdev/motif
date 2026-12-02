Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# A manual dispatch must range-check from the merge-base with origin/main, never from a fixed old base.
$resolver = Join-Path $PSScriptRoot 'Resolve-GrammarDataRange.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) "motif-grammar-range-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null
try {
    function Invoke-Git { & git -C $root @args | Out-Null; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }
    function Assert-True($condition, [string] $message) { if (-not $condition) { throw "FAILED: $message" } }
    function Add-Commit([string] $name) { Set-Content -LiteralPath (Join-Path $root $name) -Value $name; Invoke-Git add -A; Invoke-Git commit -q -m $name }
    function Get-Sha { ([string] (& git -C $root rev-parse HEAD)).Trim() }
    Invoke-Git init -q -b main
    Invoke-Git config user.email t@example.org
    Invoke-Git config user.name t
    Add-Commit 'old'
    Add-Commit 'forkpoint'
    $fork = Get-Sha
    Invoke-Git update-ref refs/remotes/origin/main $fork
    Invoke-Git checkout -q -b feature
    Add-Commit 'feature-one'
    $tip = Get-Sha
    $events = Join-Path $root '.event.json'
    Set-Content -LiteralPath $events -Value '{}'

    $dispatch = & $resolver -EventName workflow_dispatch -EventPath $events -Sha $tip -RepositoryRoot $root
    Assert-True ($dispatch.Base -eq $fork) "dispatch on a branch must use the merge-base ($fork), got $($dispatch.Base)"
    Assert-True ($dispatch.Head -eq $tip -and -not $dispatch.EmptyRange) 'dispatch on a branch must walk base..tip'

    Invoke-Git checkout -q main
    $onMain = & $resolver -EventName workflow_dispatch -EventPath $events -Sha $fork -RepositoryRoot $root
    Assert-True ($onMain.EmptyRange -and $onMain.Base -eq $fork) 'dispatch on main has an empty range'

    Set-Content -LiteralPath $events -Value (@{ pull_request = @{ base = @{ sha = 'aaa' }; head = @{ sha = 'bbb' } } } | ConvertTo-Json -Depth 5)
    $pr = & $resolver -EventName pull_request -EventPath $events -Sha $tip -RepositoryRoot $root
    Assert-True ($pr.Base -eq 'aaa' -and $pr.Head -eq 'bbb') 'a pull request uses its own base and head'
    Set-Content -LiteralPath $events -Value (@{ merge_group = @{ base_sha = 'ccc'; head_sha = 'ddd' } } | ConvertTo-Json -Depth 5)
    $mg = & $resolver -EventName merge_group -EventPath $events -Sha $tip -RepositoryRoot $root
    Assert-True ($mg.Base -eq 'ccc' -and $mg.Head -eq 'ddd') 'a merge group uses its own base and head'

    Invoke-Git update-ref -d refs/remotes/origin/main
    $threw = $false
    try { & $resolver -EventName workflow_dispatch -EventPath $events -Sha $tip -RepositoryRoot $root | Out-Null } catch { $threw = $true }
    Assert-True $threw 'a dispatch without origin/main must fail rather than guess a base'
    Write-Host 'Resolve-GrammarDataRange: all checks passed.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
