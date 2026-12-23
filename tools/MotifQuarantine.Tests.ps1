Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifQuarantine.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }
# A child pwsh can crash by itself (exit 134; #2190). Run it once more; the second answer stands.
# A child pwsh can crash by itself (exit 134, stack overflow; #2190). Run it once more; the second answer stands.
function Invoke-ChildOnceMoreOnCrash([string] $Name, [scriptblock] $Run) {
    $result = & $Run
    if ($result.Code -ne 134) { return $result }
    Write-Warning "CHILD CRASH (#2190): $Name ended with exit 134; running it once more. Output of the crashed run:`n$($result.Output)"
    return & $Run
}

foreach ($case in @(
        @{ Codes = 134, 1; Code = 1; Runs = 2; Warnings = 1 }
        @{ Codes = 134, 134; Code = 134; Runs = 2; Warnings = 1 }
        @{ Codes = @(1); Code = 1; Runs = 1; Warnings = 0 })) {
    $seen = [System.Collections.Generic.List[int]]::new()
    $all = @(Invoke-ChildOnceMoreOnCrash 'stub' {
            $seen.Add($case.Codes[$seen.Count])
            [pscustomobject]@{ Code = $seen[$seen.Count - 1]; Output = 'Stack overflow.' }
        } 3>&1)
    $warnings = @($all | Where-Object { $_ -is [System.Management.Automation.WarningRecord] })
    $answer = @($all | Where-Object { $_ -isnot [System.Management.Automation.WarningRecord] })[0]
    Assert-True ($answer.Code -eq $case.Code -and $seen.Count -eq $case.Runs -and $warnings.Count -eq $case.Warnings) `
        "Exit codes $($case.Codes -join ', '): got code $($answer.Code), $($seen.Count) run(s), $($warnings.Count) warning(s)."
    if ($case.Warnings) { Assert-True ("$($warnings[0])" -match 'CHILD CRASH' -and "$($warnings[0])" -match 'Stack overflow') 'The first crash must be logged.' }
}

# The parser: method and class-level traits, both trait names, and a malformed value.
$dir = Join-Path ([IO.Path]::GetTempPath()) "quarantine-tests-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $dir | Out-Null
try {
    $source = Join-Path $dir 'SampleTests.cs'
    [IO.File]::WriteAllText($source, @'
public sealed class SampleTests
{
    private sealed class Helper { }

    [Trait("Quarantine", "#504")]
    [Fact]
    public void First() { }

    [Trait("QuarantineOffLinux", "#7")]
    [Theory]
    [InlineData(1)]
    public async Task Second(int n) { }
}

[Trait("Quarantine", "#9")]
public sealed class WholeClass { }
'@)
    $found = @(Get-QuarantineTrait -Path $source)
    Assert-True ($found.Count -eq 3) "Expected 3 traits, got $($found.Count)."
    Assert-True ($found[0].Test -eq 'SampleTests.First' -and $found[0].Issue -eq 504 -and $found[0].Trait -eq 'Quarantine') "First trait wrong: $($found[0] | Out-String)"
    Assert-True ($found[1].Test -eq 'SampleTests.Second' -and $found[1].Trait -eq 'QuarantineOffLinux') 'A theory with data attributes must name its method.'
    Assert-True ($found[2].Test -eq 'WholeClass') 'A class-level trait must name the class.'

    $bad = Join-Path $dir 'BadTests.cs'
    [IO.File]::WriteAllText($bad, 'public class B { [Trait("Quarantine", "504")] [Fact] public void M() { } }')
    $threw = $false
    try { Get-QuarantineTrait -Path $bad | Out-Null } catch { $threw = $_.Exception.Message -match 'must be the open issue' }
    Assert-True $threw 'A trait without # must be refused.'

    # A trait that is not one literal must fail as "couldn't check", naming file and line.
    $forms = [ordered]@{
        constant      = 'Trait(Traits.Quarantine, "#5")'
        concatenation = 'Trait("Quarantine", "#" + "5")'
        'two on one'  = 'Trait("Quarantine", "#5"), Trait("Quarantine", "#6")'
    }
    foreach ($form in $forms.Keys) {
        $odd = Join-Path $dir 'OddTests.cs'
        [IO.File]::WriteAllText($odd, "public class O {`n    [$($forms[$form])]`n    [Fact] public void M() { }`n}")
        $message = ''
        try { Get-QuarantineTrait -Path $odd -RelativeTo $dir | Out-Null } catch { $message = $_.Exception.Message }
        Assert-True ($message -match "COULDN'T CHECK OddTests\.cs:2 ") "A $form trait must name file and line: $message"
    }
} finally { Remove-Item -LiteralPath $dir -Recurse -Force }

