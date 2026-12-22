Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifShardVerdict.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

$root = Join-Path ([IO.Path]::GetTempPath()) ("MotifShardVerdict-" + [guid]::NewGuid().ToString('N'))
try {
    # A shard whose host Blame killed: the summary says Failed 0, but the sequence file names the hung test.
    $hung = Join-Path $root 'hung/guid'
    New-Item -ItemType Directory -Path $hung -Force | Out-Null
    Set-Content (Join-Path $hung 'Sequence_1.xml') @'
<?xml version="1.0"?>
<TestSequence>
  <Test Name="SIL.Motif.Tests.Commands.SwitchProjectWalkthroughTests.Walks" Source="x.dll" Completed="False" />
  <Test Name="SIL.Motif.Tests.Commands.OtherTests.Fine" Source="x.dll" Completed="True" />
</TestSequence>
'@
    $log = Join-Path $root 'hung.log'
    Set-Content $log @(
        "Data collector 'Blame' message: Inactivity timeout of 10 minutes reached, the test host will be terminated."
        'Passed!  - Failed:     0, Passed:   313, Skipped:     3, Total:   316')
    $reasons = @(Get-MotifShardAbortReasons -ResultsDirectory (Join-Path $root 'hung') -LogPaths @($log) -ExitCode 0)
    Assert-True ($reasons.Count -eq 2) "Expected the hung test and the Blame message, got: $($reasons -join ' | ')"
    Assert-True ($reasons[0] -match 'SwitchProjectWalkthroughTests\.Walks') 'The hung test is not named.'

    # An abort message with no sequence file still fails.
    $abortLog = Join-Path $root 'abort.log'
    Set-Content $abortLog 'The active test run was aborted. Reason: Test host process crashed'
    Assert-True (@(Get-MotifShardAbortReasons -LogPaths @($abortLog)).Count -eq 1) 'A crashed host was not detected.'

    # A non-zero exit and a short TRX each fail.
    Assert-True (@(Get-MotifShardAbortReasons -ExitCode 1).Count -eq 1) 'A non-zero exit was not detected.'
    $short = Join-Path $root 'short'
    New-Item -ItemType Directory -Path $short -Force | Out-Null
    Set-Content (Join-Path $short 'a.trx') '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary outcome="Completed"><Counters total="316" executed="313" /></ResultSummary></TestRun>'
    Assert-True (@(Get-MotifShardAbortReasons -ResultsDirectory $short).Count -eq 1) 'A short TRX was not detected.'

    # Skipped rows count as results even when the summary's notExecuted counter is zero.
    $skipped = Join-Path $root 'skipped'
    New-Item -ItemType Directory -Path $skipped -Force | Out-Null
    Set-Content (Join-Path $skipped 'a.trx') @'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
    <UnitTestResult outcome="Passed" />
    <UnitTestResult outcome="Passed" />
    <UnitTestResult outcome="NotExecuted" />
  </Results>
  <ResultSummary outcome="Completed"><Counters total="3" executed="2" notExecuted="0" /></ResultSummary>
</TestRun>
'@
    $none = @(Get-MotifShardAbortReasons -ResultsDirectory $skipped)
    Assert-True ($none.Count -eq 0) "A complete TRX with skipped rows was flagged: $($none -join ' | ')"

    $shortWithSkipped = Join-Path $root 'short-with-skipped'
    New-Item -ItemType Directory -Path $shortWithSkipped -Force | Out-Null
    Set-Content (Join-Path $shortWithSkipped 'a.trx') @'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
    <UnitTestResult outcome="Passed" />
    <UnitTestResult outcome="NotExecuted" />
  </Results>
  <ResultSummary outcome="Completed"><Counters total="3" executed="2" notExecuted="0" /></ResultSummary>
</TestRun>
'@
    Assert-True (@(Get-MotifShardAbortReasons -ResultsDirectory $shortWithSkipped).Count -eq 1) `
        'A missing result row was hidden by skipped rows or summary counters.'

    # A clean shard (the Blame "all tests finished" note, complete sequence/TRX) has no reasons.
    $clean = Join-Path $root 'clean'
    New-Item -ItemType Directory -Path $clean -Force | Out-Null
    Set-Content (Join-Path $clean 'a.trx') '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results><UnitTestResult outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" /></ResultSummary></TestRun>'
    Set-Content (Join-Path $clean 'Sequence_2.xml') '<TestSequence><Test Name="A" Completed="True" /></TestSequence>'
    $cleanLog = Join-Path $root 'clean.log'
    Set-Content $cleanLog "Data collector 'Blame' message: All tests finished running, Sequence file will not be generated."
    $none = @(Get-MotifShardAbortReasons -ResultsDirectory $clean -LogPaths @($cleanLog))
    Assert-True ($none.Count -eq 0) "A clean shard was flagged: $($none -join ' | ')"

    # A stub dotnet lists what STUB_TESTS names, exits STUB_EXIT, and leaves a mark that it was started.
    $stubScript = Join-Path $root 'stub.ps1'
    Set-Content $stubScript @'
Add-Content -LiteralPath $env:STUB_MARK -Value ($args -join ' ')
if ($env:STUB_TESTS) { 'The following Tests are available:'; $env:STUB_TESTS -split ',' | ForEach-Object { "    $_" } }
else { 'No test matches the given testcase filter' }
exit [int] $env:STUB_EXIT
'@
    $stub = Join-Path $root $(if ($IsWindows) { 'stub.cmd' } else { 'stub.sh' })
    if ($IsWindows) { Set-Content $stub "@pwsh -NoProfile -File `"$stubScript`" %*" }
    else {
        Set-Content $stub "#!/bin/sh`nexec pwsh -NoProfile -File '$stubScript' `"`$@`""
        & chmod +x $stub
    }
    $stdin = Join-Path $root 'stdin'
    Set-Content $stdin ''
    $env:STUB_MARK = Join-Path $root 'mark'
    function Get-Verdict([string] $Tests, [int] $ListExit = 0, [int] $RunExit = 0, [string[]] $Crash = @()) {
        $env:STUB_TESTS = $Tests
        $env:STUB_EXIT = $ListExit
        Remove-Item -LiteralPath $env:STUB_MARK -ErrorAction SilentlyContinue
        Get-MotifEmptyRunVerdict -ExitCode $RunExit -CrashReasons $Crash -Assembly 'x.dll' -Configuration Debug `
            -Filter 'Name~Nothing' -InputPath $stdin -LogPath (Join-Path $root 'list.txt') -DotnetPath $stub
    }
    Assert-True ((Get-Verdict '').Verdict -eq 'none-matched') 'A filter that lists nothing was not reported as matching nothing.'
    Assert-True ((Get-Content $env:STUB_MARK -Raw) -match '--list-tests --filter Name~Nothing') 'The listing did not pass the filter.'
    $levels = Get-Verdict 'A.One,A.Two'
    Assert-True ($levels.Verdict -eq 'none-at-levels' -and $levels.Matched -eq 2) "Listed tests gave $($levels.Verdict), $($levels.Matched)."
    Assert-True ((Get-Verdict '' -ListExit 1).Verdict -eq 'unlisted') 'A failed listing was read as matching nothing.'
    foreach ($failedRun in @(@{ RunExit = 1 }, @{ RunExit = 124 }, @{ RunExit = 137 }, @{ Crash = @('test host aborted') })) {
        Assert-True ((Get-Verdict '' @failedRun).Verdict -eq 'run-failed') "A failed run was read as something else: $($failedRun.Values)"
        Assert-True (-not (Test-Path -LiteralPath $env:STUB_MARK)) 'A failed run started a listing.'
    }
}
finally {
    Remove-Item Env:STUB_TESTS, Env:STUB_EXIT, Env:STUB_MARK -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'shard verdict regression passed'
