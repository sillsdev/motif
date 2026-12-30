# Tests for MotifParallelSteps.psm1; throws on failure.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifParallelSteps.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw "Parallel steps: $Message" } }

$root = Join-Path ([IO.Path]::GetTempPath()) "motif-parallel-steps-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Force -Path $root
try {
    # Each step waits for the other's marker, so both pass only when they run at the same time.
    function New-Step([string] $Name, [string] $Other, [int] $Code) {
        $script = "Set-Content '$Name' up; `$end = (Get-Date).AddSeconds(60); " +
            "while (-not (Test-Path '$Other')) { if ((Get-Date) -gt `$end) { exit 9 }; Start-Sleep -Milliseconds 50 }; " +
            "Write-Output '$Name first'; [Console]::Error.WriteLine('$Name second'); exit $Code"
        @{ Name = $Name; File = 'pwsh'; Arguments = @('-NoProfile', '-Command', $script); WorkingDirectory = $root }
    }
    $records = @(Invoke-MotifParallelSteps -Step (New-Step 'one' 'two' 3), (New-Step 'two' 'one' 4) 6>&1)
    $results = @($records | Where-Object { $_ -isnot [Management.Automation.InformationRecord] })
    $printed = @($records | Where-Object { $_ -is [Management.Automation.InformationRecord] } | ForEach-Object { "$_" }) -join "`n"

    Assert-True (($results.Name -join ',') -eq 'one,two') "results keep the given order: $($results.Name -join ',')"
    Assert-True (($results.ExitCode -join ',') -eq '3,4') "every step's failure is reported: $($results.ExitCode -join ',')"
    Assert-True ($printed -match '(?s)--- one .*one first.*one second.*--- two .*two first.*two second') `
        "each step's output is whole and in the given order:`n$printed"

    $missing = @(Invoke-MotifParallelSteps -Step @{ Name = 'absent'; File = 'motif-no-such-tool'; Arguments = @(); WorkingDirectory = $root } 6>$null)
    Assert-True ($missing[0].ExitCode -ne 0) 'a step that cannot start fails'
    Assert-True (@(Invoke-MotifParallelSteps -Step @()).Count -eq 0) 'no steps give no results'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }

Write-Host 'Parallel step checks passed.'
