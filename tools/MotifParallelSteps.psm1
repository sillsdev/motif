Set-StrictMode -Version Latest

$script:Wrapper = Join-Path $PSScriptRoot 'Invoke-MotifScript.ps1'

# The arguments that start a script in a child PowerShell, and the file the child creates once the script returned.
function Get-MotifScriptStart {
    param([Parameter(Mandatory)][string] $Script, [AllowEmptyCollection()][string[]] $Argument = @())
    $proof = Join-Path ([IO.Path]::GetTempPath()) "motif-reached-$([guid]::NewGuid().ToString('N'))"
    [pscustomobject]@{ Proof = $proof; Arguments = @('-NoProfile', '-File', $script:Wrapper, $proof, $Script) + $Argument }
}

# The child's exit code, except that an exit 0 without the proof file is a failure.
function Get-MotifScriptExit {
    param([Parameter(Mandatory)][int] $ExitCode, [Parameter(Mandatory)][string] $Proof, [Parameter(Mandatory)][string] $What)
    $reached = [IO.File]::Exists($Proof)
    [IO.File]::Delete($Proof)
    if ($ExitCode -ne 0 -or $reached) { return $ExitCode }
    Write-Host "$What did not finish, so it did not pass."
    return 1
}

# Runs a script in a child PowerShell and returns its exit code, 0 only when the script reached its end.
function Invoke-MotifScript {
    param([Parameter(Mandatory)][string] $Script, [AllowEmptyCollection()][string[]] $Argument = @())
    $start = Get-MotifScriptStart -Script $Script -Argument $Argument
    $arguments = $start.Arguments
    & pwsh @arguments | Out-Host
    return Get-MotifScriptExit -ExitCode $LASTEXITCODE -Proof $start.Proof -What (Split-Path -Leaf $Script)
}

<#
  .SYNOPSIS
  Runs independent check commands at the same time and prints each one's output whole, in the order given.

  .DESCRIPTION
  Each step is a hashtable with Name, File, Arguments and WorkingDirectory. Every step runs to its end whatever
  the others do. The result for each, in the same order, is its Name, ExitCode and Seconds. A 'pwsh' step that runs
  a script with -File is a pass only when the script reached its end.
#>
function Invoke-MotifParallelSteps {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]] $Step)

    $proofs = @{}
    $index = 0
    $jobs = @(foreach ($one in $Step) {
        $arguments = @($one.Arguments)
        $file = [Array]::IndexOf($arguments, '-File')
        if ($one.File -eq 'pwsh' -and $file -ge 0) {
            $rest = @($arguments | Select-Object -Skip ($file + 2))
            $start = Get-MotifScriptStart -Script $arguments[$file + 1] -Argument $rest
            $arguments = $start.Arguments
            $proofs[$index] = $start.Proof
        }
        $index++
        Start-ThreadJob -ThrottleLimit ([Math]::Max(1, $Step.Count)) -ArgumentList $one.File, $arguments, $one.WorkingDirectory -ScriptBlock {
            param([string] $File, [string[]] $ArgumentList, [string] $WorkingDirectory)
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $output = [Collections.Generic.List[string]]::new()
            $code = 1
            try {
                Set-Location -LiteralPath $WorkingDirectory
                & $File @ArgumentList 2>&1 | ForEach-Object { $output.Add("$_") }
                $code = $LASTEXITCODE
            }
            catch { $output.Add("$_") }
            [pscustomobject]@{ ExitCode = $code; Output = $output.ToArray(); Seconds = $clock.Elapsed.TotalSeconds }
        }
    })
    try {
        for ($i = 0; $i -lt $jobs.Count; $i++) {
            $done = Receive-Job -Job $jobs[$i] -Wait
            Write-Host ''
            Write-Host ('--- {0} ({1:N1} s)' -f $Step[$i].Name, $done.Seconds) -ForegroundColor Cyan
            foreach ($line in $done.Output) { Write-Host $line }
            $code = $done.ExitCode
            if ($proofs.ContainsKey($i)) { $code = Get-MotifScriptExit -ExitCode $code -Proof $proofs[$i] -What $Step[$i].Name }
            [pscustomobject]@{ Name = $Step[$i].Name; ExitCode = $code; Seconds = $done.Seconds }
        }
    }
    finally { $jobs | Remove-Job -Force }
}

Export-ModuleMember -Function Invoke-MotifParallelSteps, Invoke-MotifScript, Get-MotifScriptStart, Get-MotifScriptExit
