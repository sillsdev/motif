<#
  .SYNOPSIS
  Reports costs that are over their limit in tools/cost-limits.json (ADR 0050). It only warns: it always exits 0.

  .DESCRIPTION
  With no other argument it counts project files, test projects and packaging steps, which needs no build, and names
  in one line what is over; in CI it says nothing.
  -BuildDirectory also measures one build output and hands the figures to the later CI job.
  -ResultsDirectory also reads what a CI run's shards uploaded, writes the run's figures to -OutputPath, and warns
  only about what is worse than before: the source counts against -BaseRef, the rest against the earlier runs under
  -EarlierDirectory. With nothing to compare against it says so and does not warn.
  -Nightly takes the middle value over the runs under -EarlierDirectory and keeps one GitHub issue listing what is
  over; -LastWeekDirectory holds the runs to measure growth against.
#>
param(
    [string] $RepositoryRoot = (Split-Path $PSScriptRoot -Parent),
    [string] $LimitsPath = (Join-Path $PSScriptRoot 'cost-limits.json'),
    [string] $BuildDirectory,
    [string] $ResultsDirectory,
    [int] $Shards,
    [switch] $AffectedOnly,
    [string] $BuildFigures,
    [string] $OutputPath,
    [string] $EarlierDirectory,
    [string] $BaseRef,
    [string] $LastWeekDirectory,
    [switch] $Nightly,
    [string] $IssueBodyPath
)

$ErrorActionPreference = 'Stop'
$culture = [cultureinfo]::InvariantCulture
$title = 'Cost limits: what is over'
$marker = '<!-- motif-cost-limits -->'

# What to do about each figure; the name is also its key in the limits file.
$hints = @{
    projectFiles = 'put the code in an existing project'
    testProjects = 'put the tests in an existing test project'
    packagingStepsOnOrdinaryPullRequest = 'move the packaging step to package.yml, which runs nightly and for packaging files'
    ciDiskWriteBytes = 'keep scratch in memory; disk-writes.json in each shard-results artifact lists bytes by step'
    allTestSeconds = 'remove or speed up tests'
    testsOverGoalWithoutProject = 'speed up tests that open no project'
    testsOverGoalWithProject = 'share the project setup of tests that open a project'
    buildOutputBytes = 'find the new files in the build output and do not copy them'
    duplicateLibraryBytes = 'keep one copy of each library'
    projectLoads = 'open the project once'
    grammarExports = 'reuse the exported grammar'
    keptBytes = 'keep less on disk'
    parserProcesses = 'start fewer parser processes'
}

function Show([double] $value) { [string]::Format($culture, '{0:N0}', $value) }

function Get-Hint([string] $name) { $hints[$name.Split('.')[-1]] }

function Get-Median([double[]] $values) {
    if (-not $values.Length) { return $null }
    $sorted = [double[]] $values.Clone()
    [Array]::Sort($sorted)
    ($sorted[($sorted.Count - 1) -shr 1] + $sorted[$sorted.Count -shr 1]) / 2
}

# Counted in the working tree, or at the commit -ref names.
function Get-SourceFigures([System.Collections.IDictionary] $figures, [string] $ref) {
    $files = if ($ref) { @(& git -C $RepositoryRoot ls-tree -r --name-only $ref) -like '*.csproj' }
    else { @(& git -C $RepositoryRoot ls-files --cached --others --exclude-standard -- '*.csproj') }
    if ($LASTEXITCODE -ne 0) { throw "git could not list the project files under $RepositoryRoot." }
    $figures.projectFiles = @($files).Count
    $figures.testProjects = @($files -match '(^|/)tests/').Count

    $read = {
        param($name)
        $text = if ($ref) { @(& git -C $RepositoryRoot show "${ref}:.github/workflows/$name") -join "`n" }
        else { [IO.File]::ReadAllText((Join-Path $RepositoryRoot ".github/workflows/$name")) }
        $text.Replace("`r`n", "`n") + "`n"
    }
    $linux = [regex]::Match((& $read 'ci.yml'), '(?ms)^  linux-build:.*?(?=^  build-and-test:)').Value
    $steps = [regex]::Matches($linux, 'MotifPortablePackage|package-release').Count
    $trigger = [regex]::Match((& $read 'package.yml'), '(?ms)^on:\n(.*?)(?=^\S)').Groups[1].Value
    if ($trigger -match '(?m)^  push:' -or $trigger -notmatch '(?ms)^  pull_request:\n(    #[^\n]*\n)*    paths:') { $steps++ }
    $figures.packagingStepsOnOrdinaryPullRequest = $steps
}

