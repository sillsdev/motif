Set-StrictMode -Version Latest

# What a failed test run left behind, and how to classify and report each failed test.
# Invoke-TestsClassifyingFailures.ps1 drives these; MotifFailureClassifier.Tests.ps1 covers them with fake TRX files.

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
# is never rerun: rerunning the failed tests would hide it.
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

function Get-MotifRerunFilter {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string[]] $BaseName)
    ($BaseName | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
}

# Failed tests that did not pass in the rerun: no result at all, or any row that is not a pass or a skip.
function Get-MotifStillFailing {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object[]] $Failed,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]] $RerunResult
    )
    foreach ($test in $Failed) {
        $rows = @($RerunResult | Where-Object { $_.Project -eq $test.Project -and $_.BaseName -eq $test.BaseName })
        if ($rows.Count -eq 0 -or @($rows | Where-Object { $_.Outcome -notin 'Passed', 'NotExecuted' }).Count -gt 0 -or
            @($rows | Where-Object Outcome -eq 'Passed').Count -eq 0) { $test }
    }
}

# One issue per flaky or broken test, found by exact title: a new occurrence is a comment on the open issue. Issue trouble
# is a warning, never a failed job, since the run already fails on the test. -Gh takes the argument list and returns the output.
function Publish-MotifTestIssue {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('Flaky', 'Broken')][string] $Kind,
        [Parameter(Mandatory)][string] $TestName,
        [Parameter(Mandatory)][string] $RunUrl,
        [Parameter(Mandatory)][scriptblock] $Gh
    )
    $flaky = $Kind -eq 'Flaky'
    $label = if ($flaky) { 'flaky-test' } else { 'failing-test' }
    $title = if ($flaky) { "Flaky test: $TestName" } else { "Failing test: $TestName" }
    $what = if ($flaky) { 'Failed, then passed on a single rerun' } else { 'Failed, then failed again on a single rerun' }
    $description = if ($flaky) { 'A test that failed and then passed on rerun' } else { 'A test that failed and failed again on rerun' }
    try {
        $found = (& $Gh @('issue', 'list', '--label', $label, '--state', 'open', '--search', "in:title `"$title`"", '--json', 'number,title', '--limit', '30')) | ConvertFrom-Json
        $existing = @($found | Where-Object { $_.title -ceq $title }) | Select-Object -First 1
        $body = "${what}: $TestName`n`nRun: $RunUrl"
        if ($existing) {
            & $Gh @('issue', 'comment', [string] $existing.number, '--body', $body) | Out-Null
        }
        else {
            & $Gh @('label', 'create', $label, '--description', $description, '--color', 'fbca04') *> $null
            & $Gh @('issue', 'create', '--title', $title, '--label', $label, '--body', $body) | Out-Null
        }
    }
    catch { Write-Host "::warning::could not file the $label issue for ${TestName}: $($_.Exception.Message)" }
}

Export-ModuleMember -Function Get-MotifTestBaseName, Get-MotifTrxResults, Get-MotifFailedTests, Test-MotifNonTestFailure,
    Get-MotifRerunFilter, Get-MotifStillFailing, Publish-MotifTestIssue