# The digest, with a fake GitHub answer per issue.
function New-Trait([string] $Test, [int] $Issue) { [pscustomobject]@{ Trait = 'Quarantine'; Issue = $Issue; Test = $Test; File = "tests/$Test.cs" } }
$fake = {
    param($Number)
    switch ($Number) {
        1 { [pscustomobject]@{ State = 'open' } }
        2 { [pscustomobject]@{ State = 'closed' } }
        3 { [pscustomobject]@{ State = 'missing' } }
        4 { throw 'gh api failed: could not resolve host' }
        5 { [pscustomobject]@{ Other = 'rate limited' } }
        6 { $null }
        7 { [pscustomobject]@{ State = 'pullrequest' } }
    }
}

$v = Test-QuarantineIssue -Trait @(New-Trait 'A.Open' 1) -Lookup $fake
Assert-True (-not $v.Failed -and $v.Lines.Count -eq 0) 'An open issue must be clean.'

$v = Test-QuarantineIssue -Trait @(New-Trait 'A.Closed' 2) -Lookup $fake
Assert-True ($v.Failed -and $v.Closed.Count -eq 1) 'A closed issue must fail.'
Assert-True ($v.Lines[0] -match 'A\.Closed' -and $v.Lines[0] -match 'tests/A\.Closed\.cs' -and $v.Lines[0] -match '#2' -and $v.Lines[0] -match 'closed') "Closed line must name test, file and issue: $($v.Lines[0])"

$v = Test-QuarantineIssue -Trait @(New-Trait 'A.Gone' 3) -Lookup $fake
Assert-True ($v.Failed -and $v.Missing.Count -eq 1 -and $v.Closed.Count -eq 0) 'A missing issue must fail as missing.'
Assert-True ($v.Lines[0] -match 'does not exist' -and $v.Lines[0] -notmatch 'closed') "Missing line wrong: $($v.Lines[0])"

$v = Test-QuarantineIssue -Trait @(New-Trait 'A.Open' 1; New-Trait 'A.Down' 4) -Lookup $fake
Assert-True ($v.Failed -and $v.Unchecked.Count -eq 1) 'An unreachable GitHub must fail the check.'
Assert-True ($v.Lines[0] -match "COULDN'T CHECK" -and $v.Lines[0] -match 'could not resolve host') "Unreachable line wrong: $($v.Lines[0])"

foreach ($n in 5, 6) {
    $v = Test-QuarantineIssue -Trait @(New-Trait 'A.Odd' $n) -Lookup $fake
    Assert-True ($v.Failed -and $v.Unchecked.Count -eq 1 -and $v.Lines[0] -match "COULDN'T CHECK") "An incomplete answer for #$n must be reported as not checked."
}

$v = Test-QuarantineIssue -Trait @(New-Trait 'A.Pull' 7) -Lookup $fake
Assert-True ($v.Failed -and $v.PullRequest.Count -eq 1 -and $v.Closed.Count -eq 0) 'A pull request must fail.'
Assert-True ($v.Lines[0] -match 'pull request, not an issue') "Pull request line wrong: $($v.Lines[0])"

