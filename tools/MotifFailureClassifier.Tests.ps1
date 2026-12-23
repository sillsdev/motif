Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifFailureClassifier.psm1') -Force
function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

$repoRoot = Split-Path -Parent $PSScriptRoot
$configuration = 'FailureClassifierTest' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$binRoot = Join-Path $repoRoot "bin/$configuration"
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("MotifFailureClassifier-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null

function New-Trx([string] $Path, [hashtable] $Outcomes) {
    New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
    $rows = foreach ($entry in $Outcomes.GetEnumerator()) {
        "<UnitTestResult testName=""$($entry.Key)"" outcome=""$($entry.Value)"" />"
    }
    Set-Content -LiteralPath $Path "<TestRun xmlns=""http://microsoft.com/schemas/VisualStudio/TeamTest/2010""><Results>$($rows -join '')</Results></TestRun>"
}

try {
    # Names, grouping by project and the rerun filter.
    Assert-True ((Get-MotifTestBaseName 'A.B.Method(x: 1, y: "a(b)")') -ceq 'A.B.Method') 'A theory row is not reduced to its method.'
    $trxRoot = Join-Path $scratch 'results'
    New-Trx (Join-Path $trxRoot 'P.One.shard1/P.One.shard1.trx') @{ 'N.C.Fails(a: 1)' = 'Failed'; 'N.C.Fails(a: 2)' = 'Failed'; 'N.C.Skips' = 'NotExecuted'; 'N.C.Fine' = 'Passed' }
    New-Trx (Join-Path $trxRoot 'P.Two/P.Two.trx') @{ 'M.D.Other' = 'Timeout' }
    $failed = @(Get-MotifFailedTests -ResultsDirectory $trxRoot)
    Assert-True ($failed.Count -eq 2) "Expected two failed tests, got $($failed.Count)."
    Assert-True ($failed[0].Project -ceq 'P.One' -and $failed[0].BaseName -ceq 'N.C.Fails') 'The shard suffix or theory rows were not folded.'
    Assert-True ((Get-MotifRerunFilter -BaseName @('A.B', 'C.D')) -ceq 'FullyQualifiedName~A.B|FullyQualifiedName~C.D') 'The rerun filter is wrong.'

    # A rerun that passes the test, misses it, or fails one row.
    $passed = @([pscustomobject]@{ Project = 'P.One'; BaseName = 'N.C.Fails'; Outcome = 'Passed' })
    Assert-True (@(Get-MotifStillFailing -Failed $failed[0] -RerunResult $passed).Count -eq 0) 'A passing rerun was called failing.'
    Assert-True (@(Get-MotifStillFailing -Failed $failed[0] -RerunResult @()).Count -eq 1) 'A test the rerun never ran was called passing.'
    $mixed = $passed + [pscustomobject]@{ Project = 'P.One'; BaseName = 'N.C.Fails'; Outcome = 'Failed' }
    Assert-True (@(Get-MotifStillFailing -Failed $failed[0] -RerunResult $mixed).Count -eq 1) 'A rerun with a failed row was called passing.'

    # Only a plain test failure is rerun.
    Assert-True (-not (Test-MotifNonTestFailure @('  P.One.shard1   3.0 s  passed 4  failed 2', '    P.One.shard1 did not finish cleanly, so tests may not have run: dotnet test exited with code 1'))) 'A plain failure was refused a rerun.'
    Assert-True (Test-MotifNonTestFailure @('    P.One did not finish cleanly, so tests may not have run: dotnet test exited with code 1; test host aborted: crashed')) 'A crash was rerun.'
    Assert-True (-not (Test-MotifNonTestFailure @('', 'plain'))) 'A blank log line broke the classifier.'
    Assert-True (Test-MotifNonTestFailure @('  offline restore FAILED with exit code 1')) 'A tooling regression was rerun.'
    Assert-True (Test-MotifNonTestFailure @('    reported zero test results (a shard with none means too many shards)')) 'A shard with no results was rerun.'

    # Issues: one per title and kind, a comment on the open one.
    $calls = [System.Collections.Generic.List[string]]::new()
    $none = { param($a) $calls.Add($a -join ' '); if ($a[1] -eq 'list') { '[]' } }
    Publish-MotifTestIssue -Kind Flaky -TestName 'N.C.Fails' -RunUrl 'https://run' -Gh $none
    Assert-True (@($calls | Where-Object { $_ -like 'issue create --title Flaky test: N.C.Fails*' }).Count -eq 1) 'A new flaky test did not create an issue.'
    $calls.Clear()
    Publish-MotifTestIssue -Kind Broken -TestName 'N.C.Fails' -RunUrl 'https://run' -Gh $none
    Assert-True (@($calls | Where-Object { $_ -like 'issue create --title Failing test: N.C.Fails --label failing-test*' }).Count -eq 1) 'A new broken test did not create an issue.'
    $calls.Clear()
    Publish-MotifTestIssue -Kind Nightly -TestName 'package-windows' -RunUrl 'https://run' -Gh $none
    Assert-True (@($calls | Where-Object { $_ -like 'issue create --title Nightly failure: package-windows --label failing-test --body The nightly job failed: package-windows*https://run' }).Count -eq 1) 'A failed nightly job did not create an issue.'
    $calls.Clear()
    $open = { param($a) $calls.Add($a -join ' '); if ($a[1] -eq 'list') { '[{"number":7,"title":"Flaky test: N.C.Fails"},{"number":8,"title":"Flaky test: N.C.Fails2"}]' } }
    Publish-MotifTestIssue -Kind Flaky -TestName 'N.C.Fails' -RunUrl 'https://run' -Gh $open
    Assert-True (@($calls | Where-Object { $_ -like 'issue comment 7 *' }).Count -eq 1 -and @($calls | Where-Object { $_ -like 'issue create*' }).Count -eq 0) 'A known flaky test did not comment on its issue.'

    # The driver, with a fake test script: first run fails one test, the rerun classifies it.
    $fake = Join-Path $scratch 'fake-test.ps1'
    Set-Content -LiteralPath $fake @'
param([string] $Configuration, [switch] $SkipBuild, [switch] $All, [string[]] $Project, [string] $Filter, [string] $ResultsSuffix)
$root = Join-Path (Split-Path -Parent (Split-Path -Parent $env:FAKE_DRIVER)) "bin/$Configuration"
function Write-Trx($dir, $outcome) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    Set-Content (Join-Path $dir 'x.trx') "<TestRun xmlns=""http://microsoft.com/schemas/VisualStudio/TeamTest/2010""><Results><UnitTestResult testName=""N.C.Flaky(a: 1)"" outcome=""$outcome"" /></Results></TestRun>"
}
if ($Filter) { Write-Trx (Join-Path $root "test-results-$ResultsSuffix/$Project") $env:FAKE_RERUN_OUTCOME; exit 0 }
Write-Trx (Join-Path $root 'test-results/P.Fake.shard0') 'Failed'
Write-Host ''
if ($env:FAKE_MARKER) { Write-Host $env:FAKE_MARKER }
exit 1
'@
    $driver = Join-Path $repoRoot 'tools/Invoke-TestsClassifyingFailures.ps1'
    $env:FAKE_DRIVER = $driver
    $env:GITHUB_STEP_SUMMARY = Join-Path $scratch 'summary.md'
    $env:FAKE_MARKER = ''
    $env:FAKE_RERUN_OUTCOME = 'Passed'
    $output = & pwsh -NoProfile -File $driver -Configuration $configuration -TestScript $fake 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -ne 0) "A test that failed once and passed on rerun did not fail the run: $output"
    Assert-True ($output -match '::warning title=flaky: passed on rerun::N\.C\.Flaky') 'The flaky warning is missing.'
    Assert-True ((Get-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Raw) -match 'flaky: passed on rerun: `N\.C\.Flaky`') 'The summary does not list the flaky test.'

    $env:FAKE_RERUN_OUTCOME = 'Failed'
    $output = & pwsh -NoProfile -File $driver -Configuration $configuration -TestScript $fake 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -ne 0 -and $output -match '::error::broken') "A test that failed twice was not reported broken: $output"

    $env:FAKE_RERUN_OUTCOME = 'Passed'
    $env:FAKE_MARKER = '  offline restore FAILED with exit code 1'
    $output = & pwsh -NoProfile -File $driver -Configuration $configuration -TestScript $fake 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -ne 0 -and $output -notmatch 'rerunning') "A tooling failure was rerun: $output"
    Write-Host 'MotifFailureClassifier tests passed.'
}
finally {
    foreach ($name in 'FAKE_DRIVER', 'FAKE_MARKER', 'FAKE_RERUN_OUTCOME', 'GITHUB_STEP_SUMMARY') { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $scratch, $binRoot -Recurse -Force -ErrorAction SilentlyContinue
}
