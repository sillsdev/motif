Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Per-machine receipts for build seeds and build/test runs, and the machine-wide admission lease the heavy part holds.

  .DESCRIPTION
  Receipts are JSON lines under <git common dir>/motif-build-receipts/ (restore.jsonl, runs.jsonl), shared by every
  worktree of the clone. Writing one never throws: a receipt is a measurement, never a reason to fail a build.
  Get-BuildReceipts.ps1 prints the median and p90 of what they hold.
  The lease asks `stile admit --lease --hold-pid <pid>` for the jobs the run really starts and drops it when the heavy
  part ends. Each log keeps its newest 1000 lines once it passes 2000; writes and the trim share one lock file. MOTIF_ADMIT=0 skips it (an outside scheduler already holds a lease for this run); CI and a machine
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

# $null when no lease is wanted or possible; otherwise an object Exit-MotifAdmission releases.
function Enter-MotifAdmission {
    param([Parameter(Mandatory)][int] $Jobs)
    $result = [pscustomobject]@{ Leased = $false; WaitSeconds = 0.0; Pid = $PID }
    try {
        if ($env:MOTIF_ADMIT -eq '0' -or $env:CI -match '^(?i:true|1|yes)$' -or $IsWindows) { return $result }
        if (-not (Get-Command stile -ErrorAction SilentlyContinue)) { return $result }
        $maxWait = Get-MotifAdmitMaxWaitSeconds
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            & stile admit --jobs ([Math]::Max(1, $Jobs)) --lease --hold-pid $PID *> $null
            $code = $LASTEXITCODE
            if ($code -eq 0) { $result.Leased = $true; break }
            if ($code -ne 10 -or $clock.Elapsed.TotalSeconds -ge $maxWait) { break }
            Start-Sleep -Seconds 15
        }
        $result.WaitSeconds = [Math]::Round($clock.Elapsed.TotalSeconds, 1)
    }
    catch { }
    return $result
}

function Exit-MotifAdmission {
    param($Admission)
    try { if ($Admission -and $Admission.Leased) { & stile admit --release --hold-pid $Admission.Pid *> $null; $Admission.Leased = $false } }
    catch { }
}

Export-ModuleMember -Function Get-MotifAdmitMaxWaitSeconds, Get-MotifReceiptDirectory, Add-MotifReceipt, Get-MotifHeadSha, Enter-MotifAdmission, Exit-MotifAdmission