$calls = [System.Collections.Generic.List[int]]::new()
$counting = { param($Number) $calls.Add($Number); [pscustomobject]@{ State = 'closed' } }
$v = Test-QuarantineIssue -Trait @(New-Trait 'A.One' 2; New-Trait 'A.Two' 2) -Lookup $counting
Assert-True ($v.Failed -and $v.Closed.Count -eq 2 -and $v.Lines.Count -eq 2) 'Two tests on one closed issue must both be listed.'
Assert-True ($calls.Count -eq 1) 'One issue must be asked about once.'

# The script, with a fake gh on PATH answering from a body file and an exit code.
$work = Join-Path ([IO.Path]::GetTempPath()) "quarantine-script-$([guid]::NewGuid().ToString('N'))"
# Tests below a bin folder, as on Windows (TEMP is <repo>/bin/t), must still be read.
$testsDir = Join-Path $work 'bin/t/tests'
New-Item -ItemType Directory -Path (Join-Path $work 'bin'), $testsDir | Out-Null
try {
    [IO.File]::WriteAllText((Join-Path $testsDir 'T.cs'), "public class T {`n    [Trait(""Quarantine"", ""#42"")]`n    [Fact] public void M() { }`n}")
    if ($IsWindows) {
        [IO.File]::WriteAllText((Join-Path $work 'bin/gh.cmd'), "@echo off`r`ntype ""%FAKE_GH_BODY%""`r`nexit /b %FAKE_GH_EXIT%`r`n")
    } else {
        $fakeGh = Join-Path $work 'bin/gh'
        [IO.File]::WriteAllText($fakeGh, "#!/bin/sh`ncat ""`$FAKE_GH_BODY""`nexit `$FAKE_GH_EXIT`n")
        chmod +x $fakeGh
    }
    $bodyFile = Join-Path $work 'body.txt'
    $cases = @(
        @{ Name = 'open'; Body = '{"state":"open"}'; Exit = 0; Code = 0; Match = '1 quarantine trait\(s\) checked[\s\S]*names an open issue' }
        @{ Name = 'closed'; Body = '{"state":"closed"}'; Exit = 0; Code = 1; Match = 'T\.M \(.*T\.cs\) is quarantined on #42, which is closed' }
        @{ Name = '404'; Body = 'gh: Not Found (HTTP 404)'; Exit = 1; Code = 1; Match = 'does not exist' }
        @{ Name = '401'; Body = 'gh: Bad credentials (HTTP 401)'; Exit = 1; Code = 1; Match = "COULDN'T CHECK .*HTTP 401" }
        @{ Name = 'no state'; Body = '{"message":"hello"}'; Exit = 0; Code = 1; Match = "COULDN'T CHECK" }
        @{ Name = 'pull request'; Body = '{"state":"open","pull_request":{}}'; Exit = 0; Code = 1; Match = 'pull request, not an issue' }
    )
    foreach ($case in $cases) {
        [IO.File]::WriteAllText($bodyFile, $case.Body)
        $env:FAKE_GH_BODY = $bodyFile
        $env:FAKE_GH_EXIT = [string]$case.Exit
        $saved = $env:PATH
        $env:PATH = (Join-Path $work 'bin') + [IO.Path]::PathSeparator + $saved
        try {
            $child = Invoke-ChildOnceMoreOnCrash "gh answer '$($case.Name)'" {
                $output = & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check-stale-quarantine.ps1') -Repo 'o/r' -TestsRoot $testsDir 2>&1 | Out-String
                [pscustomobject]@{ Code = $LASTEXITCODE; Output = $output }
            }
            $out = $child.Output
            $code = $child.Code
        } finally { $env:PATH = $saved }
        Assert-True ($code -eq $case.Code) "gh answer '$($case.Name)': exit $code, expected $($case.Code). $out"
        Assert-True ($out -match $case.Match) "gh answer '$($case.Name)' printed: $out"
    }
} finally {
    Remove-Item Env:FAKE_GH_BODY, Env:FAKE_GH_EXIT -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $work -Recurse -Force
}

Write-Host 'MotifQuarantine tests passed'
