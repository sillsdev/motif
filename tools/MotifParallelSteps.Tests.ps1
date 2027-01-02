# Tests for MotifParallelSteps.psm1; throws on failure.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# A shell's background job ignores SIGINT, and so would the children the interrupt cases signal.
if ($IsLinux -and (@(Get-Content /proc/self/status) -match '^SigIgn:')[0] -match '[2367aAbBeEfF]$') {
    & env --default-signal=INT "$PSHOME/pwsh" -NoProfile -File $PSCommandPath
    exit $LASTEXITCODE
}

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

    # Through the wrapper a script passes or fails as under pwsh -File, also if it never starts.
    $cases = [ordered]@{
        parse = 'if ('; req = "#Requires -Modules NoSuchModuleX`n'ran'"; bind = 'param([int]$n) $n'; missing = $null; ok = "'ok'"
        nonterm = 'Write-Error x'; throw = 'throw "x"'; stop = "`$ErrorActionPreference = 'Stop'; Write-Error x"
        e0 = 'exit 0'; e3 = 'exit 3'; native = 'sh -c "exit 5"; "after"'; natlast = '"x"; sh -c "exit 5"'
        natnonterm = 'sh -c "exit 5"; "x"; Write-Error y'; natthrow = 'sh -c "exit 5"; throw "x"'
        args = 'param([switch] $Full, [string] $Name) if ($Full -and $Name -ceq "a b") { exit 7 }; exit 8'
        boolfalse = 'param([switch] $Flag) if ($Flag) { exit 9 }; exit 4'
        booltrue = 'param([switch] $Flag) if ($Flag) { exit 9 }; exit 4'
    }
    if ($IsWindows) { foreach ($name in @($cases.Keys -like 'nat*')) { $cases[$name] = $cases[$name] -replace 'sh -c', 'cmd /c' } }
    $runs = @(foreach ($name in $cases.Keys) {
        $file = Join-Path $root "$name.ps1"
        if ($null -ne $cases[$name]) { Set-Content -LiteralPath $file -Value $cases[$name] }
        $given = @(if ($name -ceq 'bind') { '-n', 'abc' } elseif ($name -ceq 'args') { '-Full', '-Name', 'a b' } elseif ($name -ceq 'boolfalse') { '-Flag:$false' } elseif ($name -ceq 'booltrue') { '-Flag:$true' })
        $start = Get-MotifScriptStart -Script $file -Argument $given
        @{ Name = $name; Way = 'direct'; Arguments = @('-NoProfile', '-File', $file) + $given }
        @{ Name = $name; Way = 'wrapped'; Arguments = $start.Arguments; Proof = $start.Proof }
    })
    $codes = @{}
    $runs | ForEach-Object -ThrottleLimit 10 -Parallel {
        $arguments = $_.Arguments
        $null = & pwsh @arguments 2>&1
        @{ Run = $_; Code = $LASTEXITCODE }
    } | ForEach-Object {
        $code = $_.Code
        if ($_.Run.Way -ceq 'wrapped') { $code = Get-MotifScriptExit -ExitCode $code -Proof $_.Run.Proof -What $_.Run.Name 6>$null }
        $codes["$($_.Run.Name) $($_.Run.Way)"] = $code
    }
    $differing = @(foreach ($name in $cases.Keys) {
        $direct, $wrapped = $codes["$name direct"], $codes["$name wrapped"]
        $agree = if ($name -ceq 'boolfalse') { $wrapped -eq 4 } elseif ($name -ceq 'booltrue') { $wrapped -eq 9 } elseif ($name -cin 'e0', 'e3', 'args') { $direct -eq $wrapped } else { ($direct -eq 0) -eq ($wrapped -eq 0) }
        if (-not $agree) { "$name direct=$direct wrapped=$wrapped" }
    })
    Assert-True ($differing.Count -eq 0) "the wrapper changes the outcome: $($differing -join '; ')"

    # Any tool script may be a hygiene step; a new PowerShell start goes through the wrapper.
    $repo = Split-Path -Parent $PSScriptRoot
    $path = @('build.ps1') + @(Get-ChildItem -Path $PSScriptRoot -Recurse -Include *.ps1, *.psm1 |
        Where-Object Name -NotMatch '^Test-|\.Tests\.ps1$' | ForEach-Object { [IO.Path]::GetRelativePath($repo, $_.FullName) -replace '\\', '/' })
    $found = @(foreach ($name in $path) {
        $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $name), [ref] $null, [ref] $null)
        $count = @($ast.FindAll({ param($node)
                ($node -is [Management.Automation.Language.StringConstantExpressionAst] -or
                    $node -is [Management.Automation.Language.ExpandableStringExpressionAst]) -and
                $node.Value -match '(^|[/\\])(pwsh|powershell)(\.exe)?$' }, $true)).Count
        if ($count -gt 0) { "${name}=$count" }
    }) | Sort-Object
    # build.ps1: three hygiene steps. The media and test-retry scripts are not on the pre-push path.
    $known = 'build.ps1=3', 'tools/Build-Media.ps1=2', 'tools/Invoke-TestsClassifyingFailures.ps1=2',
        'tools/MotifCheckKey.psm1=2', 'tools/MotifParallelSteps.psm1=2'
    Assert-True (($found -join ' ') -ceq ($known -join ' ')) `
        "start PowerShell through Invoke-MotifScript or a parallel step, then list it here: $($found -join ' ')"

    $missing = @(Invoke-MotifParallelSteps -Step @{ Name = 'absent'; File = 'motif-no-such-tool'; Arguments = @(); WorkingDirectory = $root } 6>$null)
    Assert-True ($missing[0].ExitCode -ne 0) 'a step that cannot start fails'
    Assert-True (@(Invoke-MotifParallelSteps -Step @()).Count -eq 0) 'no steps give no results'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }

Write-Host 'Parallel step checks passed.'