function Get-BuildOutputFigures([System.Collections.IDictionary] $figures) {
    $root = (Resolve-Path -LiteralPath $BuildDirectory).Path
    $files = @(Get-ChildItem -LiteralPath $root -File -Recurse -Force |
        Where-Object { -not $_.LinkType -and [IO.Path]::GetRelativePath($root, $_.FullName) -notmatch '^test-results' })
    $figures.buildOutputBytes = [long] ($files | Measure-Object Length -Sum).Sum
    # Only files of one length can be copies, so no other file is read.
    $copied = [long] 0
    foreach ($group in $files | Where-Object Name -match '\.(dll|dylib|so(\.\d+)*)$' | Group-Object Length | Where-Object Count -gt 1) {
        foreach ($same in $group.Group | Group-Object { (Get-FileHash -LiteralPath $_.FullName).Hash } | Where-Object Count -gt 1) {
            $copied += $same.Group[0].Length * ($same.Count - 1)
        }
    }
    $figures.duplicateLibraryBytes = $copied
}

# The longest time each test took, by name without its arguments, and the figures the command tests printed.
function Read-TestResults([System.Collections.IDictionary] $figures, [System.Collections.IDictionary] $tests) {
    $total = 0.0
    foreach ($file in Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -File -Recurse) {
        $xml = [xml] [IO.File]::ReadAllText($file.FullName)
        foreach ($result in $xml.TestRun.Results.UnitTestResult) {
            if (-not $result.duration) { continue }
            $seconds = [TimeSpan]::Parse($result.duration, $culture).TotalSeconds
            $total += $seconds
            $name = $result.testName.Split('(')[0]
            if (-not $tests.Contains($name) -or $tests[$name] -lt $seconds) { $tests[$name] = [math]::Round($seconds, 2) }
            foreach ($match in [regex]::Matches([string] $result.Output.StdOut, '(?m)^cost: (\w+) projectLoads=(\d+) grammarExports=(\d+) keptBytes=(\d+)(?: parserProcesses=(\d+))?')) {
                $command = $match.Groups[1].Value
                $figures["$command.projectLoads"] = [long] $match.Groups[2].Value
                $figures["$command.grammarExports"] = [long] $match.Groups[3].Value
                $figures["$command.keptBytes"] = [long] $match.Groups[4].Value
                if ($match.Groups[5].Success) { $figures["$command.parserProcesses"] = [long] $match.Groups[5].Value }
            }
        }
    }
    if (-not $tests.Count) { Write-Host "::warning::No test time under $ResultsDirectory, so test time was not checked." }
    elseif (-not $AffectedOnly) { $figures.allTestSeconds = [math]::Round($total) }
}

function Get-DiskFigure([System.Collections.IDictionary] $figures) {
    $records = @(Get-ChildItem -LiteralPath $ResultsDirectory -Filter 'disk-writes.json' -File -Recurse)
    if ($records.Count -ne $Shards) {
        Write-Host "::warning::Disk writes not checked: $($records.Count) of $Shards shards recorded them; see the log of the shard without disk-writes.json."
        return
    }
    $total = [long] 0
    foreach ($file in $records) {
        $record = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        $total += $record.grossBytes
        foreach ($line in @($record.uncounted | Where-Object { $_ })) { Write-Host "::warning::Disk writes are incomplete in $($file.Directory.Name): $line" }
    }
    if (-not $AffectedOnly) { $figures.ciDiskWriteBytes = $total }
}

# For each test class name, whether its source names a project.
function Get-ProjectClasses {
    $classes = @{}
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $RepositoryRoot 'tests') -Filter '*.cs' -File -Recurse) {
        if ($file.FullName -match '[\\/](bin|obj)[\\/]') { continue }
        $text = [IO.File]::ReadAllText($file.FullName)
        $opens = $text -match 'PristineProject|NewLangProj|LcmCache|FwDataProjectLoader|\.fwdata|ProjectFixture|Scratch\(\)'
        foreach ($class in [regex]::Matches($text, '\bclass\s+(\w+)')) {
            $name = $class.Groups[1].Value
            $classes[$name] = $opens -or $classes[$name]
        }
    }
    $classes
}

