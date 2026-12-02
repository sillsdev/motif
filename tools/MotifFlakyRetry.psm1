Set-StrictMode -Version Latest

# What a failed test run left behind, and what to do about a test that failed once and then passed.
# Invoke-TestsWithRetry.ps1 drives these; MotifFlakyRetry.Tests.ps1 covers them with fake TRX files.

# A test's name without its theory arguments: the filter `FullyQualifiedName~<this>` selects every row of it.
function Get-MotifTestBaseName {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $TestName)
    $open = $TestName.IndexOf('(')
    if ($open -lt 0) { $TestName } else { $TestName.Substring(0, $open) }
}

# Results from every TRX under a results folder. The project is the folder name without its `.shardN` suffix.
function Get-MotifTrxResults {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $ResultsDirectory)
    foreach ($trx in Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -Recurse -ErrorAction SilentlyContinue) {
        $project = (Split-Path -Leaf $trx.Directory.FullName) -replace '\.shard\d+$', ''
        [xml] $document = Get-Content -LiteralPath $trx.FullName -Raw
        foreach ($result in $document.SelectNodes("//*[local-name()='UnitTestResult']")) {
            [pscustomobject]@{
                Project = $project
                Name = [string] $result.GetAttribute('testName')
                BaseName = Get-MotifTestBaseName ([string] $result.GetAttribute('testName'))
                Outcome = [string] $result.GetAttribute('outcome')
            }
        }
    }
}

# test.ps1 counts every outcome but Passed and NotExecuted (a skip) as a failure; so does this.
function Get-MotifFailedTests {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $ResultsDirectory)
    @(Get-MotifTrxResults -ResultsDirectory $ResultsDirectory |
        Where-Object { $_.Outcome -notin 'Passed', 'NotExecuted' } |
        Sort-Object Project, BaseName -Unique |
        ForEach-Object { [pscustomobject]@{ Project = $_.Project; BaseName = $_.BaseName } })
}

# A failure that is not a plain failed test (a tooling regression, a crashed or hung host, a shard with no results)
# is never retried: rerunning the failed tests would hide it.
function Test-MotifNonTestFailure {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyCollection()][AllowEmptyString()][string[]] $LogLine)
    foreach ($line in $LogLine) {
        if ($line -match 'FAILED with exit code|reported zero test results|^\s*stopped:') { return $true }
        if ($line -match 'did not finish cleanly, so tests may not have run: (.*)$') {
            foreach ($reason in $Matches[1] -split '; ') {
                if ($reason -notmatch '^dotnet test exited with code') { return $true }
            }
        }
    }
    return $false
}

function Get-MotifRetryFilter {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string[]] $BaseName)
    ($BaseName | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
}

# Failed tests that did not pass in the retry: no result at all, or any row that is not a pass or a skip.
function Get-MotifStillFailing {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object[]] $Failed,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]] $RetryResult
    )
    foreach ($test in $Failed) {
        $rows = @($RetryResult | Where-Object { $_.Project -eq $test.Project -and $_.BaseName -eq $test.BaseName })
        if ($rows.Count -eq 0 -or @($rows | Where-Object { $_.Outcome -notin 'Passed', 'NotExecuted' }).Count -gt 0 -or
            @($rows | Where-Object Outcome -eq 'Passed').Count -eq 0) { $test }
    }
}

# One issue per flaky test, found by exact title: a new occurrence is a comment on the open issue. Issue trouble is a
# warning, never a failed job; the test did pass. -Gh takes the argument list and returns the command's output.
function Publish-MotifFlakyIssue {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $TestName,
        [Parameter(Mandatory)][string] $RunUrl,
        [Parameter(Mandatory)][scriptblock] $Gh
    )
    $title = "Flaky test: $TestName"
    try {
        $found = (& $Gh @('issue', 'list', '--label', 'flaky-test', '--state', 'open', '--search', "in:title `"$title`"", '--json', 'number,title', '--limit', '30')) | ConvertFrom-Json
        $existing = @($found | Where-Object { $_.title -ceq $title }) | Select-Object -First 1
        $body = "Failed, then passed on a single retry: $TestName`n`nRun: $RunUrl"
        if ($existing) {
            & $Gh @('issue', 'comment', [string] $existing.number, '--body', $body) | Out-Null
        }
        else {
            & $Gh @('label', 'create', 'flaky-test', '--description', 'A test that failed and then passed on retry', '--color', 'fbca04') *> $null
            & $Gh @('issue', 'create', '--title', $title, '--label', 'flaky-test', '--body', $body) | Out-Null
        }
    }
    catch { Write-Host "::warning::could not file the flaky-test issue for ${TestName}: $($_.Exception.Message)" }
}

Export-ModuleMember -Function Get-MotifTestBaseName, Get-MotifTrxResults, Get-MotifFailedTests, Test-MotifNonTestFailure,
    Get-MotifRetryFilter, Get-MotifStillFailing, Publish-MotifFlakyIssue
