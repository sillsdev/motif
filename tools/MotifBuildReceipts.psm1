Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Per-machine receipts for build seeds and build/test runs, and the admission check the heavy part waits on.

  .DESCRIPTION
  Receipts are JSON lines under <git common dir>/motif-build-receipts/ (restore.jsonl, runs.jsonl), shared by every
  worktree of the clone. Writing one never throws: a receipt is a measurement, never a reason to fail a build.
  Get-BuildReceipts.ps1 prints the median and p90 of what they hold.
  Each log keeps its newest 1000 lines once it passes 2000; writes and the trim share one lock file.
  Admission is plain `stile admit`: exit 0 starts, exit 10 waits. It reserves nothing; the run starts as soon as it answers 0.
  MOTIF_ADMIT=0 skips it (an outside scheduler, such as `stile run`, already admitted this run); CI and a machine
  without stile skip it too. The wait never lowers a limit: it waits while stile answers 10, and gives up only after
  MOTIF_ADMIT_MAX_WAIT_SECONDS (default 7200) so a broken admit cannot hang a build for ever.
#>

function Get-MotifReceiptDirectory {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $common = (& git -C $RepoRoot rev-parse --path-format=absolute --git-common-dir 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $common) { return $null }
    return Join-Path ([string] $common).Trim() 'motif-build-receipts'
}

# Each log keeps its newest lines only; the trim runs under the same lock as every append.
$script:ReceiptMaxLines = 2000
$script:ReceiptKeepLines = 1000

function Open-MotifReceiptLock {
    param([Parameter(Mandatory)][string] $Path)
    for ($attempt = 0; $attempt -lt 50; $attempt++) {
        try { return [IO.File]::Open($Path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
        catch [IO.IOException] { Start-Sleep -Milliseconds 40 }
    }
    return $null
}

function Add-MotifReceipt {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][ValidateSet('restore', 'runs')][string] $Log, [Parameter(Mandatory)][hashtable] $Value)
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
        # About 300 bytes a line: the line count is only worth reading once the file is plainly past the cap.
        if ([IO.FileInfo]::new($path).Length -gt ($script:ReceiptMaxLines * 150)) {
            $lines = [IO.File]::ReadAllLines($path)
            if ($lines.Count -gt $script:ReceiptMaxLines) {
                $temporary = "$path.tmp"
                [IO.File]::WriteAllLines($temporary, [string[]] @($lines | Select-Object -Last $script:ReceiptKeepLines))
                [IO.File]::Move($temporary, $path, $true)
            }
        }
    }
    catch { }
    finally { if ($null -ne $lock) { $lock.Dispose() } }
}

function Get-MotifHeadSha {
    param([Parameter(Mandatory)][string] $RepoRoot)
    try { return ((& git -C $RepoRoot rev-parse HEAD 2>$null) | Select-Object -First 1) } catch { return '' }
}

# MOTIF_ADMIT_MAX_WAIT_SECONDS when it is a positive whole number, else 7200.
function Get-MotifAdmitMaxWaitSeconds {
    $parsed = 0
    if ([int]::TryParse([string] $env:MOTIF_ADMIT_MAX_WAIT_SECONDS, [ref] $parsed) -and $parsed -gt 0) { return $parsed }
    return 7200
}

# Waits while `stile admit` answers 10; returns the seconds waited (0.0 when admission is skipped).
function Wait-MotifAdmission {
    $waited = 0.0
    try {
        if ($env:MOTIF_ADMIT -eq '0' -or $env:CI -match '^(?i:true|1|yes)$' -or $IsWindows) { return $waited }
        if (-not (Get-Command stile -ErrorAction SilentlyContinue)) { return $waited }
        $maxWait = Get-MotifAdmitMaxWaitSeconds
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            & stile admit *> $null
            if ($LASTEXITCODE -ne 10 -or $clock.Elapsed.TotalSeconds -ge $maxWait) { break }
            Start-Sleep -Seconds 15
        }
        $waited = [Math]::Round($clock.Elapsed.TotalSeconds, 1)
    }
    catch { }
    return $waited
}

Export-ModuleMember -Function Get-MotifAdmitMaxWaitSeconds, Get-MotifReceiptDirectory, Add-MotifReceipt, Get-MotifHeadSha, Wait-MotifAdmission
