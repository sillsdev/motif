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

    # Regression: null/empty/whitespace AllowedRoot entries must be skipped cleanly.
    $nullSafe = @(Get-MotifUntrackedFwdata -RepoRoot $root -AllowedRoot @($null, '', '   ', $resultsDir))
    Assert-Equal 'bin/Debug/SampleSpikes/spike.fwdata.lock,leaked.fwdata,preexisting.fwdata' ($nullSafe -join ',') 'Null/empty/whitespace AllowedRoot entries must be skipped without crashing.'
    $nullArray = @(Get-MotifUntrackedFwdata -RepoRoot $root -AllowedRoot $null)
    Assert-Equal 'bin/Debug/SampleSpikes/spike.fwdata.lock,bin/Debug/test-results/results.fwdata,leaked.fwdata,preexisting.fwdata' ($nullArray -join ',') 'Null AllowedRoot parameter must be accepted without crashing.'

    # Regression: single tracked file must stay a HashSet (not unroll to a string).
    Set-Content -LiteralPath (Join-Path $root 'tracked.fwdata') -Value 'untracked-same-basename'
    $sameBase = @(Get-MotifUntrackedFwdata -RepoRoot $root -AllowedRoot @($resultsDir))
    if ($sameBase -notcontains 'tracked.fwdata') {
        throw "Untracked root tracked.fwdata must not be hidden by tracked fixtures/tracked.fwdata (got '$($sameBase -join ',')')."
    }

    # Regression: prepared portable Worker package Templates are legitimate build artifacts.
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'bin/Release/tests/prepared/portable-worker-package/Templates') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'bin/Release/tests/prepared/portable-worker-package/Templates/NewLangProj.fwdata') -Value 'tpl'
    $withPrepared = @(Get-MotifUntrackedFwdata -RepoRoot $root -AllowedRoot @($resultsDir))
    if ($withPrepared -contains 'bin/Release/tests/prepared/portable-worker-package/Templates/NewLangProj.fwdata') {
        throw "Prepared portable package Templates/NewLangProj.fwdata must be skipped (got '$($withPrepared -join ',')')."
    }

    # Regression: repo with zero tracked .fwdata files must not crash when untracked .fwdata exists.
    $emptyTrackedRoot = Join-Path $root 'empty-tracked'
    New-Item -ItemType Directory -Force -Path $emptyTrackedRoot | Out-Null
    & git -C $emptyTrackedRoot init -q
    Set-Content -LiteralPath (Join-Path $emptyTrackedRoot 'readme.txt') -Value 'hi'
    & git -C $emptyTrackedRoot add readme.txt
    & git -C $emptyTrackedRoot -c user.name=t -c user.email=t@t commit -q -m init
    Set-Content -LiteralPath (Join-Path $emptyTrackedRoot 'leak.fwdata') -Value 'leak'
    $zeroTracked = @(Get-MotifUntrackedFwdata -RepoRoot $emptyTrackedRoot -AllowedRoot @($null, '', '   '))
    Assert-Equal 'leak.fwdata' ($zeroTracked -join ',') 'Repo with zero tracked .fwdata files must still report untracked .fwdata without crashing.'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
$global:LASTEXITCODE = 0
Write-Host 'MotifFwdataGuard tests passed.'
