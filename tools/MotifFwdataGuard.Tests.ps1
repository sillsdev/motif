# Tests the post-test .fwdata working-tree leak guard.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifFwdataGuard.psm1') -Force

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -cne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('motif-fwdata-guard-test-' + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Force -Path `
        (Join-Path $root 'docs'),
        (Join-Path $root 'fixtures'),
        (Join-Path $root 'bin/.cache/test-fixtures/run1'),
        (Join-Path $root 'bin/Debug/Templates'),
        (Join-Path $root 'bin/Debug/tests/Templates'),
        (Join-Path $root 'bin/Debug/test-results'),
        (Join-Path $root 'bin/Debug/SampleSpikes') | Out-Null
    Set-Content -LiteralPath (Join-Path $root '.gitignore') -Value "*.fwdata`n*.fwdata.*"
    # Tracked fixture must never be flagged.
    Set-Content -LiteralPath (Join-Path $root 'fixtures/tracked.fwdata') -Value 'fixture'
    & git -C $root init -q
    & git -C $root add .gitignore
    & git -C $root add -f fixtures/tracked.fwdata
    & git -C $root -c user.name=t -c user.email=t@t commit -q -m init

    # Allowed locations must never be flagged.
    Set-Content -LiteralPath (Join-Path $root 'bin/.cache/test-fixtures/run1/cache.fwdata') -Value 'cache'
    Set-Content -LiteralPath (Join-Path $root 'bin/Debug/Templates/NewLangProj.fwdata') -Value 'tpl'
    Set-Content -LiteralPath (Join-Path $root 'bin/Debug/tests/Templates/NewLangProj.fwdata') -Value 'tpl'
    $resultsDir = Join-Path $root 'bin/Debug/test-results'
    Set-Content -LiteralPath (Join-Path $resultsDir 'results.fwdata') -Value 'res'

    # Pre-existing ignored file should appear in baseline, not in leak diff.
    Set-Content -LiteralPath (Join-Path $root 'preexisting.fwdata') -Value 'old'
    $before = @(Get-MotifUntrackedFwdata -RepoRoot $root -AllowedRoot @($resultsDir))
    Assert-Equal 'preexisting.fwdata' ($before -join ',') 'Only preexisting untracked .fwdata outside allowed dirs should be listed before.'

    # Simulate test leaking .fwdata and .fwdata.lock outside bin/.cache and active results.
    Set-Content -LiteralPath (Join-Path $root 'leaked.fwdata') -Value 'leak'
    Set-Content -LiteralPath (Join-Path $root 'bin/Debug/SampleSpikes/spike.fwdata.lock') -Value 'lock'
    Set-Content -LiteralPath (Join-Path $root 'docs/note.fwdata.md') -Value 'doc'
    $after = @(Get-MotifUntrackedFwdata -RepoRoot $root -AllowedRoot @($resultsDir))
    $leaked = @(Find-MotifLeakedFwdata -Before $before -After $after)
    Assert-Equal 'bin/Debug/SampleSpikes/spike.fwdata.lock,leaked.fwdata' ($leaked -join ',') 'Leak guard must catch new .fwdata/.fwdata.lock outside allowed dirs and ignore docs/tracked/allowed files.'

    # Verify test.ps1 wires the guard.
    $testScript = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../test.ps1')
    if ($testScript -notmatch 'Get-MotifUntrackedFwdata' -or $testScript -notmatch 'Find-MotifLeakedFwdata') {
        throw 'test.ps1 must invoke Get-MotifUntrackedFwdata and Find-MotifLeakedFwdata.'
    }
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
$global:LASTEXITCODE = 0
Write-Host 'MotifFwdataGuard tests passed.'
