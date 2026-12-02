Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifFlakyRetry.psm1') -Force
function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

$repoRoot = Split-Path -Parent $PSScriptRoot
$configuration = 'FlakyRetryTest' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$binRoot = Join-Path $repoRoot "bin/$configuration"
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("MotifFlakyRetry-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null

function New-Trx([string] $Path, [hashtable] $Outcomes) {
    New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
    $rows = foreach ($entry in $Outcomes.GetEnumerator()) {
        "<UnitTestResult testName=""$($entry.Key)"" outcome=""$($entry.Value)"" />"
    }
    Set-Content -LiteralPath $Path "<TestRun xmlns=""http://microsoft.com/schemas/VisualStudio/TeamTest/2010""><Results>$($rows -join '')</Results></TestRun>"
}

try {
    # Names, grouping by project and the retry filter.
    Assert-True ((Get-MotifTestBaseName 'A.B.Method(x: 1, y: "a(b)")') -ceq 'A.B.Method') 'A theory row is not reduced to its method.'
    $trxRoot = Join-Path $scratch 'results'
    New-Trx (Join-Path $trxRoot 'P.One.shard1/P.One.shard1.trx') @{ 'N.C.Fails(a: 1)' = 'Failed'; 'N.C.Fails(a: 2)' = 'Failed'; 'N.C.Skips' = 'NotExecuted'; 'N.C.Fine' = 'Passed' }
    New-Trx (Join-Path $trxRoot 'P.Two/P.Two.trx') @{ 'M.D.Other' = 'Timeout' }
    $failed = @(Get-MotifFailedTests -ResultsDirectory $trxRoot)
    Assert-True ($failed.Count -eq 2) "Expected two failed tests, got $($failed.Count)."
    Assert-True ($failed[0].Project -ceq 'P.One' -and $failed[0].BaseName -ceq 'N.C.Fails') 'The shard suffix or theory rows were not folded.'
    Assert-True ((Get-MotifRetryFilter -BaseName @('A.B', 'C.D')) -ceq 'FullyQualifiedName~A.B|FullyQualifiedName~C.D') 'The retry filter is wrong.'

    # A retry that passes the test, misses it, or fails one row.
    $passed = @([pscustomobject]@{ Project = 'P.One'; BaseName = 'N.C.Fails'; Outcome = 'Passed' })
    Assert-True (@(Get-MotifStillFailing -Failed $failed[0] -RetryResult $passed).Count -eq 0) 'A passing retry was called failing.'
    Assert-True (@(Get-MotifStillFailing -Failed $failed[0] -RetryResult @()).Count -eq 1) 'A test the retry never ran was called passing.'
    $mixed = $passed + [pscustomobject]@{ Project = 'P.One'; BaseName = 'N.C.Fails'; Outcome = 'Failed' }
    Assert-True (@(Get-MotifStillFailing -Failed $failed[0] -RetryResult $mixed).Count -eq 1) 'A retry with a failed row was called passing.'

    # Only a plain test failure is retried.
    Assert-True (-not (Test-MotifNonTestFailure @('  P.One.shard1   3.0 s  passed 4  failed 2', '    P.One.shard1 did not finish cleanly, so tests may not have run: dotnet test exited with code 1'))) 'A plain failure was refused a retry.'
    Assert-True (Test-MotifNonTestFailure @('    P.One did not finish cleanly, so tests may not have run: dotnet test exited with code 1; test host aborted: crashed')) 'A crash was retried.'
    Assert-True (-not (Test-MotifNonTestFailure @('', 'plain'))) 'A blank log line broke the classifier.'
    Assert-True (Test-MotifNonTestFailure @('  offline restore FAILED with exit code 1')) 'A tooling regression was retried.'
    Assert-True (Test-MotifNonTestFailure @('    reported zero test results (a shard with none means too many shards)')) 'A shard with no results was retried.'

    # Issues: one per title, a comment on the open one.
    $calls = [System.Collections.Generic.List[string]]::new()
    $none = { param($a) $calls.Add($a -join ' '); if ($a[1] -eq 'list') { '[]' } }
    Publish-MotifFlakyIssue -TestName 'N.C.Fails' -RunUrl 'https://run' -Gh $none
    Assert-True (@($calls | Where-Object { $_ -like 'issue create --title Flaky test: N.C.Fails*' }).Count -eq 1) 'A new flaky test did not create an issue.'
    $calls.Clear()
    $open = { param($a) $calls.Add($a -join ' '); if ($a[1] -eq 'list') { '[{"number":7,"title":"Flaky test: N.C.Fails"},{"number":8,"title":"Flaky test: N.C.Fails2"}]' } }
    Publish-MotifFlakyIssue -TestName 'N.C.Fails' -RunUrl 'https://run' -Gh $open
    Assert-True (@($calls | Where-Object { $_ -like 'issue comment 7 *' }).Count -eq 1 -and @($calls | Where-Object { $_ -like 'issue create*' }).Count -eq 0) 'A known flaky test did not comment on its issue.'

    # The driver, with a fake test script: first run fails one test, the retry decides.
    $fake = Join-Path $scratch 'fake-test.ps1'
    Set-Content -LiteralPath $fake @'
param([string] $Configuration, [switch] $SkipBuild, [switch] $All, [string[]] $Project, [string] $Filter, [string] $ResultsSuffix)
$root = Join-Path (Split-Path -Parent (Split-Path -Parent $env:FAKE_DRIVER)) "bin/$Configuration"
function Write-Trx($dir, $outcome) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    Set-Content (Join-Path $dir 'x.trx') "<TestRun xmlns=""http://microsoft.com/schemas/VisualStudio/TeamTest/2010""><Results><UnitTestResult testName=""N.C.Flaky(a: 1)"" outcome=""$outcome"" /></Results></TestRun>"
}
if ($Filter) { Write-Trx (Join-Path $root "test-results-$ResultsSuffix/$Project") $env:FAKE_RETRY_OUTCOME; exit 0 }
Write-Trx (Join-Path $root 'test-results/P.Fake.shard0') 'Failed'
Write-Host ''
if ($env:FAKE_MARKER) { Write-Host $env:FAKE_MARKER }
exit 1
'@
    $driver = Join-Path $repoRoot 'tools/Invoke-TestsWithRetry.ps1'
    $env:FAKE_DRIVER = $driver
    $env:GITHUB_STEP_SUMMARY = Join-Path $scratch 'summary.md'
    $env:FAKE_MARKER = ''
    $env:FAKE_RETRY_OUTCOME = 'Passed'
    $output = & pwsh -NoProfile -File $driver -Configuration $configuration -TestScript $fake 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -eq 0) "A test that passed on retry failed the run: $output"
    Assert-True ($output -match '::warning title=flaky: passed on retry::N\.C\.Flaky') 'The flaky warning is missing.'
    Assert-True ((Get-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Raw) -match 'flaky: passed on retry: `N\.C\.Flaky`') 'The summary does not list the flaky test.'

    $env:FAKE_RETRY_OUTCOME = 'Failed'
    $output = & pwsh -NoProfile -File $driver -Configuration $configuration -TestScript $fake 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -ne 0 -and $output -match '::error::failed twice') "A test that failed twice did not fail the run: $output"

    $env:FAKE_RETRY_OUTCOME = 'Passed'
    $env:FAKE_MARKER = '  offline restore FAILED with exit code 1'
    $output = & pwsh -NoProfile -File $driver -Configuration $configuration -TestScript $fake 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -ne 0 -and $output -notmatch 'retrying') "A tooling failure was retried: $output"
    Write-Host 'MotifFlakyRetry tests passed.'
}
finally {
    foreach ($name in 'FAKE_DRIVER', 'FAKE_MARKER', 'FAKE_RETRY_OUTCOME', 'GITHUB_STEP_SUMMARY') { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $scratch, $binRoot -Recurse -Force -ErrorAction SilentlyContinue
}