function Get-Goal($classes, [string] $test) {
    if ($classes[$test.Split('.')[-2].Split('+')[-1]]) { $limits.testGoalSeconds.withProject } else { $limits.testGoalSeconds.withoutProject }
}

function Read-Runs([string] $directory) {
    if (-not $directory -or -not (Test-Path -LiteralPath $directory)) { return }
    foreach ($file in Get-ChildItem -LiteralPath $directory -Filter 'cost-figures.json' -File -Recurse) {
        Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable
    }
}

# The middle value of each figure and each test's time over some runs, and each test's longest time.
function Get-Middle([object[]] $runs) {
    $middle = @{ figures = [ordered]@{}; tests = @{}; slowest = @{} }
    foreach ($part in 'figures', 'tests') {
        $values = @{}
        foreach ($run in $runs) {
            foreach ($entry in $run[$part].GetEnumerator()) {
                if (-not $values.ContainsKey($entry.Key)) { $values[$entry.Key] = [Collections.Generic.List[double]]::new() }
                $values[$entry.Key].Add($entry.Value)
            }
        }
        foreach ($name in $values.Keys | Sort-Object) {
            $middle[$part][$name] = Get-Median $values[$name].ToArray()
            if ($part -eq 'tests') { $middle.slowest[$name] = [Linq.Enumerable]::Max($values[$name]) }
        }
    }
    $middle
}

# Tests this run added over their goal, or made clearly slower than any earlier run had them.
function Find-SlowerTests($tests, [object[]] $earlier, $middle) {
    if (-not $earlier -or -not $tests.Count) { return }
    # A slower runner slows every test alike, so compare at the speed of the earlier runs.
    $sum = { param($times) ($times.Values | Measure-Object -Sum).Sum }
    $usual = Get-Median @($earlier | ForEach-Object { & $sum $_.tests })
    $speed = if ($usual -and -not $AffectedOnly) { (& $sum $tests) / $usual } else { 1 }
    $classes = Get-ProjectClasses
    foreach ($name in $tests.Keys) {
        $seconds = $tests[$name] / $speed
        $goal = Get-Goal $classes $name
        if ($seconds -le $goal) { continue }
        if (-not $middle.tests.ContainsKey($name)) {
            [string]::Format($culture, 'New test {0} takes {1:N1} s, over the goal of {2} s: make it faster.', $name, $seconds, $goal)
        }
        elseif ($seconds -gt 2 * $middle.slowest[$name] -and $seconds - $middle.slowest[$name] -gt 10) {
            [string]::Format($culture, '{0} grew from {1:N1} s to {2:N1} s: make it faster.', $name, $middle.tests[$name], $seconds)
        }
    }
}

function Get-Limit([string] $name) {
    if ($name -match '^(\w+)\.(\w+)$') { return $limits.commands.($Matches[1]).($Matches[2]) }
    $limits.$name
}

# The names in the limits file that a run gives no figure for.
function Find-Missing($figures, [string[]] $except) {
    $names = @($limits.PSObject.Properties.Name | Where-Object { $_ -notin 'testGoalSeconds', 'commands' })
    $names += foreach ($command in $limits.commands.PSObject.Properties) {
        $command.Value.PSObject.Properties.Name | ForEach-Object { "$($command.Name).$_" }
    }
    $names | Where-Object { $_ -notin $except -and -not $figures.Contains($_) }
}

