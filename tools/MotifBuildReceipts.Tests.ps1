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
    for ($i = 1; $i -le 25; $i++) { Add-MotifReceipt -RepoRoot $base -Log runs -Value @{ n = $i; padding = ('x' * 500) } }
    $lines = @(Get-Content -LiteralPath (Join-Path $base '.git/motif-build-receipts/runs.jsonl'))
    if ($lines.Count -gt 20 -or $lines.Count -lt 10) { throw "The log is capped, got $($lines.Count) lines." }
    Assert-Equal 25 (($lines[-1] | ConvertFrom-Json).n) 'The newest line survives the trim.'
    # A file smaller than the cap's worth of lines is not read, so short lines past the count stay for now.
    Remove-Item -Path (Join-Path $base '.git/motif-build-receipts/runs.jsonl*')
    for ($i = 1; $i -le 25; $i++) { Add-MotifReceipt -RepoRoot $base -Log runs -Value @{ n = $i } }
    Assert-Equal 25 @(Get-Content -LiteralPath (Join-Path $base '.git/motif-build-receipts/runs.jsonl')).Count 'A small log is not reread.'
    foreach ($record in 'not a number', '999999999999999') {
        Remove-Item -Path (Join-Path $base '.git/motif-build-receipts/runs.jsonl*')
        Set-Content -LiteralPath (Join-Path $base '.git/motif-build-receipts/runs.jsonl.next') -Value $record -NoNewline
        for ($i = 1; $i -le 30; $i++) { Add-MotifReceipt -RepoRoot $base -Log runs -Value @{ n = $i; padding = ('x' * 5000) } }
        $kept = @(Get-Content -LiteralPath (Join-Path $base '.git/motif-build-receipts/runs.jsonl')).Count
        if ($kept -gt 20) { throw "A runs.jsonl.next holding '$record' must not stop the trimming: $kept lines." }
    }
    # Lines added just after a trim stay past the cap, since nothing rereads them.
    Remove-Item -Path (Join-Path $base '.git/motif-build-receipts/runs.jsonl*')
    for ($i = 1; $i -le 21; $i++) { Add-MotifReceipt -RepoRoot $base -Log runs -Value @{ n = $i; padding = ('x' * 1000) } }
    for ($i = 1; $i -le 15; $i++) { Add-MotifReceipt -RepoRoot $base -Log runs -Value @{ n = $i } }
    Assert-Equal 25 @(Get-Content -LiteralPath (Join-Path $base '.git/motif-build-receipts/runs.jsonl')).Count 'An append just after a trim rereads nothing.'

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
    Set-Content -LiteralPath $io -Value 'write_bytes: not a number'
    Assert-Equal $null (Get-MotifProcessIo -Path $io) 'Counters that cannot be read give no figure and no error.'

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
    Write-MotifTestFailureReport -ResultsDirectory $results -ReportPath $report -Status 'failed' `
        -Reason 'P.shard0: hung or killed test: N.Stuck' -LogPath (Join-Path $results 'P.shard0.log')
    $text = Get-Content -LiteralPath $report -Raw
    if ([IO.FileInfo]::new($report).Length -gt 1MB) { throw 'The report passed its 1 MiB bound.' }
    if ($text -notmatch 'N\.T1 ' -or $text -notmatch 'boom1 ') { throw 'The report lacks a failed test and its message.' }
    if ($text -notmatch 'hung or killed test: N\.Stuck') { throw 'The report lacks the reason.' }
    if ($text -notmatch 'the last line of the log') { throw 'Many failed tests pushed the log tail out.' }
    if ($text -match 'N\.Green') { throw 'The report names a passing test.' }
    if ($text -notmatch 'left out') { throw 'The report does not say that it dropped sections.' }
    Write-MotifTestFailureReport -ResultsDirectory $results -ReportPath $report -Status 'did not finish' -AllLogs -MaxBytes 4096
    if ((Get-Content -LiteralPath $report -Raw) -notmatch 'did not finish') { throw 'The report does not say the run did not finish.' }
    if ([IO.FileInfo]::new($report).Length -gt 4096) { throw 'The report passed the bound it was given.' }

    if ($IsLinux) {
        $steps = New-Item -ItemType Directory -Path (Join-Path $base 'step io')
        $counter = Join-Path $PSScriptRoot 'motif-count-writes.py'
        & python3 -I -S $counter (Join-Path $steps 'a step.io') sh -c 'exit 7'
        Assert-Equal 7 $LASTEXITCODE 'A counted step keeps its exit code.'
        $rows = Get-MotifStepWrites -Directory $steps -DiskWrites ([ordered]@{ grossBytes = 10MB; cancelledBytes = 0; buildGrossBytes = 1MB; buildCancelledBytes = 0 })
        Assert-Equal 'test.ps1 and uncounted steps,build gate,a step' ($rows.step -join ',') 'Rows are sorted by size.'

        # Its own folder and limits, so that no real cost can fail the cost report's test.
        $fixture = Join-Path $base 'cost repo'
        foreach ($file in 'a.csproj', 'tests/b.csproj', '.github/workflows/ci.yml', '.github/workflows/package.yml') {
            New-Item -ItemType File -Force -Path (Join-Path $fixture $file) | Out-Null
        }
        Set-Content -LiteralPath (Join-Path $fixture '.github/workflows/package.yml') -Value "on:`n  pull_request:`n    paths:`n      - x`njobs:"
        & git -C $fixture init -q
        & git -C $fixture add -A
        & git -C $fixture -c user.name=t -c user.email=t@example.invalid commit -qm base
        $limitsFile = Join-Path $base 'limits.json'
        Set-Content -LiteralPath $limitsFile -Value ('{ "projectFiles": 2, "testProjects": 1, "ciDiskWriteBytes": 100, ' +
            '"testGoalSeconds": { "withoutProject": 1, "withProject": 5 }, "commands": { "go": { "keptBytes": 1 } } }')
        $shards = Join-Path $base 'shards'
        $figures = Join-Path $base 'cost-figures.json'
        New-Item -ItemType Directory -Force -Path (Join-Path $shards 'shard-results-0') | Out-Null
        function Write-Run([long] $Gross, [double] $Seconds, [object[]] $Uncounted = @()) {
            @{ grossBytes = $Gross; uncounted = $Uncounted; steps = @() } |
                ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $shards 'shard-results-0/disk-writes.json')
            $took = [TimeSpan]::FromSeconds($Seconds).ToString('c')
            Set-Content -LiteralPath (Join-Path $shards 'shard-results-0/run.trx') -Value (
                "<TestRun><Results><UnitTestResult testName=`"N.Fast.Grows`" duration=`"$took`" /></Results></TestRun>")
        }
        function Invoke-Report([hashtable] $Arguments) {
            $Arguments.RepositoryRoot = $fixture
            $Arguments.LimitsPath = $limitsFile
            $said = & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Report-Costs.ps1') @Arguments
            Assert-Equal 0 $LASTEXITCODE 'The cost report never fails.'
            return $said -join "`n"
        }
        function Invoke-Run([hashtable] $Arguments = @{}) {
            $Arguments.ResultsDirectory = $shards
            $Arguments.OutputPath = $figures
            if (-not $Arguments.ContainsKey('Shards')) { $Arguments.Shards = 1 }
            return Invoke-Report $Arguments
        }
        # The made-up figures stay out of the real run's summary.
        $callerCi, $callerSummary = $env:CI, $env:GITHUB_STEP_SUMMARY
        $env:GITHUB_STEP_SUMMARY = ''
        Write-Run 500 0.2
        $said = Invoke-Run
        if ($said -match '::warning::' -or $said -notmatch 'no earlier figures') { throw "Nothing to compare with is said, not warned: $said" }
        $earlier = New-Item -ItemType Directory -Path (Join-Path $base 'earlier/1')
        Copy-Item -LiteralPath $figures -Destination $earlier
        if ((Invoke-Run @{ EarlierDirectory = Split-Path $earlier; BaseRef = 'HEAD' }) -match '::warning::') {
            throw 'A cost that is over but no worse warned.'
        }
        New-Item -ItemType File -Path (Join-Path $fixture 'c.csproj') | Out-Null
        Write-Run 1000 30
        $said = Invoke-Run @{ EarlierDirectory = Split-Path $earlier; BaseRef = 'HEAD' }
        foreach ($expected in 'projectFiles grew from 2 to 3, over the limit of 2', 'ciDiskWriteBytes grew from 500 to 1,000, over the limit of 100') {
            if ($said -notmatch "::warning::$expected") { throw "Worse and over warns with from and to ($expected): $said" }
        }
        Write-Run 500 30
        $said = Invoke-Run @{ EarlierDirectory = Split-Path $earlier; AffectedOnly = $true }
        if ($said -notmatch '::warning::N\.Fast\.Grows grew from 0\.2 s to 30\.0 s') { throw "A test that grew clearly is named: $said" }
        if ($said -match '::warning::projectFiles') { throw 'A source count warned without a base commit.' }
        Write-Run 500 0.2 @('a step: no receipt')
        if ((Invoke-Run) -notmatch '::warning::Disk writes are incomplete') { throw 'An incomplete figure warns.' }
        if ((Invoke-Run @{ Shards = 2 }) -notmatch '::warning::Disk writes not checked') { throw 'A shard without a record warns.' }
        if ((Invoke-Run) -notmatch 'Not measured: go\.keptBytes') { throw 'A missing figure is not named.' }
        Set-Content -LiteralPath (Join-Path $shards 'shard-results-0/run.trx') -Value 'not xml'
        if ((Invoke-Run) -notmatch '::warning::The cost report could not finish') { throw 'A crash warns.' }

        $env:CI = ''
        if ((Invoke-Report @{}) -notmatch '^cost: projectFiles 3 over 2') { throw 'A local build does not name what is over in one line.' }
        $body = Join-Path $base 'issue.md'
        Invoke-Report @{ Nightly = $true; EarlierDirectory = Split-Path $earlier; IssueBodyPath = $body } | Out-Null
        if ((Get-Content -LiteralPath $body -Raw) -notmatch 'ciDiskWriteBytes: 500, limit 100') { throw 'The nightly issue lists what is over.' }

        # A fake gh records each call's arguments.
        $fakeGh = New-Item -ItemType Directory -Path (Join-Path $base 'fake gh')
        Set-Content -LiteralPath (Join-Path $fakeGh 'gh') -Value @'
