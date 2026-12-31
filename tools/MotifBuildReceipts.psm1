Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Per-machine receipts for build/test runs, and the run timing.

  .DESCRIPTION
  Receipts are JSON lines under <git common dir>/motif-build-receipts/ (runs.jsonl), shared by every
  worktree of the clone. Writing one never throws: a receipt is a measurement, never a reason to fail a build.
  Get-BuildReceipts.ps1 prints the median and p90 of what they hold.
  A test run's diskWrites (bytes) counts test.ps1 and the descendants that were waited for. It does not count an
  orphan (a process whose parent exited first), a process still running, filesystem journal and metadata writes, or
  swap writes.
  Each log keeps its newest 20000 lines once it passes 22000; writes and the trim share one lock file.
  Admission belongs to whoever runs the script: `stile run --class normal -- pwsh ./build.ps1`.
#>

function Get-MotifReceiptDirectory {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $common = (& git -C $RepoRoot rev-parse --path-format=absolute --git-common-dir 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $common) { return $null }
    return Join-Path ([string] $common).Trim() 'motif-build-receipts'
}

# Each log keeps its newest lines only; the trim runs under the same lock as every append.
$script:ReceiptMaxLines = 22000
$script:ReceiptKeepLines = 20000

function Open-MotifReceiptLock {
    param([Parameter(Mandatory)][string] $Path)
    for ($attempt = 0; $attempt -lt 50; $attempt++) {
        try { return [IO.File]::Open($Path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
        catch [IO.IOException] { Start-Sleep -Milliseconds 40 }
    }
    return $null
}

function Add-MotifReceipt {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][ValidateSet('runs')][string] $Log, [Parameter(Mandatory)][hashtable] $Value)
    $lock = $null
    try {
        $directory = Get-MotifReceiptDirectory -RepoRoot $RepoRoot
        if (-not $directory) { return }
        New-Item -ItemType Directory -Force -Path $directory | Out-Null
        $line = ([ordered]@{ timeUtc = [DateTime]::UtcNow.ToString('o') } + $Value) | ConvertTo-Json -Compress -Depth 4
        $path = Join-Path $directory "$Log.jsonl"
        $lock = Open-MotifReceiptLock -Path "$path.lock"
        if ($null -eq $lock) { return }
        [IO.File]::AppendAllText($path, $line + "`n")
        # Counting lines means reading the file, so each count records the size at which the cap is next reached at
        # the line length it found. Before the first count, a line is taken to be 450 bytes.
        $next = "$path.next"
        $due = [long] 0
        if (-not ([IO.File]::Exists($next) -and [long]::TryParse([IO.File]::ReadAllText($next), [ref] $due))) {
            $due = $script:ReceiptMaxLines * 450
        }
        # A record left over from another log must not put the next count out of reach.
        $due = [Math]::Min($due, [long] $script:ReceiptMaxLines * 4000)
        if ([IO.FileInfo]::new($path).Length -gt $due) {
            $lines = [IO.File]::ReadAllLines($path)
            if ($lines.Count -gt $script:ReceiptMaxLines) {
                $lines = [string[]] @($lines | Select-Object -Last $script:ReceiptKeepLines)
                $temporary = "$path.tmp"
                [IO.File]::WriteAllLines($temporary, $lines)
                [IO.File]::Move($temporary, $path, $true)
            }
            $average = [IO.FileInfo]::new($path).Length / $lines.Count
            [IO.File]::WriteAllText($next, "$([long] ($average * $script:ReceiptMaxLines))")
        }
    }
    catch { }
    finally { if ($null -ne $lock) { $lock.Dispose() } }
}

function Get-MotifHeadSha {
    param([Parameter(Mandatory)][string] $RepoRoot)
    try { return ((& git -C $RepoRoot rev-parse HEAD 2>$null) | Select-Object -First 1) } catch { return '' }
}

<#
  .SYNOPSIS
  This process's write_bytes and cancelled_write_bytes from /proc/<pid>/io; $null where there is no /proc.

  .DESCRIPTION
  Linux adds a child's counters to its parent when the parent reaps it, so the figures cover every descendant that
  was waited for. A process that outlived its parent is counted only under motif-count-writes.py. One still running,
  and filesystem journal and metadata writes, are not counted. Writes to tmpfs do not count.
#>
function Get-MotifProcessIo {
    param([string] $Path = '/proc/self/io')

    # A measurement: whatever stops the read, the run goes on without a figure.
    try {
        $values = @{}
        foreach ($line in [IO.File]::ReadAllLines($Path)) {
            $name, $value = $line -split ':', 2
            $values[$name] = [long] $value
        }
        if (-not ($values.ContainsKey('write_bytes') -and $values.ContainsKey('cancelled_write_bytes'))) { return $null }
        return [pscustomobject]@{ WriteBytes = $values['write_bytes']; CancelledBytes = $values['cancelled_write_bytes'] }
    }
    catch { return $null }
}