# The issue is the Actions bot's one that carries the marker; anyone may use the title.
function Publish-Issue([string] $body, [bool] $over) {
    $body = "$marker`n$body"
    if ($IssueBodyPath) { Set-Content -LiteralPath $IssueBodyPath -Value $body; return }
    $listed = & gh issue list --state all --author 'app/github-actions' --limit 500 --json 'number,body,state'
    if ($LASTEXITCODE -ne 0) { Write-Host '::warning::Issues could not be listed, so none was created or changed.'; return }
    $issue = @($listed | ConvertFrom-Json | Where-Object { "$($_.body)".Contains($marker) } | Sort-Object number)[0]
    if (-not $issue -and -not $over) { return }
    $bodyFile = New-TemporaryFile
    Set-Content -LiteralPath $bodyFile -Value $body
    $calls = @(if (-not $issue) { , @('create', '--title', $title, '--body-file', "$bodyFile") }
    else {
        , @('edit', $issue.number, '--body-file', "$bodyFile")
        if ($over -and $issue.state -eq 'CLOSED') { , @('reopen', $issue.number) }
        if (-not $over -and $issue.state -eq 'OPEN') { , @('close', $issue.number) }
    })
    foreach ($call in $calls) {
        & gh issue @call
        if ($LASTEXITCODE -ne 0) { Write-Host "::warning::gh issue $($call[0]) failed." }
    }
}

function Invoke-Nightly {
    $runs = @(Read-Runs $EarlierDirectory)
    if (-not $runs) { Write-Host "::warning::No run figures under $EarlierDirectory, so the issue was left as it is."; return }
    $now = Get-Middle $runs
    $classes = Get-ProjectClasses
    $slow = @(foreach ($entry in $now.tests.GetEnumerator()) {
            $goal = Get-Goal $classes $entry.Key
            if ($entry.Value -gt $goal) {
                [pscustomobject]@{ Name = $entry.Key; Seconds = $entry.Value; Project = $goal -eq $limits.testGoalSeconds.withProject; Over = $entry.Value / $goal }
            }
        })
    $now.figures.testsOverGoalWithProject = @($slow | Where-Object Project).Count
    $now.figures.testsOverGoalWithoutProject = @($slow | Where-Object { -not $_.Project }).Count

    $over = @(foreach ($entry in $now.figures.GetEnumerator()) {
            $limit = Get-Limit $entry.Key
            if ($null -ne $limit -and $entry.Value -gt $limit) {
                "- $($entry.Key): $(Show $entry.Value), limit $(Show $limit). To do: $(Get-Hint $entry.Key)."
            }
        })
    $lines = @("The middle value of the last $($runs.Count) merge-queue runs, against ``tools/cost-limits.json`` (ADR 0050). Nothing fails on this.", '', '## Over its limit', '')
    $lines += if ($over) { $over } else { 'Nothing.' }
    $missing = @(Find-Missing $now.figures)
    if ($missing) { $lines += @('', "Not measured: $($missing -join ', ').") }
    if ($over -match 'testsOverGoal') {
        $lines += @('', 'Furthest over their time goal:', '')
        $lines += $slow | Sort-Object Over -Descending | Select-Object -First 10 |
            ForEach-Object { [string]::Format($culture, '- {0}: {1:N1} s', $_.Name, $_.Seconds) }
    }

    $before = @(Read-Runs $LastWeekDirectory)
    if ($before) {
        $old = Get-Middle $before
        $grown = @(foreach ($entry in $now.figures.GetEnumerator()) {
                $was = $old.figures[$entry.Key]
                if ($was -gt 0 -and $entry.Value -gt $was) {
                    [pscustomobject]@{ By = $entry.Value / $was; Text = "- $($entry.Key): $(Show $was) to $(Show $entry.Value)" }
                }
            }) | Sort-Object By -Descending | Select-Object -First 5
        $slower = @(foreach ($entry in $now.tests.GetEnumerator()) {
                $was = $old.tests[$entry.Key]
                if ($null -ne $was -and $entry.Value - $was -gt 5) {
                    [pscustomobject]@{ By = $entry.Value - $was; Text = [string]::Format($culture, '- {0}: {1:N1} s to {2:N1} s', $entry.Key, $was, $entry.Value) }
                }
            }) | Sort-Object By -Descending | Select-Object -First 5
        $growth = @(@($grown) + @($slower) | Where-Object { $_ } | ForEach-Object Text)
        $lines += @('', '## Largest growth since last week', '')
        $lines += if ($growth) { $growth } else { 'Nothing.' }
    }
    Publish-Issue ($lines -join "`n") ([bool] $over)
}

