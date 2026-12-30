Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Runs independent check commands at the same time and prints each one's output whole, in the order given.

  .DESCRIPTION
  Each step is a hashtable with Name, File, Arguments and WorkingDirectory. Every step runs to its end whatever
  the others do. The result for each, in the same order, is its Name, ExitCode and Seconds.
#>
function Invoke-MotifParallelSteps {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]] $Step)

    $jobs = @(foreach ($one in $Step) {
        Start-ThreadJob -ThrottleLimit ([Math]::Max(1, $Step.Count)) -ArgumentList $one.File, @($one.Arguments), $one.WorkingDirectory -ScriptBlock {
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
            [pscustomobject]@{ Name = $Step[$i].Name; ExitCode = $done.ExitCode; Seconds = $done.Seconds }
        }
    }
    finally { $jobs | Remove-Job -Force }
}

Export-ModuleMember -Function Invoke-MotifParallelSteps