<#
  .SYNOPSIS
  The receipt record of what a run wrote to block devices, the build gate's share apart; $null without counters.
#>
function Get-MotifDiskWrites {
    param($Start, $AfterBuild, $End)

    if ($null -eq $Start -or $null -eq $End) { return $null }
    $built = if ($null -ne $AfterBuild) { $AfterBuild } else { $Start }
    return [ordered]@{
        grossBytes = $End.WriteBytes - $Start.WriteBytes
        cancelledBytes = $End.CancelledBytes - $Start.CancelledBytes
        buildGrossBytes = $built.WriteBytes - $Start.WriteBytes
        buildCancelledBytes = $built.CancelledBytes - $Start.CancelledBytes
    }
}

<#
  .SYNOPSIS
  What the step counters in -Directory could not count, one "step: reason" line each; nothing when the figure is whole.
#>
function Get-MotifUncountedWrites {
    param([string] $Directory)

    foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter '*.io' -File -ErrorAction SilentlyContinue) {
        if (-not (Get-MotifProcessIo -Path $file.FullName)) { "$($file.BaseName): its receipt cannot be read" }
    }
    foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter '*.uncounted' -File -ErrorAction SilentlyContinue) {
        $step = [IO.Path]::GetFileNameWithoutExtension($file.BaseName)
        foreach ($line in [IO.File]::ReadAllLines($file.FullName)) { "${step}: $line" }
    }
}

<#
  .SYNOPSIS
  The lines a run prints about its writes. A figure with anything in -DiskWrites.uncounted says it is a lower bound.
#>
function Format-MotifDiskWrites {
    param($DiskWrites, [string] $Held, [switch] $Steps)

    $missed = @(if ($DiskWrites.Contains('uncounted')) { $DiskWrites.uncounted })
    $figure = if ($missed) { 'INCOMPLETE, at least {0:N1} MiB gross' } else { '{0:N1} MiB gross' }
    "Disk writes: $figure, {1:N1} MiB cancelled, of which the build gate {2:N1} MiB gross{3}" -f
        ($DiskWrites.grossBytes / 1MB), ($DiskWrites.cancelledBytes / 1MB), ($DiskWrites.buildGrossBytes / 1MB), $Held
    foreach ($line in $missed) { "  not counted: $line" }
    if ($DiskWrites.Contains('notMeasured') -and $DiskWrites.notMeasured) {
        "  not measured: whatever outlives $($DiskWrites.notMeasured -join ', ')"
    }
    if ($Steps -and $DiskWrites.Contains('steps')) {
        '  gross MiB  cancelled MiB  step'
        foreach ($row in $DiskWrites.steps) { '  {0,9:N1}  {1,13:N1}  {2}' -f ($row.grossBytes / 1MB), ($row.cancelledBytes / 1MB), $row.step }
    }
}

<#
  .SYNOPSIS
  One row per step of a run, largest first, from the counter files motif-count-writes.py saved in -Directory.

  .DESCRIPTION
  -DiskWrites is the run's total. The build gate has its own row, and what no counted step wrote is the last kind of
  row: test.ps1 itself, and steps that were stopped before they could be counted.
#>
function Get-MotifStepWrites {
    param([string] $Directory, $DiskWrites)

    $rows = @([pscustomobject]@{ step = 'build gate'; grossBytes = $DiskWrites.buildGrossBytes; cancelledBytes = $DiskWrites.buildCancelledBytes })
    $rows += foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter '*.io' -File -ErrorAction SilentlyContinue) {
        $io = Get-MotifProcessIo -Path $file.FullName
        if (-not $io) { continue }
        $partial = if (Test-Path -LiteralPath "$($file.FullName).uncounted") { ' (incomplete)' }
        [pscustomobject]@{ step = "$($file.BaseName)$partial"; grossBytes = $io.WriteBytes; cancelledBytes = $io.CancelledBytes }
    }
    $rows += [pscustomobject]@{
        step = 'test.ps1 and uncounted steps'
        grossBytes = $DiskWrites.grossBytes - ($rows | Measure-Object grossBytes -Sum).Sum
        cancelledBytes = $DiskWrites.cancelledBytes - ($rows | Measure-Object cancelledBytes -Sum).Sum
    }
    return @($rows | Sort-Object grossBytes -Descending)
}

<#
  .SYNOPSIS
  The folder test.ps1 writes a run's results to when they are kept: under MOTIF_TEST_RESULTS_ROOT, else bin/<Configuration>.