try {
    $limits = Get-Content -LiteralPath $LimitsPath -Raw | ConvertFrom-Json
    if ($Nightly) { Invoke-Nightly; exit 0 }

    $figures = [ordered]@{}
    $tests = @{}
    Get-SourceFigures $figures
    if ($BuildDirectory) {
        Get-BuildOutputFigures $figures
        if ($env:GITHUB_OUTPUT) { "figures=$($figures | ConvertTo-Json -Compress)" >> $env:GITHUB_OUTPUT }
    }
    if ($BuildFigures) {
        foreach ($entry in ($BuildFigures | ConvertFrom-Json).PSObject.Properties) { $figures[$entry.Name] = $entry.Value }
    }
    if ($ResultsDirectory) {
        Get-DiskFigure $figures
        Read-TestResults $figures $tests
    }
    if ($OutputPath) { @{ figures = $figures; tests = $tests } | ConvertTo-Json -Compress | Set-Content -LiteralPath $OutputPath }

    if (-not $ResultsDirectory) {
        # A local build names what is over; CI compares later, in the run that has something to compare with.
        $over = @(foreach ($entry in $figures.GetEnumerator()) {
                $limit = Get-Limit $entry.Key
                if (-not $BuildDirectory -and $null -ne $limit -and $entry.Value -gt $limit) { "$($entry.Key) $(Show $entry.Value) over $(Show $limit)" }
            })
        if ($over -and -not $env:CI) { Write-Host "cost: $($over -join '; ') (tools/cost-limits.json)" }
        exit 0
    }

    $earlier = @(Read-Runs $EarlierDirectory)
    $middle = if ($earlier) { Get-Middle $earlier } else { @{ figures = @{} } }
    $before = [ordered]@{}
    foreach ($entry in $middle.figures.GetEnumerator()) { $before[$entry.Key] = $entry.Value }
    # The source counts have an exact earlier figure, the commit this change starts from, or none.
    $source = [ordered]@{}
    if ($BaseRef) {
        try { Get-SourceFigures $source $BaseRef }
        catch { Write-Host "The source counts of $BaseRef could not be read: $($_.Exception.Message)" }
    }
    foreach ($name in 'projectFiles', 'testProjects', 'packagingStepsOnOrdinaryPullRequest') { $before[$name] = $source[$name] }

    # Time and bytes move a little between identical runs; counts do not.
    $worse = @(foreach ($entry in $figures.GetEnumerator()) {
            $limit = Get-Limit $entry.Key
            $was = $before[$entry.Key]
            if ($null -eq $limit -or $null -eq $was -or $entry.Value -le $limit) { continue }
            $room = if ($entry.Key -match 'Seconds$') { 1.25 } elseif ($entry.Key -match 'Bytes$') { 1.02 } else { 1 }
            if ($entry.Value -le $was * $room) { continue }
            "$($entry.Key) grew from $(Show $was) to $(Show $entry.Value), over the limit of $(Show $limit): $(Get-Hint $entry.Key)."
        })
    $worse += @(Find-SlowerTests $tests $earlier $middle)

    # A run of the affected tests only has no whole-run figures; the nightly issue counts the tests over goal.
    $except = @('testsOverGoalWithoutProject', 'testsOverGoalWithProject')
    if ($AffectedOnly) { $except += @('allTestSeconds', 'ciDiskWriteBytes') + @(Find-Missing @{} | Where-Object { $_ -like '*.*' }) }
    $missing = @(Find-Missing $figures $except)
    $worse += @($missing | Where-Object { $null -ne $before[$_] } | ForEach-Object { "$_ was measured before and is not now: see the step that measures it." })

    foreach ($line in $worse | Select-Object -First 10) { Write-Host "::warning::$line" }
    $summary = @('### Cost limits (ADR 0050)', '')
    $summary += if ($worse) { $worse | ForEach-Object { "- $_" } } else { 'No cost got worse in what could be compared.' }
    if (-not $earlier) { $summary += 'There are no earlier figures, so test time, disk writes, build output and command costs were not compared.' }
    if (-not $source.Count) { $summary += 'There is no base commit to read, so the source counts were not compared.' }
    if ($missing) { $summary += "Not measured: $($missing -join ', ')." }
    $summary | Write-Host
    if ($env:GITHUB_STEP_SUMMARY) { $summary >> $env:GITHUB_STEP_SUMMARY }
}
catch { Write-Host "::warning::The cost report could not finish: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))" }
exit 0
