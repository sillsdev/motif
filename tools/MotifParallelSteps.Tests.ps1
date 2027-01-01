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

    # A script that takes a stop signal exits 0 half way, which is no pass.
    if ($IsLinux) {
        Set-Content -LiteralPath (Join-Path $root 'stop me.ps1') -Value 'param([switch] $Stop) if ($Stop) { & /bin/kill -INT $PID; Start-Sleep -Seconds 5 } else { exit 0 }'
        $step = @{ Name = 'stopped'; File = 'pwsh'; WorkingDirectory = $root; Arguments = @('-NoProfile', '-File', (Join-Path $root 'stop me.ps1')) }
        Assert-True (@(Invoke-MotifParallelSteps -Step $step 6>$null)[0].ExitCode -eq 0) 'a script that reaches its end passes'
        $step.Arguments += '-Stop'
        Assert-True (@(Invoke-MotifParallelSteps -Step $step 6>$null)[0].ExitCode -ne 0) 'a script stopped half way fails'
    }

    # Every place on the pre-push path that names PowerShell, each of them started through the wrapper.
    $repo = Split-Path -Parent $PSScriptRoot
    $path = @('build.ps1', 'tools/Check-GrammarData.ps1', 'tools/DocsHygiene/Check-Docs.ps1', 'tools/Report-Costs.ps1') +
        @(Get-ChildItem -Path $PSScriptRoot -Filter '*.psm1' | ForEach-Object { "tools/$($_.Name)" })
    $found = @(foreach ($name in $path) {
        $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $name), [ref] $null, [ref] $null)
        $count = @($ast.FindAll({ param($node)
                ($node -is [Management.Automation.Language.StringConstantExpressionAst] -or
                    $node -is [Management.Automation.Language.ExpandableStringExpressionAst]) -and
                $node.Value -match '(^|[/\\])(pwsh|powershell)(\.exe)?$' }, $true)).Count
        if ($count -gt 0) { "${name}=$count" }
    }) | Sort-Object
    # build.ps1: three hygiene steps. MotifCheckKey: the two keyed starts. MotifParallelSteps: the helper itself.
    $known = 'build.ps1=3', 'tools/MotifCheckKey.psm1=2', 'tools/MotifParallelSteps.psm1=2'
    Assert-True (($found -join ' ') -ceq ($known -join ' ')) `
        "start PowerShell through Invoke-MotifScript or a parallel step, then list it here: $($found -join ' ')"

    $missing = @(Invoke-MotifParallelSteps -Step @{ Name = 'absent'; File = 'motif-no-such-tool'; Arguments = @(); WorkingDirectory = $root } 6>$null)
    Assert-True ($missing[0].ExitCode -ne 0) 'a step that cannot start fails'
    Assert-True (@(Invoke-MotifParallelSteps -Step @()).Count -eq 0) 'no steps give no results'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }

Write-Host 'Parallel step checks passed.'