#!/bin/sh
printf '%s|' "$@" >>"$GH_LOG"; echo >>"$GH_LOG"
if [ "$2" = list ]; then echo "$GH_LISTED"; exit "$GH_EXIT"; fi
'@.Replace("`r`n", "`n")
        & chmod +x (Join-Path $fakeGh 'gh')
        $under = New-Item -ItemType Directory -Path (Join-Path $base 'under/1')
        @{ figures = @{ ciDiskWriteBytes = 50 }; tests = @{} } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $under 'cost-figures.json')
        $callerPath = $env:PATH
        $env:PATH = "$fakeGh$([IO.Path]::PathSeparator)$env:PATH"
        $env:GH_LOG = Join-Path $base 'gh.log'
        $list = 'issue|list|--state|all|--author|app/github-actions|--limit|500|--json|number,body,state|'
        $edit = 'issue|edit|7|--body-file|F|'
        function Assert-Calls([string] $Listed, [string] $Runs, [string[]] $Expected, [int] $ListExit = 0) {
            $env:GH_LISTED, $env:GH_EXIT = $Listed, "$ListExit"
            Set-Content -LiteralPath $env:GH_LOG -Value $null
            Invoke-Report @{ Nightly = $true; EarlierDirectory = $Runs } | Out-Null
            $calls = @(Get-Content -LiteralPath $env:GH_LOG | Where-Object { $_ }) -replace '(--body-file\|)[^|]+', '$1F'
            Assert-Equal ((@($list) + $Expected) -join "`n") ($calls -join "`n") "The gh calls for $Listed."
        }
        $open = '[{"number":7,"state":"OPEN","body":"<!-- motif-cost-limits -->"}]'
        Assert-Calls '[]' (Split-Path $earlier) 'issue|create|--title|Cost limits: what is over|--body-file|F|'
        Assert-Calls $open (Split-Path $earlier) $edit
        Assert-Calls $open.Replace('OPEN', 'CLOSED') (Split-Path $earlier) $edit, 'issue|reopen|7|'
        Assert-Calls $open (Split-Path $under) $edit, 'issue|close|7|'
        Assert-Calls $open (Split-Path $earlier) @() -ListExit 1
        $env:PATH, $env:CI, $env:GITHUB_STEP_SUMMARY = $callerPath, $callerCi, $callerSummary
        $env:GH_LOG = $env:GH_LISTED = $env:GH_EXIT = $null

        # Loosened and removed work limits warn with old value, new value (or removed), and file:line; exit 0.
        $limitRepo = Join-Path $base 'limit repo'
        foreach ($file in 'a.csproj', 'tests/b.csproj', '.github/workflows/ci.yml', '.github/workflows/package.yml', 'tools/cost-limits.json', 'tests/BudgetTests.cs', 'tests/RemovedBudgetTests.cs') {
            New-Item -ItemType File -Force -Path (Join-Path $limitRepo $file) | Out-Null
        }
        Set-Content -LiteralPath (Join-Path $limitRepo '.github/workflows/package.yml') -Value "on:`n  pull_request:`n    paths:`n      - x`njobs:"
        Set-Content -LiteralPath (Join-Path $limitRepo 'tools/cost-limits.json') -Value @'
{
  "projectFiles": 10,
  "testProjects": 5,
  "allTestSeconds": 100,
  "commands": {
    "trial": { "projectLoads": 3, "keptBytes": 500 }
  }
}
'@
        Set-Content -LiteralPath (Join-Path $limitRepo 'tests/BudgetTests.cs') -Value @'
