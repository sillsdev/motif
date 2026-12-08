# Tests for MotifBuildReceipts.psm1; no dotnet build, no stile.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($IsWindows) { Write-Host 'MotifBuildReceipts tests skipped on Windows.'; return }
Import-Module (Join-Path $PSScriptRoot 'MotifBuildReceipts.psm1') -Force

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -ne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

$saved = $env:MOTIF_ADMIT_MAX_WAIT_SECONDS
$base = Join-Path ([IO.Path]::GetTempPath()) ("motif-receipts-test-" + [guid]::NewGuid().ToString('N'))
try {
    $env:MOTIF_ADMIT_MAX_WAIT_SECONDS = $null
    Assert-Equal 7200 (Get-MotifAdmitMaxWaitSeconds) 'Unset means the default wait.'
    $env:MOTIF_ADMIT_MAX_WAIT_SECONDS = ''
    Assert-Equal 7200 (Get-MotifAdmitMaxWaitSeconds) 'Empty means the default wait.'
    $env:MOTIF_ADMIT_MAX_WAIT_SECONDS = 'soon'
    Assert-Equal 7200 (Get-MotifAdmitMaxWaitSeconds) 'Garbage means the default wait.'
    $env:MOTIF_ADMIT_MAX_WAIT_SECONDS = '0'
    Assert-Equal 7200 (Get-MotifAdmitMaxWaitSeconds) 'Zero means the default wait.'
    $env:MOTIF_ADMIT_MAX_WAIT_SECONDS = '90'
    Assert-Equal 90 (Get-MotifAdmitMaxWaitSeconds) 'A positive number is used.'

    New-Item -ItemType Directory -Path $base | Out-Null
    & git -C $base init -q
    & (Get-Module MotifBuildReceipts) { $script:ReceiptMaxLines = 20; $script:ReceiptKeepLines = 10 }
    for ($i = 1; $i -le 25; $i++) { Add-MotifReceipt -RepoRoot $base -Log runs -Value @{ n = $i; padding = ('x' * 100) } }
    $lines = @(Get-Content -LiteralPath (Join-Path $base '.git/motif-build-receipts/runs.jsonl'))
    if ($lines.Count -gt 20 -or $lines.Count -lt 10) { throw "The log is capped, got $($lines.Count) lines." }
    Assert-Equal 25 (($lines[-1] | ConvertFrom-Json).n) 'The newest line survives the trim.'
}
finally {
    $env:MOTIF_ADMIT_MAX_WAIT_SECONDS = $saved
    Remove-Item -LiteralPath $base -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'MotifBuildReceipts tests passed.'
