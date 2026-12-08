Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Per-machine receipts for build seeds and build/test runs, and the machine-wide admission lease the heavy part holds.

  .DESCRIPTION
  Receipts are JSON lines under <git common dir>/motif-build-receipts/ (restore.jsonl, runs.jsonl), shared by every
  worktree of the clone. Writing one never throws: a receipt is a measurement, never a reason to fail a build.
  Get-BuildReceipts.ps1 prints the median and p90 of what they hold.
  The lease asks `stile admit --lease --hold-pid <pid>` for the jobs the run really starts and drops it when the heavy
  part ends. MOTIF_ADMIT=0 skips it (an outside scheduler already holds a lease for this run); CI and a machine
  without stile skip it too. The wait never lowers a limit: it waits while stile answers 10, and gives up only after
  MOTIF_ADMIT_MAX_WAIT_SECONDS (default 7200) so a broken admit cannot hang a build for ever.
#>

function Get-MotifReceiptDirectory {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $common = (& git -C $RepoRoot rev-parse --path-format=absolute --git-common-dir 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $common) { return $null }
    return Join-Path ([string] $common).Trim() 'motif-build-receipts'
}

function Add-MotifReceipt {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][ValidateSet('restore', 'runs')][string] $Log, [Parameter(Mandatory)][hashtable] $Value)
    try {
        $directory = Get-MotifReceiptDirectory -RepoRoot $RepoRoot
        if (-not $directory) { return }
        New-Item -ItemType Directory -Force -Path $directory | Out-Null
        $line = ([ordered]@{ timeUtc = [DateTime]::UtcNow.ToString('o') } + $Value) | ConvertTo-Json -Compress -Depth 4
        # One append of one short line is atomic enough on a local file system for concurrent worktrees.
        [IO.File]::AppendAllText((Join-Path $directory "$Log.jsonl"), $line + "`n")
    }
    catch { }
}

function Get-MotifHeadSha {
    param([Parameter(Mandatory)][string] $RepoRoot)
    try { return ((& git -C $RepoRoot rev-parse HEAD 2>$null) | Select-Object -First 1) } catch { return '' }
}

# $null when no lease is wanted or possible; otherwise an object Exit-MotifAdmission releases.
function Enter-MotifAdmission {
    param([Parameter(Mandatory)][int] $Jobs)
    $result = [pscustomobject]@{ Leased = $false; WaitSeconds = 0.0; Pid = $PID }
    try {
        if ($env:MOTIF_ADMIT -eq '0' -or $env:CI -match '^(?i:true|1|yes)$' -or $IsWindows) { return $result }
        if (-not (Get-Command stile -ErrorAction SilentlyContinue)) { return $result }
        $maxWait = 7200
        [void] [int]::TryParse([string] $env:MOTIF_ADMIT_MAX_WAIT_SECONDS, [ref] $maxWait)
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

Export-ModuleMember -Function Get-MotifReceiptDirectory, Add-MotifReceipt, Get-MotifHeadSha, Enter-MotifAdmission, Exit-MotifAdmission