class BudgetTests {
    private const long WriteBudgetBytes = 1L * 1024 * 1024;
    private const int SameLimit = 50;
    private const int TightLimit = 100;
    void Test() {
        WorkBudget.AssertLinear(allocated, items, 1000, "the query");
        WorkBudget.AssertReads(reads, items, 2, "reading");
        WorkBudget.AssertGrowth(small, 10, large, 40, "growing", slack: 1.5);
        WorkBudget.AssertLinear(allocated, items, 500, "tightened");
        WorkBudget.AssertLinear(allocated, items, 250, "unchanged");
    }
}
'@
        Set-Content -LiteralPath (Join-Path $limitRepo 'tests/RemovedBudgetTests.cs') -Value @'
class RemovedBudgetTests {
    private const long DeletedBudgetBytes = 4096;
    void Test() {
        WorkBudget.AssertReads(reads, items, 3, "deleted call");
    }
}
'@
        & git -C $limitRepo init -q
        & git -C $limitRepo add -A
        & git -C $limitRepo -c user.name=t -c user.email=t@example.invalid commit -qm base
        & git -C $limitRepo tag base
        & git -C $limitRepo checkout -qb feature
        function Invoke-LimitReport([hashtable] $Arguments = @{}) {
            $Arguments.RepositoryRoot = $limitRepo
            $Arguments.LimitsPath = Join-Path $limitRepo 'tools/cost-limits.json'
            $Arguments.BaseRef = 'base'
            $said = & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Report-Costs.ps1') @Arguments
            Assert-Equal 0 $LASTEXITCODE 'Loosened work limits never fail the cost report.'
            return $said -join "`n"
        }
        $env:CI = 'true'
        $env:GITHUB_STEP_SUMMARY = ''
        if ((Invoke-LimitReport) -match '::warning::') { throw 'Unchanged limits must not warn.' }

        # Tightening limits produces no warning.
        Set-Content -LiteralPath (Join-Path $limitRepo 'tools/cost-limits.json') -Value @'
{
  "projectFiles": 8,
  "testProjects": 5,
  "allTestSeconds": 100,
  "commands": {
    "trial": { "projectLoads": 2, "keptBytes": 500 }
  }
}
'@
        Set-Content -LiteralPath (Join-Path $limitRepo 'tests/BudgetTests.cs') -Value @'
