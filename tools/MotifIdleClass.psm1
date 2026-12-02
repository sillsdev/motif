Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Whether this process runs in the idle scheduling class, so it may use every core nobody else wants.

  .DESCRIPTION
  SCHED_IDLE work gets CPU only when nothing else asks for it, so the caps that keep a developer build polite
  at normal priority (a quarter of the cores for MSBuild, two xUnit threads, halved shards) only throw
  throughput away there. MOTIF_IDLE_CLASS=1 declares the class; MOTIF_IDLE_CLASS=0 denies it. Otherwise
  Linux is asked: field 41 of /proc/self/stat is the scheduling policy and 5 is SCHED_IDLE.
#>
function Test-MotifIdleClass {
    [CmdletBinding()]
    param([string] $StatPath = '/proc/self/stat')

    if ($env:MOTIF_IDLE_CLASS -eq '1') { return $true }
    if ($env:MOTIF_IDLE_CLASS -eq '0') { return $false }
    if (-not $IsLinux -or -not (Test-Path -LiteralPath $StatPath -PathType Leaf)) { return $false }
    $stat = [IO.File]::ReadAllText($StatPath)
    $afterName = $stat.Substring($stat.LastIndexOf(')') + 1).Trim().Split(' ')
    # Fields restart at 3 (state) after the command name, so field 41 is index 38.
    return $afterName.Count -gt 38 -and $afterName[38] -eq '5'
}

Export-ModuleMember -Function Test-MotifIdleClass
