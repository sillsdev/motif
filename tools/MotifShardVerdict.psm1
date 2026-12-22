Set-StrictMode -Version Latest

# A test host that xUnit's Blame collector aborted (hang or crash) still lets dotnet test print a summary of the
# tests that did run, so "Passed 313 Failed 0" can hide ~150 tests that never ran. This reads the evidence the
# collector leaves behind and returns one reason per finding; an empty result means the host was not aborted.
function Get-MotifShardAbortReasons {
    [CmdletBinding()]
    param(
        [string] $ResultsDirectory,
        [string[]] $LogPaths = @(),
        [int] $ExitCode = 0
    )

    $reasons = [System.Collections.Generic.List[string]]::new()

    if ($ExitCode -ne 0) { $reasons.Add("dotnet test exited with code $ExitCode") }

    # Sequence_<guid>.xml: <Test Name=... Completed="False"/> marks a test that was running when the host died.
    if ($ResultsDirectory -and (Test-Path -LiteralPath $ResultsDirectory)) {
        foreach ($sequence in Get-ChildItem -LiteralPath $ResultsDirectory -Filter 'Sequence_*.xml' -Recurse -ErrorAction SilentlyContinue) {
            try { [xml] $document = Get-Content -LiteralPath $sequence.FullName -Raw } catch {
                $reasons.Add("unreadable Blame sequence file $($sequence.Name)")
                continue
            }
            foreach ($test in $document.SelectNodes("//*[local-name()='Test'][@Completed='False']")) {
                $reasons.Add("hung or killed test: $($test.GetAttribute('Name'))")
            }
        }

        foreach ($trx in Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -Recurse -ErrorAction SilentlyContinue) {
            try { [xml] $trxDocument = Get-Content -LiteralPath $trx.FullName -Raw } catch {
                $reasons.Add("unreadable TRX $($trx.Name)")
                continue
            }
            $summary = $trxDocument.SelectSingleNode("//*[local-name()='ResultSummary']")
            if ($summary -and $summary.GetAttribute('outcome') -eq 'Aborted') { $reasons.Add("TRX $($trx.Name) is marked Aborted") }
            $counters = $trxDocument.SelectSingleNode("//*[local-name()='ResultSummary']/*[local-name()='Counters']")
            if ($counters -and $counters.GetAttribute('total')) {
                $total = [int] $counters.GetAttribute('total')
                $recorded = $trxDocument.SelectNodes("//*[local-name()='Results']/*[local-name()='UnitTestResult']").Count
                if ($recorded -lt $total) { $reasons.Add("TRX $($trx.Name) is short: $recorded of $total test results recorded") }
            }
        }
    }

    foreach ($log in $LogPaths) {
        if (-not $log -or -not (Test-Path -LiteralPath $log)) { continue }
        foreach ($line in Get-Content -LiteralPath $log -ErrorAction SilentlyContinue) {
            if ($line -match "Data collector 'Blame' message:" -and $line -notmatch 'All tests finished running') {
                $reasons.Add("Blame collector: " + ($line -replace "^.*Data collector 'Blame' message:\s*", ''))
            }
            elseif ($line -match '(?i)test run was aborted|test host process crashed|the active test run was aborted|Test host process exited unexpectedly') {
                $reasons.Add("test host aborted: $($line.Trim())")
            }
        }
    }

    # Repeats (the same line in the log and the error log) collapse.
    return @($reasons | Select-Object -Unique)
}

# For a filtered run with no results. Only a host that exited cleanly is asked what the filter matches: a crash
# or a kill must never read as a filter that matched nothing.
function Get-MotifEmptyRunVerdict {
    [CmdletBinding()]
    param(
        [int] $ExitCode,
        [string[]] $CrashReasons = @(),
        [Parameter(Mandatory)] [string] $Assembly,
        [Parameter(Mandatory)] [string] $Configuration,
        [Parameter(Mandatory)] [string] $Filter,
        [Parameter(Mandatory)] [string] $InputPath,
        [Parameter(Mandatory)] [string] $LogPath,
        [string] $DotnetPath = 'dotnet',
        [int] $TimeoutMilliseconds = 300000
    )

    # A host that ran no test exits 0, or 8 under the testing platform.
    if ($ExitCode -notin 0, 8 -or $CrashReasons.Count -gt 0) { return [pscustomobject]@{ Verdict = 'run-failed'; Matched = $null } }
    $arguments = @('test', ('"{0}"' -f $Assembly), '--configuration', $Configuration, '--nologo', '--no-build',
        '--list-tests', '--filter', ('"{0}"' -f $Filter))
    $process = Start-Process -FilePath $DotnetPath -ArgumentList $arguments -PassThru -NoNewWindow `
        -RedirectStandardInput $InputPath -RedirectStandardOutput $LogPath -RedirectStandardError "$LogPath.err"
    [void] $process.Handle
    if (-not $process.WaitForExit($TimeoutMilliseconds)) {
        try { $process.Kill($true) } catch { }
        return [pscustomobject]@{ Verdict = 'unlisted'; Matched = $null }
    }
    if ($process.ExitCode -ne 0) { return [pscustomobject]@{ Verdict = 'unlisted'; Matched = $null } }
    $lines = [IO.File]::ReadAllLines($LogPath)
    # Zero matches prints no header.
    $header = [Array]::IndexOf($lines, 'The following Tests are available:')
    $matched = if ($header -ge 0) { @($lines | Select-Object -Skip ($header + 1) | Where-Object { $_ -match '^\s{4}\S' }).Count } else { 0 }
    [pscustomobject]@{ Verdict = $(if ($matched -eq 0) { 'none-matched' } else { 'none-at-levels' }); Matched = $matched }
}

Export-ModuleMember -Function Get-MotifShardAbortReasons, Get-MotifEmptyRunVerdict