#>
function Get-MotifTestResultsDirectory {
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string] $Configuration = 'Debug',
        [string] $Suffix,
        [string] $Root = $env:MOTIF_TEST_RESULTS_ROOT
    )

    $name = if ($Suffix) { "test-results-$Suffix" } else { 'test-results' }
    $parent = if ($Root) { [IO.Path]::GetFullPath($Root, $RepoRoot) } else { Join-Path (Join-Path $RepoRoot 'bin') $Configuration }
    return [IO.Path]::GetFullPath((Join-Path $parent $name))
}

function Get-MotifTextTail {
    param([string] $Path, [int] $Lines = 40)
    $tail = @(Get-Content -LiteralPath $Path -Tail $Lines -ErrorAction SilentlyContinue)
    return (@($tail | ForEach-Object { if ($_.Length -gt 400) { $_.Substring(0, 400) + ' ...' } else { $_ } }) -join "`n")
}

<#
  .SYNOPSIS
  Write what a person needs from a run whose results are about to be removed: failed tests, their messages, log tails.

  .DESCRIPTION
  The report never passes -MaxBytes; what comes first survives that bound: -Reason, then log tails, then failed
  tests. -LogPath names the logs whose tails to add; a run that did not finish passes
  -AllLogs, since no verdict says which process mattered.
#>
function Write-MotifTestFailureReport {
    param(
        [Parameter(Mandatory)][string] $ResultsDirectory,
        [Parameter(Mandatory)][string] $ReportPath,
        [Parameter(Mandatory)][string] $Status,
        [string[]] $Reason,
        [string[]] $LogPath,
        [switch] $AllLogs,
        [int] $MaxBytes = 1MB
    )

    $report = [Text.StringBuilder]::new()
    # Room kept for the closing line that says what did not fit.
    $script:reportLeft = $MaxBytes - 200
    $script:reportOmitted = 0
    function Add-Section([string] $Text) {
        $bytes = [Text.Encoding]::UTF8.GetByteCount($Text) + 1
        if ($bytes -gt $script:reportLeft) { $script:reportOmitted++; return }
        $script:reportLeft -= $bytes
        [void] $report.Append($Text).Append("`n")
    }
    function Limit-Text([string] $Text, [int] $Length) {
        if ($Text.Length -le $Length) { return $Text }
        return $Text.Substring(0, $Length) + ' ...'
    }

    Add-Section "Test run $Status."
    foreach ($line in @($Reason | Where-Object { $_ })) { Add-Section (Limit-Text $line 2000) }
    $logs = @($LogPath | Where-Object { $_ })
    if ($AllLogs) { $logs = @(Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.log' -File | ForEach-Object FullName) }
    foreach ($log in $logs) {
        if (-not (Test-Path -LiteralPath $log -PathType Leaf)) { continue }
        $tail = Get-MotifTextTail -Path $log
        if ($tail) { Add-Section "`n## Last lines of $(Split-Path -Leaf $log)`n$tail" }
    }
    foreach ($trx in Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -File -Recurse -ErrorAction SilentlyContinue) {
        try { [xml] $document = Get-Content -LiteralPath $trx.FullName -Raw }
        catch { Add-Section "`n## $($trx.Name) could not be read (the process may have died while writing it)"; continue }
        foreach ($result in $document.SelectNodes("//*[local-name()='UnitTestResult']")) {
            if ($result.GetAttribute('outcome') -in @('Passed', 'NotExecuted')) { continue }
            $section = "`n## $($result.GetAttribute('outcome')): $($result.GetAttribute('testName'))  [$($trx.BaseName)]"
            foreach ($part in @(@('Message', 4000), @('StackTrace', 3000), @('StdOut', 3000))) {
                $node = $result.SelectSingleNode(".//*[local-name()='$($part[0])']")
                if ($node -and $node.InnerText) { $section += "`n$($part[0]):`n$(Limit-Text $node.InnerText $part[1])" }
            }
            Add-Section $section
        }
    }
    if ($script:reportOmitted) { [void] $report.Append("`n$($script:reportOmitted) section(s) left out to keep this report under $MaxBytes bytes.`n") }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $ReportPath) | Out-Null
    [IO.File]::WriteAllText($ReportPath, $report.ToString())
}

<#
  .SYNOPSIS
  The bytes a folder occupies, 0 when it is missing; Linux and macOS only.
#>
function Get-MotifDirectoryBytes {
    param([string] $Path)
    if ($IsWindows -or -not $Path -or -not (Test-Path -LiteralPath $Path)) { return [long] 0 }
    if ("$(& du -sk -- $Path 2>$null)" -match '^(\d+)') { return [long] $Matches[1] * 1024 }
    return [long] 0
}

Export-ModuleMember -Function Get-MotifReceiptDirectory, Add-MotifReceipt, Get-MotifHeadSha, Get-MotifProcessIo, Get-MotifDiskWrites, Get-MotifStepWrites, Get-MotifUncountedWrites, Format-MotifDiskWrites,
    Get-MotifTestResultsDirectory, Write-MotifTestFailureReport, Get-MotifDirectoryBytes
