Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Per-machine receipts for build seeds and build/test runs, and the run timing.

  .DESCRIPTION
  Receipts are JSON lines under <git common dir>/motif-build-receipts/ (restore.jsonl, runs.jsonl), shared by every
  worktree of the clone. Writing one never throws: a receipt is a measurement, never a reason to fail a build.
  Get-BuildReceipts.ps1 prints the median and p90 of what they hold.
  Each log keeps its newest 1000 lines once it passes 2000; writes and the trim share one lock file.
  Admission belongs to whoever runs the script: `stile run --class normal -- pwsh ./build.ps1`.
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

Export-ModuleMember -Function Get-MotifReceiptDirectory, Add-MotifReceipt, Get-MotifHeadSha
