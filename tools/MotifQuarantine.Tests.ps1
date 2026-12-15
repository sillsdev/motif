Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifQuarantine.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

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

$calls = [System.Collections.Generic.List[int]]::new()
$counting = { param($Number) $calls.Add($Number); [pscustomobject]@{ State = 'closed' } }
$v = Test-QuarantineIssue -Trait @(New-Trait 'A.One' 2; New-Trait 'A.Two' 2) -Lookup $counting
Assert-True ($v.Failed -and $v.Closed.Count -eq 2 -and $v.Lines.Count -eq 2) 'Two tests on one closed issue must both be listed.'
Assert-True ($calls.Count -eq 1) 'One issue must be asked about once.'

Write-Host 'MotifQuarantine tests passed'
