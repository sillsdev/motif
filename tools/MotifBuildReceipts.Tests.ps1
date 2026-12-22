# Tests for MotifBuildReceipts.psm1; no dotnet build, no stile.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($IsWindows) { Write-Host 'MotifBuildReceipts tests skipped on Windows.'; return }
Import-Module (Join-Path $PSScriptRoot 'MotifBuildReceipts.psm1') -Force

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -ne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

$base = Join-Path ([IO.Path]::GetTempPath()) ("motif-receipts-test-" + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $base | Out-Null
    & git -C $base init -q
    & (Get-Module MotifBuildReceipts) { $script:ReceiptMaxLines = 20; $script:ReceiptKeepLines = 10 }
    for ($i = 1; $i -le 25; $i++) { Add-MotifReceipt -RepoRoot $base -Log runs -Value @{ n = $i; padding = ('x' * 100) } }
    $lines = @(Get-Content -LiteralPath (Join-Path $base '.git/motif-build-receipts/runs.jsonl'))
    if ($lines.Count -gt 20 -or $lines.Count -lt 10) { throw "The log is capped, got $($lines.Count) lines." }
    Assert-Equal 25 (($lines[-1] | ConvertFrom-Json).n) 'The newest line survives the trim.'

    # Read from a written file: a test that dirtied real pages to move the counters would write to the disk.
    $io = Join-Path $base 'io'
    Set-Content -LiteralPath $io -Value 'rchar: 9', 'write_bytes: 1000', 'cancelled_write_bytes: 30'
    $start = Get-MotifProcessIo -Path $io
    Set-Content -LiteralPath $io -Value 'write_bytes: 5000', 'cancelled_write_bytes: 130'
    $built = Get-MotifProcessIo -Path $io
    Set-Content -LiteralPath $io -Value 'write_bytes: 5600', 'cancelled_write_bytes: 150'
    $writes = Get-MotifDiskWrites -Start $start -AfterBuild $built -End (Get-MotifProcessIo -Path $io)
    Assert-Equal 4600 $writes.grossBytes 'Gross bytes cover the whole run.'
    Assert-Equal 120 $writes.cancelledBytes 'Cancelled bytes cover the whole run.'
    Assert-Equal 4000 $writes.buildGrossBytes 'The build gate has its own figure.'
    Assert-Equal $null (Get-MotifProcessIo -Path (Join-Path $base 'absent')) 'No counters, no figure.'

    $savedRoot = $env:MOTIF_TEST_RESULTS_ROOT
    try {
        $env:MOTIF_TEST_RESULTS_ROOT = $null
        Assert-Equal (Join-Path $base 'bin/Debug/test-results') (Get-MotifTestResultsDirectory -RepoRoot $base) 'Results default to bin.'
        $env:MOTIF_TEST_RESULTS_ROOT = Join-Path $base 'kept'
        Assert-Equal (Join-Path $base 'kept/test-results-x') (Get-MotifTestResultsDirectory -RepoRoot $base -Suffix x) 'The variable names the parent folder.'
    }
    finally { $env:MOTIF_TEST_RESULTS_ROOT = $savedRoot }

    $results = Join-Path $base 'results'
    New-Item -ItemType Directory -Force -Path (Join-Path $results 'P.shard0') | Out-Null
    $failures = (1..3000 | ForEach-Object {
        "<UnitTestResult testName=`"N.T$_`" outcome=`"Failed`"><Output><ErrorInfo><Message>boom$_ $('m' * 600)</Message></ErrorInfo></Output></UnitTestResult>"
    }) -join ''
    Set-Content -LiteralPath (Join-Path $results 'P.shard0/P.shard0.trx') -Value "<TestRun><Results><UnitTestResult testName=`"N.Green`" outcome=`"Passed`" />$failures</Results></TestRun>"
    Set-Content -LiteralPath (Join-Path $results 'P.shard0.log') -Value 'first line', 'the last line of the log'
    $report = Join-Path $base 'out/failure-report.txt'
    Write-MotifTestFailureReport -ResultsDirectory $results -ReportPath $report -Status 'failed' -LogPath (Join-Path $results 'P.shard0.log')
    $text = Get-Content -LiteralPath $report -Raw
    if ([IO.FileInfo]::new($report).Length -gt 1MB) { throw 'The report passed its 1 MiB bound.' }
    if ($text -notmatch 'N\.T1 ' -or $text -notmatch 'boom1 ') { throw 'The report lacks a failed test and its message.' }
    if ($text -match 'N\.Green') { throw 'The report names a passing test.' }
    if ($text -notmatch 'left out') { throw 'The report does not say that it dropped sections.' }
    Write-MotifTestFailureReport -ResultsDirectory $results -ReportPath $report -Status 'did not finish' -AllLogs -MaxBytes 4096
    if ((Get-Content -LiteralPath $report -Raw) -notmatch 'did not finish') { throw 'The report does not say the run did not finish.' }
    if ([IO.FileInfo]::new($report).Length -gt 4096) { throw 'The report passed the bound it was given.' }
}
finally {
    Remove-Item -LiteralPath $base -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'MotifBuildReceipts tests passed.'
