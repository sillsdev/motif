Set-StrictMode -Version Latest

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
    param(
        [Parameter(Mandatory)][string] $ResultsDirectory,
        # Collects the files a killed host left half written; without it such a file is an error.
        [System.Collections.Generic.List[string]] $Unreadable
    )
    foreach ($trx in Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -Recurse -ErrorAction SilentlyContinue) {
        $project = (Split-Path -Leaf $trx.Directory.FullName) -replace '\.shard\d+$', ''
        try { [xml] $document = Get-Content -LiteralPath $trx.FullName -Raw }
        catch {
            if ($null -eq $Unreadable) { throw }
            $Unreadable.Add($trx.FullName)
            continue
        }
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
    param(
        [Parameter(Mandatory)][string] $ResultsDirectory,
        [System.Collections.Generic.List[string]] $Unreadable
    )
    @(Get-MotifTrxResults -ResultsDirectory $ResultsDirectory -Unreadable $Unreadable |
        Where-Object { $_.Outcome -notin 'Passed', 'NotExecuted' } |
        Sort-Object Project, BaseName -Unique |
        ForEach-Object { [pscustomobject]@{ Project = $_.Project; BaseName = $_.BaseName } })
}

# A tooling regression, crashed host or empty shard is never rerun, because rerunning the failed tests would hide it.
function Get-MotifNonTestFailureLine {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyCollection()][AllowEmptyString()][string[]] $LogLine)
    foreach ($line in $LogLine) {
        if ($line -match 'FAILED with exit code|reported zero test results|^\s*stopped:') { $line.Trim() }
        elseif ($line -match 'did not finish cleanly, so tests may not have run: (.*)$' -and
            @($Matches[1] -split '; ' | Where-Object { $_ -notmatch '^dotnet test exited with code' })) { $line.Trim() }
    }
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

# Issue trouble is only a warning because the run already fails on the test; a repeat is a comment on the open issue.
function Publish-MotifTestIssue {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('Flaky', 'Broken', 'Nightly')][string] $Kind,
        [Parameter(Mandatory)][string] $TestName,
        [Parameter(Mandatory)][string] $RunUrl,
        [Parameter(Mandatory)][scriptblock] $Gh,
        [string] $Detail
    )
    $flaky = $Kind -eq 'Flaky'
    $label = if ($flaky) { 'flaky-test' } else { 'failing-test' }
    $title, $what = switch ($Kind) {
        'Flaky' { "Flaky test: $TestName", 'Failed, then passed on a single rerun' }
        'Broken' { "Failing test: $TestName", 'Failed, then failed again on a single rerun' }
        'Nightly' { "Nightly failure: $TestName", 'The nightly job failed' }
    }
    $description = if ($flaky) { 'A test that failed and then passed on rerun' } else { 'A test that failed and failed again on rerun' }
    try {
        $found = (& $Gh @('issue', 'list', '--label', $label, '--state', 'open', '--search', "in:title `"$title`"", '--json', 'number,title', '--limit', '30')) | ConvertFrom-Json
        $existing = @($found | Where-Object { $_.title -ceq $title }) | Select-Object -First 1
        $body = "${what}: $TestName`n`nRun: $RunUrl"
        if ($Kind -eq 'Nightly') { $body += "`n`nNothing closes this issue; a person closes it after a green night." }
        if ($Detail) { $body += "`n`n$Detail" }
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

# A log line goes into a public issue, so its absolute paths are dropped and its length bounded.
function Hide-MotifPath([string] $Line) {
    $shown = $Line -replace '(?<![\w.:/\\])(?:[A-Za-z]:[\\/]|/)(?:[^\\/:''"]+[\\/])+[^\s:;''"]*', '<path>'
    if ($shown.Length -gt 300) { $shown.Substring(0, 300) + '...' } else { $shown }
}

# One entry per platform whose nightly did not pass, from the run's jobs and the results those jobs uploaded.
function Get-MotifNightlyFailure {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]] $Job,
        [Parameter(Mandatory)][string] $ArtifactDirectory,
        [int] $First = 20
    )
    $bad = 'failure', 'cancelled', 'timed_out'
    $failedJobs = @($Job | Where-Object { $_.conclusion -in $bad })
    # A failed plan job leaves no Windows or macOS leg to name.
    foreach ($leg in $failedJobs | Where-Object { $_.name -like 'build-and-test (*' -or $_.name -ceq 'plan' }) {
        $os = if ($leg.name -match '\(([^,)]+)') { $Matches[1] } else { '' }
        # The Linux leg is the aggregate: its steps and results belong to the jobs it waits for.
        $linux = $os -like 'ubuntu*'
        $jobs = @($leg) + @(if ($linux) { $failedJobs | Where-Object { $_.name -like 'linux-*' } })
        $steps = @(foreach ($one in $jobs) {
                foreach ($step in $one.steps | Where-Object { $_.conclusion -in $bad }) { "- $($one.name): $($step.name)" }
            })
        $pattern = if ($linux) { 'shard-results-*' } else { "test-results-$os" }
        $folders = @(Get-Item -Path (Join-Path $ArtifactDirectory $pattern) -ErrorAction SilentlyContinue |
            ForEach-Object {
                $nested = Join-Path $_.FullName 'test-results'
                if (Test-Path -LiteralPath $nested) { $nested } else { $_.FullName }
            })
        $tooling = @($folders | ForEach-Object { Get-ChildItem -LiteralPath $_ -Filter 'non-test-failures.txt' -File } |
            ForEach-Object { Get-Content -LiteralPath $_.FullName } | Select-Object -Unique -First $First |
            ForEach-Object { Hide-MotifPath $_ })
        $unreadable = [System.Collections.Generic.List[string]]::new()
        $tests = @($folders | ForEach-Object { Get-MotifFailedTests -ResultsDirectory $_ -Unreadable $unreadable })
        $tooling += @($unreadable | ForEach-Object {
                "unreadable results file: $([IO.Path]::GetRelativePath((Resolve-Path -LiteralPath $ArtifactDirectory).Path, $_))"
            })
        $detail = @(
            if ($steps) { "Failed steps:"; $steps | Select-Object -First $First; '' }
            if ($tooling) { 'Failures that are not test results:'; $tooling | ForEach-Object { "- $_" }; '' }
            if ($tests) {
                "Failed tests: $($tests.Count), the first $([Math]::Min($First, $tests.Count)):"
                $tests | Select-Object -First $First | ForEach-Object { "- $($_.Project): $($_.BaseName)" }
            }
            else { 'No failed test result was uploaded; see the run.' }
        ) -join "`n"
        [pscustomobject]@{ Name = $leg.name; Detail = $detail }
    }
}

Export-ModuleMember -Function Get-MotifTestBaseName, Get-MotifTrxResults, Get-MotifFailedTests, Get-MotifNonTestFailureLine,
    Get-MotifRerunFilter, Get-MotifStillFailing, Publish-MotifTestIssue, Get-MotifNightlyFailure