class BudgetTests {
    private const long WriteBudgetBytes = 1L * 1024 * 1024;
    private const int SameLimit = 50;
    private const int TightLimit = 80;
    void Test() {
        WorkBudget.AssertLinear(allocated, items, 1000, "the query");
        WorkBudget.AssertReads(reads, items, 2, "reading");
        WorkBudget.AssertGrowth(small, 10, large, 40, "growing", slack: 1.5);
        WorkBudget.AssertLinear(allocated, items, 400, "tightened");
        WorkBudget.AssertLinear(allocated, items, 250, "unchanged");
    }
}
'@
        if ((Invoke-LimitReport) -match '::warning::') { throw 'Tightened or unchanged limits must not warn.' }

        # Loosened and removed limits warn with old, new (or removed), and file:line.
        Set-Content -LiteralPath (Join-Path $limitRepo 'tools/cost-limits.json') -Value @'
{
  "projectFiles": 12,
  "testProjects": 5,
  "commands": {
    "trial": { "projectLoads": 5, "keptBytes": 500 }
  }
}
'@
        Set-Content -LiteralPath (Join-Path $limitRepo 'tests/BudgetTests.cs') -Value @'
class BudgetTests {
    private const long WriteBudgetBytes = 2L * 1024 * 1024;
    private const int SameLimit = 50;
    private const int TightLimit = 80;
    void Test() {
        WorkBudget.AssertLinear(allocated, items, 2500, "the query");
        WorkBudget.AssertReads(reads, items, 4, "reading");
        WorkBudget.AssertGrowth(small, 10, large, 40, "growing", slack: 2.5);
        WorkBudget.AssertLinear(allocated, items, 400, "tightened");
        WorkBudget.AssertLinear(allocated, items, 250, "unchanged");
    }
}
'@
        Remove-Item -LiteralPath (Join-Path $limitRepo 'tests/RemovedBudgetTests.cs')
        $said = Invoke-LimitReport
        foreach ($expected in @(
            '::warning::cost limit projectFiles loosened from 10 to 12 at tools/cost-limits.json:2',
            '::warning::cost limit allTestSeconds removed (was 100) at tools/cost-limits.json:4',
            '::warning::cost limit commands.trial.projectLoads loosened from 3 to 5 at tools/cost-limits.json:5',
            '::warning::work limit WriteBudgetBytes loosened from 1048576 to 2097152 at tests/BudgetTests.cs:2',
            '::warning::work limit WorkBudget.AssertLinear("the query") loosened from 1000 to 2500 at tests/BudgetTests.cs:6',
            '::warning::work limit WorkBudget.AssertReads("reading") loosened from 2 to 4 at tests/BudgetTests.cs:7',
            '::warning::work limit WorkBudget.AssertGrowth("growing") slack loosened from 1.5 to 2.5 at tests/BudgetTests.cs:8',
            '::warning::work limit DeletedBudgetBytes removed (was 4096) at tests/RemovedBudgetTests.cs:2',
            '::warning::work limit WorkBudget.AssertReads("deleted call") removed (was 3) at tests/RemovedBudgetTests.cs:4'
        )) {
            if (-not $said.Contains($expected)) { throw "Missing loosened/removed limit warning ($expected):`n$said" }
        }
        foreach ($unexpected in 'SameLimit', 'TightLimit', 'tightened', 'unchanged', 'keptBytes', 'testProjects') {
            if ($said -match "::warning::.*$unexpected") { throw "Tightened or unchanged limit warned ($unexpected):`n$said" }
        }
        $env:CI, $env:GITHUB_STEP_SUMMARY = $callerCi, $callerSummary

        # On disk on purpose: a write to tmpfs is not counted.
        $disk = New-Item -ItemType Directory -Force -Path (Join-Path (Split-Path -Parent $PSScriptRoot) "bin/.cache/write-count-$PID")
        try {
            $orphanIo = Join-Path $disk 'orphan.io'
            & python3 -I -S $counter $orphanIo sh -c '(sleep 0.5; head -c 16384 /dev/zero >"$1") >/dev/null 2>&1 &' sh (Join-Path $disk 'late')
            if ((Get-MotifProcessIo -Path $orphanIo).WriteBytes -lt 16KB) { throw 'What an orphan wrote after its parent ended is not counted.' }
            Assert-Equal 0 @(Get-MotifUncountedWrites -Directory $disk).Count 'A figure that waited for everything is complete.'

            $whole = [ordered]@{ grossBytes = 2MB; cancelledBytes = 0; buildGrossBytes = 0; uncounted = @() }
            if ((Format-MotifDiskWrites -DiskWrites $whole) -match 'INCOMPLETE|at least') { throw 'A whole figure reads as partial.' }

            # Bookkeeping that fails leaves the command's exit code alone.
            $gone = New-Item -ItemType Directory -Path (Join-Path $disk 'gone')
            & python3 -I -S $counter (Join-Path $gone 'x.io') sh -c 'rm -r "$1"; exit 7' sh $gone 2>$null
            Assert-Equal 7 $LASTEXITCODE 'A counter that cannot write its receipt returns the exit code of the command.'

            # No receipt is not a zero: the figure stays partial until one can be read.
            $unread = New-Item -ItemType Directory -Path (Join-Path $disk 'unread')
            Set-Content -LiteralPath (Join-Path $unread 'y.io') -Value ''
            Assert-Equal 'y: its receipt cannot be read' (@(Get-MotifUncountedWrites -Directory $unread) -join ';') 'An unreadable receipt is named.'

            $env:MOTIF_WRITE_COUNT_WAIT_SECONDS = '0.2'
            $pidFile = Join-Path $disk 'survivor.pid'
            & python3 -I -S $counter (Join-Path $disk 'survivor.io') sh -c 'sleep 30 >/dev/null 2>&1 & echo $! >"$1"' sh $pidFile
            $survivor = [int] (Get-Content -LiteralPath $pidFile)
            try {
                if (-not (Get-Process -Id $survivor -ErrorAction SilentlyContinue)) { throw 'The counter ended a process it was only waiting for.' }
                Assert-Equal "survivor: pid $survivor sleep 30" (@(Get-MotifUncountedWrites -Directory $disk) -join ';') 'What is still running is named.'
                $whole.uncounted = @(Get-MotifUncountedWrites -Directory $disk)
                $printed = @(Format-MotifDiskWrites -DiskWrites $whole)
                if ($printed[0] -notmatch '^Disk writes: INCOMPLETE, at least ' -or $printed[1] -notmatch "not counted: survivor: pid $survivor ") {
                    throw 'A partial figure reads as whole.'
                }
                $partial = Get-MotifStepWrites -Directory $disk -DiskWrites ([ordered]@{ grossBytes = 10MB; cancelledBytes = 0; buildGrossBytes = 0; buildCancelledBytes = 0 })
                if ($partial.step -notcontains 'survivor (incomplete)') { throw "The step's own row does not say it is partial." }
            }
            finally { Stop-Process -Id $survivor -ErrorAction SilentlyContinue }
        }
        finally {
            $env:MOTIF_WRITE_COUNT_WAIT_SECONDS = $null
            Remove-Item -LiteralPath $disk -Recurse -Force
        }
    }

    # test.ps1's exit codes, on a throwaway checkout with a stub build gate, so no dotnet runs.
    if (-not $IsLinux) { return }
    $checkout = Join-Path $base 'checkout'
    $source = Split-Path -Parent $PSScriptRoot
    function Write-CheckoutFile([string] $Relative, [string] $Text) {
        $path = Join-Path $checkout $Relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
        Set-Content -LiteralPath $path -Value $Text
    }
    New-Item -ItemType Directory -Force -Path (Join-Path $checkout 'tools') | Out-Null
    Copy-Item -LiteralPath (Join-Path $source 'test.ps1') -Destination $checkout
    Copy-Item -Path (Join-Path $source 'tools/*.psm1'), (Join-Path $source 'tools/motif-count-writes.py') -Destination (Join-Path $checkout 'tools')
    Write-CheckoutFile 'build.ps1' 'if ($env:STUB_BUILD_HANGS) { Set-Content -LiteralPath $env:STUB_BUILD_HANGS -Value up; Start-Sleep 120 }; exit 0'
    Write-CheckoutFile 'Motif.sln' 'Project("{X}") = "P.Tests", "tests\P.Tests\P.Tests.csproj", "{Y}"'
    Write-CheckoutFile 'tests/P.Tests/P.Tests.csproj' '<Project><PropertyGroup><IsTestProject>true</IsTestProject><MotifTestDefaultLevel>Unit</MotifTestDefaultLevel></PropertyGroup></Project>'
    Write-CheckoutFile 'tests/test-smoke-classes.txt' '# none'
    Write-CheckoutFile 'tests/test-shard-weights.json' '{}'
    & git -C $checkout init -q
    & git -C $checkout add -A
    & git -C $checkout -c user.email=t@example.org -c user.name=t commit -q -m fixture
    $savedCi = $env:CI
    $env:CI = 'true'
    try {
        $cases = [ordered]@{
            'no quarantined tests' = @('-Quarantined')
            '-Explain' = @('-Changed', '-Explain', '-Base', 'HEAD')
            '-PlanShards' = @('-All', '-PlanShards', '2', '-PlanPath', (Join-Path $base 'plan.json'))
        }
        foreach ($case in $cases.GetEnumerator()) {
            $arguments = $case.Value
            $output = & pwsh -NoProfile -File (Join-Path $checkout 'test.ps1') -NoProcessSweep @arguments 2>&1
            Assert-Equal 0 $LASTEXITCODE "$($case.Key) exits 0: $($output -join "`n")"
        }

        # CI's plan and shard runs leave the grammar-data guard to the workflow; every other -SkipBuild run keeps it.
        $guardRan = Join-Path $base 'guard-ran'
        Write-CheckoutFile 'tools/Check-GrammarData.ps1' "Add-Content -LiteralPath '$guardRan' -Value ran; exit 1"
        $guardCases = @(
            @{ Name = 'a developer -PlanShards'; CI = $null; Guard = $true; Arguments = @('-All', '-PlanShards', '2', '-PlanPath', (Join-Path $base 'plan.json')) }
            @{ Name = 'a CI -Project run'; CI = 'true'; Guard = $true; Arguments = @('-All', '-Project', 'P.Tests') }
            @{ Name = 'a CI -PlanShards'; CI = 'true'; Guard = $false; Arguments = @('-All', '-PlanShards', '2', '-PlanPath', (Join-Path $base 'plan.json')) }
            # The only run is dealt to shard 1, so shard 0 stops right after the build gate.
            @{ Name = 'a CI -RunShard'; CI = 'true'; Guard = $false; Arguments = @('-All', '-RunShard', '0/2') }
        )
        foreach ($case in $guardCases) {
            Remove-Item -LiteralPath $guardRan -ErrorAction SilentlyContinue
            $env:CI = $case.CI
            $arguments = $case.Arguments
            $output = & pwsh -NoProfile -File (Join-Path $checkout 'test.ps1') -NoProcessSweep -SkipBuild @arguments 2>&1
            Assert-Equal $case.Guard (Test-Path -LiteralPath $guardRan) "$($case.Name) runs the grammar-data guard: $($output -join "`n")"
        }
        $env:CI = 'true'

        # The quarantined test puts an exclusion into the run's filter, which the receipt must not record.
        Write-CheckoutFile 'tests/P.Tests/Q.cs' "public class Q {`n    [Trait(`"Quarantine`", `"#1`")]`n    public void T() { }`n}"
        $filterCases = @(
            @{ Arguments = @('-All'); Filter = 'filter=' }
            @{ Arguments = @('-All', '-Project', 'P.Tests'); Filter = 'none' }
            @{ Arguments = @('-Project', 'P.Tests'); Filter = 'none' }
            @{ Arguments = @('-Project', 'P.Tests', '-Filter', 'Name~X'); Filter = 'filter=Name~X' }
            @{ Arguments = @('-Quarantined'); Filter = 'none' }
            @{ Arguments = @('-Changed', '-Base', 'HEAD'); Filter = 'none' }
        )
        foreach ($case in $filterCases) {
            $arguments = $case.Arguments
            $null = & pwsh -NoProfile -File (Join-Path $checkout 'test.ps1') -NoProcessSweep -SkipBuild @arguments 2>&1
            $receipt = Get-Content -LiteralPath (Join-Path $checkout '.git/motif-build-receipts/runs.jsonl') -Tail 1 | ConvertFrom-Json
            $said = if ($receipt.PSObject.Properties['filter']) { "filter=$($receipt.filter)" } else { 'none' }
            Assert-Equal $case.Filter $said "The receipt of test.ps1 $arguments"
        }
        Remove-Item -LiteralPath (Join-Path $checkout 'tests/P.Tests/Q.cs')

        # A host without python3: the run goes on and says that its figure is partial.
        $tools = New-Item -ItemType Directory -Path (Join-Path $base 'tools without python')
        foreach ($name in 'pwsh', 'git', 'sh', 'bash', 'env', 'uname') {
            $found = (Get-Command $name -CommandType Application | Select-Object -First 1).Source
            New-Item -ItemType SymbolicLink -Path (Join-Path $tools $name) -Target $found | Out-Null
        }
        $savedPath = $env:PATH
        try {
            $env:PATH = "$tools"
            $output = @(& pwsh -NoProfile -File (Join-Path $checkout 'test.ps1') -NoProcessSweep -Quarantined 2>&1) -join "`n"
            Assert-Equal 0 $LASTEXITCODE "Without python3 the run goes on: $output"
        }
        finally { $env:PATH = $savedPath }
        if ($output -notmatch 'Disk writes: INCOMPLETE' -or $output -notmatch 'not counted: every step: python3 was not found') {
            throw "Without python3 the figure does not say it is partial, and why: $output"
        }

        $started = Join-Path $base 'build-started'
        $env:STUB_BUILD_HANGS = $started
        $log = Join-Path $base 'interrupted.log'
        $scratch = New-Item -ItemType Directory -Path (Join-Path $base 'interrupted tmp')
        $savedTmp = $env:TMPDIR
        $env:TMPDIR = "$scratch"
        # A group of its own to signal as a terminal does, with SIGINT restored in case this test inherited it ignored.
        $run = Start-Process -FilePath 'env' -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err" `
            -ArgumentList '--default-signal=INT', 'setsid', 'pwsh', '-NoProfile', '-File', (Join-Path $checkout 'test.ps1'), '-NoProcessSweep', '-All', '-Project', 'P.Tests'
        [void] $run.Handle
        $waited = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $started) -and -not $run.HasExited -and $waited.Elapsed.TotalSeconds -lt 120) { Start-Sleep -Milliseconds 100 }
        if (-not (Test-Path -LiteralPath $started)) { throw "The interrupted run never reached its build: $(Get-Content -LiteralPath $log, "$log.err" -Raw)" }
        & /bin/kill -INT -- "-$($run.Id)"
        if (-not $run.WaitForExit(60000)) { $run.Kill($true); throw 'The interrupted run did not end.' }
        $env:TMPDIR = $savedTmp
        $printed = Get-Content -LiteralPath $log -Raw
        Assert-Equal 130 $run.ExitCode "An interrupted run exits 130: $(Get-Content -LiteralPath $log, "$log.err" -Raw)"
        if ($printed -notmatch 'Disk writes: INCOMPLETE' -or $printed -notmatch 'not counted: build gate') {
            throw "An interrupted build gate reads as whole: $printed"
        }
        Assert-Equal 0 @(Get-ChildItem -LiteralPath $scratch -Filter 'motif-build-writes-*').Count 'The interrupted run leaves no counter folder.'
    }
    finally {
        $env:CI = $savedCi
        $env:STUB_BUILD_HANGS = $null
    }
}
finally {
    Remove-Item -LiteralPath $base -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'MotifBuildReceipts tests passed.'
